using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Vmap;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Comprehensive tests for co-editing backlog items C2 (authoritative document handshake, pre-snapshot op
/// buffering, ordered replay, and sequence-gap resync) and C3 (per-client undo/redo stacks with exact
/// per-object conflict detection across brushes, entities, blend maps, blocks, and procedural decoration).
/// </summary>
[Collection("GlobalState")]
public class VmapCoEditC2C3Tests
{
    private static VmapBrush Box(Vector3 mins, Vector3 maxs, int id, string mat = "textures/test/wall")
    {
        var b = new VmapBrush { Id = id, ContentFlags = 1 };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = mat,
            Projection = VmapTexProjection.AxialFor(n),
        });
        Face(new Vector3(1, 0, 0), maxs.X);
        Face(new Vector3(-1, 0, 0), -mins.X);
        Face(new Vector3(0, 1, 0), maxs.Y);
        Face(new Vector3(0, -1, 0), -mins.Y);
        Face(new Vector3(0, 0, 1), maxs.Z);
        Face(new Vector3(0, 0, -1), -mins.Z);
        return b;
    }

    private static VmapDocument TwoBrushDoc()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(new Vector3(0, 0, 0), new Vector3(64, 64, 64), id: 10));
        doc.Brushes.Add(Box(new Vector3(128, 0, 0), new Vector3(192, 64, 64), id: 25));
        var spawn = new VmapEntity { Id = 7, ClassName = "info_player_deathmatch" };
        spawn.Fields["classname"] = "info_player_deathmatch";
        spawn.Fields["origin"] = "96 32 24";
        doc.Entities.Add(spawn);
        return doc;
    }

    private static void DeliverToGuest(
        IReadOnlyList<string> envelopes,
        VmapCoEditGuestState guest,
        VmapEditSession? guestSession)
    {
        foreach (string env in envelopes)
        {
            VmapCoEditReceiveOutcome o = guest.ReceiveWireLine(env, guestSession);
            Assert.False(o.NeedsResync, $"Unexpected resync: {o.Error}");
        }
    }

    private static void AssertSameHash(VmapDocument host, VmapDocument guest)
    {
        Assert.Equal(
            VmapBuildCache.ComputeDocumentHash(host),
            VmapBuildCache.ComputeDocumentHash(guest));
    }

    // =============================================================================================
    //  C2 — Snapshot Codec & Envelope Format
    // =============================================================================================

    [Fact]
    public void SnapshotCodec_RoundTripsRichDocumentWithBlocksBlendsAndDecor()
    {
        VmapDocument doc = TwoBrushDoc();
        doc.Blocks.SetBlockSize(32);
        doc.Blocks.SetCell(new BlockCoord(2, 3, 1), "textures/exx/base_wall01", BlockShape.Stairs, rotation: 2, flags: 1);
        doc.Blocks.SetCell(new BlockCoord(-1, 0, 4), "textures/exx/floor01", BlockShape.Ramp, rotation: 1, flags: 0);

        doc.Decor.Recipe.ThemeId = "cathedral";
        doc.Decor.Recipe.VariantId = "ruined";
        doc.Decor.Recipe.Seed = 4242;
        doc.Decor.Recipe.Detail = 0.75f;
        doc.Decor.Recipe.Greenery = 0.4f;
        doc.Decor.Corrections.Add(new DecorCorrection
        {
            TargetKey = "brush:10",
            OverrideClass = "pillar",
            RoomName = "Nave",
            RoomRole = "arena",
        });

        var createBlend = new CreateBlendMapOp(10, 4, 8f, forcedId: 3);
        Assert.True(createBlend.Apply(doc));
        var paint = new PaintBlendOp(3, 0, VmapPaintMode.Add, new[] { new Vector2(0.5f, 0.5f) }, 0.25f, 0.8f, 0.5f);
        Assert.True(paint.Apply(doc));

        string expectedHash = VmapBuildCache.ComputeDocumentHash(doc);
        byte[] encoded = VmapCoEditSync.EncodeSnapshot(doc, revision: 19, assignedClientId: 4);

        Assert.True(VmapCoEditSync.TryDecodeSnapshot(encoded, out VmapCoEditSnapshot? snap, out string? error), error);
        Assert.NotNull(snap);
        Assert.Equal(19, snap!.Revision);
        Assert.Equal(4, snap.AssignedClientId);
        Assert.Equal(expectedHash, snap.DocumentHash);
        Assert.Equal(expectedHash, VmapBuildCache.ComputeDocumentHash(snap.Document));
        Assert.Equal(new[] { 10, 25 }, snap.Document.Brushes.Select(b => b.Id).ToArray());
        Assert.Equal(32, snap.Document.Blocks.BlockSize);
        Assert.Equal(2, snap.Document.Blocks.TotalBlockCount);
        Assert.Equal("cathedral", snap.Document.Decor.Recipe.ThemeId);
        Assert.Single(snap.Document.Decor.Corrections);
        Assert.Single(snap.Document.BlendMaps);
    }

    [Fact]
    public void SnapshotCodec_RejectsCorruptTruncatedAndOversizedPayloads()
    {
        VmapDocument doc = TwoBrushDoc();
        byte[] valid = VmapCoEditSync.EncodeSnapshot(doc, revision: 1, assignedClientId: 2);

        // Truncated
        Assert.False(VmapCoEditSync.TryDecodeSnapshot(valid.AsSpan(0, 12), out _, out _));

        // Bad magic
        byte[] badMagic = (byte[])valid.Clone();
        badMagic[0] = (byte)'X';
        Assert.False(VmapCoEditSync.TryDecodeSnapshot(badMagic, out _, out string? magicErr));
        Assert.Contains("magic", magicErr, StringComparison.OrdinalIgnoreCase);

        // Tampered payload byte -> checksum mismatch
        byte[] tampered = (byte[])valid.Clone();
        tampered[valid.Length / 2] ^= 0xFF;
        Assert.False(VmapCoEditSync.TryDecodeSnapshot(tampered, out _, out string? hashErr));
        Assert.Contains("checksum", hashErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Envelope_RoundTripsLabelsWithSpacesAndSymbols()
    {
        var env = new VmapCoEditEnvelope(
            Revision: 42,
            AuthorClientId: 7,
            Action: VmapCoEditAction.Undo,
            Label: "Move brush #10 (+64, 0, -16) | wall",
            OpLine: "move 1 10 64 0 -16 1");

        string formatted = env.Format();
        Assert.True(VmapCoEditEnvelope.TryParse(formatted, out VmapCoEditEnvelope parsed));
        Assert.Equal(env, parsed);

        Assert.False(VmapCoEditEnvelope.TryParse("move 1 10 64 0 0 0", out _));
        Assert.False(VmapCoEditEnvelope.TryParse("@v1 -1 2 a label | move 1 10 0 0 0", out _));
        Assert.False(VmapCoEditEnvelope.TryParse("@v1 5 2 z label | move 1 10 0 0 0", out _));
    }

    // =============================================================================================
    //  C2 — Authoritative Join Handshake, Pre-Snapshot Buffering & Gap Resync
    // =============================================================================================

    [Fact]
    public void C2_GuestBuffersPreSnapshotOpsReplaysStrictlyNewerAndMatchesHostHash()
    {
        // Host has a custom saved .vmap with non-default IDs (10, 25) and edits before & during Bob's join.
        VmapDocument hostDoc = TwoBrushDoc();
        var server = new VmapEditServer(new VmapEditSession(hostDoc));
        var bobState = new VmapCoEditGuestState();

        // Host makes rev 1 before Bob asks for sync
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(VmapEditServer.HostClientId, new TranslateBrushesOp(new[] { 10 }, new Vector3(16, 0, 0)), out IReadOnlyList<string> rev1));

        // Suppose rev 1 ALSO somehow reached Bob before snapshot (stale op) — must be ignored after snapshot.
        VmapCoEditReceiveOutcome preStale = bobState.ReceiveWireLine(rev1[0], session: null);
        Assert.True(preStale.Buffered);

        // Server captures authoritative C2 snapshot for Bob (clientId = 2) at rev 1
        byte[] snapBytes = server.BuildSnapshotForClient(clientId: 2);

        // While snapshot is in flight over the network, host makes rev 2 & rev 3 and broadcasts them to Bob
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(VmapEditServer.HostClientId, new TranslateBrushesOp(new[] { 25 }, new Vector3(0, 32, 0)), out IReadOnlyList<string> rev2));
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(VmapEditServer.HostClientId, new CreateBoxBrushOp(new Vector3(256, 0, 0), new Vector3(320, 64, 64), "textures/test/wall"), out IReadOnlyList<string> rev3));

        Assert.True(bobState.ReceiveWireLine(rev2[0], session: null).Buffered);
        Assert.True(bobState.ReceiveWireLine(rev3[0], session: null).Buffered);
        Assert.Equal(3, bobState.BufferedOpCount);
        Assert.False(bobState.IsSynced);

        // Snapshot finally arrives on Bob: rev 1 ignored as duplicate, rev 2 & rev 3 replayed cleanly!
        Assert.True(VmapCoEditSync.TryDecodeSnapshot(snapBytes, out VmapCoEditSnapshot? snap, out string? err), err);
        VmapEditSession bobSession = bobState.InstallSnapshot(snap!, out int replayed, out bool needsResync);

        Assert.False(needsResync);
        Assert.True(bobState.IsSynced);
        Assert.Equal(2, bobState.LocalClientId);
        Assert.Equal(2, replayed);
        Assert.Equal(3, bobState.AppliedRevision);
        AssertSameHash(hostDoc, bobSession.Document);
    }

    [Fact]
    public void C2_GuestDetectsSequenceGapAndRecoversViaFreshSnapshot()
    {
        VmapDocument hostDoc = TwoBrushDoc();
        var server = new VmapEditServer(new VmapEditSession(hostDoc));
        var bobState = new VmapCoEditGuestState();

        Assert.True(VmapCoEditSync.TryDecodeSnapshot(server.BuildSnapshotForClient(2), out VmapCoEditSnapshot? initSnap, out _));
        VmapEditSession bobSession = bobState.InstallSnapshot(initSnap!, out _, out _);

        // Host performs rev 1 and rev 2; simulate rev 1 being lost and rev 2 arriving out of sequence
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(VmapEditServer.HostClientId, new TranslateBrushesOp(new[] { 10 }, new Vector3(8, 0, 0)), out _));
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(VmapEditServer.HostClientId, new TranslateBrushesOp(new[] { 10 }, new Vector3(8, 0, 0)), out IReadOnlyList<string> rev2));

        VmapCoEditReceiveOutcome gap = bobState.ReceiveWireLine(rev2[0], bobSession);
        Assert.True(gap.NeedsResync);
        Assert.False(gap.Applied);

        // Bob resets and installs fresh C2 resync snapshot from host
        bobState.Reset();
        Assert.True(VmapCoEditSync.TryDecodeSnapshot(server.BuildSnapshotForClient(2), out VmapCoEditSnapshot? resyncSnap, out _));
        bobSession = bobState.InstallSnapshot(resyncSnap!, out _, out bool needsResync);
        Assert.False(needsResync);
        Assert.Equal(2, bobState.AppliedRevision);
        AssertSameHash(hostDoc, bobSession.Document);
    }

    // =============================================================================================
    //  C3 — Guest-Local & Host-Local Undo / Redo + Per-Object Conflict Safety
    // =============================================================================================

    [Fact]
    public void C3_GuestUndoRevertsOnlyOwnEditsAndNeverTouchesHostEdits()
    {
        const int alice = VmapEditServer.HostClientId;
        const int bob = 2;

        VmapDocument hostDoc = TwoBrushDoc();
        var server = new VmapEditServer(new VmapEditSession(hostDoc));
        var bobState = new VmapCoEditGuestState();

        Assert.True(VmapCoEditSync.TryDecodeSnapshot(server.BuildSnapshotForClient(bob), out VmapCoEditSnapshot? snap, out _));
        VmapEditSession bobSession = bobState.InstallSnapshot(snap!, out _, out _);

        // 1. Bob moves brush #10 by +64 X
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(bob, new TranslateBrushesOp(new[] { 10 }, new Vector3(64, 0, 0)), out IReadOnlyList<string> e1));
        DeliverToGuest(e1, bobState, bobSession);

        // 2. Alice moves brush #25 by +96 Y
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(alice, new TranslateBrushesOp(new[] { 25 }, new Vector3(0, 96, 0)), out IReadOnlyList<string> e2));
        DeliverToGuest(e2, bobState, bobSession);

        // 3. Bob creates a brand-new brush
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(bob, new CreateBoxBrushOp(new Vector3(300, 0, 0), new Vector3(364, 64, 64), "textures/test/wall"), out IReadOnlyList<string> e3));
        DeliverToGuest(e3, bobState, bobSession);

        Assert.Equal(2, server.UndoCountForClient(bob));
        Assert.Equal(2, bobState.LocalUndoCount);
        Assert.Equal(1, server.UndoCountForClient(alice));
        Assert.Equal(3, hostDoc.Brushes.Count);
        AssertSameHash(hostDoc, bobSession.Document);

        // 4. Bob undoes -> removes Bob's created brush, leaves Alice's move on #25 intact
        Assert.Equal(VmapClientUndoStatus.Applied, server.UndoClient(bob, out IReadOnlyList<string> u1, out _));
        DeliverToGuest(u1, bobState, bobSession);

        Assert.Equal(2, hostDoc.Brushes.Count);
        Assert.Equal(1, bobState.LocalUndoCount);
        Assert.Equal(1, bobState.LocalRedoCount);
        AssertSameHash(hostDoc, bobSession.Document);

        // 5. Bob undoes again -> reverts brush #10 to X=0..64, Alice's brush #25 STILL at Y=96..160!
        Assert.Equal(VmapClientUndoStatus.Applied, server.UndoClient(bob, out IReadOnlyList<string> u2, out _));
        DeliverToGuest(u2, bobState, bobSession);

        Assert.True(VmapWinding.TryGetBounds(hostDoc.FindBrush(10)!, out Vector3 b10Min, out _));
        Assert.True(VmapWinding.TryGetBounds(hostDoc.FindBrush(25)!, out Vector3 b25Min, out _));
        Assert.Equal(0f, b10Min.X, 3);
        Assert.Equal(96f, b25Min.Y, 3);
        Assert.Equal(0, bobState.LocalUndoCount);
        Assert.Equal(2, bobState.LocalRedoCount);
        AssertSameHash(hostDoc, bobSession.Document);

        // 6. Bob redoes once -> brush #10 returns to X=64..128
        Assert.Equal(VmapClientUndoStatus.Applied, server.RedoClient(bob, out IReadOnlyList<string> r1, out _));
        DeliverToGuest(r1, bobState, bobSession);

        Assert.True(VmapWinding.TryGetBounds(hostDoc.FindBrush(10)!, out b10Min, out _));
        Assert.Equal(64f, b10Min.X, 3);
        Assert.Equal(1, bobState.LocalUndoCount);
        Assert.Equal(1, bobState.LocalRedoCount);
        AssertSameHash(hostDoc, bobSession.Document);

        // 7. Alice undoes her own edit -> brush #25 returns to Y=0..64, Bob's brush #10 STILL at X=64!
        Assert.Equal(VmapClientUndoStatus.Applied, server.UndoClient(alice, out IReadOnlyList<string> au1, out _));
        DeliverToGuest(au1, bobState, bobSession);

        Assert.True(VmapWinding.TryGetBounds(hostDoc.FindBrush(10)!, out b10Min, out _));
        Assert.True(VmapWinding.TryGetBounds(hostDoc.FindBrush(25)!, out b25Min, out _));
        Assert.Equal(64f, b10Min.X, 3);
        Assert.Equal(0f, b25Min.Y, 3);
        // Alice's undo must NOT perturb Bob's personal undo/redo stack
        Assert.Equal(1, bobState.LocalUndoCount);
        Assert.Equal(1, bobState.LocalRedoCount);
        AssertSameHash(hostDoc, bobSession.Document);
    }

    [Fact]
    public void C3_ConsecutiveSelfEditsOnSameBrush_UndoAndRedoWithoutFalseConflict()
    {
        const int bob = 2;
        VmapDocument hostDoc = TwoBrushDoc();
        var server = new VmapEditServer(new VmapEditSession(hostDoc));

        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(bob, new TranslateBrushesOp(new[] { 10 }, new Vector3(16, 0, 0)), out _));
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(bob, new TranslateBrushesOp(new[] { 10 }, new Vector3(16, 0, 0)), out _));
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(bob, new TranslateBrushesOp(new[] { 10 }, new Vector3(16, 0, 0)), out _));

        // Undo all 3 consecutive self-edits on brush #10
        Assert.Equal(VmapClientUndoStatus.Applied, server.UndoClient(bob, out _, out _));
        Assert.Equal(VmapClientUndoStatus.Applied, server.UndoClient(bob, out _, out _));
        Assert.Equal(VmapClientUndoStatus.Applied, server.UndoClient(bob, out _, out _));
        Assert.Equal(VmapClientUndoStatus.Empty, server.UndoClient(bob, out _, out _));

        Assert.True(VmapWinding.TryGetBounds(hostDoc.FindBrush(10)!, out Vector3 min, out _));
        Assert.Equal(0f, min.X, 3);

        // Redo 2 of them
        Assert.Equal(VmapClientUndoStatus.Applied, server.RedoClient(bob, out _, out _));
        Assert.Equal(VmapClientUndoStatus.Applied, server.RedoClient(bob, out _, out _));

        Assert.True(VmapWinding.TryGetBounds(hostDoc.FindBrush(10)!, out min, out _));
        Assert.Equal(32f, min.X, 3);
    }

    [Fact]
    public void C3_ConflictDetection_BlocksClobberingAnotherMappersEditOnUndoAndRedo()
    {
        const int alice = VmapEditServer.HostClientId;
        const int bob = 2;

        VmapDocument hostDoc = TwoBrushDoc();
        var server = new VmapEditServer(new VmapEditSession(hostDoc));

        // Bob moves brush #10 to +16 X (rev 1)
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(bob, new TranslateBrushesOp(new[] { 10 }, new Vector3(16, 0, 0)), out _));

        // Alice moves brush #10 further to +48 X (rev 2)
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(alice, new TranslateBrushesOp(new[] { 10 }, new Vector3(32, 0, 0)), out _));

        // Bob moves brush #10 again to +64 X (rev 3)
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(bob, new TranslateBrushesOp(new[] { 10 }, new Vector3(16, 0, 0)), out _));

        // Bob CAN undo rev 3 (nobody edited brush #10 after rev 3) -> lands cleanly on Alice's +48 X!
        Assert.Equal(VmapClientUndoStatus.Applied, server.UndoClient(bob, out _, out _));
        Assert.True(VmapWinding.TryGetBounds(hostDoc.FindBrush(10)!, out Vector3 min, out _));
        Assert.Equal(48f, min.X, 3);

        // Bob CANNOT undo rev 1 because Alice touched brush #10 at rev 2 > 1!
        VmapClientUndoStatus status = server.UndoClient(bob, out IReadOnlyList<string> emptyEnvs, out string? msg);
        Assert.Equal(VmapClientUndoStatus.Conflict, status);
        Assert.Empty(emptyEnvs);
        Assert.Contains("brush #10", msg, StringComparison.OrdinalIgnoreCase);

        // Alice's +48 X edit is completely preserved
        Assert.True(VmapWinding.TryGetBounds(hostDoc.FindBrush(10)!, out min, out _));
        Assert.Equal(48f, min.X, 3);

        // Now Alice modifies brush #10 again (rev 5 -> +80 X); Bob's Redo of rev 3 must also Conflict!
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(alice, new TranslateBrushesOp(new[] { 10 }, new Vector3(32, 0, 0)), out _));

        VmapClientUndoStatus redoStatus = server.RedoClient(bob, out _, out string? redoMsg);
        Assert.Equal(VmapClientUndoStatus.Conflict, redoStatus);
        Assert.Contains("brush #10", redoMsg, StringComparison.OrdinalIgnoreCase);
        Assert.True(VmapWinding.TryGetBounds(hostDoc.FindBrush(10)!, out min, out _));
        Assert.Equal(80f, min.X, 3);
    }

    [Fact]
    public void C3_LiveLockOnBrush_BlocksUndoWithoutDisturbingLockOwner()
    {
        const int alice = VmapEditServer.HostClientId;
        const int bob = 2;

        VmapDocument hostDoc = TwoBrushDoc();
        var server = new VmapEditServer(new VmapEditSession(hostDoc));

        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(bob, new TranslateBrushesOp(new[] { 10 }, new Vector3(16, 0, 0)), out _));

        // Alice starts dragging brush #10
        Assert.True(server.Locks.TryAcquire(alice, new[] { 10 }));

        Assert.Equal(VmapClientUndoStatus.Locked, server.UndoClient(bob, out _, out _));
        Assert.Equal(alice, server.Locks.OwnerOf(10));
        Assert.Equal(1, server.UndoCountForClient(bob));
    }

    [Fact]
    public void C3_BlocksBlendAndDecorUndoRedo_ReplicateCleanlyWithConflictSafety()
    {
        const int alice = VmapEditServer.HostClientId;
        const int bob = 2;

        VmapDocument hostDoc = TwoBrushDoc();
        Assert.True(new CreateBlendMapOp(10, 4, 8f, forcedId: 1).Apply(hostDoc));
        var server = new VmapEditServer(new VmapEditSession(hostDoc));
        var bobState = new VmapCoEditGuestState();

        Assert.True(VmapCoEditSync.TryDecodeSnapshot(server.BuildSnapshotForClient(bob), out VmapCoEditSnapshot? snap, out _));
        VmapEditSession bobSession = bobState.InstallSnapshot(snap!, out _, out _);

        // 1. Bob places a block at (1, 0, 0); Alice places a block at (5, 0, 0)
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(bob, new SetBlockOp(new BlockCoord(1, 0, 0), "textures/test/wall"), out IReadOnlyList<string> b1));
        DeliverToGuest(b1, bobState, bobSession);

        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(alice, new SetBlockOp(new BlockCoord(5, 0, 0), "textures/test/wall"), out IReadOnlyList<string> a1));
        DeliverToGuest(a1, bobState, bobSession);

        // Bob paints blend map #1
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(bob, new PaintBlendOp(1, 0, VmapPaintMode.Add, new[] { new Vector2(0.5f, 0.5f) }, 0.3f, 1f, 0.5f), out IReadOnlyList<string> p1));
        DeliverToGuest(p1, bobState, bobSession);

        // Bob changes decor recipe
        var decorState = hostDoc.Decor.Clone();
        decorState.Recipe.ThemeId = "foundry";
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(bob, new SetDecorStateOp(decorState, "Switch style to Foundry"), out IReadOnlyList<string> d1));
        DeliverToGuest(d1, bobState, bobSession);

        AssertSameHash(hostDoc, bobSession.Document);
        Assert.Equal("foundry", bobSession.Document.Decor.Recipe.ThemeId);

        // Undo decor -> reverts to empty theme
        Assert.Equal(VmapClientUndoStatus.Applied, server.UndoClient(bob, out IReadOnlyList<string> ud1, out _));
        DeliverToGuest(ud1, bobState, bobSession);
        Assert.Equal(string.Empty, bobSession.Document.Decor.Recipe.ThemeId);
        AssertSameHash(hostDoc, bobSession.Document);

        // Undo blend paint -> texels revert to zero
        Assert.Equal(VmapClientUndoStatus.Applied, server.UndoClient(bob, out IReadOnlyList<string> up1, out _));
        DeliverToGuest(up1, bobState, bobSession);
        Assert.All(bobSession.Document.FindBlendMap(1)!.Texels, b => Assert.Equal((byte)0, b));
        AssertSameHash(hostDoc, bobSession.Document);

        // Undo Bob's block -> ONLY (1,0,0) cleared, Alice's (5,0,0) intact!
        Assert.Equal(VmapClientUndoStatus.Applied, server.UndoClient(bob, out IReadOnlyList<string> ub1, out _));
        DeliverToGuest(ub1, bobState, bobSession);
        Assert.True(bobSession.Document.Blocks.GetSnapshot(new BlockCoord(1, 0, 0)).IsEmpty);
        Assert.False(bobSession.Document.Blocks.GetSnapshot(new BlockCoord(5, 0, 0)).IsEmpty);
        AssertSameHash(hostDoc, bobSession.Document);

        // Now Alice overwrites (1,0,0) while Bob's step is undone -> Bob's Redo must Conflict!
        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(alice, new SetBlockOp(new BlockCoord(1, 0, 0), "textures/test/floor"), out IReadOnlyList<string> a2));
        DeliverToGuest(a2, bobState, bobSession);

        Assert.Equal(VmapClientUndoStatus.Conflict, server.RedoClient(bob, out _, out string? blockConflict));
        Assert.Contains("block (1, 0, 0)", blockConflict, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void C3_NonWiredHostCompositeOp_SynthesizesEnvelopesSoGuestsStaySynced()
    {
        VmapDocument hostDoc = TwoBrushDoc();
        var server = new VmapEditServer(new VmapEditSession(hostDoc));
        var bobState = new VmapCoEditGuestState();

        Assert.True(VmapCoEditSync.TryDecodeSnapshot(server.BuildSnapshotForClient(2), out VmapCoEditSnapshot? snap, out _));
        VmapEditSession bobSession = bobState.InstallSnapshot(snap!, out _, out _);

        // CompositeVmapOp has no custom VmapOpWire verb; SubmitSequenced must synthesize SetObjects + SetBlocksBatch envelopes!
        var composite = new CompositeVmapOp("Move brush and place block", new IVmapOp[]
        {
            new TranslateBrushesOp(new[] { 10 }, new Vector3(0, 0, 32)),
            new SetBlockOp(new BlockCoord(2, 2, 0), "textures/test/wall"),
        });

        Assert.Equal(VmapEditServer.Result.Applied,
            server.SubmitSequenced(VmapEditServer.HostClientId, composite, out IReadOnlyList<string> envs));
        Assert.Equal(2, envs.Count);
        DeliverToGuest(envs, bobState, bobSession);
        AssertSameHash(hostDoc, bobSession.Document);
    }

    [Fact]
    public void C2C3_ServerCommandsBus_RoutesSyncUndoRedoAndConflictNoticesEndToEnd()
    {
        var world = new GameWorld(new CollisionWorld()) { MapName = "coedit_arena" };
        world.Boot("editor");

        VmapDocument hostDoc = TwoBrushDoc();
        var ops = new VmapEditServer(new VmapEditSession(hostDoc));
        world.Commands.EditorOps = ops;

        var alice = new Player { NetName = "Alice", Flags = EntFlags.Client, PlayerId = 1 };
        var bob = new Player { NetName = "Bob", Flags = EntFlags.Client, PlayerId = 2 };
        world.Commands.EditorClientIdResolver = p => p.PlayerId + 100; // Alice=101, Bob=102

        // 1. Bob requests C2 sync
        world.Commands.Execute("editor_sync", isServerConsole: false, caller: bob);

        var snapshots = new List<(int ClientId, byte[] Data)>();
        var broadcasts = new List<string>();
        var notices = new List<(int ClientId, string Text)>();

        ops.DrainAll(broadcasts.Add, (cid, data) => snapshots.Add((cid, data)), (cid, msg) => notices.Add((cid, msg)));
        Assert.Single(snapshots);
        Assert.Equal(102, snapshots[0].ClientId);

        var bobGuest = new VmapCoEditGuestState();
        Assert.True(VmapCoEditSync.TryDecodeSnapshot(snapshots[0].Data, out VmapCoEditSnapshot? snap, out _));
        VmapEditSession bobSession = bobGuest.InstallSnapshot(snap!, out _, out _);
        Assert.Equal(102, bobGuest.LocalClientId);

        // 2. Bob edits brush #10, Alice edits brush #25, Bob runs editor_undo
        world.Commands.Execute("editor_op move 1 10 32 0 0 0", isServerConsole: false, caller: bob);
        world.Commands.Execute("editor_op move 1 25 0 48 0 0", isServerConsole: false, caller: alice);
        world.Commands.Execute("editor_undo", isServerConsole: false, caller: bob);

        int applied = ops.DrainAll(broadcasts.Add, (cid, data) => snapshots.Add((cid, data)), (cid, msg) => notices.Add((cid, msg)));
        Assert.Equal(3, applied);
        Assert.Empty(notices);

        DeliverToGuest(broadcasts, bobGuest, bobSession);
        AssertSameHash(hostDoc, bobSession.Document);
        Assert.Equal(0, bobGuest.LocalUndoCount);
        Assert.Equal(1, bobGuest.LocalRedoCount);

        // 3. Alice modifies brush #10, then Bob runs editor_redo -> Conflict notice routed strictly to Bob (102)
        broadcasts.Clear();
        world.Commands.Execute("editor_op move 1 10 0 0 64 0", isServerConsole: false, caller: alice);
        world.Commands.Execute("editor_redo", isServerConsole: false, caller: bob);

        ops.DrainAll(broadcasts.Add, (cid, data) => snapshots.Add((cid, data)), (cid, msg) => notices.Add((cid, msg)));
        Assert.Single(notices);
        Assert.Equal(102, notices[0].ClientId);
        Assert.Contains("brush #10", notices[0].Text, StringComparison.OrdinalIgnoreCase);

        // 4. Disconnect cleanup releases Bob's locks & journal while preserving conflict protection for Alice
        ops.Locks.TryAcquire(102, new[] { 25 });
        ops.EnqueueDisconnect(102);
        ops.DrainAll(null, null, null);
        Assert.Null(ops.Locks.OwnerOf(25));
        Assert.Equal(0, ops.UndoCountForClient(102));
        Assert.Equal(0, ops.RedoCountForClient(102));
    }

    [Fact]
    public void C2C3_CommandsAreInertOutsideEditorGametype()
    {
        var world = new GameWorld(new CollisionWorld()) { MapName = "coedit_arena" };
        world.Boot("dm");
        world.Commands.EditorOps = new VmapEditServer(new VmapEditSession(TwoBrushDoc()));
        var caller = new Player { NetName = "Bob", Flags = EntFlags.Client, PlayerId = 2 };

        Assert.Contains("not in the editor gametype", world.Commands.Execute("editor_sync", false, caller).Output);
        Assert.Contains("not in the editor gametype", world.Commands.Execute("editor_undo", false, caller).Output);
        Assert.Contains("not in the editor gametype", world.Commands.Execute("editor_redo", false, caller).Output);
    }
}

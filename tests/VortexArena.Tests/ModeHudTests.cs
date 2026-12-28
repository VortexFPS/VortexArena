using System;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>What a live server puts in a player's <see cref="ModeHud"/>: the Race / CTS panels and the Assault role.</summary>
[Collection("GlobalState")]
public class ModeHudSourceTests
{
    private static EngineServices Facade(string qualifying = "0")
    {
        var es = new EngineServices(new CollisionWorld());
        Api.Services = es;
        RaceRecords.Clear();
        Api.Cvars.Set("mapname", "testmap");
        Api.Cvars.Set("g_race_qualifying", qualifying);
        Api.Cvars.Set("g_race_teams", "0");
        Api.Cvars.Set("g_race_laps_limit", "5");
        return es;
    }

    private static void SetTime(EngineServices es, float t) =>
        typeof(GameClock).GetProperty("Time")!.SetValue(es.ClockImpl, t);

    private static Player Racer(string name) =>
        new() { NetName = name, PersistentId = "uid-" + name, Flags = EntFlags.Client };

    [Fact]
    public void Race_Panels_Follow_The_Crossings_Per_Player()
    {
        EngineServices es = Facade();
        var race = new Race();
        race.OnInit();
        race.Activate();
        try
        {
            race.SpawnCheckpoint(Vector3.Zero, 0);
            race.SpawnCheckpoint(new Vector3(500, 0, 0), 1);
            Player ann = Racer("ann"), bob = Racer("bob");
            race.AddPlayer(ann);
            race.AddPlayer(bob);
            var source = new ModeHudSource();

            SetTime(es, 10f);
            race.CrossCheckpoint(ann, 0, isFinishLine: true);
            ModeHud hud = source.Capture(race, ann)!;
            Assert.Equal((ModeHudKind.Race, 10f, 1), (hud.Kind, hud.LapStart, hud.NextCheckpoint));
            Assert.Equal(ModeHud.NoCheckpoint, hud.LastCheckpoint);
            Assert.Empty(hud.Splits);
            Assert.Equal(-1, hud.MedalStatus);

            SetTime(es, 14f);
            ann.Velocity = new Vector3(300, 400, 99);
            race.CrossCheckpoint(ann, 1, isFinishLine: false);
            SetTime(es, 20f);
            race.CrossCheckpoint(ann, 0, isFinishLine: true);
            race.CrossCheckpoint(bob, 0, isFinishLine: true);
            SetTime(es, 26f);
            race.CrossCheckpoint(bob, 1, isFinishLine: false);

            hud = source.Capture(race, ann)!;
            Assert.Equal((0, 20f, 10f), (hud.LastCheckpoint, hud.LastCheckpointTime, hud.LastSplit));
            Assert.Equal(new[] { 0, 1 }, hud.Splits.Select(s => s.Checkpoint));
            Assert.Equal((3, 1, 20f, "ann"), (hud.MedalStatus, hud.MedalRank, hud.MedalTime, hud.MedalName));
            Assert.Equal((10f, 10f), (hud.PersonalBest, hud.ServerRecord));
            Assert.Equal((4f, "ann"), (hud.NextBestTime, hud.NextBestName));

            hud = source.Capture(race, bob)!;
            Assert.Equal((1, 6f, 4f, "ann", 500f), (hud.LastCheckpoint, hud.LastSplit, hud.LastBestTime, hud.LastBestName, hud.LastBestSpeed));
            Assert.Equal((1, 2f), hud.Splits.Single());          // two seconds behind ann
            Assert.Equal((0f, 10f), (hud.PersonalBest, hud.ServerRecord));
            Assert.Equal(-1, hud.MedalStatus);                   // ann's medal is hers

            bob.IsObserver = true;
            Assert.Null(source.Capture(race, bob));
        }
        finally
        {
            race.Deactivate();
        }
    }

    [Fact]
    public void Cts_Carries_The_Run_Clock_And_The_Record_Medal()
    {
        EngineServices es = Facade("1");
        var cts = new Cts();
        cts.OnInit();
        Player p = Racer("cat");
        cts.AddPlayer(p);
        var source = new ModeHudSource();
        SetTime(es, 5f);
        cts.StartTimer(p);
        Assert.Equal((ModeHudKind.Cts, 5f), (source.Capture(cts, p)!.Kind, source.Capture(cts, p)!.LapStart));
        SetTime(es, 12f);
        Assert.Equal(7f, cts.FinishStage(p), 3);
        ModeHud hud = source.Capture(cts, p)!;
        Assert.Equal(0f, hud.LapStart);
        Assert.Equal((3, 12f), (hud.MedalStatus, hud.MedalTime));
        Assert.Equal(7f, hud.PersonalBest, 3);
    }

    [Fact]
    public void Assault_Names_The_Players_Role_And_Other_Modes_Have_No_Block()
    {
        Facade();
        var assault = new Assault();
        var source = new ModeHudSource();
        Assert.Equal(2, source.Capture(assault, new Player { Team = assault.AttackerTeam })!.AssaultRole);
        Assert.Equal(1, source.Capture(assault, new Player { Team = assault.DefenderTeam })!.AssaultRole);
        assault.State.AttackerTeam = assault.DefenderTeam;   // the second round swaps them
        Assert.Equal(1, source.Capture(assault, new Player { Team = Teams.Red })!.AssaultRole);
        Assert.Null(source.Capture(assault, new Player { Team = Teams.None }));
        Assert.Null(source.Capture(new Deathmatch(), new Player()));
        Assert.False(ModeHudSource.Tracks(new Deathmatch()));
    }
}

/// <summary>The recorded per-player mode panels and Onslaught's generator destruction, recorded and replayed.</summary>
public partial class DemoFormatV3Tests
{
    private static ModeHud RaceHud(float lapStart, float crossed = 0f) => new()
    {
        Kind = ModeHudKind.Race, ShowRecords = true, LapStart = lapStart, NextCheckpoint = 2, NextBestTime = 8.5f,
        NextBestName = "^1ann", LastCheckpoint = crossed > 0f ? 1 : ModeHud.NoCheckpoint, LastCheckpointTime = crossed,
        LastSplit = 4.25f, PenaltyReason = "shortcut", MedalStatus = 3, MedalRank = 1, MedalTime = crossed, MedalName = "bob",
        Splits = { (1, -0.5f), (3, 1.25f) },
    };

    private static byte[] ModeHudBlock(int netId, ModeHud hud)
    {
        var w = new BitWriter();
        w.WriteUShort(netId);
        hud.Write(w);
        return w.ToArray();
    }

    private static ModeHud ReadModeHudPacket(BitWriter w)
    {
        var r = new BitReader(w.WrittenSpan);
        Assert.Equal(ModeHud.Control, r.ReadByte());
        return ModeHud.Read(ref r)!;
    }

    [Fact]
    public void Mode_Hud_Is_Sent_For_The_Followed_Player_At_The_Playhead_And_Cleared_After()
    {
        using MemoryStream ms = Record(300, (t, rec) =>
        {
            if (t >= 50)
                rec.RecordState(DemoStateChannel.PlayerModeHud,
                    ModeHudBlock(1, t < 150 ? RaceHud(TimeOf(50)) : RaceHud(TimeOf(50), crossed: TimeOf(150))));
            if (t < 200)
                rec.RecordState(DemoStateChannel.PlayerModeHud, ModeHudBlock(2, new ModeHud { Kind = ModeHudKind.Assault, AssaultRole = 2 }));
            else
                rec.RecordState(DemoStateChannel.PlayerModeHud, DemoLiveState.Tombstone(2));
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true) { Interpolate = false };
        var viewer = new ReplayViewerLive();
        var w = new BitWriter();

        pb.Seek(100 * TickDt);
        Copy(pb, 1000f);
        Assert.Equal(ReplayLiveAction.None, ReplayLiveSend.ModeHud(viewer, pb, 0, w));          // following nobody
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.ModeHud(viewer, pb, Replay(1), w));
        ModeHud hud = ReadModeHudPacket(w);
        Assert.Equal((float)(TimeOf(50) + pb.ReplayClockOffset), hud.LapStart);                 // on the replay clock
        Assert.Equal((ModeHud.NoCheckpoint, 0f, 0f), (hud.LastCheckpoint, hud.LastCheckpointTime, hud.MedalTime));
        Assert.Equal(new[] { (1, -0.5f), (3, 1.25f) }, hud.Splits);
        Assert.Equal(("^1ann", "shortcut", 2), (hud.NextBestName, hud.PenaltyReason, hud.NextCheckpoint));
        Assert.Equal(ReplayLiveAction.None, ReplayLiveSend.ModeHud(viewer, pb, Replay(1), w));

        // Paused: the replay clock runs on and the playhead does not, so the lap start moves with it.
        Copy(pb, 1000.5f);
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.ModeHud(viewer, pb, Replay(1), w));
        Assert.Equal(hud.LapStart + 0.5f, ReadModeHudPacket(w).LapStart, 3);

        // Another player: their own panels. They leave later: the panels go, once.
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.ModeHud(viewer, pb, Replay(2), w));
        Assert.Equal(2, ReadModeHudPacket(w).AssaultRole);
        pb.Seek(250 * TickDt);
        Assert.Equal(ReplayLiveAction.Clear, ReplayLiveSend.ModeHud(viewer, pb, Replay(2), w));
        Assert.Equal(ModeHudKind.None, ReadModeHudPacket(w).Kind);
        Assert.Equal(ReplayLiveAction.None, ReplayLiveSend.ModeHud(viewer, pb, Replay(2), w));

        // A seek back gives the same panels as the first time, and one to before the race clears them.
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.ModeHud(viewer, pb, Replay(1), w));
        Assert.Equal(1, ReadModeHudPacket(w).LastCheckpoint);
        pb.Seek(100 * TickDt);
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.ModeHud(viewer, pb, Replay(1), w));
        Assert.Equal(ModeHud.NoCheckpoint, ReadModeHudPacket(w).LastCheckpoint);
        pb.Seek(20 * TickDt);
        Assert.Equal(ReplayLiveAction.Clear, ReplayLiveSend.ModeHud(viewer, pb, Replay(1), w));
    }

    [Fact]
    public void A_Seek_Preserves_Laps_Before_The_Viewer_Clock_And_Crossings_At_Its_Origin()
    {
        var w = new BitWriter();
        var race = RaceHud(10f, crossed: 28f);
        race.PenaltyTime = 0f;
        race.MedalTime = 27.5f;
        race.Write(w, offset: -28.0); // recording time 30, replay world time 2
        var r = new BitReader(w.WrittenSpan);
        ModeHud hud = ModeHud.Read(ref r)!;
        Assert.Equal(20f, 2f - hud.LapStart);
        Assert.NotEqual(0f, hud.LastCheckpointTime);
        Assert.Equal(2f, 2f - hud.LastCheckpointTime, 4);
        Assert.Equal(2.5f, 2f - hud.MedalTime);
        Assert.Equal(0f, hud.PenaltyTime);
    }

    [Fact]
    public void A_Malformed_Mode_Hud_Block_Is_Refused()
    {
        byte[] good = ModeHudBlock(1, RaceHud(12f, 14f));
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerModeHud, good));
        for (int n = 0; n < good.Length; n++)
            Assert.Equal(n == 2, DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerModeHud, good.AsSpan(0, n))); // 2 = tombstone
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerModeHud, good.Append((byte)0).ToArray()));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerModeHud, ModeHudBlock(0, RaceHud(1f))));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerModeHud, ModeHudBlock(1, RaceHud(float.NaN))));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerModeHud, ModeHudBlock(1, new ModeHud())));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerModeHud, new byte[] { 1, 0, 9 }));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerModeHud,
            ModeHudBlock(1, new ModeHud { Kind = ModeHudKind.Assault, AssaultRole = 7 })));
    }

    [Fact]
    public void Generator_Destruction_Replays_After_A_Seek_But_Is_Not_Restarted_By_A_Pause()
    {
        var boom = new OnslaughtDestruction(new Vector3(1, 2, 3), 90f, TimeOf(100));
        static byte[] Block(OnslaughtDestruction? d)
        {
            var b = new BitWriter();
            OnslaughtDestructionWire.Write(b, d, showCamera: false);
            return b.ToArray();
        }
        using MemoryStream ms = Record(300, (t, rec) => rec.RecordState(DemoStateChannel.OnslaughtDestruction, Block(t < 100 ? null : boom)));
        using var pb = new DemoPlayback(ms, leaveOpen: true) { Interpolate = false };
        var viewer = new ReplayViewerLive();
        var w = new BitWriter();
        ReplayLiveAction Send(bool camera) => ReplayLiveSend.OnslaughtDestruction(viewer, pb, pb.DiscontinuityGeneration, camera, 29, w);
        (OnslaughtDestruction? State, bool Camera) Read()
        {
            var r = new BitReader(w.WrittenSpan[1..]);
            Assert.True(OnslaughtDestructionWire.TryRead(ref r, out OnslaughtDestruction? d, out bool cam));
            return (d, cam);
        }

        pb.Seek(110 * TickDt);
        Copy(pb, 1000f);
        Assert.Equal(ReplayLiveAction.Send, Send(camera: false));
        Assert.Equal((boom with { Time = (float)(boom.Time + pb.ReplayClockOffset) }, false), (Read().State!.Value, Read().Camera));
        Copy(pb, 1003f);                                                  // paused for three seconds
        Assert.Equal(ReplayLiveAction.None, Send(camera: false));
        Assert.Equal(ReplayLiveAction.Send, Send(camera: true));          // now spectating a player: the camera
        Assert.True(Read().Camera);

        pb.Seek(105 * TickDt);                                            // same recorded block, another instant
        Assert.Equal(ReplayLiveAction.Send, Send(camera: true));
        pb.Seek(50 * TickDt);
        Assert.Equal(ReplayLiveAction.Send, Send(camera: true));
        Assert.Equal((null, false), Read());
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.OnslaughtDestruction, new byte[] { 2 }));
    }
}

using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using VortexArena.Server;
using Xunit;
using R = VortexArena.Engine.Simulation.RagdollRig;

namespace VortexArena.Tests;

/// <summary>Bodies that the server simulates and the clients follow.</summary>
[Collection("GlobalState")]
public partial class PlayerRagdollTests
{
    private const float Tick = SimulationLoop.TicRate;

    private static byte[]? Content(string file)
    {
        string path = Path.Combine(TestPaths.CorePk3Dir, file.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    // A match on a big floor, in which one player is alive and the skeletons are loaded.
    private static void OnServer(Action<GameWorld, Player> check, bool models = true, int players = 1)
    {
        if (Find("erebus") is null) return;
        var map = new CollisionWorld();
        map.AddBrush(Brush.FromBox(new(-4096, -4096, -64), new(4096, 4096, 0), SuperContents.Solid));
        map.BuildGrid();
        var spots = new List<EntityDict> { new("worldspawn") };
        for (int i = 0; i < 12; i++) spots.Add(new EntityDict("info_player_deathmatch", new Vector3(-1500 + 250 * i, 0, 32)));
        var world = new GameWorld(map, spots) { ContentReader = models ? Content : null };
        world.Boot("dm");
        try
        {
            Cvars.Set("g_spawnshieldtime", "0");
            Player first = world.Clients.ClientConnect(netName: "one").Player;
            for (int i = 1; i < players; i++) world.Clients.ClientConnect(netName: "more" + i);
            foreach (Player p in world.Clients.Players)
            {
                Assert.True(!p.IsObserver || world.Clients.Join(p));
                p.Model = "models/player/erebus.iqm";
                world.UpdatePlayerSpecies(p);
            }
            world.Ragdolls?.Prepare("models/player/erebus.iqm", 0).Wait();
            Pass(world, 0.5f);
            Assert.False(first.IsDead || first.IsObserver);
            check(world, first);
        }
        finally { world.Shutdown(); }
    }

    private static void Pass(GameWorld world, float seconds, Action? each = null)
    {
        for (int i = 0; i < seconds / Tick - 0.5f; i++)
        {
            world.Frame(Tick);
            each?.Invoke();
        }
    }

    private static void Slay(Player p, Vector3 force, float amount = 150f)
    {
        p.SpawnShieldExpire = 0f;
        Combat.Damage(p, null, null, amount, DeathTypes.Generic, p.Origin, force);
    }

    [Fact]
    public void A_runner_who_dies_keeps_going_and_slides_to_a_stop() => OnServer((world, p) =>
    {
        p.Velocity = new Vector3(400f, 0f, 0f);
        Pass(world, Tick);
        p.Velocity = new Vector3(400f, 0f, 0f);
        Vector3 at = p.Origin;
        Slay(p, Vector3.Zero);
        Assert.True(p.IsDead);
        Pass(world, Tick);
        Assert.NotNull(p.RagdollBody);
        Assert.InRange(p.Velocity.X, 330f, 430f);
        Pass(world, 0.25f);
        Assert.InRange(p.Origin.X - at.X, 60f, 110f);
        float went = 0f, sunk = 0f;
        Pass(world, 3.5f, () => (went, sunk) = (MathF.Max(went, p.Velocity.Length()), MathF.Min(sunk, p.Origin.Z + p.Mins.Z)));
        Assert.InRange(p.Origin.X - at.X, 90f, 400f);
        Assert.True(went < 420f, $"sped up to {went}");
        Assert.True(sunk > -3f, $"sank to {sunk}");
        Assert.Equal(Vector3.Zero, p.Velocity);
        Assert.True(p.OnGround);
        Assert.True(RagdollFrame.Read(p.RagdollPose)!.Still);
        Assert.InRange(Vector3.Distance(RagdollFrame.Read(p.RagdollPose)!.Pelvis, p.Origin with { Z = 0f }), 0f, 45f);
        Assert.Equal(0, world.Ragdolls!.Awake);
    });

    [Fact]
    public void Without_a_skeleton_the_box_slides_as_well() => OnServer((world, p) =>
    {
        p.Velocity = new Vector3(400f, 0f, 0f);
        Vector3 at = p.Origin;
        Slay(p, Vector3.Zero);
        Pass(world, 4f);
        Assert.Null(p.RagdollPose);
        Assert.InRange(p.Origin.X - at.X, 80f, 260f);
        Assert.InRange(p.Velocity.Length(), 0f, 0.01f);
        Assert.True(p.OnGround);
    }, models: false);

    [Fact]
    public void A_body_at_rest_can_be_shot_and_moves_again() => OnServer((world, p) =>
    {
        Slay(p, new Vector3(100f, 0f, 0f), 110f); // corpses fade after six seconds
        Pass(world, 2.7f);
        byte[] lay = p.RagdollPose!;
        Vector3 at = p.Origin;
        Pass(world, 0.5f);
        Assert.Same(lay, p.RagdollPose); // nothing is sent for a body that lies still
        Combat.Damage(p, null, null, 5f, DeathTypes.Generic, p.Origin, new Vector3(0f, 90f, 60f));
        Pass(world, Tick);
        Assert.NotSame(lay, p.RagdollPose);
        Assert.False(RagdollFrame.Read(p.RagdollPose)!.Still);
        Pass(world, 2.7f);
        Assert.True(p.Origin.Y - at.Y > 20f, $"moved {p.Origin - at}");
        Assert.True(RagdollFrame.Read(p.RagdollPose)!.Still);
    });

    [Fact]
    public void Being_moved_by_the_game_moves_the_body() => OnServer((world, p) =>
    {
        Slay(p, new Vector3(50f, 0f, 0f));
        Pass(world, 2.7f);
        Vector3 pelvis = RagdollFrame.Read(p.RagdollPose)!.Pelvis, by = new(300f, 200f, 100f);
        p.Origin += by;
        Pass(world, Tick);
        Assert.InRange(Vector3.Distance(RagdollFrame.Read(p.RagdollPose)!.Pelvis, pelvis + by), 0f, 3f);
        Pass(world, 2.7f);
        Assert.InRange(RagdollFrame.Read(p.RagdollPose)!.Pelvis.Z, 0f, 20f); // and then it falls
        Assert.True(RagdollFrame.Read(p.RagdollPose)!.Still);
    });

    [Fact]
    public void The_corpse_that_is_left_behind_has_the_body() => OnServer((world, p) =>
    {
        Cvars.Set("g_respawn_ghosts", "0");
        Slay(p, new Vector3(300f, 0f, 200f));
        Pass(world, 0.3f);
        object body = p.RagdollBody!;
        world.Clients.Spawn(p);
        Assert.Null(p.RagdollBody);
        Assert.Null(p.RagdollPose);
        Entity left = Assert.Single(world.Services.EntityTable.All, e => !e.IsFreed && e.IsCorpse);
        Assert.Same(body, left.RagdollBody);
        byte[] pose = left.RagdollPose!;
        Pass(world, 0.3f);
        Assert.NotSame(pose, left.RagdollPose);
        Assert.Null(p.RagdollPose);
    });

    [Fact]
    public void The_server_moves_only_so_many_bodies() => OnServer((world, _) =>
    {
        Cvars.Set("g_ragdolls", "2");
        Pass(world, Tick);
        foreach (Player p in world.Clients.Players) Slay(p, new Vector3(200f, 0f, 100f));
        Pass(world, 2 * Tick);
        Assert.Equal(2, world.Clients.Players.Count(p => p.RagdollPose != null));
        Assert.Equal(2, world.Ragdolls!.Awake);
    }, players: 4);

    [Fact]
    public void A_client_sees_the_body_where_the_server_has_it() => OnServer((world, p) =>
    {
        // The client draws players a moment behind the server, and hears of them through snapshots.
        const float behind = 0.05f;
        var (doll, stage) = (new Doll(Find("nyx")!), new RagdollStage { Trace = Floor }); // drawn with another model
        var seen = new Entity { Index = 7, Flags = EntFlags.OnGround };
        var past = new Queue<(float Time, Vector3 Origin, Vector3 Velocity, Vector3 Angles)>();
        Vector3[]? last = null;
        float jump = 0f;
        void Draw()
        {
            past.Enqueue((world.Time, p.Origin, p.Velocity, new Vector3(0f, p.Angles.Y, 0f)));
            while (past.Count > 1 && past.Peek().Time < world.Time - behind) past.Dequeue();
            (_, seen.Origin, seen.Velocity, seen.Angles) = past.Peek();
            (seen.DeadState, seen.RagdollPose) = (p.IsDead ? DeadFlag.Dead : DeadFlag.No, p.RagdollPose);
            stage.ServerTime = world.Time - behind;
            stage.NextFrame(Tick);
            bool dead = seen.DeadState != DeadFlag.No;
            if (dead && doll.Corpse.NotYet(seen, stage)) seen.DeadState = DeadFlag.No;
            doll.Draw(seen, stage, dt: Tick);
            Vector3[] now = doll.World(seen);
            if (last != null) jump = MathF.Max(jump, now.Zip(last, Vector3.Distance).Max());
            last = now;
        }
        Pass(world, 0.4f, Draw);
        Slay(p, new Vector3(110f, 40f, 60f));
        jump = 0f;
        Pass(world, 3.5f, Draw);
        Assert.True(doll.Corpse.Limp);
        Assert.True(doll.Corpse.Still(seen));
        Assert.True(jump < 13f, $"a bone jumped {jump}"); // 940 units/s, as a kicked leg moves
        RagdollFrame body = RagdollFrame.Read(p.RagdollPose)!;
        Assert.InRange(Vector3.Distance(doll.Corpse.Body!.Solver.Offset + doll.Corpse.Body.Solver.Bodies[R.Pelvis].At, body.Pelvis), 0f, 0.6f);
        for (int i = 0; i < R.Count; i++)
            Assert.True(MathF.Abs(Quaternion.Dot(doll.Corpse.Body.Solver.Bodies[i].Turn, body.Turns[i])) > 0.9995f, $"part {i} is turned differently");
    });

    private static RagdollFrame FrameAt(float time, Vector3 pelvis, float yaw = 0f, bool still = false)
    {
        var f = new RagdollFrame { Time = time, Pelvis = pelvis, Still = still };
        for (int i = 0; i < R.Count; i++) f.Turns[i] = Quaternion.CreateFromYawPitchRoll(0.3f * i, 0.2f, yaw * Deg);
        return f;
    }

    [Fact]
    public void A_frame_survives_the_wire()
    {
        RagdollFrame sent = FrameAt(12.5f, new Vector3(1000.25f, -7f, 33f), 70f, still: true);
        byte[] bytes = sent.Write();
        Assert.Equal(RagdollFrame.Bytes, bytes.Length);
        RagdollFrame got = RagdollFrame.Read(bytes)!;
        Assert.Equal((sent.Time, sent.Pelvis, sent.Still), (got.Time, got.Pelvis, got.Still));
        for (int i = 0; i < R.Count; i++) Assert.True(MathF.Abs(Quaternion.Dot(sent.Turns[i], got.Turns[i])) > 0.99999f);
        Assert.Null(RagdollFrame.Read(bytes.AsSpan(1)));
        bytes[3] = 0x7f; bytes[2] = 0xc0; // not a time
        Assert.Null(RagdollFrame.Read(bytes));
    }

    [Fact]
    public void A_track_is_sampled_between_its_frames()
    {
        var track = new RagdollTrack();
        var turns = new Quaternion[R.Count];
        Assert.False(track.Sample(1f, turns, out _, out _));
        track.Add(FrameAt(1f, new(0, 0, 20)).Write());
        track.Add(FrameAt(1.1f, new(10, 0, 20)).Write());
        Assert.Equal(1f, track.Since);
        Assert.True(track.Sample(1.05f, turns, out Vector3 at, out bool still));
        Assert.Equal(5f, at.X, 2);
        Assert.False(still);
        track.Sample(9f, turns, out at, out _);
        Assert.InRange(at.X, 10.1f, 15.1f); // goes on for a moment, not forever
        track.Add(FrameAt(1.2f, new(14, 0, 20), still: true).Write());
        track.Sample(9f, turns, out at, out still);
        Assert.Equal((14f, true), (at.X, still));
        // It lay there for two seconds before somebody shot it.
        track.Add(FrameAt(3.2f, new(20, 0, 20)).Write());
        track.Sample(2.5f, turns, out at, out _);
        Assert.Equal(14f, at.X, 2);
        // A teleporter is not flown through.
        track.Add(FrameAt(3.225f, new(2000, 0, 20)).Write());
        track.Sample(3.21f, turns, out at, out _);
        Assert.Equal(20f, at.X, 2);
        track.Add(FrameAt(0.5f, new(1, 0, 20)).Write()); // the next match
        Assert.Equal(0.5f, track.Since);
    }

    [Fact]
    public void Snapshots_carry_the_body_and_only_when_it_changed()
    {
        byte[] first = FrameAt(1f, new(0, 0, 20)).Write(), second = FrameAt(1.1f, new(1, 0, 20), still: true).Write();
        NetEntityState was = NetEntityState.Empty(5);
        foreach (byte[]? pose in new[] { first, second, second, null })
        {
            NetEntityState now = was;
            now.Ragdoll = pose;
            var w = new BitWriter();
            EntityStateCodec.WriteDelta(w, was, now);
            Assert.InRange(w.WrittenSpan.Length, 0, ReferenceEquals(pose, was.Ragdoll) || pose == null ? 12 : RagdollFrame.Bytes + 12);
            was = now;
        }
        var server = new ServerSnapshotHistory();
        var client = new ClientSnapshotHistory();
        var state = NetEntityState.Empty(5);
        state.Health = 1;
        ushort seq = 0;
        foreach (byte[]? pose in new[] { null, first, second, second, null })
        {
            state.Ragdoll = pose;
            var w = new BitWriter();
            server.EncodeSnapshot(w, new Dictionary<int, NetEntityState> { [5] = state }, ++seq);
            var r = new BitReader(w.WrittenSpan);
            Assert.Equal(pose, client.DecodeSnapshot(ref r)![5].Ragdoll);
            server.Ack(client.LastDecodedSeq);
        }
    }
}

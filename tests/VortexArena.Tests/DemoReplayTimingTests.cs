using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using VortexArena.Net.Demo;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T76] replay-core, the data/timing layer of native <c>.xgd</c> replay (planning/demo-features-2026-12-16.md §3):
/// the double playhead (small-step vs big-step parity, NaN guards), smooth rewind (negative speed, end-then-rewind,
/// backward seek after forward play), Teleported surviving folded ticks (fast-forward and rewind), sub-tick
/// interpolation, the recording-clock → replay-clock rebase, the client visual clock factor, a demo cut
/// mid-frame, cross-thread use, and the event entity-id remap (<see cref="DemoEventIndex"/>).
/// </summary>
public class DemoReplayTimingTests
{
    private const float TickRate = 72f;
    private const float TickDt = 1f / TickRate;
    private const float T0 = 10f; // demos never start at time 0 in a real match

    private static DemoHeaderInfo Header() => new()
    {
        BuildParity = 0xC0FFEE,
        TickRate = TickRate,
        MapName = "catharsis",
        Gametype = "dm",
    };

    private static NetEntityState Player(int id, Vector3 origin) => new()
    {
        EntNum = id, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = origin, Health = 100,
        Model = "models/player/erebus.iqm",
    };

    private static float TimeOf(int tick) => T0 + tick * TickDt;

    /// <summary>Record <paramref name="ticks"/> ticks; <paramref name="build"/> returns the set for tick t and
    /// may record events through the recorder. Returns the finished stream, rewound.</summary>
    private static MemoryStream Record(int ticks, Func<int, DemoRecorder, Dictionary<int, NetEntityState>> build,
        float keyframeInterval = 1f, bool finalize = true)
    {
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, Header(), keyframeInterval, leaveOpen: true);
        for (int t = 0; t < ticks; t++)
        {
            Dictionary<int, NetEntityState> set = build(t, rec);
            rec.RecordTick(TimeOf(t), set);
        }
        if (finalize)
            rec.Stop();
        ms.Position = 0;
        return ms;
    }

    /// <summary>One player walking +4 qu/tick along X — origin X equals 4 × the tick it shows.</summary>
    private static MemoryStream Walker(int ticks = 288, float keyframeInterval = 1f, bool finalize = true)
        => Record(ticks, (t, _) => new Dictionary<int, NetEntityState> { [1] = Player(1, new Vector3(t * 4f, 0, 16)) },
            keyframeInterval, finalize);

    private static Dictionary<int, NetEntityState> Sample(DemoPlayback pb, float replayNow = 0f)
    {
        var into = new Dictionary<int, NetEntityState>();
        pb.CopyEntities(into, replayNow);
        return into;
    }

    private static readonly int P1 = DemoPlayback.RemapId(1);

    private static float WalkerTick(DemoPlayback pb) => Sample(pb)[P1].Origin.X / 4f;

    private static bool Teleported(in NetEntityState s) => (s.Flags & NetEntityFlags.Teleported) != 0;

    // ---------------------------------------------------------------------------------------------
    //  Playhead precision + guards
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Many_Small_Steps_Match_One_Big_Step()
    {
        using MemoryStream ms = Walker();
        using var small = new DemoPlayback(ms, leaveOpen: true);
        ms.Position = 0;
        using var big = new DemoPlayback(ms, leaveOpen: true);

        // 1/144 s render frames for 1.5 s (108 ticks, on a tick boundary) vs one 1.5 s step: same frame, same pose.
        for (int i = 0; i < 216; i++)
            small.Advance(1.0 / 144.0);
        big.Advance(1.5);
        Assert.Equal(big.Playhead, small.Playhead, 9);
        Assert.Equal(108f, WalkerTick(small), 3);
        Assert.Equal(108f, WalkerTick(big), 3);

        // And mid-tick (sub-tick interpolation on both): positions agree to float precision.
        small.Advance(0.3 * TickDt);
        big.Advance(0.3 * TickDt);
        Assert.Equal(WalkerTick(big), WalkerTick(small), 3);
        Assert.Equal(108.3f, WalkerTick(small), 2);
    }

    [Fact]
    public void NaN_And_Infinity_Never_Reach_The_Playhead()
    {
        using MemoryStream ms = Walker();
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(0.5);
        double before = pb.Playhead;

        Assert.False(pb.Seek(double.NaN));
        Assert.False(pb.Seek(double.PositiveInfinity));
        pb.Advance(double.NaN);
        pb.Advance(double.PositiveInfinity);
        pb.Advance(-1.0);
        Assert.Equal(before, pb.Playhead);

        pb.Speed = float.NaN;                       // ignored (Math.Sign used to throw here)
        Assert.Equal(1f, pb.Speed);
        pb.Speed = float.NegativeInfinity;          // clamps like any other huge rewind factor
        Assert.Equal(-DemoPlayback.MaxSpeed, pb.Speed);
        pb.Speed = -0.01f;
        Assert.Equal(-DemoPlayback.MinSpeed, pb.Speed);

        // and playback still works afterwards
        pb.Speed = 1f;
        pb.Advance(0.5);
        Assert.Equal(before + 0.5, pb.Playhead, 9);
    }

    // ---------------------------------------------------------------------------------------------
    //  Rewind
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Negative_Speed_Rewinds_Smoothly_Without_Events_Or_Snaps()
    {
        byte[] evt = { 99, 1 }; // an unknown control byte: passes through untouched
        using MemoryStream ms = Record(288, (t, rec) =>
        {
            if (t == 100) rec.RecordEventPacket(evt, reliable: false);
            return new Dictionary<int, NetEntityState> { [1] = Player(1, new Vector3(t * 4f, 0, 16)) };
        });
        // recorded events only (the RewindStart marker is ReplayTimelineTests' business)
        using var pb = new DemoPlayback(ms, leaveOpen: true) { DiscontinuityMarkers = false };
        pb.Advance(2.0);             // tick 144, crossing the event at tick 100
        pb.DrainEvents(new List<DemoEventPacket>());
        Sample(pb);                  // the forward copy

        pb.Speed = -1f;
        for (int i = 0; i < 72; i++) // one second back, one tick per step
        {
            pb.Advance(TickDt);
            Dictionary<int, NetEntityState> set = Sample(pb);
            Assert.Equal(144 - (i + 1), set[P1].Origin.X / 4f, 2);
            Assert.False(Teleported(set[P1]), $"continuous rewind step {i} snapped");
        }
        Assert.Equal(1.0, pb.Playhead, 6);

        // events fire forward only: the loop above rewound back across tick 100 and nothing was queued
        pb.Advance(0.75);
        Assert.Empty(pb.PendingEvents);

        // rewind stops at 0 and holds
        pb.Advance(100.0);
        Assert.Equal(0.0, pb.Playhead);
        pb.Advance(1.0);
        Assert.Equal(0.0, pb.Playhead);
        Assert.Equal(0f, WalkerTick(pb), 3);
    }

    [Fact]
    public void End_Reached_Then_Rewind_Resumes()
    {
        using MemoryStream ms = Walker(ticks: 144);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Speed = 4f;
        pb.Advance(100.0);
        Assert.True(pb.EndReached);
        Assert.Equal(143f, WalkerTick(pb), 3);
        Assert.Equal(0f, pb.VisualTimeScale); // held on the last frame: visuals freeze too

        pb.Speed = -1f;
        pb.Advance(0.5);
        Assert.False(pb.EndReached);
        Assert.Equal(pb.DurationSeconds - 0.5, pb.Playhead, 4);
        Assert.Equal(143f - 36f, WalkerTick(pb), 2);

        // and forward play from there emits/advances again
        pb.Speed = 1f;
        pb.Advance(0.25);
        Assert.Equal(143f - 18f, WalkerTick(pb), 2);
    }

    [Fact]
    public void Backward_Seek_After_Forward_Play_Rebuilds_And_Replays_Events()
    {
        byte[] sound = SoundBundle(new SoundWire { Sample = "weapons/arc_loop.wav", Volume = 1, Attenuation = 1, SourceNetId = 1, Loop = true });
        using MemoryStream ms = Record(288, (t, rec) =>
        {
            if (t == 80) rec.RecordEventPacket(sound, reliable: false);
            return new Dictionary<int, NetEntityState> { [1] = Player(1, new Vector3(t * 4f, 0, 16)) };
        }, keyframeInterval: 1f);
        using var pb = new DemoPlayback(ms, leaveOpen: true) { DiscontinuityMarkers = false }; // recorded events only

        pb.Advance(3.0);
        var drained = new List<DemoEventPacket>();
        pb.DrainEvents(drained);
        Assert.Single(drained);

        Assert.True(pb.Seek(1.0)); // back over a keyframe boundary to tick 72
        Assert.Equal(72f, WalkerTick(pb), 3);
        drained.Clear();
        pb.DrainEvents(drained);
        Assert.Empty(drained);     // a seek fires nothing

        pb.Advance(0.25);          // tick 90: crosses tick 80 again → the sound re-fires
        Assert.Equal(90f, WalkerTick(pb), 2);
        pb.DrainEvents(drained);
        Assert.Single(drained);
    }

    // ---------------------------------------------------------------------------------------------
    //  Teleported folding
    // ---------------------------------------------------------------------------------------------

    /// <summary>Player 1 walks, respawns at tick 100 (Teleported for that one tick, SpawnParity flips, origin
    /// jumps far away), then keeps walking.</summary>
    private static MemoryStream Respawner() => Record(288, (t, _) =>
    {
        NetEntityState p = Player(1, t < 100 ? new Vector3(t * 4f, 0, 16) : new Vector3(-2000 + t * 4f, 500, 16));
        if (t >= 100) p.Flags |= NetEntityFlags.SpawnParity;
        if (t == 100) p.Flags |= NetEntityFlags.Teleported;
        return new Dictionary<int, NetEntityState> { [1] = p };
    });

    [Fact]
    public void Fast_Forward_Keeps_A_Teleport_From_A_Skipped_Tick()
    {
        using MemoryStream ms = Respawner();
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(98 * TickDt);
        Sample(pb);
        pb.Speed = 4f;
        pb.Advance(TickDt);        // 4 ticks folded: 99..102 — tick 100's Teleported is not the last one
        NetEntityState s = Sample(pb)[P1];
        Assert.True(Teleported(s), "respawn inside a folded span lost its Teleported stamp");
        Assert.False(Teleported(Sample(pb)[P1]), "the folded stamp is one-shot");
    }

    [Fact]
    public void Rewind_Across_A_Respawn_Snaps()
    {
        using MemoryStream ms = Respawner();
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(104 * TickDt);
        Sample(pb);
        pb.Speed = -1f;
        bool snapped = false;
        for (int i = 0; i < 8; i++) // tick 104 → 96, crossing the respawn backwards
        {
            pb.Advance(TickDt);
            NetEntityState s = Sample(pb)[P1];
            bool beforeRespawn = s.Origin.Y == 0f; // the spawn point is at Y 500
            if (beforeRespawn && !snapped)
            {
                Assert.True(Teleported(s), "rewinding across the respawn did not snap");
                snapped = true;
            }
        }
        Assert.True(snapped);

        // and a 4× rewind step that jumps over it in one go also snaps
        pb.Speed = 1f;
        pb.Seek(104 * TickDt);
        Sample(pb);
        pb.Speed = -4f;
        pb.Advance(2 * TickDt);    // 104 → 96 in one step
        Assert.True(Teleported(Sample(pb)[P1]));
    }

    [Fact]
    public void Despawn_And_Reuse_Of_An_Id_Inside_A_Fold_Snaps()
    {
        const int proj = DemoFormat.LiveEntityIdBase + 7;
        using MemoryStream ms = Record(144, (t, _) =>
        {
            var set = new Dictionary<int, NetEntityState> { [1] = Player(1, new Vector3(t * 4f, 0, 16)) };
            // a projectile id freed at tick 50 and reused at tick 52 by a new projectile 300 qu away
            if (t < 50)
                set[proj] = new NetEntityState { EntNum = proj, Kind = NetEntityKind.Projectile, Origin = new Vector3(t, 0, 0) };
            else if (t >= 52)
                set[proj] = new NetEntityState { EntNum = proj, Kind = NetEntityKind.Projectile, Origin = new Vector3(300 + t, 0, 0) };
            return set;
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(49 * TickDt);
        Sample(pb);
        pb.Speed = 4f;
        pb.Advance(TickDt);        // 50..53 folded: removed and re-added under the same id
        Dictionary<int, NetEntityState> set = Sample(pb);
        Assert.True(Teleported(set[proj]), "reused id must not lerp from the old projectile");
        Assert.False(Teleported(set[P1]), "unrelated entities keep interpolating");
    }

    [Fact]
    public void Slow_Motion_Delivers_A_Recorded_Teleport_Once()
    {
        using MemoryStream ms = Respawner();
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(99 * TickDt);
        Sample(pb);
        pb.Speed = 0.25f;
        pb.Advance(4 * TickDt);    // exactly tick 100
        Assert.True(Teleported(Sample(pb)[P1]));
        pb.Advance(TickDt);        // still showing tick 100 (+ a quarter): repeats must not keep snapping
        Assert.False(Teleported(Sample(pb)[P1]));
    }

    // ---------------------------------------------------------------------------------------------
    //  Sub-tick interpolation
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Slow_Motion_Interpolates_Between_Recorded_Ticks()
    {
        using MemoryStream ms = Walker();
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(10 * TickDt);
        pb.Speed = 0.25f;
        var seen = new List<float>();
        for (int i = 0; i < 8; i++)
        {
            pb.Advance(TickDt);    // a quarter tick of demo time per real tick
            seen.Add(WalkerTick(pb));
        }
        for (int i = 0; i < seen.Count; i++)
            Assert.Equal(10f + 0.25f * (i + 1), seen[i], 2); // a ramp, not 10,10,10,11,11,11…

        pb.Interpolate = false;
        Assert.Equal(12f, WalkerTick(pb), 3);
    }

    [Fact]
    public void Interpolation_Never_Blends_Across_A_Respawn()
    {
        using MemoryStream ms = Respawner();
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(99.5 * TickDt); // halfway between the death tick and the (teleported) spawn tick
        NetEntityState s = Sample(pb)[P1];
        Assert.Equal(99f * 4f, s.Origin.X, 2);
        Assert.Equal(0f, s.Origin.Y);
    }

    [Fact]
    public void Angles_Interpolate_Along_The_Short_Arc()
    {
        Assert.Equal(360f, DemoPlayback.LerpAngle(350f, 10f, 0.5f), 3);
        Assert.Equal(-5f, DemoPlayback.LerpAngle(5f, 345f, 0.5f), 3);
        Assert.Equal(85f, DemoPlayback.LerpAngle(0f, 170f, 0.5f), 3);
    }

    // ---------------------------------------------------------------------------------------------
    //  Recording clock → replay clock
    // ---------------------------------------------------------------------------------------------

    /// <summary>Player 1 starts a torso action at tick 20 and keeps it; HitTime advances at ticks 30 and 60.</summary>
    private static MemoryStream Timed() => Record(144, (t, _) =>
    {
        NetEntityState p = Player(1, new Vector3(t * 4f, 0, 16));
        if (t >= 20) { p.UpperAction = 1; p.AnimActionTime = TimeOf(20); }
        if (t >= 30) p.HitTime = TimeOf(t >= 60 ? 60 : 30);
        if (t >= 40) p.OrbExpire = TimeOf(100);
        return new Dictionary<int, NetEntityState> { [1] = p };
    });

    [Fact]
    public void Phase_Fields_Are_Rebased_Onto_The_Replay_Clock()
    {
        using MemoryStream ms = Timed();
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(50 * TickDt);
        const float replayNow = 500f; // the replay world's clock has nothing to do with the recording's
        NetEntityState s = Sample(pb, replayNow)[P1];
        // the client computes phase = now − AnimActionTime and remaining = OrbExpire − now
        Assert.Equal(30 * TickDt, replayNow - s.AnimActionTime, 3);
        Assert.Equal(50 * TickDt, s.OrbExpire - replayNow, 3);

        // paused: the replay clock runs on, the phase must hold (within a tick)
        pb.Paused = true;
        float now = replayNow;
        for (int i = 0; i < 72; i++)
        {
            now += TickDt;
            s = Sample(pb, now)[P1];
        }
        Assert.InRange(now - s.AnimActionTime, 30 * TickDt - 0.0001f, 31 * TickDt + 0.0001f);
        Assert.Equal(0f, Sample(pb, now)[DemoPlayback.RemapId(1)].NadeDarknessTime); // 0 = none stays 0
    }

    [Fact]
    public void Edge_Times_Change_Only_When_The_Recording_Does_Going_Forward()
    {
        using MemoryStream ms = Timed();
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        float now = 500f;
        pb.Advance(35 * TickDt);
        float hit = Sample(pb, now)[P1].HitTime;
        Assert.NotEqual(0f, hit);

        // paused for a second while the replay clock runs: HitSoundLogic compares for change — no change allowed
        pb.Paused = true;
        for (int i = 0; i < 72; i++)
        {
            now += TickDt;
            Assert.Equal(hit, Sample(pb, now)[P1].HitTime);
        }
        pb.Paused = false;

        // crossing tick 60 going forward changes it (a real hit) …
        pb.Advance(30 * TickDt);
        now += TickDt;
        float hit2 = Sample(pb, now)[P1].HitTime;
        Assert.NotEqual(hit, hit2);

        // … seeking back across it does not (events fire forward only), and neither does resuming
        pb.Seek(40 * TickDt);
        now += TickDt;
        Assert.Equal(hit2, Sample(pb, now)[P1].HitTime);
        pb.Advance(TickDt);
        now += TickDt;
        Assert.Equal(hit2, Sample(pb, now)[P1].HitTime);
    }

    /// <summary>Player 1 lands a 25-damage hit at ticks 30 and 90 and frags at ticks 60 and 120 (feedback stats as
    /// the server's EndFrame flushes them: HitTime/KillTime hold the stamp, the damage total accumulates).</summary>
    private static MemoryStream Fragger() => Record(216, (t, _) =>
    {
        NetEntityState p = Player(1, new Vector3(t * 4f, 0, 16));
        if (t >= 30) { p.HitTime = TimeOf(t >= 90 ? 90 : 30); p.HitDamageDealtTotal = t >= 90 ? 50f : 25f; }
        if (t >= 60) p.KillTime = TimeOf(t >= 120 ? 120 : 60);
        return new Dictionary<int, NetEntityState> { [1] = p };
    });

    /// <summary>
    /// [T76] The hit/kill feedback state machine fed straight from the replay (what a follow viewer reads off the
    /// watched entity), one replay-server tick per sample. Sounds fire only when playback crosses a hit or frag
    /// going FORWARD: never on a seek either way, a smooth rewind, its settle, a pause, or a backward step, and
    /// again when forward play re-crosses a frag after going back.
    /// </summary>
    [Fact]
    public void HitSound_Fires_Only_On_Forward_Crossings_Across_Seeks_And_Rewind()
    {
        using MemoryStream ms = Fragger();
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var logic = new HitSoundLogic();
        float now = 500f;
        var heard = new List<string>();
        void Tick(int n = 1)
        {
            for (int i = 0; i < n; i++)
            {
                pb.Advance(TickDt);
                now += TickDt;
                NetEntityState s = Sample(pb, now)[P1];
                HitSoundCues c = logic.Update(now, 1, HitSoundLogic.DefaultAntispamTime, HitSoundLogic.DefaultMaxPitch,
                    HitSoundLogic.DefaultMinPitch, HitSoundLogic.DefaultNomDamage, false, P1,
                    s.HitTime, s.HitDamageDealtTotal, s.TypeHitTime, s.KillTime);
                if (c.PlayHit) heard.Add("hit");   // the beep window is free-running: up to one window late
                if (c.PlayKill) heard.Add($"kill@{pb.Playhead / TickDt:0}");
                if (c.PlayTypeHit) heard.Add($"typehit@{pb.Playhead / TickDt:0}");
            }
        }

        Tick(70);                               // forward over hit@30 and kill@60
        Assert.Equal(new[] { "hit", "kill@60" }, heard);
        heard.Clear();

        pb.Seek(150 * TickDt); Tick(5);         // seek forward over hit@90 and kill@120: silent
        pb.Seek(10 * TickDt); Tick(5);          // seek back before everything: silent
        pb.Paused = true; Tick(72); pb.Paused = false; // paused while the replay clock runs: silent
        Assert.Empty(heard);

        Tick(60);                               // forward again from 15 to 75: the hit and frag re-fire
        Assert.Equal(new[] { "hit", "kill@60" }, heard);
        heard.Clear();

        pb.Speed = -1f; Tick(30);               // rewind 75 → 45 across the frag
        pb.Speed = 1f; Tick(2);                 // settle
        pb.Step(-5); Tick(1);                   // backward step
        Assert.Empty(heard);

        pb.Paused = false;
        Tick(90);                               // forward over kill@60, hit@90 and kill@120
        Assert.Equal(new[] { "kill@60", "hit", "kill@120" }, heard);
    }

    [Fact]
    public void Status_Effect_Expiries_Are_Rebased_And_Permanent_Ones_Kept()
    {
        // major group 0, minor bits 0 and 2: effect 0 expires at 12 s, effect 2 is permanent (0)
        var blob = new List<byte> { 0b1, 0b101 };
        blob.AddRange(BitConverter.GetBytes(12f)); blob.Add(1);
        blob.AddRange(BitConverter.GetBytes(0f)); blob.Add(3);
        byte[] src = blob.ToArray();

        byte[] rebased = DemoPlayback.RebaseStatusEffectTimes(src, 488.0);
        Dictionary<int, (float Time, StatusEffectFlags Flags)> read = StatusEffectsCatalog.Read(rebased);
        Assert.Equal(500f, read[0].Time, 3);
        Assert.Equal((StatusEffectFlags)1, read[0].Flags);
        Assert.Equal(0f, read[2].Time);
        Assert.Equal(12f, BitConverter.ToSingle(src, 2)); // the recorded blob itself is never mutated

        // truncated blob: shifted as far as it decodes, no throw
        byte[] cut = DemoPlayback.RebaseStatusEffectTimes(src[..8], 1.0);
        Assert.Equal(8, cut.Length);
    }

    // ---------------------------------------------------------------------------------------------
    //  Client visual clock
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Visual_Time_Scale_Follows_The_Playhead()
    {
        using MemoryStream ms = Walker();
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        Assert.Equal(1f, pb.VisualTimeScale);
        pb.Speed = 0.5f;
        Assert.Equal(0.5f, pb.VisualTimeScale);
        pb.Paused = true;
        Assert.Equal(0f, pb.VisualTimeScale);
        pb.Paused = false;
        pb.Speed = -1f;
        Assert.Equal(0f, pb.VisualTimeScale); // rewind freezes visuals rather than running them forward
    }

    // ---------------------------------------------------------------------------------------------
    //  Truncation + threading
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Demo_Cut_Mid_Frame_Plays_To_The_Last_Intact_Frame()
    {
        using MemoryStream full = Walker(ticks: 144, finalize: false);
        byte[] bytes = full.ToArray();
        // cut 7 bytes into the end: the final frame's payload is incomplete
        using var cut = new MemoryStream(bytes[..^7]);
        using var pb = new DemoPlayback(cut, leaveOpen: true);
        Assert.Equal(142 * TickDt, pb.DurationSeconds, 4);

        pb.Advance(100.0);
        Assert.True(pb.EndReached);
        Assert.Equal(142f, WalkerTick(pb), 3);
        Assert.True(pb.Seek(1.0));
        Assert.Equal(72f, WalkerTick(pb), 3);
        pb.Speed = -1f;
        pb.Advance(0.5);
        Assert.Equal(36f, WalkerTick(pb), 2);
    }

    [Fact]
    public async Task Copy_And_Drain_Are_Safe_Against_A_Concurrent_Playhead()
    {
        byte[] evt = SoundBundle(new SoundWire { Sample = "a.wav", Volume = 1, Attenuation = 1, SourceNetId = 2 });
        using MemoryStream ms = Record(720, (t, rec) =>
        {
            if (t % 10 == 0) rec.RecordEventPacket(evt, reliable: false);
            var set = new Dictionary<int, NetEntityState> { [1] = Player(1, new Vector3(t * 4f, 0, 16)) };
            for (int i = 0; i < 40; i++)
                set[DemoFormat.LiveEntityIdBase + i] = new NetEntityState
                    { EntNum = DemoFormat.LiveEntityIdBase + i, Kind = NetEntityKind.Projectile, Origin = new Vector3(t, i, 0) };
            return set;
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        // the "main thread": playhead control, seeks and rewind as fast as it can
        Task driver = Task.Run(() =>
        {
            var rng = new Random(7);
            while (!stop.IsCancellationRequested)
            {
                switch (rng.Next(4))
                {
                    case 0: pb.Seek(rng.NextDouble() * 9.0); break;
                    case 1: pb.Speed = -2f; pb.Advance(0.02); break;
                    default: pb.Speed = 2f; pb.Advance(0.02); break;
                }
            }
        });
        // the "sim worker": copy + drain, which used to enumerate the dictionary the driver was clearing
        var into = new Dictionary<int, NetEntityState>();
        var events = new List<DemoEventPacket>();
        while (!stop.IsCancellationRequested)
        {
            into.Clear();
            pb.CopyEntities(into, 0f);
            Assert.Equal(41, into.Count); // never a torn (half-cleared) set
            pb.DrainEvents(events);
            events.Clear();
        }
        await driver;
    }

    [Fact]
    public void Drained_Events_Come_In_Recorded_Order_After_Their_State()
    {
        using MemoryStream ms = Record(144, (t, rec) =>
        {
            var set = new Dictionary<int, NetEntityState> { [1] = Player(1, new Vector3(t * 4f, 0, 16)) };
            if (t is 10 or 11 or 12)
                rec.RecordEventPacket(new byte[] { 99, (byte)t }, reliable: t == 11);
            return set;
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(12 * TickDt);
        Assert.Equal(12f, WalkerTick(pb), 3); // the copy the server sends first already shows tick 12
        var events = new List<DemoEventPacket>();
        pb.DrainEvents(events);
        Assert.Equal(new byte[] { 10, 11, 12 }, events.ConvertAll(e => e.Data[1]).ToArray());
        Assert.True(events[1].Reliable);
        Assert.Empty(pb.PendingEvents);
    }

    // ---------------------------------------------------------------------------------------------
    //  Event entity-id remap
    // ---------------------------------------------------------------------------------------------

    private static byte[] SoundBundle(params SoundWire[] records)
    {
        var w = new BitWriter();
        w.WriteByte(DemoEventIndex.ControlSoundBundle);
        w.WriteUShort(records.Length);
        foreach (SoundWire r in records)
            r.Write(w);
        return w.ToArray();
    }

    private static List<SoundWire> ReadSounds(byte[] packet)
    {
        var r = new BitReader(packet);
        Assert.Equal(DemoEventIndex.ControlSoundBundle, r.ReadByte());
        int n = r.ReadUShort();
        var list = new List<SoundWire>();
        for (int i = 0; i < n; i++)
            list.Add(SoundWire.Read(ref r));
        Assert.False(r.BadRead);
        Assert.Equal(0, r.Remaining);
        return list;
    }

    [Fact]
    public void Sound_Bundle_Source_Ids_Follow_The_Snapshot_Remap()
    {
        byte[] packet = SoundBundle(
            new SoundWire { Sample = "weapons/arc_loop.wav", Origin = new Vector3(1, 2, 3), Volume = 1, Attenuation = 0.5f, Channel = 4, SourceNetId = 1, Loop = true, Pitch = 1f },
            new SoundWire { Sample = "", Channel = 4, SourceNetId = 1, Stop = true, Pitch = 1f },
            new SoundWire { Sample = "misc/hit.wav", Volume = 1, Attenuation = 1, SourceNetId = 0, Pitch = 0.29f },          // no source
            new SoundWire { Sample = "ünïcode/lift.wav", Volume = 1, Attenuation = 1, SourceNetId = DemoFormat.LiveEntityIdBase + 5, Pitch = 1f });
        byte[] original = (byte[])packet.Clone();

        Assert.Equal(DemoEventKind.SoundBundle, DemoEventIndex.RemapEntityIds(packet, DemoPlayback.RemapId));

        List<SoundWire> before = ReadSounds(original), after = ReadSounds(packet);
        Assert.Equal(DemoPlayback.RemapId(1), after[0].SourceNetId);
        Assert.Equal(DemoPlayback.RemapId(1), after[1].SourceNetId);
        Assert.Equal(0, after[2].SourceNetId);                                 // 0 = no entity, never remapped
        Assert.Equal(DemoFormat.LiveEntityIdBase + 5, after[3].SourceNetId);   // non-player ids already collision-free
        for (int i = 0; i < before.Count; i++)
        {
            Assert.Equal(before[i].Sample, after[i].Sample);
            Assert.Equal(before[i].Origin, after[i].Origin);
            Assert.Equal(before[i].Loop, after[i].Loop);
            Assert.Equal(before[i].Stop, after[i].Stop);
            Assert.Equal(before[i].Pitch, after[i].Pitch);                     // byte-exact: patched, not re-encoded
        }
        Assert.Equal(original.Length, packet.Length);
    }

    [Fact]
    public void Effect_And_Notification_Bundles_Pass_Through_Unchanged()
    {
        // EventBundle: count, then (effect id, body length, body) — positions only, no entity ids.
        byte[] effects = { DemoEventIndex.ControlEventBundle, 1, 0, 7, 0, 3, 0, 1, 2, 3 };
        byte[] notes = { DemoEventIndex.ControlReliableBundle, 0, 0 };
        byte[] e2 = (byte[])effects.Clone(), n2 = (byte[])notes.Clone();
        Assert.Equal(DemoEventKind.EffectBundle, DemoEventIndex.RemapEntityIds(e2, DemoPlayback.RemapId));
        Assert.Equal(DemoEventKind.ReliableBundle, DemoEventIndex.RemapEntityIds(n2, DemoPlayback.RemapId));
        Assert.Equal(effects, e2);
        Assert.Equal(notes, n2);
    }

    [Fact]
    public void Truncated_Sound_Bundle_Patches_Only_What_Decodes()
    {
        byte[] packet = SoundBundle(
            new SoundWire { Sample = "a.wav", Volume = 1, Attenuation = 1, SourceNetId = 3 },
            new SoundWire { Sample = "b.wav", Volume = 1, Attenuation = 1, SourceNetId = 4 });
        byte[] cut = packet[..^1]; // second record loses its flags byte
        DemoEventIndex.RemapEntityIds(cut, DemoPlayback.RemapId);
        var r = new BitReader(cut);
        r.ReadByte(); r.ReadUShort();
        Assert.Equal(DemoPlayback.RemapId(3), SoundWire.Read(ref r).SourceNetId);
        Assert.Equal(packet[^3..^1], cut[^2..]); // the broken record's id bytes are left as recorded
    }

    [Fact]
    public void Playback_Remaps_Recorded_Sounds_And_Logs_Unknown_Types_Once()
    {
        byte[] sound = SoundBundle(new SoundWire { Sample = "weapons/arc_loop.wav", Volume = 1, Attenuation = 1, SourceNetId = 1, Loop = true });
        byte[] unknown = { 200, 1, 2 };
        using MemoryStream ms = Record(72, (t, rec) =>
        {
            if (t is 5 or 6) rec.RecordEventPacket(unknown, reliable: false);
            if (t == 7) rec.RecordEventPacket(sound, reliable: false);
            return new Dictionary<int, NetEntityState> { [1] = Player(1, Vector3.Zero) };
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var log = new List<string>();
        pb.Log = log.Add;
        pb.Advance(0.5);

        var events = new List<DemoEventPacket>();
        pb.DrainEvents(events);
        Assert.Equal(3, events.Count);
        Assert.Equal(unknown, events[0].Data);  // passed through byte for byte
        Assert.Equal(unknown, events[1].Data);
        Assert.Single(log);                    // …and reported once per type, not per packet
        Assert.Equal(DemoPlayback.RemapId(1), ReadSounds(events[2].Data)[0].SourceNetId);
        Assert.Equal(P1, Assert.Single(Sample(pb)).Key); // the snapshot names the same id the loop is keyed by
    }
}

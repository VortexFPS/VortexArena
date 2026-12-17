using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Common.Presentation;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using VortexArena.Net.Camera;
using VortexArena.Net.Capture;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;

namespace VortexArena.Tests;

/// <summary>
/// [T65] A headless stand-in for a capture render child, at the simulation and presentation-state level (no GPU,
/// no Godot): the shipped pieces wired in the game's order, and a FNV-64 hash per CLIP frame of everything a frame
/// would show. Two runs that differ only in what must not matter (load time, warm-up length, what the replay did
/// before the capture took the playhead) must produce identical hash lists; that is the owner's bar, bit-identical
/// frames, checked one level below the pixels.
///
/// <para>Per host frame, as NetGame._Process runs it: the capture drive (<see cref="CaptureDrivePlan"/> over a real
/// <see cref="DemoPlayback"/>, with the real seek-frame pin, tick-phase alignment and asset gate; on the seek step the
/// real <see cref="ReplayVisualSeeding"/> reseeds), then the replay server (a real <see cref="SimulationLoop"/> with
/// its float accumulator at the fixed frame delta; each tick copies the replayed entities and drains the crossed
/// events into an <see cref="InProcessLink"/>, snapshot first), then the viewer (drains the link; discontinuity
/// markers go through the real <see cref="ReplayPresentationReset"/> then reseed; effect and sound events draw from
/// their visual streams; a real <see cref="FollowDirector"/> under <see cref="CameraDirectorCore"/> frames the
/// followed player; particles integrate at the fixed delta).</para>
///
/// <para>What each clip frame hashes: the window index, the playhead, the replay world clock, the presentation
/// clock, every entity pose the viewer holds, every effect spawned this frame with each random draw it made, every
/// sound trigger with its variant and start offset, every live particle, the camera pose, and the draw count of
/// every stream.</para>
/// </summary>
internal sealed class CaptureDeterminismHarness
{
    public const byte EffectEvent = 200;
    public const byte SoundEvent = 201;
    private const byte SnapshotPacket = 250;

    public sealed record Options
    {
        public int Fps { get; init; } = 60;
        public double Start { get; init; } = 4.0;
        public double End { get; init; } = 5.5;
        public double PrerollSeconds { get; init; } = 0.5;
        public int WarmupFrames { get; init; } = 10;
        /// <summary>Frames before the viewer is "ready" (map load, first snapshot, curtain).</summary>
        public int NotReadyFrames { get; init; }
        /// <summary>Frames the asset queues stay busy after the start.</summary>
        public int AssetBusyFrames { get; init; }
        /// <summary>Playhead the replay had wandered to before the capture took it.</summary>
        public double PreJunkSeconds { get; init; }
        /// <summary>Pin the seek frame like the render child does (<see cref="CaptureDrivePlan.PinnedSeekFrame"/>),
        /// with a smaller allowance so the tests stay quick.</summary>
        public int SeekNotBeforeFrame { get; init; } = 120;
        /// <summary>False: the viewer draws from an unseeded set (the negative control).</summary>
        public bool Seeded { get; init; } = true;
        /// <summary>The followed recorded player.</summary>
        public int FollowId { get; init; } = 1;
    }

    public sealed class Result
    {
        public List<ulong> FrameHashes { get; } = new();
        public CaptureDrivePlan Plan { get; init; } = null!;
        public long SeekDriveFrame => Plan.SeekDriveFrame;
        public int EffectsSpawnedInClip { get; set; }
        public int SoundsInClip { get; set; }
        public int ClearsApplied { get; set; }
    }

    // ---------------------------------------------------------------------------------------------
    //  The recording
    // ---------------------------------------------------------------------------------------------

    /// <summary>8 s at 72 Hz: two players running circles, an effect every 9 ticks and a sound every 13, keyframes
    /// every second.</summary>
    public static byte[] RecordDemo()
    {
        var header = new DemoHeaderInfo
        {
            BuildParity = 1, TickRate = 72f, MapName = "harness", Gametype = "dm", StartWallclockUnixMs = 1_765_000_000_000,
        };
        header.Roster.Add(new DemoRosterEntry(1, "alice", 0, "erebus", 0));
        header.Roster.Add(new DemoRosterEntry(2, "bob", 0, "erebus", 0));
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, header, 1f, leaveOpen: true);
        for (int t = 0; t < 72 * 8; t++)
        {
            float a = t / 72f;
            rec.RecordTick(20f + t / 72f, new Dictionary<int, NetEntityState>
            {
                [1] = Player(1, new Vector3(MathF.Cos(a) * 300f, MathF.Sin(a) * 300f, 24f), a * 57.3f),
                [2] = Player(2, new Vector3(400f + t * 2f, -100f + MathF.Sin(a * 3f) * 50f, 24f), 180f),
            });
            if (t % 9 == 4)
                rec.RecordEventPacket(new byte[] { EffectEvent, (byte)(1 + t % 2), (byte)(t & 0xFF), (byte)(t >> 8) }, reliable: false);
            if (t % 13 == 6)
                rec.RecordEventPacket(new byte[] { SoundEvent, (byte)(1 + t % 2), 3 }, reliable: true);
        }
        rec.Stop();
        return ms.ToArray();
    }

    private static NetEntityState Player(int id, Vector3 origin, float yaw) => new()
    {
        EntNum = id, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = origin, Angles = new Vector3(0, yaw, 0), Health = 100,
    };

    // ---------------------------------------------------------------------------------------------
    //  The run
    // ---------------------------------------------------------------------------------------------

    private static int s_port = 47_600;

    public static Result Run(byte[] demo, Options o)
    {
        using var pb = new DemoPlayback(new MemoryStream(demo));
        pb.Advance(o.PreJunkSeconds); // whatever the replay did before the capture took the playhead
        var timeline = new DemoCaptureTimeline(pb);
        var plan = new CaptureDrivePlan(new CaptureTimeRange(o.Start, o.End), o.Fps, o.WarmupFrames, o.PrerollSeconds,
            pb.TickSeconds, o.SeekNotBeforeFrame);
        var job = new CaptureRenderJob
        {
            Demo = "harness.xgd", Start = o.Start, End = o.End, Fps = o.Fps, WarmupFrames = o.WarmupFrames,
            PrerollSeconds = o.PrerollSeconds, View = new CaptureView(CaptureViewKind.Follow, o.FollowId.ToString()),
        };

        // The viewer's visual streams and the shipped seeding policy over them.
        var rng = o.Seeded ? new VisualRandomSet(0) : new VisualRandomSet();
        var seeding = new ReplayVisualSeeding(rng);
        if (o.Seeded)
        {
            seeding.BeginReplay(pb.Header);
            seeding.BeginCapture(job);
        }

        // The replay host and its viewer, connected in-process.
        int port = System.Threading.Interlocked.Increment(ref s_port);
        InProcessLink hub = InProcessLink.Listen(port) ?? throw new InvalidOperationException("port in use");
        InProcessLink.Client link = InProcessLink.Connect(port)!;
        var hubEvents = new List<InProcessEvent>();
        hub.Drain(hubEvents); // the Connected event
        var sim = new SimulationLoop(new CollisionWorld());
        var copy = new Dictionary<int, NetEntityState>();
        var drained = new List<DemoEventPacket>();
        sim.EndFrame = () =>
        {
            copy.Clear();
            pb.CopyEntities(copy, sim.Time);
            hub.Send(link.PeerId, EncodeSnapshot(copy), channel: 1);
            drained.Clear();
            pb.DrainEvents(drained);
            foreach (DemoEventPacket e in drained)
                hub.Send(link.PeerId, e.Data, channel: e.Reliable ? 0 : 1);
        };

        var viewer = new Viewer(rng, seeding, o.Seeded, 1f / o.Fps, ReplayIdFor(o.FollowId));
        var result = new Result { Plan = plan };
        try
        {
            for (int f = 0; f < 50_000 && !plan.QuitThisStep; f++)
            {
                // 1) The capture drive (NetGame.DriveCapture).
                plan.Step(timeline, replayReady: f >= o.NotReadyFrames, assetsSettled: f >= o.AssetBusyFrames);
                if (plan.SeekedThisStep && o.Seeded)
                    seeding.CaptureSeeked();

                // 2) The replay server at the fixed delta (ServerNet.Tick → SimulationLoop.Advance).
                sim.Advance(1f / o.Fps);

                // 3) The viewer.
                viewer.Frame(link, sim.Time, result);

                if (plan.WindowIndex < 0)
                    continue;
                var h = new Fnv();
                h.Add(plan.WindowIndex);
                h.Add(pb.Time);
                h.Add(sim.Time);
                h.Add(plan.PresentationSeconds);
                viewer.HashInto(ref h);
                result.FrameHashes.Add(h.Value);
            }
        }
        finally
        {
            hub.Close();
        }
        return result;
    }

    private static int ReplayIdFor(int recordedId) => DemoPlayback.RemapId(recordedId);

    private static byte[] EncodeSnapshot(Dictionary<int, NetEntityState> entities)
    {
        var w = new BitWriter(16 + entities.Count * 32);
        w.WriteByte(SnapshotPacket);
        var ids = new List<int>(entities.Keys);
        ids.Sort();
        w.WriteUShort((ushort)ids.Count);
        foreach (int id in ids)
        {
            NetEntityState s = entities[id];
            w.WriteLong(id);
            w.WriteFloat(s.Origin.X);
            w.WriteFloat(s.Origin.Y);
            w.WriteFloat(s.Origin.Z);
            w.WriteFloat(s.Angles.Y);
        }
        return w.ToArray();
    }

    // ---------------------------------------------------------------------------------------------
    //  The viewer: presentation state only
    // ---------------------------------------------------------------------------------------------

    private struct Particle
    {
        public Vector3 Pos, Vel;
        public float Life;
    }

    private sealed class Viewer : IReplayPresentationSink, IEntitySampler
    {
        private readonly VisualRandomSet _rng;
        private readonly ReplayVisualSeeding _seeding;
        private readonly bool _seeded;
        private readonly float _dt;
        private readonly int _follow;
        private readonly ReplayPresentationReset _reset = new();
        private readonly SortedDictionary<int, (Vector3 Origin, float Yaw)> _entities = new();
        private readonly List<Particle> _particles = new();
        private readonly CameraDirectorCore _camera = new();
        private readonly FakeWorld _world = new();
        private readonly List<InProcessEvent> _inbox = new();
        private readonly List<(int Kind, ulong Bits)> _frameLog = new();
        private ViewPose? _pose;
        private Result? _result;

        public Viewer(VisualRandomSet rng, ReplayVisualSeeding seeding, bool seeded, float dt, int follow)
        {
            _rng = rng;
            _seeding = seeding;
            _seeded = seeded;
            _dt = dt;
            _follow = follow;
            _camera.Register(new FollowDirector());
            _camera.FollowedId = follow;
        }

        public void Frame(InProcessLink.Client link, float worldTime, Result result)
        {
            _result = result;
            _frameLog.Clear();
            _inbox.Clear();
            link.Drain(_inbox);
            foreach (InProcessEvent e in _inbox)
                if (e.Payload is { Length: > 0 } p)
                    Receive(p);

            for (int i = _particles.Count - 1; i >= 0; i--)
            {
                Particle q = _particles[i];
                q.Vel.Z -= 800f * _dt;
                q.Pos += q.Vel * _dt;
                q.Life -= _dt;
                if (q.Life <= 0f) _particles.RemoveAt(i);
                else _particles[i] = q;
            }

            var ctx = new CameraContext(worldTime, _dt, this, _world, _follow, CameraInput.None);
            if (_camera.Active is null)
                _camera.Activate(FollowDirector.DirectorName, CameraTransition.Cut, ctx);
            _pose = _camera.Update(ctx);
        }

        private void Receive(byte[] p)
        {
            switch (p[0])
            {
                case SnapshotPacket:
                {
                    var r = new BitReader(p);
                    r.ReadByte();
                    int n = r.ReadUShort();
                    _entities.Clear();
                    for (int i = 0; i < n; i++)
                    {
                        int id = (int)r.ReadLong();
                        var o = new Vector3(r.ReadFloat(), r.ReadFloat(), r.ReadFloat());
                        float yaw = r.ReadFloat();
                        _entities[id] = (o, yaw);
                    }
                    break;
                }
                case ReplayDiscontinuityWire.ControlReplayDiscontinuity:
                {
                    ReplayDiscontinuityMarker? marker = ReplayDiscontinuityWire.Decode(p);
                    // NetGame.OnReplayDiscontinuity: clear/cut/rebuild, then reseed.
                    if (marker is not null && _reset.Apply(marker, this) && _seeded)
                        _seeding.Discontinuity(marker.Discontinuity);
                    break;
                }
                case EffectEvent:
                {
                    // A burst: eight particles, jittered from the effect stream, life from the particle stream, and
                    // the seed a GPU emitter would get (DeterministicParticles).
                    int owner = DemoPlayback.RemapId(p[1]);
                    Vector3 at = _entities.TryGetValue(owner, out var e) ? e.Origin : Vector3.Zero;
                    VisualRng fx = _rng.Get(VisualStream.Effects), life = _rng.Get(VisualStream.Particles);
                    uint gpuSeed = _rng.Get(VisualStream.GpuParticleSeeds).NextUInt();
                    _frameLog.Add((1, gpuSeed));
                    for (int i = 0; i < 8; i++)
                    {
                        var q = new Particle
                        {
                            Pos = at + new Vector3(fx.Signed(), fx.Signed(), fx.Signed()) * 8f,
                            Vel = new Vector3(fx.Signed(), fx.Signed(), fx.NextSingle()) * 300f,
                            Life = life.Range(0.3f, 0.9f),
                        };
                        _particles.Add(q);
                        _frameLog.Add((2, Bits(q.Pos) ^ Bits(q.Vel) ^ BitConverter.SingleToUInt32Bits(q.Life)));
                    }
                    if (_result!.Plan.WindowIndex >= 0) _result.EffectsSpawnedInClip++;
                    break;
                }
                case SoundEvent:
                {
                    // A player sound: the variant (PlayerSoundResolver) and the identical-sound start offset (DpAudio).
                    VisualRng snd = _rng.Get(VisualStream.Sounds);
                    int variant = snd.Next(1, p[2] + 1);
                    double offset = snd.NextDouble();
                    _frameLog.Add((3, ((ulong)p[1] << 40) ^ ((ulong)variant << 32) ^ (ulong)BitConverter.DoubleToInt64Bits(offset)));
                    if (_result!.Plan.WindowIndex >= 0) _result.SoundsInClip++;
                    break;
                }
            }
        }

        public void HashInto(ref Fnv h)
        {
            foreach (var (id, (o, yaw)) in _entities)
            {
                h.Add(id);
                h.Add(Bits(o));
                h.Add(BitConverter.SingleToUInt32Bits(yaw));
            }
            foreach (var (kind, bits) in _frameLog)
            {
                h.Add(kind);
                h.Add(bits);
            }
            h.Add(_particles.Count);
            foreach (Particle q in _particles)
                h.Add(Bits(q.Pos) ^ BitConverter.SingleToUInt32Bits(q.Life));
            if (_pose is { } pose)
            {
                h.Add(Bits(pose.Origin));
                h.Add(Bits(pose.Angles));
            }
            foreach (VisualStream s in Enum.GetValues<VisualStream>())
                h.Add(_rng.Get(s).Draws);
        }

        private static ulong Bits(Vector3 v)
            => BitConverter.SingleToUInt32Bits(v.X) * 0x9E37_79B9UL ^ ((ulong)BitConverter.SingleToUInt32Bits(v.Y) << 21)
               ^ ((ulong)BitConverter.SingleToUInt32Bits(v.Z) << 42);

        // --- IReplayPresentationSink: what NetGame's ReplayPresentationSink does, at this level ---
        public void ClearTransients(ReplayDiscontinuityKind kind)
        {
            _particles.Clear();
            _result!.ClearsApplied++;
        }

        public void CameraCut() => _camera.NotifyTimelineDiscontinuity();
        public void RebuildPacket(byte[] packet, float ageSeconds) { }
        public void RebuildFinished(in ReplayDiscontinuity discontinuity) { }

        // --- IEntitySampler over the viewer's latest snapshot ---
        public bool IsTimeAddressable => false;

        public void GetEntities(List<CameraEntity> into)
        {
            into.Clear();
            foreach (int id in _entities.Keys)
                into.Add(new CameraEntity(id, CameraEntityKind.Player, 0, false));
        }

        public bool TrySample(int id, double time, out EntityPose pose)
        {
            if (_entities.TryGetValue(id, out var e))
            {
                pose = new EntityPose(e.Origin, new Vector3(0, e.Yaw, 0));
                return true;
            }
            pose = default;
            return false;
        }
    }

    /// <summary>FNV-1a 64 over typed values.</summary>
    internal struct Fnv
    {
        private ulong _h;
        public Fnv() => _h = 0xCBF2_9CE4_8422_2325UL;
        public readonly ulong Value => _h;

        public void Add(ulong v)
        {
            for (int i = 0; i < 8; i++)
            {
                _h ^= (byte)(v >> (8 * i));
                _h *= 0x0000_0100_0000_01B3UL;
            }
        }

        public void Add(long v) => Add((ulong)v);
        public void Add(int v) => Add((ulong)(uint)v);
        public void Add(double v) => Add((ulong)BitConverter.DoubleToInt64Bits(v));
        public void Add(float v) => Add((ulong)BitConverter.SingleToUInt32Bits(v));
    }
}

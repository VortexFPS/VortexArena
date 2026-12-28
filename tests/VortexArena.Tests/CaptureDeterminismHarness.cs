using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using VortexArena.Common.Presentation;
using VortexArena.Engine.Audio;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Particles;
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
/// before the capture took the playhead, how long assets take, how the particle worker is scheduled) must produce
/// identical hash lists; that is the owner's bar, bit-identical frames, checked one level below the pixels.
///
/// <para>Per host frame, as NetGame._Process runs it: the capture drive (<see cref="CaptureDrivePlan"/> over a real
/// <see cref="DemoPlayback"/>, with the real seek-frame pin, tick-phase alignment, asset gate and optional rehearsal;
/// on the seek step the real <see cref="ReplayVisualSeeding"/> reseeds), then the replay server (a real
/// <see cref="SimulationLoop"/> with its float accumulator at the fixed frame delta; each tick copies the replayed
/// entities and drains the crossed events into an <see cref="InProcessLink"/>, snapshot first), then the viewer.</para>
///
/// <para>The viewer runs SHIPPED client code where it is Godot-free: the faithful particle simulation
/// (<see cref="ParticleSim"/>) on its worker thread through the real <see cref="ParticleSimRunner"/>, drawing from
/// <see cref="VisualParticleRng"/> exactly as FaithfulParticleBackend wires it (including the clock restart on a
/// discontinuity); the real <see cref="DpSoundSystem"/> starting sounds, whose identical-sound start offset draws from
/// the sound stream as DpAudio wires it; the real <see cref="ReplayPresentationReset"/> for discontinuity markers;
/// a real <see cref="FollowDirector"/> under <see cref="CameraDirectorCore"/>. What the Godot node classes add on top
/// (EffectSystem's scene nodes, gibs, casings, decals) is covered by the source audit instead
/// (<c>CaptureDeterminismAuditTests</c>): it fails when visual code draws from an unseeded generator or reads a wall
/// clock outside its allowlist.</para>
///
/// <para>What each clip frame hashes: the window index, the playhead, the replay world clock, the presentation
/// clock, the shader clock, every entity pose the viewer holds and whether its model is loaded, every effect spawned
/// this frame with each random draw it made, every sound started with its variant and start offset, the particle
/// pool byte for byte, the camera pose, and the draw count of every stream.</para>
/// </summary>
internal sealed class CaptureDeterminismHarness
{
    public const byte EffectEvent = 200;
    public const byte SoundEvent = 201;
    private const byte SnapshotPacket = 250;

    /// <summary>The model index of the entity that first appears inside the clip (the lazy-load case).</summary>
    public const int LateModelIndex = 9;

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
        /// <summary>Frames a model takes to load after the viewer first sees it (a stand-in for streaming and
        /// pipeline compilation, whose time is the machine's). 0: ready on first sight.</summary>
        public int ModelLoadFrames { get; init; }
        /// <summary>Playhead the replay had wandered to before the capture took it.</summary>
        public double PreJunkSeconds { get; init; }
        /// <summary>Pin the seek frame like the render child does (<see cref="CaptureDrivePlan.PinnedSeekFrame"/>),
        /// with a smaller allowance so the tests stay quick. A rehearsal moves it by its own length, as in NetGame.</summary>
        public int SeekNotBeforeFrame { get; init; } = 120;
        /// <summary>Play the clip once before the seek. A render child always does (<see cref="CaptureRenderJob.Rehearse"/>);
        /// off here only for the negative controls that show why.</summary>
        public bool Rehearse { get; init; }
        /// <summary>False: the viewer draws from an unseeded set (the negative control).</summary>
        public bool Seeded { get; init; } = true;
        /// <summary>The followed recorded player.</summary>
        public int FollowId { get; init; } = 1;
        /// <summary>Seed of a random spin on the particle worker after each run: varies how the worker is scheduled
        /// against the main thread (null: no spin).</summary>
        public int? WorkerJitterSeed { get; init; }
    }

    public sealed class Result
    {
        public List<ulong> FrameHashes { get; } = new();
        public CaptureDrivePlan Plan { get; init; } = null!;
        public long SeekDriveFrame => Plan.SeekDriveFrame;
        public int EffectsSpawnedInClip { get; set; }
        public int SoundsInClip { get; set; }
        public int ClearsApplied { get; set; }
        public int MaxLiveParticlesInClip { get; set; }
        /// <summary>Reseeds that happened while a particle worker run was in flight (the race the private
        /// particle generator makes harmless).</summary>
        public int ReseedsDuringWorkerRun { get; set; }
    }

    // ---------------------------------------------------------------------------------------------
    //  The recording
    // ---------------------------------------------------------------------------------------------

    /// <summary>8 s at 72 Hz: two players running circles, a third (a model nobody has shown yet,
    /// <see cref="LateModelIndex"/>) from 4.6 s, an effect every 9 ticks and a sound every 13, keyframes every
    /// second.</summary>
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
            var tick = new Dictionary<int, NetEntityState>
            {
                [1] = Player(1, new Vector3(MathF.Cos(a) * 300f, MathF.Sin(a) * 300f, 24f), a * 57.3f),
                [2] = Player(2, new Vector3(400f + t * 2f, -100f + MathF.Sin(a * 3f) * 50f, 24f), 180f),
            };
            if (t >= 72 * 46 / 10)
                tick[3] = Player(3, new Vector3(-200f, t * 1.5f, 24f), 90f) with { ModelIndex = LateModelIndex };
            rec.RecordTick(20f + t / 72f, tick);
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
        var window = new CaptureTimeRange(o.Start, o.End);
        // NetGame.DriveCapture: a rehearsal moves the pin by its own length (whole tick-phase periods).
        int period = FixedStepClock.TickPhasePeriod(o.Fps, pb.TickSeconds);
        long pin = o.SeekNotBeforeFrame + (o.Rehearse ? CaptureDrivePlan.RehearsalFrames(window, o.Fps, o.PrerollSeconds) : 0);
        pin = (pin + period - 1) / period * period;
        var plan = new CaptureDrivePlan(window, o.Fps, o.WarmupFrames, o.PrerollSeconds, pb.TickSeconds, (int)pin, o.Rehearse);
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

        var result = new Result { Plan = plan };
        using var viewer = new Viewer(rng, seeding, o, 1f / o.Fps, ReplayIdFor(o.FollowId), result);
        try
        {
            for (int f = 0; f < 50_000 && !plan.QuitThisStep; f++)
            {
                // 1) The capture drive (NetGame.DriveCapture). The particle worker may still be running last frame's
                //    update here: a reseed must not reach it mid-run (VisualParticleRng).
                plan.Step(timeline, replayReady: f >= o.NotReadyFrames,
                    assetsSettled: f >= o.AssetBusyFrames && !viewer.ModelsLoading(f));
                if (plan.SeekedThisStep && o.Seeded)
                {
                    if (viewer.WorkerInFlight)
                        result.ReseedsDuringWorkerRun++;
                    seeding.CaptureSeeked();
                }

                // 2) The replay server at the fixed delta (ServerNet.Tick → SimulationLoop.Advance).
                sim.Advance(1f / o.Fps);

                // 3) The viewer.
                viewer.Frame(link, sim.Time, f);

                if (plan.WindowIndex < 0)
                    continue;
                var h = new Fnv();
                h.Add(plan.WindowIndex);
                h.Add(pb.Time);
                h.Add(sim.Time);
                h.Add(plan.PresentationSeconds);
                h.Add(plan.ShaderSeconds);
                viewer.HashInto(ref h, f);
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
            w.WriteUShort((ushort)s.ModelIndex);
            w.WriteFloat(s.Origin.X);
            w.WriteFloat(s.Origin.Y);
            w.WriteFloat(s.Origin.Z);
            w.WriteFloat(s.Angles.Y);
        }
        return w.ToArray();
    }

    // ---------------------------------------------------------------------------------------------
    //  The viewer: presentation state, through the shipped Godot-free client code
    // ---------------------------------------------------------------------------------------------

    /// <summary>Two effectinfo-style blocks the effect events spawn: sparks that fall, smoke that rises.</summary>
    private static ParticleEmitterInfo[] Blocks() => new[]
    {
        new ParticleEmitterInfo
        {
            Type = ParticleType.Spark, Orientation = ParticleOrientation.Spark, Blend = ParticleBlend.Add,
            CountMultiplier = 1f, TimeMin = 0.3f, TimeMax = 0.9f, AlphaMin = 200f, AlphaMax = 256f, AlphaFade = 60f,
            SizeMin = 1f, SizeMax = 2f, Gravity = 1f, AirFriction = 0.2f, StretchFactor = 2f,
            Color0 = 0xFF8020, Color1 = 0xFFFF80, Tex0 = 40, Tex1 = 44, StainTex0 = -1, StainTex1 = -1,
            VelocityJitter = new Vector3(300f, 300f, 300f), OriginJitter = new Vector3(8f, 8f, 8f),
        },
        new ParticleEmitterInfo
        {
            Type = ParticleType.Smoke, Blend = ParticleBlend.Alpha, CountAbsolute = 0.4f, CountMultiplier = 0.25f, TimeMin = 1f, TimeMax = 2f,
            AlphaMin = 100f, AlphaMax = 200f, AlphaFade = 150f, SizeMin = 4f, SizeMax = 9f, SizeIncrease = 12f, Gravity = -0.1f,
            Color0 = 0x202020, Color1 = 0x606060, Tex0 = 0, Tex1 = 8, StainTex0 = -1, StainTex1 = -1,
            RotateBaseMin = 0f, RotateBaseMax = 360f, RotateSpinMin = -40f, RotateSpinMax = 40f,
            VelocityOffset = new Vector3(0f, 0f, 30f), VelocityJitter = new Vector3(10f, 10f, 10f), OriginJitter = new Vector3(8f, 8f, 8f),
        },
    };

    private sealed class Viewer : IReplayPresentationSink, IEntitySampler, IDisposable
    {
        private readonly VisualRandomSet _rng;
        private readonly ReplayVisualSeeding _seeding;
        private readonly Options _o;
        private readonly float _dt;
        private readonly int _follow;
        private readonly Result _result;
        private readonly ReplayPresentationReset _reset = new();
        private readonly SortedDictionary<int, (Vector3 Origin, float Yaw, int Model)> _entities = new();
        private readonly CameraDirectorCore _camera = new();
        private readonly FakeWorld _world = new();
        private readonly List<InProcessEvent> _inbox = new();
        private readonly List<(int Kind, ulong Bits)> _frameLog = new();
        private readonly Dictionary<int, long> _modelReadyFrame = new();
        private readonly ParticleSim _particles;
        private readonly ParticleSimRunner _runner;
        private readonly ParticleEmitterInfo[] _blocks = Blocks();
        private readonly Random? _jitter;
        private readonly DpSoundSystem _sound = new() { ServerTickSeconds = 0 };
        private readonly DpSfx[] _sfx = new DpSfx[4];
        private float _particleClock;
        private long _frame;
        private ViewPose? _pose;

        public Viewer(VisualRandomSet rng, ReplayVisualSeeding seeding, Options o, float dt, int follow, Result result)
        {
            _rng = rng;
            _seeding = seeding;
            _o = o;
            _dt = dt;
            _follow = follow;
            _result = result;
            _camera.Register(new FollowDirector());
            _camera.FollowedId = follow;
            // FaithfulParticleBackend's wiring: the sim draws from VisualParticleRng, on a worker thread.
            var services = new ParticleTestServices(new ParticleAnalyticWorld(), new MutableClock(), collisions: false);
            _particles = new ParticleSim(new VisualParticleRng(rng), 256, 4096)
            {
                Cvars = services.Cvars, Trace = services.Trace,
            };
            _runner = new ParticleSimRunner(_particles) { Threaded = true };
            _jitter = o.WorkerJitterSeed is { } js ? new Random(js) : null;
            // DpAudio's wiring: the identical-sound start offset draws from the sound stream.
            _sound.Random = () => _rng.Get(VisualStream.Sounds).NextDouble();
            for (int i = 0; i < _sfx.Length; i++)
            {
                var data = new short[9600];
                Array.Fill(data, (short)(1000 * (i + 1)));
                _sfx[i] = new DpSfx($"player/pain{i}", data, 1, 48000);
            }
        }

        public bool WorkerInFlight => _runner.InFlight;

        /// <summary>A model first seen less than <see cref="Options.ModelLoadFrames"/> ago is still loading.</summary>
        public bool ModelsLoading(long frame)
        {
            foreach (long ready in _modelReadyFrame.Values)
                if (ready > frame)
                    return true;
            return false;
        }

        public void Frame(InProcessLink.Client link, float worldTime, long frame)
        {
            _frame = frame;
            _frameLog.Clear();
            _inbox.Clear();
            link.Drain(_inbox);
            foreach (InProcessEvent e in _inbox)
                if (e.Payload is { Length: > 0 } p)
                    Receive(p);

            // FaithfulParticleBackend.Update: the clock advances by the frame step, then the worker runs the spawns
            // recorded this frame and the update.
            _particleClock += _dt;
            Action? spin = _jitter is null ? null : SpinOnWorker;
            _runner.Begin(_particleClock, new ParticleSim.UpdateSettings(false, 800f, false), spin);

            var ctx = new CameraContext(worldTime, _dt, this, _world, _follow, CameraInput.None);
            if (_camera.Active is null)
                _camera.Activate(FollowDirector.DirectorName, CameraTransition.Cut, ctx);
            _pose = _camera.Update(ctx);
        }

        // Runs on the worker: a random delay, so the worker finishes at a different point of the main thread's frame.
        private void SpinOnWorker()
        {
            int spins;
            lock (_jitter!)
                spins = _jitter.Next(0, 20_000);
            System.Threading.Thread.SpinWait(spins);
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
                        int model = r.ReadUShort();
                        var o = new Vector3(r.ReadFloat(), r.ReadFloat(), r.ReadFloat());
                        float yaw = r.ReadFloat();
                        _entities[id] = (o, yaw, model);
                        // First sight of a model: it is ready ModelLoadFrames later (streaming, pipeline compile).
                        if (!_modelReadyFrame.ContainsKey(model))
                            _modelReadyFrame[model] = _frame + _o.ModelLoadFrames;
                    }
                    break;
                }
                case ReplayDiscontinuityWire.ControlReplayDiscontinuity:
                {
                    ReplayDiscontinuityMarker? marker = ReplayDiscontinuityWire.Decode(p);
                    // NetGame.OnReplayDiscontinuity: clear/cut/rebuild, then reseed.
                    if (marker is not null && _reset.Apply(marker, this) && _o.Seeded)
                        _seeding.Discontinuity(marker.Discontinuity);
                    break;
                }
                case EffectEvent:
                {
                    // EffectSystem: the GPU seed a burst would get (DeterministicParticles), a jittered origin from the
                    // effect stream, then the faithful particle spawn (recorded for the worker).
                    int owner = DemoPlayback.RemapId(p[1]);
                    Vector3 at = _entities.TryGetValue(owner, out var e) ? e.Origin : Vector3.Zero;
                    VisualRng fx = _rng.Get(VisualStream.Effects);
                    uint gpuSeed = _rng.Get(VisualStream.GpuParticleSeeds).NextUInt();
                    Vector3 jitter = new Vector3(fx.Signed(), fx.Signed(), fx.Signed()) * 4f;
                    _frameLog.Add((1, gpuSeed));
                    _frameLog.Add((2, Bits(jitter)));
                    _runner.Spawn(_blocks, 6f, at + jitter, at + jitter, new Vector3(0, 0, 100f), new Vector3(0, 0, 100f));
                    if (_result.Plan.WindowIndex >= 0) _result.EffectsSpawnedInClip++;
                    break;
                }
                case SoundEvent:
                {
                    // PlayerSoundResolver picks the variant from the sound stream; ClientWorld starts it on the entity
                    // and, here, a second copy the same frame, so DpSoundSystem's identical-sound offset draws too.
                    int owner = DemoPlayback.RemapId(p[1]);
                    int variant = _rng.Get(VisualStream.Sounds).Next(1, p[2] + 1);
                    DpSfx sfx = _sfx[variant];
                    int first = _sound.StartSound(owner, 1, sfx, default, 1f, 1f);
                    int second = _sound.StartSound(owner + 100, 1, sfx, default, 1f, 1f);
                    _frameLog.Add((3, ((ulong)p[1] << 40) ^ ((ulong)variant << 32)
                                      ^ BitConverter.SingleToUInt32Bits(_sound.GetChannelPosition(first))));
                    _frameLog.Add((4, BitConverter.SingleToUInt32Bits(_sound.GetChannelPosition(second))));
                    if (_result.Plan.WindowIndex >= 0) _result.SoundsInClip++;
                    break;
                }
            }
        }

        public void HashInto(ref Fnv h, long frame)
        {
            foreach (var (id, (o, yaw, model)) in _entities)
            {
                h.Add(id);
                h.Add(Bits(o));
                h.Add(BitConverter.SingleToUInt32Bits(yaw));
                h.Add(model);
                h.Add(_modelReadyFrame.TryGetValue(model, out long ready) && ready <= frame ? 1 : 0); // drawn, or a placeholder
            }
            foreach (var (kind, bits) in _frameLog)
            {
                h.Add(kind);
                h.Add(bits);
            }
            // The particle pool, byte for byte, as the worker left it this frame.
            _runner.Join();
            h.Add(_particles.LiveCount);
            _result.MaxLiveParticlesInClip = Math.Max(_result.MaxLiveParticlesInClip, _particles.LiveCount);
            foreach (byte b in MemoryMarshal.AsBytes(_particles.Pool.AsSpan(0, _particles.HighWater)))
                h.AddByte(b);
            if (_pose is { } pose)
            {
                h.Add(Bits(pose.Origin));
                h.Add(Bits(pose.Angles));
            }
            foreach (VisualStream s in Enum.GetValues<VisualStream>())
                if (s != VisualStream.Particles) // the sim draws from its private copy (VisualParticleRng)
                    h.Add(_rng.Get(s).Draws);
        }

        private static ulong Bits(Vector3 v)
            => BitConverter.SingleToUInt32Bits(v.X) * 0x9E37_79B9UL ^ ((ulong)BitConverter.SingleToUInt32Bits(v.Y) << 21)
               ^ ((ulong)BitConverter.SingleToUInt32Bits(v.Z) << 42);

        // --- IReplayPresentationSink: what NetGame's ReplayPresentationSink does, at this level ---
        public void ClearTransients(ReplayDiscontinuityKind kind)
        {
            // EffectSystem.ClearTransients → FaithfulParticleBackend.ClearAndRestartClock; ClientWorld's sound clear.
            _runner.Flush();
            _particles.RestartClock();
            _particleClock = 0f;
            _sound.StopAllSounds();
            _result.ClearsApplied++;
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

        public void Dispose() => _runner.Dispose();
    }

    /// <summary>FNV-1a 64 over typed values.</summary>
    internal struct Fnv
    {
        private ulong _h;
        public Fnv() => _h = 0xCBF2_9CE4_8422_2325UL;
        public readonly ulong Value => _h;

        public void AddByte(byte b)
        {
            _h ^= b;
            _h *= 0x0000_0100_0000_01B3UL;
        }

        public void Add(ulong v)
        {
            for (int i = 0; i < 8; i++)
                AddByte((byte)(v >> (8 * i)));
        }

        public void Add(long v) => Add((ulong)v);
        public void Add(int v) => Add((ulong)(uint)v);
        public void Add(double v) => Add((ulong)BitConverter.DoubleToInt64Bits(v));
        public void Add(float v) => Add((ulong)BitConverter.SingleToUInt32Bits(v));
    }
}

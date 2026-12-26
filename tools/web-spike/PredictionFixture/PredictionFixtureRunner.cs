using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Net;

namespace VortexArena.Tools.WebSpike.PredictionFixture;

/// <summary>
/// Phase 3 browser-port prediction determinism fixture (planning/web-port-2026-11-19.md).
/// Runs the real <see cref="PlayerPhysics"/> + <see cref="Reconciler"/> + <see cref="PredictionBuffer"/> +
/// <see cref="PrandomContext"/> prediction step from identical serialized initial state, seed, and input commands
/// on both native desktop .NET 10 and <c>browser-wasm</c>, recording exact IEEE-754 float bit patterns and
/// integer/state fields per tick so any cross-target drift is pinpointed to the exact scenario, tick, field, and ULP.
/// </summary>
public sealed record PredictionTickSample(
    int Tick,
    uint OriginXBits,
    uint OriginYBits,
    uint OriginZBits,
    uint VelXBits,
    uint VelYBits,
    uint VelZBits,
    uint ViewOfsZBits,
    bool OnGround,
    int Flags,
    int WaterLevel,
    uint PrandomBits,
    uint AckedSeq);

public sealed record PredictionScenarioTrace(
    string Name,
    uint Seed,
    float DeltaTime,
    int Ticks,
    string DigestHex,
    double ElapsedMs,
    double MedianTickUs,
    double P95TickUs,
    List<PredictionTickSample> Samples);

public sealed record PredictionRunReport(
    string Runtime,
    string OsDescription,
    string Architecture,
    uint Seed,
    string CombinedDigestHex,
    List<PredictionScenarioTrace> Scenarios);

public sealed record FieldMismatch(
    string Scenario,
    int Tick,
    string Field,
    string DesktopValue,
    string WasmValue,
    long? UlpDelta);

public sealed record ComparisonSummary(
    bool BitIdentical,
    int ScenariosCompared,
    int TicksCompared,
    int FloatFieldsCompared,
    int IntBoolFieldsCompared,
    int TotalFieldMismatches,
    long MaxFloatUlpDelta,
    FieldMismatch? FirstMismatch,
    List<FieldMismatch> SampleMismatches);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PredictionRunReport))]
[JsonSerializable(typeof(ComparisonSummary))]
public sealed partial class PredictionJsonContext : JsonSerializerContext;

public static class PredictionFixtureRunner
{
    public const uint DefaultSeed = 0x564F5254u; // "VORT"
    public const float DefaultDt = 1f / 72f;
    private const float WishSpeed = 360f;

    public static PredictionRunReport RunAll(uint seed = DefaultSeed)
    {
        var scenarios = new List<PredictionScenarioTrace>
        {
            RunSteadyMovement(seed),
            RunCollision(seed),
            RunJump(seed),
            RunReconciliation(seed),
        };

        ulong combined = FnvOffset;
        foreach (var s in scenarios)
            combined = MixU64(combined, ulong.Parse(s.DigestHex.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));

        return new PredictionRunReport(
            Runtime: RuntimeInformation.FrameworkDescription,
            OsDescription: RuntimeInformation.OSDescription,
            Architecture: RuntimeInformation.ProcessArchitecture.ToString(),
            Seed: seed,
            CombinedDigestHex: $"0x{combined:X16}",
            Scenarios: scenarios);
    }

    public static string Serialize(PredictionRunReport report)
        => JsonSerializer.Serialize(report, PredictionJsonContext.Default.PredictionRunReport);

    public static string Serialize(ComparisonSummary summary)
        => JsonSerializer.Serialize(summary, PredictionJsonContext.Default.ComparisonSummary);

    public static PredictionRunReport Deserialize(string json)
        => JsonSerializer.Deserialize(json, PredictionJsonContext.Default.PredictionRunReport)
            ?? throw new InvalidOperationException("Invalid prediction report JSON.");

    // ---- Scenario 1: Steady grounded movement + continuous yaw turn (makevectors sin/cos) + friction + Prandom ----
    private static PredictionScenarioTrace RunSteadyMovement(uint seed)
    {
        var world = BuildArenaWorld();
        var (clock, rng) = BootWorld(world, seed);
        var physics = new PlayerPhysics();
        var player = MakePlayer(origin: new Vector3(0f, 0f, 24.125f), velocity: new Vector3(120f, 0f, 0f), onGround: true);

        const int ticks = 64;
        var samples = new List<PredictionTickSample>(ticks);
        var tickUs = new double[ticks];
        ulong digest = FnvOffset;
        var totalSw = Stopwatch.StartNew();

        for (int t = 0; t < ticks; t++)
        {
            var sw = Stopwatch.StartNew();
            clock.Time += DefaultDt;
            clock.FrameTime = DefaultDt;

            float yaw = 1.25f * t;
            float fwd = t < 48 ? 1f : 0f; // 48 ticks accelerating/turning, 16 ticks braking via ground friction
            float side = t < 48 ? (t % 16 < 8 ? 0.5f : -0.5f) : 0f;
            var input = new MovementInput
            {
                ViewAngles = new Vector3(0f, yaw, 0f),
                MoveValues = new Vector3(fwd * WishSpeed, side * WishSpeed, 0f),
                FrameTime = DefaultDt,
                Predicted = true,
            };
            physics.Move(player, input);
            uint randBits = BitConverter.SingleToUInt32Bits(rng.Float());
            sw.Stop();
            tickUs[t] = sw.Elapsed.TotalMicroseconds;

            var s = Capture(t, player, randBits, ackedSeq: 0);
            digest = FoldSample(digest, s);
            samples.Add(s);
        }
        totalSw.Stop();
        return BuildTrace("steady_movement", seed, ticks, digest, totalSw.Elapsed.TotalMilliseconds, tickUs, samples);
    }

    // ---- Scenario 2: Wall slide, corner crease, 16u step-up / step-down, and low-ceiling clip ----
    private static PredictionScenarioTrace RunCollision(uint seed)
    {
        var world = BuildArenaWorld();
        var (clock, rng) = BootWorld(world, seed ^ 0x1111u);
        var physics = new PlayerPhysics();
        // Start near the east wall (x=256) and 16u step block (y in [96..256], top z=16) so we hit wall, corner, and step.
        var player = MakePlayer(origin: new Vector3(210f, 40f, 24.125f), velocity: new Vector3(280f, 180f, 0f), onGround: true);

        const int ticks = 64;
        var samples = new List<PredictionTickSample>(ticks);
        var tickUs = new double[ticks];
        ulong digest = FnvOffset;
        var totalSw = Stopwatch.StartNew();

        for (int t = 0; t < ticks; t++)
        {
            var sw = Stopwatch.StartNew();
            clock.Time += DefaultDt;
            clock.FrameTime = DefaultDt;

            // Phase A (0..23): drive diagonally into east wall + corner crease;
            // Phase B (24..47): pivot north onto the 16-unit step;
            // Phase C (48..63): jump under the low overhang ceiling (z=96) and slide out.
            float yaw = t < 24 ? 32f : (t < 48 ? 82f : 135f);
            bool jump = t == 48;
            bool crouch = t >= 54 && t < 60;
            var input = new MovementInput
            {
                ViewAngles = new Vector3(0f, yaw, 0f),
                MoveValues = new Vector3(WishSpeed, t < 24 ? 0.25f * WishSpeed : 0f, 0f),
                FrameTime = DefaultDt,
                ButtonJump = jump,
                ButtonCrouch = crouch,
                Predicted = true,
            };
            physics.Move(player, input);
            uint randBits = BitConverter.SingleToUInt32Bits(rng.Float());
            sw.Stop();
            tickUs[t] = sw.Elapsed.TotalMicroseconds;

            var s = Capture(t, player, randBits, ackedSeq: 0);
            digest = FoldSample(digest, s);
            samples.Add(s);
        }
        totalSw.Stop();
        return BuildTrace("collision", seed ^ 0x1111u, ticks, digest, totalSw.Elapsed.TotalMilliseconds, tickUs, samples);
    }

    // ---- Scenario 3: Jump impulse, mid-air strafe acceleration, gravity half-step apex, landing ----
    private static PredictionScenarioTrace RunJump(uint seed)
    {
        var world = BuildArenaWorld();
        var (clock, rng) = BootWorld(world, seed ^ 0x2222u);
        var physics = new PlayerPhysics();
        var player = MakePlayer(origin: new Vector3(-200f, -120f, 24.125f), velocity: new Vector3(320f, 0f, 0f), onGround: true);

        const int ticks = 64;
        var samples = new List<PredictionTickSample>(ticks);
        var tickUs = new double[ticks];
        ulong digest = FnvOffset;
        var totalSw = Stopwatch.StartNew();

        for (int t = 0; t < ticks; t++)
        {
            var sw = Stopwatch.StartNew();
            clock.Time += DefaultDt;
            clock.FrameTime = DefaultDt;

            bool jump = t is 2 or 3 or 42 or 43;
            float yaw = 0.8f * t;
            float side = t >= 4 && t < 40 ? 1f : 0f; // air-strafe right after launch
            float fwd = t < 4 || t >= 40 ? 1f : 0f;
            var input = new MovementInput
            {
                ViewAngles = new Vector3(0f, yaw, 0f),
                MoveValues = new Vector3(fwd * WishSpeed, side * WishSpeed, 0f),
                FrameTime = DefaultDt,
                ButtonJump = jump,
                Predicted = true,
            };
            physics.Move(player, input);
            uint randBits = BitConverter.SingleToUInt32Bits(rng.Float());
            sw.Stop();
            tickUs[t] = sw.Elapsed.TotalMicroseconds;

            var s = Capture(t, player, randBits, ackedSeq: 0);
            digest = FoldSample(digest, s);
            samples.Add(s);
        }
        totalSw.Stop();
        return BuildTrace("jump", seed ^ 0x2222u, ticks, digest, totalSw.Elapsed.TotalMilliseconds, tickUs, samples);
    }

    // ---- Scenario 4: Full PredictionBuffer + Reconciler replay after server correction + incremental predict ----
    private static PredictionScenarioTrace RunReconciliation(uint seed)
    {
        var world = BuildArenaWorld();
        var (clock, rng) = BootWorld(world, seed ^ 0x3333u);

        var inputBuf = new PredictionBuffer();
        var step = new FixtureMovementStep();
        var reconciler = new Reconciler(inputBuf, step);
        var vars = new PlayerState { MaxSpeed = WishSpeed };
        var serverState = new PredictedState
        {
            Origin = new Vector3(-64f, -64f, 24.125f),
            Velocity = new Vector3(160f, 0f, 0f),
            OnGround = true,
        };
        uint ackedSeq = 0;

        const int ticks = 48;
        var samples = new List<PredictionTickSample>(ticks);
        var tickUs = new double[ticks];
        ulong digest = FnvOffset;
        var totalSw = Stopwatch.StartNew();
        PredictedState latest = serverState;
        PredictedState predAt10 = default;

        for (int t = 0; t < ticks; t++)
        {
            var sw = Stopwatch.StartNew();
            clock.Time = (t + 1) * DefaultDt;
            clock.FrameTime = DefaultDt;

            var cmd = new InputCommand
            {
                Forward = t < 40 ? 1f : 0f,
                Side = t >= 12 && t < 36 ? 0.75f : -0.25f,
                Up = 0f,
                DeltaTime = DefaultDt,
                ViewAngles = new Vector3(0f, 1.5f * t, 0f),
                Buttons = (int)((t == 6 || t == 30) ? InputButtons.Jump : InputButtons.None),
            };

            uint seq = inputBuf.Push(cmd);
            latest = reconciler.Predict(serverState, ackedSeq, vars, now: clock.Time);
            if (seq == 10)
                predAt10 = latest;

            // At tick 23 (seq 24), simulate an authoritative server snapshot acknowledging seq 10 with a
            // 4.25u horizontal correction + small velocity impulse, forcing Reconciler to replay seq 11..24.
            if (t == 23)
            {
                ackedSeq = 10;
                serverState = new PredictedState
                {
                    Origin = predAt10.Origin + new Vector3(4.25f, -2.5f, 0f),
                    Velocity = predAt10.Velocity + new Vector3(12f, -8f, 0f),
                    OnGround = predAt10.OnGround,
                };
                reconciler.Reconcile(serverState, ackedSeq, vars, now: clock.Time, previousPredictionAtAck: predAt10);
                latest = reconciler.Predicted;

                // Cross-check incremental/reconciled result against a fresh full replay from seq 10.
                var freshStep = new FixtureMovementStep();
                var freshReconciler = new Reconciler(inputBuf, freshStep);
                PredictedState fullReplay = freshReconciler.Predict(serverState, ackedSeq, vars, now: clock.Time);
                if (BitConverter.SingleToUInt32Bits(fullReplay.Origin.X) != BitConverter.SingleToUInt32Bits(latest.Origin.X)
                    || BitConverter.SingleToUInt32Bits(fullReplay.Origin.Y) != BitConverter.SingleToUInt32Bits(latest.Origin.Y)
                    || BitConverter.SingleToUInt32Bits(fullReplay.Origin.Z) != BitConverter.SingleToUInt32Bits(latest.Origin.Z)
                    || BitConverter.SingleToUInt32Bits(fullReplay.Velocity.X) != BitConverter.SingleToUInt32Bits(latest.Velocity.X)
                    || BitConverter.SingleToUInt32Bits(fullReplay.Velocity.Y) != BitConverter.SingleToUInt32Bits(latest.Velocity.Y)
                    || BitConverter.SingleToUInt32Bits(fullReplay.Velocity.Z) != BitConverter.SingleToUInt32Bits(latest.Velocity.Z)
                    || fullReplay.OnGround != latest.OnGround)
                {
                    throw new InvalidOperationException("Reconciler incremental replay diverged from fresh full replay.");
                }
            }

            uint randBits = BitConverter.SingleToUInt32Bits(rng.Float());
            sw.Stop();
            tickUs[t] = sw.Elapsed.TotalMicroseconds;

            var s = new PredictionTickSample(
                Tick: t,
                OriginXBits: BitConverter.SingleToUInt32Bits(latest.Origin.X),
                OriginYBits: BitConverter.SingleToUInt32Bits(latest.Origin.Y),
                OriginZBits: BitConverter.SingleToUInt32Bits(latest.Origin.Z),
                VelXBits: BitConverter.SingleToUInt32Bits(latest.Velocity.X),
                VelYBits: BitConverter.SingleToUInt32Bits(latest.Velocity.Y),
                VelZBits: BitConverter.SingleToUInt32Bits(latest.Velocity.Z),
                ViewOfsZBits: BitConverter.SingleToUInt32Bits(step.Carrier.ViewOfs.Z),
                OnGround: latest.OnGround,
                Flags: (int)step.Carrier.Flags,
                WaterLevel: step.Carrier.WaterLevel,
                PrandomBits: randBits,
                AckedSeq: ackedSeq);
            digest = FoldSample(digest, s);
            samples.Add(s);
        }
        totalSw.Stop();
        return BuildTrace("reconciliation", seed ^ 0x3333u, ticks, digest, totalSw.Elapsed.TotalMilliseconds, tickUs, samples);
    }

    // ---- Comparator: reports exact first differing scenario, tick, field, bit patterns, and ULP delta ----
    public static ComparisonSummary Compare(PredictionRunReport desktop, PredictionRunReport wasm, int maxSampleMismatches = 16)
    {
        var mismatches = new List<FieldMismatch>();
        int totalMismatches = 0;
        int ticksCompared = 0;
        int floatFields = 0;
        int intBoolFields = 0;
        long maxUlp = 0;

        int scenarioCount = System.Math.Min(desktop.Scenarios.Count, wasm.Scenarios.Count);
        for (int si = 0; si < scenarioCount; si++)
        {
            var ds = desktop.Scenarios[si];
            var ws = wasm.Scenarios[si];
            int tickCount = System.Math.Min(ds.Samples.Count, ws.Samples.Count);
            for (int ti = 0; ti < tickCount; ti++)
            {
                ticksCompared++;
                var a = ds.Samples[ti];
                var b = ws.Samples[ti];

                CheckFloat(ds.Name, ti, "Origin.X", a.OriginXBits, b.OriginXBits);
                CheckFloat(ds.Name, ti, "Origin.Y", a.OriginYBits, b.OriginYBits);
                CheckFloat(ds.Name, ti, "Origin.Z", a.OriginZBits, b.OriginZBits);
                CheckFloat(ds.Name, ti, "Velocity.X", a.VelXBits, b.VelXBits);
                CheckFloat(ds.Name, ti, "Velocity.Y", a.VelYBits, b.VelYBits);
                CheckFloat(ds.Name, ti, "Velocity.Z", a.VelZBits, b.VelZBits);
                CheckFloat(ds.Name, ti, "ViewOfs.Z", a.ViewOfsZBits, b.ViewOfsZBits);
                CheckFloat(ds.Name, ti, "Prandom", a.PrandomBits, b.PrandomBits);

                CheckVal(ds.Name, ti, "OnGround", a.OnGround.ToString(), b.OnGround.ToString());
                CheckVal(ds.Name, ti, "Flags", $"0x{a.Flags:X8}", $"0x{b.Flags:X8}");
                CheckVal(ds.Name, ti, "WaterLevel", a.WaterLevel.ToString(CultureInfo.InvariantCulture), b.WaterLevel.ToString(CultureInfo.InvariantCulture));
                CheckVal(ds.Name, ti, "AckedSeq", a.AckedSeq.ToString(CultureInfo.InvariantCulture), b.AckedSeq.ToString(CultureInfo.InvariantCulture));
            }
        }

        if (desktop.Scenarios.Count != wasm.Scenarios.Count)
        {
            totalMismatches++;
            mismatches.Add(new FieldMismatch("<root>", -1, "Scenarios.Count",
                desktop.Scenarios.Count.ToString(CultureInfo.InvariantCulture),
                wasm.Scenarios.Count.ToString(CultureInfo.InvariantCulture), null));
        }

        return new ComparisonSummary(
            BitIdentical: totalMismatches == 0,
            ScenariosCompared: scenarioCount,
            TicksCompared: ticksCompared,
            FloatFieldsCompared: floatFields,
            IntBoolFieldsCompared: intBoolFields,
            TotalFieldMismatches: totalMismatches,
            MaxFloatUlpDelta: maxUlp,
            FirstMismatch: mismatches.Count > 0 ? mismatches[0] : null,
            SampleMismatches: mismatches);

        void CheckFloat(string scenario, int tick, string field, uint ab, uint bb)
        {
            floatFields++;
            if (ab == bb) return;
            long ulp = FloatUlpDistance(ab, bb);
            if (ulp > maxUlp) maxUlp = ulp;
            totalMismatches++;
            if (mismatches.Count < maxSampleMismatches)
            {
                float af = BitConverter.UInt32BitsToSingle(ab);
                float bf = BitConverter.UInt32BitsToSingle(bb);
                mismatches.Add(new FieldMismatch(
                    scenario, tick, field,
                    $"0x{ab:X8} ({af.ToString("R", CultureInfo.InvariantCulture)})",
                    $"0x{bb:X8} ({bf.ToString("R", CultureInfo.InvariantCulture)})",
                    ulp));
            }
        }

        void CheckVal(string scenario, int tick, string field, string av, string bv)
        {
            intBoolFields++;
            if (av == bv) return;
            totalMismatches++;
            if (mismatches.Count < maxSampleMismatches)
                mismatches.Add(new FieldMismatch(scenario, tick, field, av, bv, null));
        }
    }

    public static long FloatUlpDistance(uint aBits, uint bBits)
    {
        int aOrd = FloatBitsToOrderedInt(aBits);
        int bOrd = FloatBitsToOrderedInt(bBits);
        return System.Math.Abs((long)aOrd - bOrd);
    }

    private static int FloatBitsToOrderedInt(uint bits)
    {
        int signed = unchecked((int)bits);
        return signed < 0 ? unchecked((int)0x80000000u) - signed : signed;
    }

    // ---- Shared world & deterministic services ----

    private static Entity MakePlayer(Vector3 origin, Vector3 velocity, bool onGround) => new()
    {
        Origin = origin,
        Velocity = velocity,
        Mins = new Vector3(-16f, -16f, -24f),
        Maxs = new Vector3(16f, 16f, 45f),
        Gravity = 1f,
        ViewOfs = PlayerPhysics.StandViewOfs,
        Flags = (onGround ? EntFlags.OnGround : EntFlags.None) | EntFlags.JumpReleased,
        ClassName = "player",
    };

    private static (FixtureClock clock, PrandomContext rng) BootWorld(FixtureWorld world, uint seed)
    {
        var clock = new FixtureClock();
        Api.Services = new FixtureServices(world, clock);
        MutatorHooks.PlayerJump.Clear();
        MutatorHooks.PlayerCanCrouch.Clear();
        MutatorHooks.PlayerPhysics.Clear();
        var rng = new PrandomContext();
        rng.Seed(seed);
        Prandom.Active = rng;
        return (clock, rng);
    }

    private static PredictionTickSample Capture(int tick, Entity p, uint randBits, uint ackedSeq) => new(
        Tick: tick,
        OriginXBits: BitConverter.SingleToUInt32Bits(p.Origin.X),
        OriginYBits: BitConverter.SingleToUInt32Bits(p.Origin.Y),
        OriginZBits: BitConverter.SingleToUInt32Bits(p.Origin.Z),
        VelXBits: BitConverter.SingleToUInt32Bits(p.Velocity.X),
        VelYBits: BitConverter.SingleToUInt32Bits(p.Velocity.Y),
        VelZBits: BitConverter.SingleToUInt32Bits(p.Velocity.Z),
        ViewOfsZBits: BitConverter.SingleToUInt32Bits(p.ViewOfs.Z),
        OnGround: p.OnGround,
        Flags: (int)p.Flags,
        WaterLevel: p.WaterLevel,
        PrandomBits: randBits,
        AckedSeq: ackedSeq);

    private static PredictionScenarioTrace BuildTrace(
        string name, uint seed, int ticks, ulong digest, double elapsedMs, double[] tickUs, List<PredictionTickSample> samples)
    {
        Array.Sort(tickUs);
        double median = tickUs[tickUs.Length / 2];
        double p95 = tickUs[(int)System.Math.Min(tickUs.Length - 1, System.Math.Ceiling(tickUs.Length * 0.95) - 1)];
        return new PredictionScenarioTrace(name, seed, DefaultDt, ticks, $"0x{digest:X16}", elapsedMs, median, p95, samples);
    }

    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    private static ulong MixU32(ulong h, uint v) { h ^= v; return h * FnvPrime; }
    private static ulong MixU64(ulong h, ulong v) { h ^= v; return h * FnvPrime; }

    private static ulong FoldSample(ulong h, PredictionTickSample s)
    {
        h = MixU32(h, (uint)s.Tick);
        h = MixU32(h, s.OriginXBits);
        h = MixU32(h, s.OriginYBits);
        h = MixU32(h, s.OriginZBits);
        h = MixU32(h, s.VelXBits);
        h = MixU32(h, s.VelYBits);
        h = MixU32(h, s.VelZBits);
        h = MixU32(h, s.ViewOfsZBits);
        h = MixU32(h, s.OnGround ? 1u : 0u);
        h = MixU32(h, (uint)s.Flags);
        h = MixU32(h, (uint)s.WaterLevel);
        h = MixU32(h, s.PrandomBits);
        h = MixU32(h, s.AckedSeq);
        return h;
    }

    private sealed class FixtureMovementStep : IMovementStep
    {
        private readonly PlayerPhysics _physics = new();
        public Entity Carrier { get; } = MakePlayer(Vector3.Zero, Vector3.Zero, onGround: true);

        public void Step(ref PredictedState state, in InputCommand cmd, in PlayerState vars)
        {
            Carrier.Origin = state.Origin;
            Carrier.Velocity = state.Velocity;
            if (state.OnGround) Carrier.Flags |= EntFlags.OnGround;
            else Carrier.Flags &= ~EntFlags.OnGround;

            InputButtons b = cmd.TypedButtons;
            var input = new MovementInput
            {
                ViewAngles = cmd.ViewAngles,
                MoveValues = new Vector3(cmd.Forward * WishSpeed, cmd.Side * WishSpeed, cmd.Up * WishSpeed),
                FrameTime = cmd.DeltaTime > 0f ? cmd.DeltaTime : DefaultDt,
                ButtonJump = (b & InputButtons.Jump) != 0,
                ButtonCrouch = (b & InputButtons.Crouch) != 0,
                ButtonAttack1 = (b & InputButtons.Attack) != 0,
                ButtonAttack2 = (b & InputButtons.Attack2) != 0,
                ButtonUse = (b & InputButtons.Use) != 0,
                Predicted = true,
            };
            _physics.Move(Carrier, input);
            state.Origin = Carrier.Origin;
            state.Velocity = Carrier.Velocity;
            state.OnGround = Carrier.OnGround;
        }
    }

    private static FixtureWorld BuildArenaWorld() => FixtureWorld.FromBoxes(new[]
    {
        // Floor: z in [-256..0], x/y in [-8192..8192]
        (FixtureWorld.ContSolid, new Vector3(-8192, -8192, -256), new Vector3(8192, 8192, 0)),
        // East wall: x in [256..320], y in [-512..512], z in [0..512]
        (FixtureWorld.ContSolid, new Vector3(256, -512, 0), new Vector3(320, 512, 512)),
        // North wall: x in [-512..320], y in [256..320], z in [0..512] (forms 90-deg corner at (256, 256))
        (FixtureWorld.ContSolid, new Vector3(-512, 256, 0), new Vector3(320, 320, 512)),
        // 16-unit climbable step: x in [128..256], y in [96..256], z in [0..16]
        (FixtureWorld.ContSolid, new Vector3(128, 96, 0), new Vector3(256, 256, 16)),
        // Low overhang ceiling above the step: x in [64..256], y in [128..256], z in [96..160]
        (FixtureWorld.ContSolid, new Vector3(64, 128, 96), new Vector3(256, 256, 160)),
    });

    private sealed class FixtureWorld
    {
        public const int ContSolid = 0x00000001;
        private const float TraceDistEpsilon = 1.0f / 32.0f;

        private readonly record struct Plane(Vector3 Normal, float Dist);
        private sealed class Brush { public Plane[] Planes = Array.Empty<Plane>(); public int Contents; }
        private readonly List<Brush> _brushes = new();

        public static FixtureWorld FromBoxes(IReadOnlyList<(int contents, Vector3 mins, Vector3 maxs)> boxes)
        {
            var w = new FixtureWorld();
            foreach (var (contents, mins, maxs) in boxes)
            {
                w._brushes.Add(new Brush
                {
                    Contents = contents,
                    Planes = new[]
                    {
                        new Plane(new Vector3( 1, 0, 0),  maxs.X),
                        new Plane(new Vector3(-1, 0, 0), -mins.X),
                        new Plane(new Vector3( 0, 1, 0),  maxs.Y),
                        new Plane(new Vector3( 0,-1, 0), -mins.Y),
                        new Plane(new Vector3( 0, 0, 1),  maxs.Z),
                        new Plane(new Vector3( 0, 0,-1), -mins.Z),
                    },
                });
            }
            return w;
        }

        private void ClipBoxToBrush(ref TraceResult tr, Vector3 start, Vector3 end, Vector3 mins, Vector3 maxs, Brush b)
        {
            float enterfrac = -1.0f, leavefrac = 1.0f;
            Vector3 clipnormal = Vector3.Zero;
            bool startout = false, endout = false;
            for (int i = 0; i < b.Planes.Length; i++)
            {
                Vector3 n = b.Planes[i].Normal;
                float d = b.Planes[i].Dist;
                d -= (n.X > 0 ? n.X * mins.X : n.X * maxs.X);
                d -= (n.Y > 0 ? n.Y * mins.Y : n.Y * maxs.Y);
                d -= (n.Z > 0 ? n.Z * mins.Z : n.Z * maxs.Z);
                float d1 = Vector3.Dot(n, start) - d;
                float d2 = Vector3.Dot(n, end) - d;
                if (d1 > 0) startout = true;
                if (d2 > 0) endout = true;
                if (d1 > 0 && d2 >= 0) return;
                if (d1 <= 0 && d2 <= 0) continue;
                if (d1 > d2)
                {
                    float f = (d1 - TraceDistEpsilon) / (d1 - d2);
                    if (f > enterfrac) { enterfrac = f; clipnormal = n; }
                }
                else
                {
                    float f = (d1 + TraceDistEpsilon) / (d1 - d2);
                    if (f < leavefrac) leavefrac = f;
                }
            }
            if (!startout)
            {
                tr.StartSolid = true;
                if (!endout) tr.AllSolid = true;
                if ((b.Contents & ContSolid) != 0) tr.DpHitContents |= b.Contents;
                return;
            }
            if (enterfrac < leavefrac && enterfrac > -1.0f)
            {
                if (enterfrac < 0.0f) enterfrac = 0.0f;
                if (enterfrac < tr.Fraction)
                {
                    tr.Fraction = enterfrac;
                    tr.PlaneNormal = clipnormal;
                    tr.DpHitContents = b.Contents;
                }
            }
        }

        public TraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end)
        {
            var tr = new TraceResult { Fraction = 1.0f, EndPos = end, PlaneNormal = Vector3.Zero };
            foreach (Brush b in _brushes)
            {
                if ((b.Contents & ContSolid) == 0) continue;
                ClipBoxToBrush(ref tr, start, end, mins, maxs, b);
                if (tr.AllSolid) tr.Fraction = 0.0f;
            }
            if (tr.StartSolid) tr.Fraction = tr.AllSolid ? 0.0f : tr.Fraction;
            tr.EndPos = start + (end - start) * tr.Fraction;
            return tr;
        }

        public int PointContents(Vector3 p)
        {
            int c = 0;
            foreach (Brush b in _brushes)
            {
                bool inside = true;
                foreach (Plane pl in b.Planes)
                    if (Vector3.Dot(pl.Normal, p) - pl.Dist > 0) { inside = false; break; }
                if (inside) c |= b.Contents;
            }
            return c;
        }
    }

    private sealed class FixtureClock : IGameClock
    {
        public float Time { get; set; }
        public float FrameTime { get; set; }
    }

    private sealed class FixtureServices : IEngineServices
    {
        public ITraceService Trace { get; }
        public IGameClock Clock { get; }
        public ICvarService Cvars { get; } = new EmptyCvars();
        public IEntityService Entities { get; } = new MinimalEntities();
        public ISoundService Sound { get; } = new NullSound();
        public IModelService Models { get; } = new NullModels();

        public FixtureServices(FixtureWorld world, FixtureClock clock)
        {
            Trace = new WorldTrace(world);
            Clock = clock;
        }

        private sealed class WorldTrace(FixtureWorld w) : ITraceService
        {
            public TraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, MoveFilter filter, Entity? ignore)
                => w.Trace(start, mins, maxs, end);
            public int PointContents(Vector3 point) => w.PointContents(point);
            public bool CheckPvs(Vector3 viewpoint, Vector3 target) => true;
        }

        private sealed class EmptyCvars : ICvarService
        {
            public float GetFloat(string name) => 0f;
            public string GetString(string name) => "";
            public void Set(string name, string value) { }
            public void Register(string name, string defaultValue, CvarFlags flags = CvarFlags.None) { }
        }

        private sealed class MinimalEntities : IEntityService
        {
            public Entity Spawn() => new();
            public void Remove(Entity e) { }
            public void SetOrigin(Entity e, Vector3 origin) => e.Origin = origin;
            public void SetSize(Entity e, Vector3 mins, Vector3 maxs) { e.Mins = mins; e.Maxs = maxs; }
            public void SetModel(Entity e, string model) { }
            public IEnumerable<Entity> FindByClass(string className) => Array.Empty<Entity>();
            public IEnumerable<Entity> FindInRadius(Vector3 origin, float radius) => Array.Empty<Entity>();
        }

        private sealed class NullSound : ISoundService
        {
            public void Play(Entity e, SoundChannel channel, string sample, float volume = 1f, float attenuation = 1f, bool loop = false, float pitch = 1f) { }
            public void Stop(Entity e, SoundChannel channel) { }
        }

        private sealed class NullModels : IModelService
        {
            public bool TryGetTag(Entity e, string tagName, out Vector3 origin, out Vector3 forward, out Vector3 right, out Vector3 up)
            { origin = forward = right = up = Vector3.Zero; return false; }
            public void SetAttachment(Entity e, Entity parent, string tagName) { }
        }
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Physics;

namespace VortexArena.Server.Bot.Neural;

// =================================================================================================
// Wave 15 Pillar 1 (R4): Exact serialized scenario snapshot types, canonical IEEE-754 hashing,
// held-out/alias admission guards, deck & priority math, and atomic filesystem host mailboxes.
// =================================================================================================

public readonly record struct RVec(float X, float Y, float Z)
{
    public static RVec From(Vector3 v) => new(v.X, v.Y, v.Z);
    public Vector3 ToVector3() => new(X, Y, Z);
    [JsonIgnore]
    public bool IsFinite => float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z);
}

public readonly record struct RLeg(
    RVec Goal, byte Arrival, float DwellSeconds,
    float AcceptRadius, bool RequirePickup, int EntityOrdinal);

/// <summary>Scheduled weapon-slot transition think kind persisted for exact replay timing (R4.1).</summary>
public enum ReplayWeaponThinkKind : byte
{
    None = 0,
    BecomeReady = 1,
    BecomeClear = 2,
    FinishInUse = 3,
    FinishReload = 4,
}

public readonly record struct RWeapon(
    int CurrentId, int SwitchId, int[] OwnedIds,
    float[] Ammo, float Health, float Armor,
    byte SlotState, float AttackReadyIn, bool Reloading,
    bool Permit, int PermitFlipStep,
    float NextThinkIn = 0f, byte ThinkKind = 0);

public readonly record struct RTactics(
    float Urgency, bool AimRequired, RVec AimAngles,
    float AimWeight, RVec GoalVelocity, int DangerStart,
    int DangerDuration, RVec DangerDir, float DangerUrgency);

public readonly record struct RCombat(
    byte Kind, bool Hard, RVec Origin, RVec Velocity,
    RVec View, RVec Anchor, RVec LateralAxis,
    float LateralSign, RVec OccludedOffset, float Speed,
    bool Revealed, int Team, RWeapon Loadout);

public readonly record struct RCtf(
    int Team, int EnemyTeam, byte StartKind,
    RVec HomeFlag, RVec EnemyFlag, RVec HomeNav,
    RVec EnemyNav, bool Carrying, bool PickupAwarded,
    int TeamCaps, int PlayerCaps, bool Defender, bool LiveRole);

public readonly record struct RHold(
    byte StartKind, byte Phase, int Tier,
    RVec Stop, RVec Release, float ApproachUrgency,
    float DwellSeconds, float CalmSpeed, float GraceSeconds,
    float InitialLift, int DisplacementStep,
    float DisplacementBearing);

public sealed record ReplayScenario(
    int Version, string Map, string GeometryHash,
    string BspSha256, string ConfigSha256, int Stage,
    int ScenarioSeed, int BotSeed, int SpawnSeed,
    int MaxSteps, int TicksPerStep, float TickSeconds,
    byte RouteKind, RVec CourseSpawn, RVec CourseTarget,
    RVec Spawn, RVec Origin, RVec Velocity, RVec View,
    bool OnGround, bool Ducked, RLeg[] Legs,
    RWeapon Weapon, RTactics Tactics,
    RCombat? Combat, RCtf? Ctf, RHold? Hold,
    string OpeningObsSha256)
{
    public const int CurrentVersion = 1;
}

/// <summary>Slot category in the 20-episode failure replay deck (R4.3).</summary>
public enum ReplaySource : byte
{
    FreshOrdinary = 0,
    FreshHard = 1,
    PrioritizedFailure = 2,
    SolvedSentinel = 3,
}

/// <summary>Explicit fresh-hard subtype requested by the replay scheduler (R4.3).</summary>
public enum ReplayHardSubtype : byte
{
    None = 0,
    S6LongRoute = 1,
    S6HazardOrMultiLevel = 2,
    S9VerticalOrObstructed = 3,
    S10ReturnLeg = 4,
    S10HazardApproach = 5,
    S11HardCircuit = 6,
    S12RingBrake = 7,
    S12HighSpeedGrounded = 8,
    S12HighSpeedAirborne = 9,
}

/// <summary>Compact zero-allocation death cause code stored in the hot-path outcome ring (R4.4).</summary>
public enum ReplayDeathCause : byte
{
    None = 0,
    Unknown = 1,
    FallVoid = 2,
    Lava = 3,
    Slime = 4,
    TriggerHurt = 5,
    WeaponSelf = 6,
    WeaponEnemy = 7,
    Turret = 8,
    Telefrag = 9,
    Drown = 10,
    Crush = 11,
}

/// <summary>
/// Wave 16 F1 fine-grained physics death subtype stored zero-allocation on the hot path and
/// exported as an additive optional <c>deathSubtype</c>/<c>death_subtype</c> metadata field.
/// </summary>
public enum ReplayDeathSubtype : byte
{
    None = 0,
    Unknown = 1,
    SkyDrop = 2,
    DeepFall = 3,
    LethalTrigger = 4,
    DamageTrigger = 5,
    Lava = 6,
    Slime = 7,
    Weapon = 8,
}

/// <summary>Lifecycle status of a scenario in the failure replay scheduler (R4.3).</summary>
public enum ReplayEntryStatus : byte
{
    Active = 0,
    GraduatedSentinel = 1,
    Quarantined = 2,
    NavRepair = 3,
    CourseGenRepair = 4,
    Evicted = 5,
}

/// <summary>Immutable ticket published by the coordinator into <c>host-NN/inbox/</c> (R4.4).</summary>
public sealed record ReplayTicket(
    string TicketId,
    byte Source,
    byte RequestedSubtype,
    int Stage,
    string? ScenarioKey,
    ReplayScenario? Scenario,
    int ScenarioSeed = 0,
    int BotSeed = 0,
    int SpawnSeed = 0,
    string? RunId = null,
    int HostId = 0,
    int Generation = 1,
    string? ParentKey = null,
    string? Perturbation = null);

/// <summary>Atomic JSONL outbox event emitted by a C# host during reset or clean shutdown (R4.4).</summary>
public sealed record ReplayOutcomeEvent(
    string RunId,
    int HostId,
    int Generation,
    long Sequence,
    string TicketId,
    string ScenarioKey,
    string OpeningObsSha256,
    int Stage,
    string Map,
    byte Source,
    byte RequestedSubtype,
    byte RealizedSubtype,
    int OutcomeCode,
    byte DeathCause,
    int Steps,
    float ArrivalTime,
    float Progress,
    float MaxProgress,
    float StartDistance,
    int FailureLeg,
    byte FailurePhase,
    int FailedRecoveries,
    ReplayScenario? Scenario,
    string? ParentKey = null,
    string? Perturbation = null,
    string? DeathSubtype = null);

/// <summary>
/// Preallocated zero-allocation hot-path outcome slot recorded inside <c>Step()</c> and drained to JSONL
/// only at the next <c>Reset()</c> or clean shutdown (R4.4).
/// </summary>
internal struct ReplayOutcomeSlot
{
    public bool Occupied;
    public long Sequence;
    public int Stage;
    public byte Source;
    public byte RequestedSubtype;
    public byte RealizedSubtype;
    public int OutcomeCode;
    public byte DeathCause;
    public byte DeathSubtype;
    public int Steps;
    public float ArrivalTime;
    public float Progress;
    public float MaxProgress;
    public float StartDistance;
    public int FailureLeg;
    public byte FailurePhase;
    public int FailedRecoveries;
    public int SnapshotIndex;
}

/// <summary>
/// Strict JSON serialization, canonical IEEE-754 identity hashing, validation, and config digest helpers
/// for Wave 15 R4 failure replay.
/// </summary>
public static class FailureReplayJson
{
    /// <summary>Versioned resource-ID order for <see cref="RWeapon.Ammo"/> (R4.1).</summary>
    public static readonly ResourceType[] VersionedAmmoOrder =
    {
        ResourceType.Shells,
        ResourceType.Bullets,
        ResourceType.Rockets,
        ResourceType.Cells,
        ResourceType.Fuel,
    };

    public static readonly JsonSerializerOptions StrictOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false,
    };

    public static string SerializeScenario(ReplayScenario scenario)
    {
        if (!ValidateScenarioSchema(scenario, out string? error))
            throw new InvalidOperationException($"invalid ReplayScenario: {error}");
        return JsonSerializer.Serialize(scenario, StrictOptions);
    }

    public static bool TryDeserializeScenario(string json, out ReplayScenario? scenario, out string? error)
    {
        scenario = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "empty JSON";
            return false;
        }
        try
        {
            ReplayScenario? parsed = JsonSerializer.Deserialize<ReplayScenario>(json, StrictOptions);
            if (parsed is null)
            {
                error = "null ReplayScenario";
                return false;
            }
            if (!ValidateScenarioSchema(parsed, out error))
                return false;
            scenario = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"JSON parse error: {ex.Message}";
            return false;
        }
    }

    public static bool TryDeserializeTicket(string json, out ReplayTicket? ticket, out string? error)
    {
        ticket = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "empty ticket JSON";
            return false;
        }
        try
        {
            ReplayTicket? parsed = JsonSerializer.Deserialize<ReplayTicket>(json, StrictOptions);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.TicketId))
            {
                error = "null ticket or missing ticketId";
                return false;
            }
            if (parsed.Source > (byte)ReplaySource.SolvedSentinel)
            {
                error = $"ticket source out of range: {parsed.Source}";
                return false;
            }
            if (parsed.RequestedSubtype > (byte)ReplayHardSubtype.S12HighSpeedAirborne)
            {
                error = $"ticket requestedSubtype out of range: {parsed.RequestedSubtype}";
                return false;
            }
            if (parsed.Scenario is not null && !ValidateScenarioSchema(parsed.Scenario, out error))
                return false;
            ticket = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"ticket JSON parse error: {ex.Message}";
            return false;
        }
    }

    public static bool TryDeserializeOutcomeEvent(string json, out ReplayOutcomeEvent? ev, out string? error)
    {
        ev = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "empty event JSON";
            return false;
        }
        try
        {
            ReplayOutcomeEvent? parsed = JsonSerializer.Deserialize<ReplayOutcomeEvent>(json, StrictOptions);
            if (parsed is null)
            {
                error = "null event";
                return false;
            }
            if (!float.IsFinite(parsed.ArrivalTime) || !float.IsFinite(parsed.Progress)
                || !float.IsFinite(parsed.MaxProgress) || !float.IsFinite(parsed.StartDistance))
            {
                error = "non-finite event float";
                return false;
            }
            if (parsed.Scenario is not null && !ValidateScenarioSchema(parsed.Scenario, out error))
                return false;
            ev = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"event JSON parse error: {ex.Message}";
            return false;
        }
    }

    public static bool IsLowerHex(string? s, int expectedLength)
    {
        if (s is null || s.Length != expectedLength) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        }
        return true;
    }

    public static bool ValidateScenarioSchema(ReplayScenario s, out string? error)
    {
        error = null;
        if (s.Version != ReplayScenario.CurrentVersion)
        {
            error = $"unsupported version {s.Version} (expected {ReplayScenario.CurrentVersion})";
            return false;
        }
        if (string.IsNullOrWhiteSpace(s.Map) || !MapCourseSource.IsValidMapName(s.Map))
        {
            error = $"invalid map name '{s.Map}'";
            return false;
        }
        if (!IsLowerHex(s.GeometryHash, 16))
        {
            error = $"geometryHash must be 16 lowercase hex chars, got '{s.GeometryHash}'";
            return false;
        }
        if (!IsLowerHex(s.BspSha256, 64))
        {
            error = $"bspSha256 must be 64 lowercase hex chars";
            return false;
        }
        if (!IsLowerHex(s.ConfigSha256, 64))
        {
            error = $"configSha256 must be 64 lowercase hex chars";
            return false;
        }
        if (!string.IsNullOrEmpty(s.OpeningObsSha256) && !IsLowerHex(s.OpeningObsSha256, 64))
        {
            error = $"openingObsSha256 must be empty or 64 lowercase hex chars";
            return false;
        }
        if (s.MaxSteps <= 0 || s.TicksPerStep <= 0 || !float.IsFinite(s.TickSeconds) || s.TickSeconds <= 0f)
        {
            error = "invalid step/tick parameters";
            return false;
        }
        if (!s.CourseSpawn.IsFinite || !s.CourseTarget.IsFinite || !s.Spawn.IsFinite
            || !s.Origin.IsFinite || !s.Velocity.IsFinite || !s.View.IsFinite)
        {
            error = "non-finite top-level vector";
            return false;
        }
        if (s.Legs is null || s.Legs.Length == 0)
        {
            error = "legs array must be non-empty";
            return false;
        }
        for (int i = 0; i < s.Legs.Length; i++)
        {
            RLeg l = s.Legs[i];
            if (!l.Goal.IsFinite || !float.IsFinite(l.DwellSeconds) || !float.IsFinite(l.AcceptRadius))
            {
                error = $"non-finite field in leg {i}";
                return false;
            }
        }
        if (!ValidateWeapon(s.Weapon, out error))
            return false;
        if (!ValidateTactics(s.Tactics, out error))
            return false;
        if (s.Combat is RCombat c)
        {
            if (!c.Origin.IsFinite || !c.Velocity.IsFinite || !c.View.IsFinite
                || !c.Anchor.IsFinite || !c.LateralAxis.IsFinite || !c.OccludedOffset.IsFinite
                || !float.IsFinite(c.LateralSign) || !float.IsFinite(c.Speed))
            {
                error = "non-finite field in combat";
                return false;
            }
            if (!ValidateWeapon(c.Loadout, out error))
                return false;
        }
        if (s.Ctf is RCtf ctf)
        {
            if (!ctf.HomeFlag.IsFinite || !ctf.EnemyFlag.IsFinite
                || !ctf.HomeNav.IsFinite || !ctf.EnemyNav.IsFinite)
            {
                error = "non-finite field in ctf";
                return false;
            }
        }
        if (s.Hold is RHold h)
        {
            if (!h.Stop.IsFinite || !h.Release.IsFinite
                || !float.IsFinite(h.ApproachUrgency) || !float.IsFinite(h.DwellSeconds)
                || !float.IsFinite(h.CalmSpeed) || !float.IsFinite(h.GraceSeconds)
                || !float.IsFinite(h.InitialLift) || !float.IsFinite(h.DisplacementBearing))
            {
                error = "non-finite field in hold";
                return false;
            }
        }
        return true;
    }

    private static bool ValidateWeapon(in RWeapon w, out string? error)
    {
        error = null;
        if (w.OwnedIds is null || w.Ammo is null)
        {
            error = "null weapon arrays";
            return false;
        }
        if (!float.IsFinite(w.Health) || !float.IsFinite(w.Armor)
            || !float.IsFinite(w.AttackReadyIn) || !float.IsFinite(w.NextThinkIn) || w.NextThinkIn < 0f)
        {
            error = "non-finite or invalid weapon scalar";
            return false;
        }
        if (w.ThinkKind > (byte)ReplayWeaponThinkKind.FinishReload)
        {
            error = $"invalid weapon thinkKind {w.ThinkKind}";
            return false;
        }
        for (int i = 0; i < w.Ammo.Length; i++)
        {
            if (!float.IsFinite(w.Ammo[i]))
            {
                error = $"non-finite ammo[{i}]";
                return false;
            }
        }
        return true;
    }

    private static bool ValidateTactics(in RTactics t, out string? error)
    {
        error = null;
        if (!float.IsFinite(t.Urgency) || !t.AimAngles.IsFinite || !float.IsFinite(t.AimWeight)
            || !t.GoalVelocity.IsFinite || !t.DangerDir.IsFinite || !float.IsFinite(t.DangerUrgency))
        {
            error = "non-finite tactics field";
            return false;
        }
        return true;
    }

    /// <summary>8-character lowercase IEEE-754 big-endian hex bit pattern for canonical hashing (R4.1).</summary>
    public static string FloatBitsHex(float value)
    {
        float norm = value == 0f ? 0f : value; // canonicalize -0.0f -> +0.0f
        return BitConverter.SingleToUInt32Bits(norm).ToString("x8", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Deterministic canonical UTF-8 JSON for scenario identity hashing (R4.1):
    /// every float encoded as its 8-char IEEE-754 hex bit pattern, all object keys sorted ordinally,
    /// array order preserved, no whitespace, and <c>openingObsSha256</c> excluded.
    /// </summary>
    public static byte[] CanonicalScenarioUtf8(ReplayScenario s)
    {
        using var ms = new MemoryStream(1024);
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            WriteCanonicalScenario(w, s);
        }
        return ms.ToArray();
    }

    /// <summary>64-char lowercase SHA-256 identity key of <paramref name="scenario"/> (excluding openingObsSha256).</summary>
    public static string ComputeScenarioKey(ReplayScenario scenario)
    {
        byte[] canonical = CanonicalScenarioUtf8(scenario);
        return Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant();
    }

    /// <summary>64-char lowercase SHA-256 over the 576 little-endian IEEE-754 opening observation floats.</summary>
    public static string ComputeOpeningObsSha256(ReadOnlySpan<float> observation)
    {
        int byteLen = observation.Length * sizeof(float);
        Span<byte> buf = byteLen <= 4096 ? stackalloc byte[byteLen] : new byte[byteLen];
        for (int i = 0; i < observation.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(i * 4, 4), observation[i]);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(buf, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Compute the deterministic <c>ConfigSha256</c> covering build revision, physics parameters, map manifest,
    /// navfield version, course filters, stage profile, step/tick settings, weapon/curriculum environment flags,
    /// and observation layout fingerprint. Controller-side intervention flags (<c>bot_neural_traversal_gaze</c>,
    /// <c>bot_neural_pro_strafe</c>) and scheduling-only settings are excluded so paired benchmark comparisons
    /// across anchor and intervention arms share identical scenario IDs and opening checksums.
    /// </summary>
    public static string ComputeConfigSha256(
        TrainingEnv.Config cfg,
        float tickSeconds,
        string mapManifestSha256,
        in MovementParameters mp,
        bool expertAimOwnership,
        bool settleGuard,
        bool waterResolve,
        bool s12Ramp,
        bool ctfDefender,
        bool ctfLiveRole)
    {
        string buildRev = typeof(TrainingEnv).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(TrainingEnv).Assembly.GetName().Version?.ToString()
            ?? "dev";

        using var ms = new MemoryStream(512);
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteString("aimConstraintChance", FloatBitsHex(cfg.AimConstraintChance));
            w.WriteString("airAccel", FloatBitsHex(mp.AirAccelerate));
            w.WriteString("airAccelQw", FloatBitsHex(mp.AirAccelQW));
            w.WriteString("airControl", FloatBitsHex(mp.AirControl));
            w.WriteString("airStrafeAccel", FloatBitsHex(mp.AirStrafeAccelerate));
            w.WriteString("buildRev", buildRev);
            w.WriteBoolean("courseFilters", cfg.CourseFilters);
            w.WriteBoolean("ctfDefender", ctfDefender);
            w.WriteBoolean("ctfLiveRole", ctfLiveRole);
            w.WriteBoolean("expertAimOwnership", expertAimOwnership);
            w.WriteString("friction", FloatBitsHex(mp.Friction));
            w.WriteString("gravity", FloatBitsHex(mp.Gravity));
            w.WriteString("jumpVelocity", FloatBitsHex(mp.JumpVelocity));
            w.WriteString("layoutFingerprint", NeuralLayoutDescriptor.ShortForm);
            w.WriteString("mapManifestSha256", mapManifestSha256);
            w.WriteString("maxAirSpeed", FloatBitsHex(mp.MaxAirSpeed));
            w.WriteString("maxSpeed", FloatBitsHex(mp.MaxSpeed));
            w.WriteNumber("maxSteps", cfg.MaxSteps);
            w.WriteNumber("navFieldVersion", NavFieldIo.Version);
            w.WriteString("permitFlipChance", FloatBitsHex(cfg.PermitFlipChance));
            w.WriteBoolean("s12Ramp", s12Ramp);
            w.WriteBoolean("settleGuard", settleGuard);
            w.WriteNumber("stage", (int)cfg.Stage);
            w.WriteString("tickSeconds", FloatBitsHex(tickSeconds));
            w.WriteNumber("ticksPerStep", cfg.TicksPerStep);
            w.WriteBoolean("traceFan", cfg.TraceFan);
            w.WriteBoolean("waterResolve", waterResolve);
            w.WriteString("weaponChance", FloatBitsHex(cfg.WeaponChance));
            w.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(ms.ToArray())).ToLowerInvariant();
    }

    /// <summary>Canonical snake_case string name for <see cref="ReplayDeathSubtype"/> (null for <see cref="ReplayDeathSubtype.None"/>).</summary>
    public static string? DeathSubtypeName(ReplayDeathSubtype subtype) => subtype switch
    {
        ReplayDeathSubtype.None => null,
        ReplayDeathSubtype.SkyDrop => "sky_drop",
        ReplayDeathSubtype.DeepFall => "deep_fall",
        ReplayDeathSubtype.LethalTrigger => "lethal_trigger",
        ReplayDeathSubtype.DamageTrigger => "damage_trigger",
        ReplayDeathSubtype.Lava => "lava",
        ReplayDeathSubtype.Slime => "slime",
        ReplayDeathSubtype.Weapon => "weapon",
        _ => "unknown",
    };

    /// <summary>
    /// Classify top-level <see cref="ReplayDeathCause"/> checking actual inflictor (<c>trigger_hurt</c>,
    /// turret, crush movers, lava, slime) BEFORE falling back to generic <c>void</c>/<c>fall</c>, fixing the
    /// Wave 15 misattribution where <c>trigger_hurt</c> (which deals <see cref="DeathTypes.Void"/>) was bucketed
    /// under <see cref="ReplayDeathCause.FallVoid"/> (Wave 16 F1).
    /// </summary>
    public static ReplayDeathCause ClassifyDeathCause(int outcomeCode, string? deathType, string? inflictor)
        => ClassifyDeathCause(outcomeCode, deathType, inflictor, isSelfKill: false);

    /// <inheritdoc cref="ClassifyDeathCause(int, string?, string?)"/>
    public static ReplayDeathCause ClassifyDeathCause(int outcomeCode, string? deathType, string? inflictor,
        bool isSelfKill)
    {
        if (outcomeCode == 3)
            return ReplayDeathCause.FallVoid;
        if (outcomeCode != 2)
            return ReplayDeathCause.None;

        string dt = deathType ?? "";
        string inf = inflictor ?? "";

        if (dt.Contains("lava", StringComparison.OrdinalIgnoreCase)) return ReplayDeathCause.Lava;
        if (dt.Contains("slime", StringComparison.OrdinalIgnoreCase)) return ReplayDeathCause.Slime;
        if (dt.Contains("turret", StringComparison.OrdinalIgnoreCase)
            || inf.Contains("turret", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathCause.Turret;
        if (dt.Contains("telefrag", StringComparison.OrdinalIgnoreCase)) return ReplayDeathCause.Telefrag;
        if (dt.Contains("drown", StringComparison.OrdinalIgnoreCase)) return ReplayDeathCause.Drown;
        if (dt.Contains("crush", StringComparison.OrdinalIgnoreCase)
            || inf.StartsWith("func_door", StringComparison.OrdinalIgnoreCase)
            || inf.StartsWith("func_plat", StringComparison.OrdinalIgnoreCase)
            || inf.StartsWith("door", StringComparison.OrdinalIgnoreCase)
            || inf.StartsWith("plat", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathCause.Crush;

        // Check actual trigger_hurt / laser inflictors BEFORE generic "void" (Triggers.HurtTouch passes DeathTypes.Void).
        if (inf.Contains("trigger_hurt", StringComparison.OrdinalIgnoreCase)
            || dt.Contains("hurt", StringComparison.OrdinalIgnoreCase)
            || inf.StartsWith("misc_laser", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathCause.TriggerHurt;

        if (dt.Contains("fall", StringComparison.OrdinalIgnoreCase)
            || dt.Contains("void", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathCause.FallVoid;

        if (dt.Contains("suicide", StringComparison.OrdinalIgnoreCase)
            || dt.Contains("self", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathCause.WeaponSelf;

        if (dt.Length == 0 || dt.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathCause.Unknown;

        return isSelfKill ? ReplayDeathCause.WeaponSelf : ReplayDeathCause.WeaponEnemy;
    }

    /// <summary>
    /// Wave 16 F1 fine-grained physics death subtype classification separating <c>sky_drop</c>, <c>deep_fall</c>,
    /// <c>lethal_trigger</c>, <c>damage_trigger</c>, <c>lava</c>, <c>slime</c>, <c>weapon</c>, and <c>unknown</c>
    /// from inflictor identity, trigger damage magnitude, and pre-death vertical trajectory. Zero allocations.
    /// </summary>
    public static ReplayDeathSubtype ClassifyDeathSubtype(
        int outcomeCode,
        string? deathType,
        string? inflictorClassName,
        float inflictorDamage = 0f,
        float fallDistance = 0f,
        bool hitSkyOrOutOfBounds = false,
        bool isWeaponKill = false)
    {
        if (outcomeCode == 3)
            return ReplayDeathSubtype.SkyDrop;
        if (outcomeCode != 2)
            return ReplayDeathSubtype.None;

        string dt = deathType ?? "";
        string inf = inflictorClassName ?? "";

        if (dt.Contains("lava", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathSubtype.Lava;
        if (dt.Contains("slime", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathSubtype.Slime;
        if (dt.Contains("turret", StringComparison.OrdinalIgnoreCase)
            || inf.Contains("turret", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathSubtype.Weapon;

        // Check actual hurt/laser triggers BEFORE generic "void" (Triggers.HurtTouch deals DeathTypes.Void).
        bool isHurtTrigger = inf.Contains("trigger_hurt", StringComparison.OrdinalIgnoreCase)
            || dt.Contains("hurt", StringComparison.OrdinalIgnoreCase)
            || inf.StartsWith("misc_laser", StringComparison.OrdinalIgnoreCase);
        if (isHurtTrigger)
        {
            if (hitSkyOrOutOfBounds && fallDistance >= 512f)
                return ReplayDeathSubtype.SkyDrop;
            if (inflictorDamage > 0f && inflictorDamage < 1000f)
                return ReplayDeathSubtype.DamageTrigger;
            return ReplayDeathSubtype.LethalTrigger;
        }

        if (dt.Contains("fall", StringComparison.OrdinalIgnoreCase))
            return hitSkyOrOutOfBounds ? ReplayDeathSubtype.SkyDrop : ReplayDeathSubtype.DeepFall;

        if (dt.Contains("void", StringComparison.OrdinalIgnoreCase))
        {
            if (hitSkyOrOutOfBounds)
                return ReplayDeathSubtype.SkyDrop;
            if (fallDistance >= 256f)
                return ReplayDeathSubtype.DeepFall;
            return ReplayDeathSubtype.LethalTrigger;
        }

        if (dt.Contains("drown", StringComparison.OrdinalIgnoreCase)
            || dt.Contains("telefrag", StringComparison.OrdinalIgnoreCase)
            || dt.Contains("crush", StringComparison.OrdinalIgnoreCase)
            || inf.StartsWith("func_door", StringComparison.OrdinalIgnoreCase)
            || inf.StartsWith("func_plat", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathSubtype.Unknown;

        if (isWeaponKill
            || dt.Contains("suicide", StringComparison.OrdinalIgnoreCase)
            || dt.Contains("self", StringComparison.OrdinalIgnoreCase)
            || dt.Contains("weapon", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathSubtype.Weapon;

        if (dt.Length == 0 || dt.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            return ReplayDeathSubtype.Unknown;

        // Remaining named weapon death tags (blaster, devastator, vortex, machinegun, etc.).
        if (Weapons.ByName(DeathTypes.WeaponNetNameOf(dt)) is not null)
            return ReplayDeathSubtype.Weapon;

        return ReplayDeathSubtype.Unknown;
    }

    // ---- canonical ordinal-key writers (all keys strictly sorted in ordinal order!) ----

    private static void WriteCanonicalScenario(Utf8JsonWriter w, ReplayScenario s)
    {
        // Ordinal order of all ReplayScenario keys excluding openingObsSha256:
        // botSeed, bspSha256, combat, configSha256, courseSpawn, courseTarget, ctf, ducked,
        // geometryHash, hold, legs, map, maxSteps, onGround, origin, routeKind, scenarioSeed,
        // spawn, spawnSeed, stage, tactics, tickSeconds, ticksPerStep, velocity, version, view, weapon
        w.WriteStartObject();
        w.WriteNumber("botSeed", s.BotSeed);
        w.WriteString("bspSha256", s.BspSha256);
        w.WritePropertyName("combat");
        if (s.Combat is RCombat c) WriteCanonicalCombat(w, c); else w.WriteNullValue();
        w.WriteString("configSha256", s.ConfigSha256);
        w.WritePropertyName("courseSpawn"); WriteCanonicalVec(w, s.CourseSpawn);
        w.WritePropertyName("courseTarget"); WriteCanonicalVec(w, s.CourseTarget);
        w.WritePropertyName("ctf");
        if (s.Ctf is RCtf ctf) WriteCanonicalCtf(w, ctf); else w.WriteNullValue();
        w.WriteBoolean("ducked", s.Ducked);
        w.WriteString("geometryHash", s.GeometryHash);
        w.WritePropertyName("hold");
        if (s.Hold is RHold hold) WriteCanonicalHold(w, hold); else w.WriteNullValue();
        w.WritePropertyName("legs");
        w.WriteStartArray();
        for (int i = 0; i < s.Legs.Length; i++) WriteCanonicalLeg(w, s.Legs[i]);
        w.WriteEndArray();
        w.WriteString("map", s.Map);
        w.WriteNumber("maxSteps", s.MaxSteps);
        w.WriteBoolean("onGround", s.OnGround);
        w.WritePropertyName("origin"); WriteCanonicalVec(w, s.Origin);
        w.WriteNumber("routeKind", s.RouteKind);
        w.WriteNumber("scenarioSeed", s.ScenarioSeed);
        w.WritePropertyName("spawn"); WriteCanonicalVec(w, s.Spawn);
        w.WriteNumber("spawnSeed", s.SpawnSeed);
        w.WriteNumber("stage", s.Stage);
        w.WritePropertyName("tactics"); WriteCanonicalTactics(w, s.Tactics);
        w.WriteString("tickSeconds", FloatBitsHex(s.TickSeconds));
        w.WriteNumber("ticksPerStep", s.TicksPerStep);
        w.WritePropertyName("velocity"); WriteCanonicalVec(w, s.Velocity);
        w.WriteNumber("version", s.Version);
        w.WritePropertyName("view"); WriteCanonicalVec(w, s.View);
        w.WritePropertyName("weapon"); WriteCanonicalWeapon(w, s.Weapon);
        w.WriteEndObject();
    }

    private static void WriteCanonicalVec(Utf8JsonWriter w, RVec v)
    {
        w.WriteStartObject();
        w.WriteString("x", FloatBitsHex(v.X));
        w.WriteString("y", FloatBitsHex(v.Y));
        w.WriteString("z", FloatBitsHex(v.Z));
        w.WriteEndObject();
    }

    private static void WriteCanonicalLeg(Utf8JsonWriter w, RLeg l)
    {
        // acceptRadius, arrival, dwellSeconds, entityOrdinal, goal, requirePickup
        w.WriteStartObject();
        w.WriteString("acceptRadius", FloatBitsHex(l.AcceptRadius));
        w.WriteNumber("arrival", l.Arrival);
        w.WriteString("dwellSeconds", FloatBitsHex(l.DwellSeconds));
        w.WriteNumber("entityOrdinal", l.EntityOrdinal);
        w.WritePropertyName("goal"); WriteCanonicalVec(w, l.Goal);
        w.WriteBoolean("requirePickup", l.RequirePickup);
        w.WriteEndObject();
    }

    private static void WriteCanonicalWeapon(Utf8JsonWriter w, RWeapon wp)
    {
        // ammo, armor, attackReadyIn, currentId, health, nextThinkIn, ownedIds, permit, permitFlipStep, reloading, slotState, switchId, thinkKind
        w.WriteStartObject();
        w.WritePropertyName("ammo");
        w.WriteStartArray();
        for (int i = 0; i < wp.Ammo.Length; i++) w.WriteStringValue(FloatBitsHex(wp.Ammo[i]));
        w.WriteEndArray();
        w.WriteString("armor", FloatBitsHex(wp.Armor));
        w.WriteString("attackReadyIn", FloatBitsHex(wp.AttackReadyIn));
        w.WriteNumber("currentId", wp.CurrentId);
        w.WriteString("health", FloatBitsHex(wp.Health));
        w.WriteString("nextThinkIn", FloatBitsHex(wp.NextThinkIn));
        w.WritePropertyName("ownedIds");
        w.WriteStartArray();
        for (int i = 0; i < wp.OwnedIds.Length; i++) w.WriteNumberValue(wp.OwnedIds[i]);
        w.WriteEndArray();
        w.WriteBoolean("permit", wp.Permit);
        w.WriteNumber("permitFlipStep", wp.PermitFlipStep);
        w.WriteBoolean("reloading", wp.Reloading);
        w.WriteNumber("slotState", wp.SlotState);
        w.WriteNumber("switchId", wp.SwitchId);
        w.WriteNumber("thinkKind", wp.ThinkKind);
        w.WriteEndObject();
    }

    private static void WriteCanonicalTactics(Utf8JsonWriter w, RTactics t)
    {
        // aimAngles, aimRequired, aimWeight, dangerDir, dangerDuration, dangerStart, dangerUrgency, goalVelocity, urgency
        w.WriteStartObject();
        w.WritePropertyName("aimAngles"); WriteCanonicalVec(w, t.AimAngles);
        w.WriteBoolean("aimRequired", t.AimRequired);
        w.WriteString("aimWeight", FloatBitsHex(t.AimWeight));
        w.WritePropertyName("dangerDir"); WriteCanonicalVec(w, t.DangerDir);
        w.WriteNumber("dangerDuration", t.DangerDuration);
        w.WriteNumber("dangerStart", t.DangerStart);
        w.WriteString("dangerUrgency", FloatBitsHex(t.DangerUrgency));
        w.WritePropertyName("goalVelocity"); WriteCanonicalVec(w, t.GoalVelocity);
        w.WriteString("urgency", FloatBitsHex(t.Urgency));
        w.WriteEndObject();
    }

    private static void WriteCanonicalCombat(Utf8JsonWriter w, RCombat c)
    {
        // anchor, hard, kind, lateralAxis, lateralSign, loadout, occludedOffset, origin, revealed, speed, team, velocity, view
        w.WriteStartObject();
        w.WritePropertyName("anchor"); WriteCanonicalVec(w, c.Anchor);
        w.WriteBoolean("hard", c.Hard);
        w.WriteNumber("kind", c.Kind);
        w.WritePropertyName("lateralAxis"); WriteCanonicalVec(w, c.LateralAxis);
        w.WriteString("lateralSign", FloatBitsHex(c.LateralSign));
        w.WritePropertyName("loadout"); WriteCanonicalWeapon(w, c.Loadout);
        w.WritePropertyName("occludedOffset"); WriteCanonicalVec(w, c.OccludedOffset);
        w.WritePropertyName("origin"); WriteCanonicalVec(w, c.Origin);
        w.WriteBoolean("revealed", c.Revealed);
        w.WriteString("speed", FloatBitsHex(c.Speed));
        w.WriteNumber("team", c.Team);
        w.WritePropertyName("velocity"); WriteCanonicalVec(w, c.Velocity);
        w.WritePropertyName("view"); WriteCanonicalVec(w, c.View);
        w.WriteEndObject();
    }

    private static void WriteCanonicalCtf(Utf8JsonWriter w, RCtf c)
    {
        // carrying, defender, enemyFlag, enemyNav, enemyTeam, homeFlag, homeNav, liveRole, pickupAwarded, playerCaps, startKind, team, teamCaps
        w.WriteStartObject();
        w.WriteBoolean("carrying", c.Carrying);
        w.WriteBoolean("defender", c.Defender);
        w.WritePropertyName("enemyFlag"); WriteCanonicalVec(w, c.EnemyFlag);
        w.WritePropertyName("enemyNav"); WriteCanonicalVec(w, c.EnemyNav);
        w.WriteNumber("enemyTeam", c.EnemyTeam);
        w.WritePropertyName("homeFlag"); WriteCanonicalVec(w, c.HomeFlag);
        w.WritePropertyName("homeNav"); WriteCanonicalVec(w, c.HomeNav);
        w.WriteBoolean("liveRole", c.LiveRole);
        w.WriteBoolean("pickupAwarded", c.PickupAwarded);
        w.WriteNumber("playerCaps", c.PlayerCaps);
        w.WriteNumber("startKind", c.StartKind);
        w.WriteNumber("team", c.Team);
        w.WriteNumber("teamCaps", c.TeamCaps);
        w.WriteEndObject();
    }

    private static void WriteCanonicalHold(Utf8JsonWriter w, RHold h)
    {
        // approachUrgency, calmSpeed, displacementBearing, displacementStep, dwellSeconds, graceSeconds, initialLift, phase, release, startKind, stop, tier
        w.WriteStartObject();
        w.WriteString("approachUrgency", FloatBitsHex(h.ApproachUrgency));
        w.WriteString("calmSpeed", FloatBitsHex(h.CalmSpeed));
        w.WriteString("displacementBearing", FloatBitsHex(h.DisplacementBearing));
        w.WriteNumber("displacementStep", h.DisplacementStep);
        w.WriteString("dwellSeconds", FloatBitsHex(h.DwellSeconds));
        w.WriteString("graceSeconds", FloatBitsHex(h.GraceSeconds));
        w.WriteString("initialLift", FloatBitsHex(h.InitialLift));
        w.WriteNumber("phase", h.Phase);
        w.WritePropertyName("release"); WriteCanonicalVec(w, h.Release);
        w.WriteNumber("startKind", h.StartKind);
        w.WritePropertyName("stop"); WriteCanonicalVec(w, h.Stop);
        w.WriteNumber("tier", h.Tier);
        w.WriteEndObject();
    }
}

/// <summary>
/// Mandatory Wave 15 R4.2 held-out isolation and map/stage admission guard enforced on capture,
/// JSON import, merge, assignment, and immediately before <see cref="MapCourseSource.Prepare"/>.
/// </summary>
public static class FailureReplayGuard
{
    public static bool IsEligibleReplayStage(CourseGenerator.Stage stage) =>
        stage is CourseGenerator.Stage.RealMaps
            or CourseGenerator.Stage.CombatTraversal
            or CourseGenerator.Stage.RealCtf
            or CourseGenerator.Stage.WaypointCircuits
            or CourseGenerator.Stage.ArrivalHold;

    public static bool IsForbiddenMapName(string? mapName)
    {
        if (string.IsNullOrWhiteSpace(mapName)) return true;
        if (!MapCourseSource.IsValidMapName(mapName)) return true;
        if (mapName[0] == '_') return true;
        foreach (string held in MapCourseSource.HeldOut)
            if (string.Equals(mapName, held, StringComparison.OrdinalIgnoreCase))
                return true;
        foreach (string excl in MapCourseSource.Excluded)
            if (string.Equals(mapName, excl, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    public static bool ValidateContext(
        bool isTrainingCurriculumActive,
        bool hasEvalPolicy,
        bool benchMode,
        bool allowHeldOutForEvalOnly,
        CourseGenerator.Stage stage,
        int agents,
        out string? reason)
    {
        reason = null;
        if (!isTrainingCurriculumActive || hasEvalPolicy || benchMode || allowHeldOutForEvalOnly)
        {
            reason = "failure replay requires active training curriculum (no eval policy, BenchMode=false, AllowHeldOutForEvalOnly=false)";
            return false;
        }
        if (!IsEligibleReplayStage(stage))
        {
            reason = $"stage {stage} ({(int)stage}) is not eligible for failure replay (allowed: 6, 9, 10, 11, 12)";
            return false;
        }
        if (agents != 1)
        {
            reason = $"failure replay requires single learner (agents=1, got {agents})";
            return false;
        }
        return true;
    }

    public static bool ValidateMapAdmission(
        string? mapName,
        string? bspSha256,
        CourseGenerator.Stage stage,
        MapCourseSource? source,
        bool isTrainingCurriculumActive,
        bool hasEvalPolicy,
        bool benchMode,
        bool allowHeldOutForEvalOnly,
        int agents,
        out string? reason)
    {
        if (!ValidateContext(isTrainingCurriculumActive, hasEvalPolicy, benchMode, allowHeldOutForEvalOnly, stage, agents, out reason))
            return false;

        if (string.IsNullOrWhiteSpace(mapName) || !MapCourseSource.IsValidMapName(mapName))
        {
            reason = $"invalid map basename '{mapName}'";
            return false;
        }
        if (mapName[0] == '_')
        {
            reason = $"underscore-prefixed internal map '{mapName}' is forbidden";
            return false;
        }
        foreach (string held in MapCourseSource.HeldOut)
        {
            if (string.Equals(mapName, held, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"map '{mapName}' is in the 8-map held-out evaluation split";
                return false;
            }
        }
        foreach (string excl in MapCourseSource.Excluded)
        {
            if (string.Equals(mapName, excl, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"map '{mapName}' is excluded from training and evaluation";
                return false;
            }
        }

        if (source is not null)
        {
            if (source.IncludesHeldOutForEval)
            {
                reason = "MapCourseSource has IncludesHeldOutForEval=true";
                return false;
            }
            if (!string.IsNullOrEmpty(bspSha256) && source.IsHeldOutBspDigest(bspSha256))
            {
                reason = $"map '{mapName}' BSP SHA-256 matches a held-out map (renamed alias)";
                return false;
            }
            string? mountedSha = source.GetBspSha256(mapName);
            if (string.IsNullOrEmpty(mountedSha))
            {
                reason = $"map '{mapName}' is not installed in the training content root";
                return false;
            }
            if (source.IsHeldOutBspDigest(mountedSha))
            {
                reason = $"mounted map '{mapName}' BSP SHA-256 matches a held-out map (renamed alias)";
                return false;
            }
            if (!string.IsNullOrEmpty(bspSha256) && !string.Equals(bspSha256, mountedSha, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"map '{mapName}' BSP SHA-256 mismatch (scenario={bspSha256[..Math.Min(12, bspSha256.Length)]}, mounted={mountedSha[..12]})";
                return false;
            }

            bool inPool = false;
            for (int i = 0; i < source.Pool.Count; i++)
            {
                if (string.Equals(source.Pool[i], mapName, StringComparison.OrdinalIgnoreCase))
                {
                    inPool = true;
                    break;
                }
            }
            if (!inPool)
            {
                reason = $"map '{mapName}' is not in the approved training MapCourseSource.Pool";
                return false;
            }

            if (stage == CourseGenerator.Stage.RealCtf)
            {
                IReadOnlyList<string> ctfMaps = source.DiscoverCtfMaps();
                bool inCtf = false;
                for (int i = 0; i < ctfMaps.Count; i++)
                {
                    if (string.Equals(ctfMaps[i], mapName, StringComparison.OrdinalIgnoreCase))
                    {
                        inCtf = true;
                        break;
                    }
                }
                if (!inCtf)
                {
                    reason = $"map '{mapName}' is not in Stage 10 eligible two-flag CTF subset";
                    return false;
                }
            }
            else if (source.Only.Length > 0)
            {
                bool inOnly = false;
                for (int i = 0; i < source.Only.Length; i++)
                {
                    if (string.Equals(source.Only[i], mapName, StringComparison.OrdinalIgnoreCase))
                    {
                        inOnly = true;
                        break;
                    }
                }
                if (!inOnly)
                {
                    reason = $"map '{mapName}' is not in active stage eligible subset";
                    return false;
                }
            }
        }

        reason = null;
        return true;
    }

    public static bool ValidateScenarioAdmission(
        ReplayScenario scenario,
        CourseGenerator.Stage expectedStage,
        MapCourseSource? source,
        bool isTrainingCurriculumActive,
        bool hasEvalPolicy,
        bool benchMode,
        bool allowHeldOutForEvalOnly,
        int agents,
        out string? reason)
    {
        if (!FailureReplayJson.ValidateScenarioSchema(scenario, out reason))
            return false;
        if (scenario.Stage != (int)expectedStage)
        {
            reason = $"scenario stage {scenario.Stage} does not match active stage {(int)expectedStage}";
            return false;
        }
        return ValidateMapAdmission(
            scenario.Map, scenario.BspSha256, expectedStage, source,
            isTrainingCurriculumActive, hasEvalPolicy, benchMode, allowHeldOutForEvalOnly, agents,
            out reason);
    }
}

/// <summary>
/// Independent 20-episode shuffled replay deck (7 ordinary, 5 hard, 6 failure, 2 sentinel) and
/// R4.3 priority/graduation/quarantine scheduler model.
/// </summary>
public sealed class FailureReplayDeck
{
    public const int DeckSize = 20;
    public const int OrdinarySlots = 7;
    public const int HardSlots = 5;
    public const int FailureSlots = 6;
    public const int SentinelSlots = 2;

    private readonly ReplaySource[] _slots = new ReplaySource[DeckSize];
    private int _cursor = DeckSize;

    public ReplaySource NextSlot(Random rng, bool hasFailures, bool hasSentinels)
    {
        if (_cursor >= DeckSize)
        {
            int k = 0;
            for (int i = 0; i < OrdinarySlots; i++) _slots[k++] = ReplaySource.FreshOrdinary;
            for (int i = 0; i < HardSlots; i++) _slots[k++] = ReplaySource.FreshHard;
            for (int i = 0; i < FailureSlots; i++) _slots[k++] = ReplaySource.PrioritizedFailure;
            for (int i = 0; i < SentinelSlots; i++) _slots[k++] = ReplaySource.SolvedSentinel;
            for (int i = DeckSize - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (_slots[i], _slots[j]) = (_slots[j], _slots[i]);
            }
            _cursor = 0;
        }

        ReplaySource picked = _slots[_cursor++];
        if (picked == ReplaySource.PrioritizedFailure && !hasFailures)
            return rng.Next(OrdinarySlots + HardSlots) < OrdinarySlots ? ReplaySource.FreshOrdinary : ReplaySource.FreshHard;
        if (picked == ReplaySource.SolvedSentinel && !hasSentinels)
            return rng.Next(OrdinarySlots + HardSlots) < OrdinarySlots ? ReplaySource.FreshOrdinary : ReplaySource.FreshHard;
        return picked;
    }

    public static ReplayHardSubtype PickFreshHardSubtype(CourseGenerator.Stage stage, Random rng)
    {
        double r = rng.NextDouble();
        return stage switch
        {
            CourseGenerator.Stage.RealMaps => r < 0.50
                ? ReplayHardSubtype.S6LongRoute
                : ReplayHardSubtype.S6HazardOrMultiLevel,
            CourseGenerator.Stage.CombatTraversal => ReplayHardSubtype.S9VerticalOrObstructed,
            CourseGenerator.Stage.RealCtf => r < 0.40
                ? ReplayHardSubtype.S10ReturnLeg
                : ReplayHardSubtype.S10HazardApproach,
            CourseGenerator.Stage.WaypointCircuits => ReplayHardSubtype.S11HardCircuit,
            CourseGenerator.Stage.ArrivalHold => r < 0.40
                ? ReplayHardSubtype.S12RingBrake
                : (r < 0.75 ? ReplayHardSubtype.S12HighSpeedGrounded : ReplayHardSubtype.S12HighSpeedAirborne),
            _ => ReplayHardSubtype.None,
        };
    }
}

/// <summary>R4.3 priority, progress, EMA, graduation, and quarantine calculations.</summary>
public static class FailureReplayPriority
{
    public const float EmaAlpha = 0.2f;
    public const int MaxConcurrentAssignmentsPerKey = 2;
    public const float MaxSingleMapShare = 0.20f;
    public const int MaxActiveScenariosPerStage = 16384;
    public const int MaxSentinelsPerStage = 4096;

    public static float ComputeProgress(
        CourseGenerator.Stage stage,
        int completedLegs,
        int totalLegs,
        float legStartDist,
        float legCurrentDist,
        TrainingEnv.HoldPhase holdPhase = TrainingEnv.HoldPhase.Approach,
        float dwellFraction = 0f,
        bool arrived = false)
    {
        if (arrived) return 1f;
        if (stage == CourseGenerator.Stage.ArrivalHold)
        {
            float baseFrac = Math.Clamp((int)holdPhase * 0.25f, 0f, 0.75f);
            float inPhase = holdPhase switch
            {
                TrainingEnv.HoldPhase.Dwell => Math.Clamp(dwellFraction, 0f, 1f),
                _ => legStartDist > 1e-3f ? Math.Clamp(1f - legCurrentDist / legStartDist, 0f, 1f) : 0f,
            };
            return Math.Clamp(baseFrac + 0.25f * inPhase, 0f, 1f);
        }

        int legs = Math.Max(1, totalLegs);
        float legGeo = legStartDist > 1e-3f
            ? Math.Clamp(1f - legCurrentDist / legStartDist, 0f, 1f)
            : 0f;
        return Math.Clamp((completedLegs + legGeo) / legs, 0f, 1f);
    }

    public static float ComputePriority(
        int successes,
        float recentSuccess,
        float recentDeath,
        float recentTimeout,
        float bestProgress,
        float bestProgressEightAttemptsAgo,
        long currentSequence,
        long lastSampleSequence)
    {
        float learnability = successes == 0
            ? 0.5f * Math.Clamp(bestProgress, 0f, 1f)
            : 4f * recentSuccess * (1f - recentSuccess);
        float stagnation = 1f - Math.Clamp((bestProgress - bestProgressEightAttemptsAgo) / 0.15f, 0f, 1f);
        float freshness = MathF.Min(1f, MathF.Max(0f, currentSequence - lastSampleSequence) / 500f);

        float raw = 0.30f * recentDeath
                  + 0.25f * recentTimeout
                  + 0.20f * learnability
                  + 0.15f * stagnation
                  + 0.10f * freshness;
        return Math.Clamp(raw, 0.05f, 1f);
    }

    public static float UpdateEma(float current, float sample, bool isFirst)
        => isFirst ? sample : (1f - EmaAlpha) * current + EmaAlpha * sample;
}

/// <summary>
/// Per-host atomic filesystem mailbox for R4.4 (<c>&lt;dir&gt;/host-NN/inbox/</c> and <c>outbox/</c>),
/// plus deduplicated JSONL batch ingestion resilient to duplicates, interrupted/partial lines, and restarts.
/// </summary>
public sealed class FailureReplayMailbox
{
    public string RootDir { get; }
    public int HostId { get; }
    public string RunId { get; }
    public int Generation { get; }
    public string HostDir { get; }
    public string InboxDir { get; }
    public string OutboxDir { get; }

    private long _outboxBatchIndex;

    public long CorruptedTicketsSkipped { get; private set; }
    public long MissingTicketCount { get; private set; }
    public long TicketsConsumed { get; private set; }
    public long EventsPublished { get; private set; }

    public FailureReplayMailbox(string rootDir, int hostId, string runId = "run", int generation = 1)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
            throw new ArgumentException("replay rootDir must be non-empty", nameof(rootDir));
        if (hostId < 0)
            throw new ArgumentOutOfRangeException(nameof(hostId), "hostId must be >= 0");

        RootDir = Path.GetFullPath(rootDir);
        HostId = hostId;
        RunId = string.IsNullOrWhiteSpace(runId) ? "run" : runId;
        Generation = Math.Max(1, generation);
        HostDir = Path.Combine(RootDir, $"host-{HostId:D2}");
        InboxDir = Path.Combine(HostDir, "inbox");
        OutboxDir = Path.Combine(HostDir, "outbox");

        Directory.CreateDirectory(InboxDir);
        Directory.CreateDirectory(OutboxDir);
    }

    /// <summary>Publish an immutable numbered ticket into <paramref name="inboxDir"/> via same-directory temp + atomic rename.</summary>
    public static string PublishTicketAtomic(string inboxDir, long ticketNumber, ReplayTicket ticket)
    {
        Directory.CreateDirectory(inboxDir);
        string finalPath = Path.Combine(inboxDir, $"ticket-{ticketNumber:D8}.json");
        string tmpPath = Path.Combine(inboxDir, $".ticket-{ticketNumber:D8}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        string json = JsonSerializer.Serialize(ticket, FailureReplayJson.StrictOptions);
        File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmpPath, finalPath, overwrite: true);
        return finalPath;
    }

    /// <summary>
    /// Consume the next valid numbered ticket from <see cref="InboxDir"/> without waiting.
    /// Skips partial/corrupt files cleanly and returns false when no valid ticket is available.
    /// </summary>
    public bool TryConsumeNextTicket(out ReplayTicket? ticket, out string? error)
    {
        ticket = null;
        error = null;
        if (!Directory.Exists(InboxDir))
        {
            MissingTicketCount++;
            return false;
        }

        string[] files = Directory.GetFiles(InboxDir, "*.json", SearchOption.TopDirectoryOnly);
        if (files.Length == 0)
        {
            MissingTicketCount++;
            return false;
        }
        Array.Sort(files, StringComparer.Ordinal);

        for (int i = 0; i < files.Length; i++)
        {
            string file = files[i];
            try
            {
                string raw = File.ReadAllText(file, Encoding.UTF8);
                if (FailureReplayJson.TryDeserializeTicket(raw, out ReplayTicket? parsed, out string? parseErr))
                {
                    try { File.Delete(file); }
                    catch (IOException) { }
                    TicketsConsumed++;
                    ticket = parsed;
                    return true;
                }
                CorruptedTicketsSkipped++;
                error = parseErr;
                TryQuarantineCorruptFile(file);
            }
            catch (IOException ex)
            {
                // Transient partial/locked file: skip without blocking learner.
                error = ex.Message;
            }
        }

        MissingTicketCount++;
        return false;
    }

    /// <summary>Write a batch of completed outcome events atomically as JSONL into <see cref="OutboxDir"/>.</summary>
    public string? PublishOutboxBatch(IReadOnlyList<ReplayOutcomeEvent> events)
    {
        if (events.Count == 0) return null;
        Directory.CreateDirectory(OutboxDir);
        long batchIdx = ++_outboxBatchIndex;
        string finalPath = Path.Combine(OutboxDir, $"batch-g{Generation:D4}-{batchIdx:D8}.jsonl");
        string tmpPath = Path.Combine(OutboxDir, $".batch-g{Generation:D4}-{batchIdx:D8}.{Environment.ProcessId}.tmp");

        var sb = new StringBuilder(events.Count * 256);
        for (int i = 0; i < events.Count; i++)
        {
            sb.Append(JsonSerializer.Serialize(events[i], FailureReplayJson.StrictOptions));
            sb.Append('\n');
        }
        File.WriteAllText(tmpPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmpPath, finalPath, overwrite: true);
        EventsPublished += events.Count;
        return finalPath;
    }

    /// <summary>
    /// Ingest JSONL outbox files with strict <c>(runId, hostId, generation, sequence)</c> deduplication
    /// and partial/corrupted trailing-line resilience (T4).
    /// </summary>
    public static int IngestOutboxDirectory(
        string outboxDir,
        HashSet<(string RunId, int HostId, int Generation, long Sequence)> seenKeys,
        List<ReplayOutcomeEvent> acceptedOut,
        out int duplicateCount,
        out int malformedLineCount)
    {
        duplicateCount = 0;
        malformedLineCount = 0;
        int added = 0;
        if (!Directory.Exists(outboxDir))
            return 0;

        string[] files = Directory.GetFiles(outboxDir, "*.jsonl", SearchOption.TopDirectoryOnly);
        Array.Sort(files, StringComparer.Ordinal);
        for (int f = 0; f < files.Length; f++)
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(files[f], Encoding.UTF8);
            }
            catch (IOException)
            {
                continue;
            }

            for (int l = 0; l < lines.Length; l++)
            {
                string line = lines[l];
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (!FailureReplayJson.TryDeserializeOutcomeEvent(line, out ReplayOutcomeEvent? ev, out _) || ev is null)
                {
                    malformedLineCount++;
                    continue;
                }
                var dedupKey = (ev.RunId, ev.HostId, ev.Generation, ev.Sequence);
                if (!seenKeys.Add(dedupKey))
                {
                    duplicateCount++;
                    continue;
                }
                acceptedOut.Add(ev);
                added++;
            }
        }
        return added;
    }

    private static void TryQuarantineCorruptFile(string file)
    {
        try
        {
            string bad = file + ".corrupt";
            File.Move(file, bad, overwrite: true);
        }
        catch (IOException) { }
    }
}

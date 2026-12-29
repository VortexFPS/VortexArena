using System;
using VortexArena.Common.Services;

namespace VortexArena.Server.Bot;

/// <summary>
/// Decision-making / team-tactics grade (3 tiers): governs CTF team role coordination, human-teammate role
/// detection, flag-carrier cover/shelter behavior, guaranteed enemy-flag-carrier hunters, and Duel major item
/// respawn timing and stack-aware map control.
/// </summary>
public enum BotTacticsGrade : byte
{
    Low = 1,
    Medium = 2,
    High = 3,
}

/// <summary>
/// Weapon skill grade (5 tiers): governs combat aim tracking speed, aim error, reaction delay, projectile
/// intercept lead, vertical pitch freedom, scenario-aware weapon selection, weapon-switch cadence, comboing,
/// and ammo tracking.
/// </summary>
public enum BotWeaponGrade : byte
{
    Novice = 1,
    Casual = 2,
    Skilled = 3,
    Expert = 4,
    Aimbot = 5,
}

/// <summary>
/// Movement grade (5 tiers): governs bunnyhop frequency and touchdown timing, air-strafe acceleration quality,
/// CPM air-control corner carving, circle-jump starts, and smooth pro-human traversal camera curves.
/// </summary>
public enum BotMovementGrade : byte
{
    Basic = 1,
    Casual = 2,
    Fast = 3,
    Pro = 4,
    Speedrunner = 5,
}

/// <summary>Per-grade combat aiming and weapon-management parameters (value type, 0 allocs).</summary>
public readonly record struct BotWeaponTuning(
    BotWeaponGrade Grade,
    float MaxYawRateDegPerSec,
    float MaxPitchRateDegPerSec,
    float MaxYawAccelDegPerSec2,
    float MaxPitchAccelDegPerSec2,
    float TrackingGain,
    float AimErrorDeg,
    float ReactionDelaySec,
    float LeadFactor,
    bool IterativeLead,
    bool SplashAtFeet,
    float FireConeScale,
    float ChooseWeaponIntervalSec,
    float ComboLockoutSec,
    float ComboThresholdScale,
    bool ScenarioScoring,
    bool SmartCombos,
    bool TrackAmmoAndReload,
    bool Live64HzCombatAim,
    float MaxCombatPitchDeg);

/// <summary>Per-grade movement and bunnyhop parameters (value type, 0 allocs).</summary>
public readonly record struct BotMovementTuning(
    BotMovementGrade Grade,
    bool EnableProStrafe,
    bool AutoBhopOnSafeRunway,
    int BhopFrictionDelayTicks,
    float NonObstacleJumpSuppressChance,
    bool EnableCircleJump,
    bool EnableFineStrafeSearch,
    bool EnableCornerAirControl,
    bool EnableSpeedBlasterBoost,
    float StrafeMaxYawRate,
    float StrafeMaxYawAccel,
    float StrafeGazeLeadDeg,
    float MinCorridorClearanceQu,
    float CorridorLateralMarginQu,
    float TargetSpeedCapQu);

/// <summary>Per-grade team tactics and Duel item-timing parameters (value type, 0 allocs).</summary>
public readonly record struct BotTacticsTuning(
    BotTacticsGrade Grade,
    bool CoordinateTeamRoles,
    bool DetectHumanTeammateRoles,
    bool CarrierCoverShelter,
    bool CarrierDynamicEvade,
    bool GuaranteeEfcHunter,
    bool DualInterceptorCutoff,
    bool DuelItemTiming,
    bool DuelHearEnemyPickups,
    float DuelPrepositionLeadSec,
    float DuelTimerJitterSec,
    bool DuelStackAwareEngagement);

/// <summary>
/// Resolved 3-axis bot difficulty configuration: <see cref="Tactics"/> (3 grades), <see cref="Weapon"/> (5
/// grades), and <see cref="Movement"/> (5 grades). Each axis reads its own cvar (<c>bot_tactics</c>,
/// <c>bot_weapon_skill</c>, <c>bot_movement_skill</c>) and falls back cleanly to deriving its grade from
/// legacy <c>skill</c> whenever its cvar is <c>0</c> (Auto).
/// </summary>
public readonly record struct BotDifficultyProfile(
    BotTacticsGrade Tactics,
    BotWeaponGrade Weapon,
    BotMovementGrade Movement)
{
    public const string TacticsCvar = "bot_tactics";
    public const string WeaponCvar = "bot_weapon_skill";
    public const string MovementCvar = "bot_movement_skill";

    public static readonly (string Label, string Value)[] TacticsChoices =
    {
        ("Auto (from skill)", "0"),
        ("Low", "1"),
        ("Medium", "2"),
        ("High", "3"),
    };

    public static readonly (string Label, string Value)[] WeaponChoices =
    {
        ("Auto (from skill)", "0"),
        ("1 · Novice", "1"),
        ("2 · Casual", "2"),
        ("3 · Skilled", "3"),
        ("4 · Expert", "4"),
        ("5 · Near-Aimbot", "5"),
    };

    public static readonly (string Label, string Value)[] MovementChoices =
    {
        ("Auto (from skill)", "0"),
        ("1 · Basic", "1"),
        ("2 · Casual", "2"),
        ("3 · Fast", "3"),
        ("4 · Pro", "4"),
        ("5 · Speedrunner", "5"),
    };

    public static BotTacticsGrade TacticsFromSkill(float skill) => skill switch
    {
        < 4f => BotTacticsGrade.Low,
        < 8f => BotTacticsGrade.Medium,
        _ => BotTacticsGrade.High,
    };

    public static BotWeaponGrade WeaponFromSkill(float skill) => skill switch
    {
        < 2f => BotWeaponGrade.Novice,
        < 4.5f => BotWeaponGrade.Casual,
        < 6.5f => BotWeaponGrade.Skilled,
        < 8.5f => BotWeaponGrade.Expert,
        _ => BotWeaponGrade.Aimbot,
    };

    public static BotMovementGrade MovementFromSkill(float skill) => skill switch
    {
        < 2f => BotMovementGrade.Basic,
        < 4.5f => BotMovementGrade.Casual,
        < 6.5f => BotMovementGrade.Fast,
        < 8.5f => BotMovementGrade.Pro,
        _ => BotMovementGrade.Speedrunner,
    };

    private struct ProfileCvarCache
    {
        public ICvarService? Store;
        public int Version;
        public int RawTactics;
        public int RawWeapon;
        public int RawMovement;
    }

    [ThreadStatic] private static ProfileCvarCache t_cache;

    private static (int Tactics, int Weapon, int Movement) ReadRawOverrides()
    {
        ICvarService? cv = Api.Services?.Cvars;
        if (cv is null)
            return (0, 0, 0);
        int ver = cv.ChangeVersion;
        if (ver != 0 && ReferenceEquals(t_cache.Store, cv) && t_cache.Version == ver)
            return (t_cache.RawTactics, t_cache.RawWeapon, t_cache.RawMovement);

        int t = (int)MathF.Round(Cvars.FloatOr(TacticsCvar, 0f));
        int w = (int)MathF.Round(Cvars.FloatOr(WeaponCvar, 0f));
        int m = (int)MathF.Round(Cvars.FloatOr(MovementCvar, 0f));
        if (ver != 0)
        {
            t_cache = new ProfileCvarCache
            {
                Store = cv,
                Version = ver,
                RawTactics = t,
                RawWeapon = w,
                RawMovement = m,
            };
        }
        return (t, w, m);
    }

    /// <summary>Resolve the active 3-axis profile for a bot with legacy <paramref name="skill"/>.</summary>
    public static BotDifficultyProfile Resolve(float skill)
    {
        (int rawT, int rawW, int rawM) = ReadRawOverrides();
        BotTacticsGrade tactics = rawT is >= 1 and <= 3
            ? (BotTacticsGrade)rawT
            : TacticsFromSkill(skill);
        BotWeaponGrade weapon = rawW is >= 1 and <= 5
            ? (BotWeaponGrade)rawW
            : WeaponFromSkill(skill);
        BotMovementGrade movement = rawM is >= 1 and <= 5
            ? (BotMovementGrade)rawM
            : MovementFromSkill(skill);
        return new BotDifficultyProfile(tactics, weapon, movement);
    }

    /// <summary>True when any explicit per-axis movement cvar override is configured.</summary>
    public static bool HasExplicitMovementOverride => ReadRawOverrides().Movement is >= 1 and <= 5;

    /// <summary>True when any explicit per-axis weapon cvar override is configured.</summary>
    public static bool HasExplicitWeaponOverride => ReadRawOverrides().Weapon is >= 1 and <= 5;

    /// <summary>Representative 0..10 skill scalar for a Weapon Skill grade (decouples overrides from legacy skill).</summary>
    public static float EffectiveSkillForWeapon(BotWeaponGrade grade) => grade switch
    {
        BotWeaponGrade.Novice => 1f,
        BotWeaponGrade.Casual => 3.5f,
        BotWeaponGrade.Skilled => 5.5f,
        BotWeaponGrade.Expert => 8f,
        _ => 10f,
    };

    public BotWeaponTuning WeaponTuning => GetWeaponTuning(Weapon);
    public BotMovementTuning MovementTuning => GetMovementTuning(Movement);
    public BotTacticsTuning TacticsTuning => GetTacticsTuning(Tactics);

    public static BotWeaponTuning GetWeaponTuning(BotWeaponGrade grade) => grade switch
    {
        BotWeaponGrade.Novice => new(
            Grade: BotWeaponGrade.Novice,
            MaxYawRateDegPerSec: 210f,
            MaxPitchRateDegPerSec: 150f,
            MaxYawAccelDegPerSec2: 2000f,
            MaxPitchAccelDegPerSec2: 1400f,
            TrackingGain: 8f,
            AimErrorDeg: 6.5f,
            ReactionDelaySec: 0.35f,
            LeadFactor: 0.30f,
            IterativeLead: false,
            SplashAtFeet: false,
            FireConeScale: 1.75f,
            ChooseWeaponIntervalSec: 0.70f,
            ComboLockoutSec: 1.40f,
            ComboThresholdScale: 1.6f,
            ScenarioScoring: false,
            SmartCombos: false,
            TrackAmmoAndReload: false,
            Live64HzCombatAim: true,
            MaxCombatPitchDeg: 58f),

        BotWeaponGrade.Casual => new(
            Grade: BotWeaponGrade.Casual,
            MaxYawRateDegPerSec: 270f,
            MaxPitchRateDegPerSec: 200f,
            MaxYawAccelDegPerSec2: 2800f,
            MaxPitchAccelDegPerSec2: 2000f,
            TrackingGain: 12f,
            AimErrorDeg: 3.6f,
            ReactionDelaySec: 0.22f,
            LeadFactor: 0.60f,
            IterativeLead: false,
            SplashAtFeet: false,
            FireConeScale: 1.35f,
            ChooseWeaponIntervalSec: 0.45f,
            ComboLockoutSec: 1.10f,
            ComboThresholdScale: 1.25f,
            ScenarioScoring: false,
            SmartCombos: false,
            TrackAmmoAndReload: true,
            Live64HzCombatAim: true,
            MaxCombatPitchDeg: 58f),

        BotWeaponGrade.Skilled => new(
            Grade: BotWeaponGrade.Skilled,
            MaxYawRateDegPerSec: 520f,
            MaxPitchRateDegPerSec: 360f,
            MaxYawAccelDegPerSec2: 6800f,
            MaxPitchAccelDegPerSec2: 4600f,
            TrackingGain: 18f,
            AimErrorDeg: 1.6f,
            ReactionDelaySec: 0.11f,
            LeadFactor: 0.85f,
            IterativeLead: true,
            SplashAtFeet: false,
            FireConeScale: 1.00f,
            ChooseWeaponIntervalSec: 0.26f,
            ComboLockoutSec: 0.85f,
            ComboThresholdScale: 1.0f,
            ScenarioScoring: true,
            SmartCombos: false,
            TrackAmmoAndReload: true,
            Live64HzCombatAim: true,
            MaxCombatPitchDeg: 58f),

        BotWeaponGrade.Expert => new(
            Grade: BotWeaponGrade.Expert,
            MaxYawRateDegPerSec: 960f,
            MaxPitchRateDegPerSec: 680f,
            MaxYawAccelDegPerSec2: 18000f,
            MaxPitchAccelDegPerSec2: 12000f,
            TrackingGain: 28f,
            AimErrorDeg: 0.45f,
            ReactionDelaySec: 0.04f,
            LeadFactor: 0.96f,
            IterativeLead: true,
            SplashAtFeet: true,
            FireConeScale: 0.72f,
            ChooseWeaponIntervalSec: 0.14f,
            ComboLockoutSec: 0.55f,
            ComboThresholdScale: 0.75f,
            ScenarioScoring: true,
            SmartCombos: true,
            TrackAmmoAndReload: true,
            Live64HzCombatAim: true,
            MaxCombatPitchDeg: 59f),

        _ => new( // BotWeaponGrade.Aimbot (Grade 5 — Unhuman / Godlike near-aimbot, protected by 2s spin guard)
            Grade: BotWeaponGrade.Aimbot,
            MaxYawRateDegPerSec: 1800f,
            MaxPitchRateDegPerSec: 1300f,
            MaxYawAccelDegPerSec2: 48000f,
            MaxPitchAccelDegPerSec2: 36000f,
            TrackingGain: 44f,
            AimErrorDeg: 0.08f,
            ReactionDelaySec: 0.00f,
            LeadFactor: 1.00f,
            IterativeLead: true,
            SplashAtFeet: true,
            FireConeScale: 0.55f,
            ChooseWeaponIntervalSec: 0.08f,
            ComboLockoutSec: 0.35f,
            ComboThresholdScale: 0.55f,
            ScenarioScoring: true,
            SmartCombos: true,
            TrackAmmoAndReload: true,
            Live64HzCombatAim: true,
            MaxCombatPitchDeg: 59f),
    };

    public static BotMovementTuning GetMovementTuning(BotMovementGrade grade) => grade switch
    {
        BotMovementGrade.Basic => new(
            Grade: BotMovementGrade.Basic,
            EnableProStrafe: false,
            AutoBhopOnSafeRunway: false,
            BhopFrictionDelayTicks: 12,
            NonObstacleJumpSuppressChance: 0.92f,
            EnableCircleJump: false,
            EnableFineStrafeSearch: false,
            EnableCornerAirControl: false,
            EnableSpeedBlasterBoost: false,
            StrafeMaxYawRate: 165f,
            StrafeMaxYawAccel: 2100f,
            StrafeGazeLeadDeg: 10f,
            MinCorridorClearanceQu: 128f,
            CorridorLateralMarginQu: 64f,
            TargetSpeedCapQu: 390f),

        BotMovementGrade.Casual => new(
            Grade: BotMovementGrade.Casual,
            EnableProStrafe: true,
            AutoBhopOnSafeRunway: false,
            BhopFrictionDelayTicks: 3,
            NonObstacleJumpSuppressChance: 0.45f,
            EnableCircleJump: false,
            EnableFineStrafeSearch: false,
            EnableCornerAirControl: false,
            EnableSpeedBlasterBoost: false,
            StrafeMaxYawRate: 185f,
            StrafeMaxYawAccel: 2400f,
            StrafeGazeLeadDeg: 16f,
            MinCorridorClearanceQu: 112f,
            CorridorLateralMarginQu: 56f,
            TargetSpeedCapQu: 520f),

        BotMovementGrade.Fast => new(
            Grade: BotMovementGrade.Fast,
            EnableProStrafe: true,
            AutoBhopOnSafeRunway: true,
            BhopFrictionDelayTicks: 1,
            NonObstacleJumpSuppressChance: 0.0f,
            EnableCircleJump: false,
            EnableFineStrafeSearch: false,
            EnableCornerAirControl: false,
            EnableSpeedBlasterBoost: false,
            StrafeMaxYawRate: 215f,
            StrafeMaxYawAccel: 2800f,
            StrafeGazeLeadDeg: 18f,
            MinCorridorClearanceQu: 80f,
            CorridorLateralMarginQu: 48f,
            TargetSpeedCapQu: 610f),

        BotMovementGrade.Pro => new(
            Grade: BotMovementGrade.Pro,
            EnableProStrafe: true,
            AutoBhopOnSafeRunway: true,
            BhopFrictionDelayTicks: 0,
            NonObstacleJumpSuppressChance: 0.0f,
            EnableCircleJump: false,
            EnableFineStrafeSearch: true,
            EnableCornerAirControl: true,
            EnableSpeedBlasterBoost: false,
            StrafeMaxYawRate: 255f,
            StrafeMaxYawAccel: 3400f,
            StrafeGazeLeadDeg: 20f,
            MinCorridorClearanceQu: 56f,
            CorridorLateralMarginQu: 40f,
            TargetSpeedCapQu: 700f),

        _ => new( // BotMovementGrade.Speedrunner (Grade 5 — human-smooth max Xonotic speed!)
            Grade: BotMovementGrade.Speedrunner,
            EnableProStrafe: true,
            AutoBhopOnSafeRunway: true,
            BhopFrictionDelayTicks: 0,
            NonObstacleJumpSuppressChance: 0.0f,
            EnableCircleJump: true,
            EnableFineStrafeSearch: true,
            EnableCornerAirControl: true,
            EnableSpeedBlasterBoost: true,
            StrafeMaxYawRate: 320f,
            StrafeMaxYawAccel: 4200f,
            StrafeGazeLeadDeg: 32f,
            MinCorridorClearanceQu: 36f,
            CorridorLateralMarginQu: 28f,
            TargetSpeedCapQu: 1400f),
    };

    public static BotTacticsTuning GetTacticsTuning(BotTacticsGrade grade) => grade switch
    {
        BotTacticsGrade.Low => new(
            Grade: BotTacticsGrade.Low,
            CoordinateTeamRoles: false,
            DetectHumanTeammateRoles: false,
            CarrierCoverShelter: false,
            CarrierDynamicEvade: false,
            GuaranteeEfcHunter: false,
            DualInterceptorCutoff: false,
            DuelItemTiming: false,
            DuelHearEnemyPickups: false,
            DuelPrepositionLeadSec: 0f,
            DuelTimerJitterSec: 0f,
            DuelStackAwareEngagement: false),

        BotTacticsGrade.Medium => new(
            Grade: BotTacticsGrade.Medium,
            CoordinateTeamRoles: true,
            DetectHumanTeammateRoles: true,
            CarrierCoverShelter: true,
            CarrierDynamicEvade: false,
            GuaranteeEfcHunter: true,
            DualInterceptorCutoff: false,
            DuelItemTiming: true,
            DuelHearEnemyPickups: false,
            DuelPrepositionLeadSec: 2.5f,
            DuelTimerJitterSec: 2.5f,
            DuelStackAwareEngagement: false),

        _ => new( // BotTacticsGrade.High (Grade 3 — competitive team & duel awareness)
            Grade: BotTacticsGrade.High,
            CoordinateTeamRoles: true,
            DetectHumanTeammateRoles: true,
            CarrierCoverShelter: true,
            CarrierDynamicEvade: true,
            GuaranteeEfcHunter: true,
            DualInterceptorCutoff: true,
            DuelItemTiming: true,
            DuelHearEnemyPickups: true,
            DuelPrepositionLeadSec: 5.0f,
            DuelTimerJitterSec: 0.4f,
            DuelStackAwareEngagement: true),
    };
}

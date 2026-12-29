using System.Numerics;
using VortexArena.Common.Framework;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Shared internal destination arrival semantic (Wave 7 F9). Mapped onto the existing
/// <see cref="MoveIntent.StopAtGoal"/> and <see cref="MoveIntent.Urgency"/> observation channels
/// without changing the 322-float observation contract.
/// </summary>
public enum ArrivalSemantic
{
    /// <summary>Carry speed through the destination (waypoints, items, flag pickups). Never engages settle guard.</summary>
    PassThrough = 0,
    /// <summary>Decelerate and come to rest at the destination.</summary>
    Stop = 1,
    /// <summary>Remain stationary and calm at the destination until released or threatened.</summary>
    Hold = 2,
}

/// <summary>
/// The three exclusive control arbitration modes between the expert tactician and the neural locomotor
/// (Wave 7 F4 / F9).
/// </summary>
public enum NeuralControlMode
{
    /// <summary>Neural policy owns view angles, locomotion, and permitted movement weapons.</summary>
    FreeTraversal = 0,
    /// <summary>Expert owns view angles, combat weapon, and firing; neural owns view-decoupled locomotion only.</summary>
    CombatTracking = 1,
    /// <summary>Programmatic settle guard holds neutral posture at a settled Stop/Hold destination.</summary>
    SettledHold = 2,
}

/// <summary>
/// What the deterministic tactician (<see cref="BotBrain"/> + <see cref="BotRoles"/>) tells the learned
/// locomotion policy each think. This is the ENTIRE contract between the two halves: a destination and a
/// set of permissions. Nothing in here says *how* to move.
///
/// <para>Keeping it that way is load-bearing. The moment the strategist starts encoding technique into the
/// intent — "jump here", "use the devastator for this gap" — the split rots and the policy stops being
/// swappable, which is the whole point of the seam (risk R-N5 in
/// <c>planning/neural-bots-2026-08-07.md</c>).</para>
/// </summary>
public struct MoveIntent
{
    /// <summary>World position the strategist wants reached (QC the current <c>goalcurrent</c> origin).</summary>
    public Vector3 GoalPos;

    /// <summary>
    /// The goal's own entity when it has one (an item, a flag, a player), else null. The policy never reads
    /// it; the reward and the arrival test do (arriving AT a moving player is not the same test as arriving
    /// at a point).
    /// </summary>
    public Entity? GoalEntity;

    /// <summary>
    /// The next route node beyond <see cref="GoalPos"/>, for look-ahead. Equal to <see cref="GoalPos"/> when
    /// the route runs out. Two nodes of warning is what lets the policy carry speed through a corner instead
    /// of arriving at it flat.
    /// </summary>
    public Vector3 CorridorA;

    /// <summary>The node after <see cref="CorridorA"/>. Same fallback.</summary>
    public Vector3 CorridorB;

    /// <summary>
    /// 0..1. 1 = get there now and accept risk (an enemy is escaping with the flag); 0 = amble. Feeds the
    /// speed-versus-safety trade the policy learns, and scales the time penalty during training.
    /// </summary>
    public float Urgency;

    /// <summary>
    /// The goal's distance field over the baked navigation lattice, or null while one is still building.
    ///
    /// <para>This is the policy's map knowledge: the observation reads it for the per-probe
    /// distance-to-goal deltas and the route ribbon. It is DERIVED from map geometry (a Dijkstra flood over
    /// the baked field), never from authored waypoint data, so it exists on any map -- which is the whole
    /// point. Null degrades every reader to a straight-line-to-goal approximation.</para>
    /// </summary>
    public NavDistanceField? Route;

    /// <summary>
    /// False = the deterministic combat logic has claimed the weapon this think and the policy MUST NOT
    /// fire. Enforced as a hard mask on the attack logits before the argmax, not as a reward penalty: a
    /// soft penalty would let a well-trained policy occasionally override combat, and that bug would be
    /// invisible in a live match. Training randomises the flag so both settings are in distribution.
    /// </summary>
    public bool WeaponMovementAllowed;

    /// <summary>Generated launch slab with a mandatory weapon crossing, before takeoff.</summary>
    public bool WeaponGapLaunch;

    /// <summary>Mandatory trick launches and dedicated speed drills use full strafe lead and turn gain.</summary>
    public bool PrecisionLaunch;

    /// <summary>True when combat wants the crosshair somewhere specific this think.</summary>
    public bool AimRequired;
    // Synthetic training constraints have no live target that needs instant combat tracking.
    internal bool SmoothAimConstraint;

    /// <summary>
    /// Where combat wants the crosshair, in world pitch/yaw/roll degrees (Quake convention, pitch
    /// down-positive). Already lead-compensated for projectile travel and already degraded by the bot's
    /// skill error model — the policy sees the angle it is *supposed* to hit, not the perfect one, so aim
    /// skill never has to be learned. See <see cref="BotAim.ComputeDesiredAngles"/>.
    /// </summary>
    public Vector3 RequiredAimAngles;

    /// <summary>
    /// 0..1: how badly combat needs <see cref="RequiredAimAngles"/>. Enters the observation directly and
    /// the reward as <c>-AimWeight * angularError</c>, which is what teaches the policy to find speed from
    /// the wishmove pattern when it cannot get it from turning.
    /// </summary>
    public float AimWeight;

    /// <summary>
    /// The hull the policy is steering, so the navigation-field sampler and the reward's clearance terms use
    /// the same box the physics does. Crouched bots have a different one.
    /// </summary>
    public Vector3 HullMins, HullMaxs;

    /// <summary>
    /// True when the brain's 0.2 s ramp-jump latch (<c>_jumpTime</c>) is still holding jump down this think,
    /// so the policy knows its effective jump button state matches physics.
    /// </summary>
    public bool EffectiveJumpHeld;

    /// <summary>True when the active weapon slot is ready to fire (not switching, not reloading, past refire).</summary>
    public bool WeaponFireReady;

    /// <summary>True when a weapon drop/raise switch is currently pending or in flight.</summary>
    public bool WeaponSwitchPending;

    /// <summary>Seconds elapsed since <see cref="Route"/> was built (0 when freshly built).</summary>
    public float RouteAgeSeconds;

    /// <summary>
    /// World-space evasion direction away from the highest-urgency incoming projectile or hazard, or zero
    /// when no immediate danger is present.
    /// </summary>
    public Vector3 DangerDir;

    /// <summary>0..1 urgency of the threat named by <see cref="DangerDir"/> (0 = no active danger).</summary>
    public float DangerUrgency;

    /// <summary>Estimated seconds until impact for the active danger (meaningful when <see cref="DangerUrgency"/> &gt; 0).</summary>
    public float DangerTimeToImpact;

    /// <summary>World-space velocity of a moving goal entity (flag carrier, enemy, mover), or zero for static goals.</summary>
    public Vector3 GoalVelocity;

    /// <summary>True when the tactician wants the bot to stop at <see cref="GoalPos"/> rather than carry speed through it.</summary>
    public bool StopAtGoal;

    /// <summary>
    /// Internal arrival semantic (Wave 7 F9). Pass-through goals (waypoints, pickups, flag grabs) must never
    /// engage the programmatic settle guard; <see cref="ArrivalSemantic.Stop"/> and
    /// <see cref="ArrivalSemantic.Hold"/> map onto <see cref="StopAtGoal"/> and declining <see cref="Urgency"/>.
    /// </summary>
    public ArrivalSemantic ArrivalMode;

    /// <summary>
    /// Optional prebuilt distance field for the next leg in a multi-leg objective plan (Wave 7 D4).
    /// Used by composite corridor/ribbon sampling to look ahead past the current leg endpoint while keeping
    /// <see cref="GoalPos"/> and the 322-float observation contract intact.
    /// </summary>
    public NavDistanceField? NextRoute;

    /// <summary>
    /// True during the short post-switch commit window (~0.45 s) after the policy switches to a movement
    /// weapon so the tactician holds off overwriting it mid-prepare.
    /// </summary>
    public bool WeaponCommitActive;

    /// <summary>Optional pre-walked route ribbon points/hazards, extended ribbon metadata, and geodesic distance at origin
    /// (populated by <see cref="TrainingEnv"/> and <see cref="BotBrain"/> when fusing corridor + ribbon walks).</summary>
    internal Vector3[]? PrecomputedRibbonPoints;
    internal float[]? PrecomputedRibbonHazards;
    internal float[]? PrecomputedRibbonExtra;
    internal float PrecomputedDistanceHere;
    internal bool HasPrecomputedDistanceHere;

    // ---- Wave 14 R3 execution context (offsets 546..575) ----

    /// <summary>Original objective world position before any temporary detour substitution.</summary>
    public Vector3 OriginalGoalPos;

    /// <summary>True when <see cref="OriginalGoalPos"/> was explicitly supplied (false falls back to <see cref="GoalPos"/>).</summary>
    public bool HasOriginalGoalPos;

    /// <summary>True while a temporary stagnant escape, unreachable rescue, or backtrack detour is active.</summary>
    public bool DetourActive;

    /// <summary>True while a Tier-2 blocked-edge or breadcrumb backtrack detour is active.</summary>
    public bool BacktrackActive;

    /// <summary>True while actively navigating back to a safe grounded breadcrumb.</summary>
    public bool BreadcrumbActive;

    /// <summary>Consecutive tight-radius stagnant decision count.</summary>
    public int StagnantDecisions;

    /// <summary>Consecutive decisions without best-distance progress.</summary>
    public int NoProgressDecisions;

    /// <summary>Consecutive decisions stranded on an unreachable span.</summary>
    public int UnreachableDecisions;

    /// <summary>Repeated distinct-span loop revisits since last genuine progress.</summary>
    public int SpanLoopRevisits;

    /// <summary>True when the planned forward edge is currently in the banned directed-edge ring.</summary>
    public bool PlannedEdgeBanned;

    /// <summary>Number of currently active (non-expired) banned directed edges.</summary>
    public int ActiveBanCount;

    /// <summary>Decaying recent leg-change indicator in [0, 1] (1.0 on leg change, decaying over 8 decisions).</summary>
    public float RecentLegChange;

    /// <summary>True when the bot is currently carrying a CTF flag.</summary>
    public bool CarryingFlag;

    /// <summary>Validated world-space swim-exit unit direction when in water, or <see cref="Vector3.Zero"/>.</summary>
    public Vector3 SwimExitDir;

    /// <summary>True when exposed in a hostile team-relative turret's line of fire.</summary>
    public bool TurretExposed;

    /// <summary>World-space unit vector from bot toward the highest-urgency exposing turret, or <see cref="Vector3.Zero"/>.</summary>
    public Vector3 TurretSourceDir;

    /// <summary>World-space relative velocity (projectile velocity - bot velocity) of the highest-urgency incoming projectile.</summary>
    public Vector3 IncomingProjectileRelVel;

    /// <summary>True when projected velocity/ballistic trajectory leads into an unsafe landing hazard.</summary>
    public bool ProjectedLandingDanger;

    /// <summary>Estimated seconds until projected unsafe landing when <see cref="ProjectedLandingDanger"/> is true.</summary>
    public float ProjectedLandingTimeToUnsafe;

    /// <summary>An intent with no goal, no aim requirement, and weapons released back to the policy.</summary>
    public static MoveIntent Idle(Vector3 at) => new()
    {
        GoalPos = at,
        CorridorA = at,
        CorridorB = at,
        Urgency = 0f,
        WeaponMovementAllowed = true,
        AimRequired = false,
        RequiredAimAngles = Vector3.Zero,
        AimWeight = 0f,
        HullMins = new Vector3(-16f, -16f, -24f),
        HullMaxs = new Vector3(16f, 16f, 45f),
    };
}

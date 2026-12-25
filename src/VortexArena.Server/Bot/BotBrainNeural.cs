using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Server.Bot.Neural;

namespace VortexArena.Server.Bot;

/// <summary>
/// The learned-locomotion arm of <see cref="BotBrain.ThinkProduce"/>. Kept in its own file so
/// <c>BotBrain.cs</c> stays the classic HavocBot path, one QC citation per behaviour, with a single branch
/// pointing here.
/// </summary>
public sealed partial class BotBrain
{
    /// <summary>
    /// This bot's learned locomotor, or null to use the classic steer. Set by <see cref="BotPopulation"/>
    /// when <c>bot_neural</c> is on and the service has both a policy and a field.
    /// </summary>
    public NeuralLocomotor? Locomotor;

    /// <summary>The server-wide neural resources (policy weights, baked field, map features).</summary>
    public NeuralBotService? Neural;

    /// <summary>
    /// TRAINING / EVAL ONLY. Set when an agent has finished its episode (with <c>auto_reset=0</c>) and is
    /// waiting for peers to finish, preventing <see cref="ThinkProduce"/> from advancing recurrent GRU state.
    /// </summary>
    internal bool NeuralSuspended;

    /// <summary>Sim time of this bot's previous neural think, for the true inter-think delta.</summary>
    private float _neuralPrevThink;

    /// <summary>
    /// Short post-switch commit window (~0.45 s) after the policy switches to a movement weapon so
    /// <see cref="ChooseWeapon"/> does not immediately yank the weapon back mid-prepare.
    /// </summary>
    private float _neuralWeaponCommitUntil;
    private const float WeaponCommitDuration = 0.45f;

    /// <summary>
    /// TRAINING ONLY. Last chance to rewrite the intent before the policy sees it, so the training
    /// environment can substitute its own destination, weapon permit and aim constraint for the ones the
    /// tactician computed. Null on a live server, where the tactician's intent is the intent.
    /// </summary>
    public Func<MoveIntent, MoveIntent>? IntentOverride;

    /// <summary>
    /// WAVE 7 SCENARIO HOOK (S9-S12). Unlike <see cref="IntentOverride"/>, this keeps the FULL live expert
    /// combat targeting, weapon selection, aiming, firing, danger scanning, and settle-guard pipeline active
    /// while letting the scenario supply destination, prebuilt distance fields, composite lookahead, urgency,
    /// and arrival semantics.
    /// </summary>
    public Func<MoveIntent, MoveIntent>? ScenarioDestinationProvider;

    /// <summary>
    /// Optional expert-owned multi-leg <see cref="RoutePlan"/> for live composite corridor/ribbon lookahead
    /// and atomic next-leg <see cref="NavDistanceField"/> swaps (Wave 7 D4).
    /// </summary>
    public RoutePlan? NeuralPlan;

    /// <summary>
    /// When true (default), expert <see cref="BotAim"/> owns camera angles and combat weapon selection during
    /// active combat tracking while neural owns fast view-decoupled locomotion projected into the final view.
    /// Set <c>bot_neural_expert_aim_ownership 0</c> to restore legacy neural camera ownership for A/B testing.
    /// </summary>
    public static bool ExpertAimOwnershipEnabled => Cvars.FloatOr("bot_neural_expert_aim_ownership", 1f) != 0f;

    /// <summary>
    /// When true (default in live play), the programmatic settle guard holds neutral posture once a Stop/Hold
    /// destination settles inside <see cref="SettleInnerRadius"/> (Wave 7 F9).
    /// </summary>
    public static bool SettleGuardEnabled => Cvars.FloatOr("bot_neural_settle_guard", 1f) != 0f;

    // ---- Shared arrival & settle-guard radii (Wave 7 F9 / Finding #7) ----
    internal const float SettleInnerRadius = 32f;
    internal const float SettleExitRadius = 64f;
    internal const float SettleMaxVerticalDelta = 48f;
    internal const float SettleSpeedThreshold = 12f;
    internal const float SettleStableDuration = 0.2f;

    private bool _settleGuardEngaged;
    private float _settleStableSince = -1f;
    private Vector3 _settleGoal;

    /// <summary>
    /// Authoritative frozen scenario decision computed BEFORE writing an observation on Stages 9–12 and
    /// consumed ONCE during the subsequent think, guaranteeing 0 mask mismatches between observation
    /// offset 41 (<c>AimRequired</c>) / offset 26 (<c>WeaponMovementAllowed</c>) and runtime execution.
    /// </summary>
    private struct FrozenScenarioDecision
    {
        public MoveIntent Intent;
        public Entity? Enemy;
        public Vector3 FireDir;
        public float MaxDev;
        public bool LosClear;
        public bool CombatTracking;
        public bool Settled;
    }

    private FrozenScenarioDecision _frozenScenarioDecision;
    private bool _hasFrozenScenarioDecision;

    /// <summary>True when a frozen authoritative scenario decision is queued for the next neural think.</summary>
    internal bool HasFrozenScenarioDecision => _hasFrozenScenarioDecision;

    /// <summary>The frozen authoritative <see cref="MoveIntent"/> prepared for the next observation/think.</summary>
    internal MoveIntent FrozenScenarioIntent => _frozenScenarioDecision.Intent;

    internal void ClearFrozenScenarioDecision()
    {
        _hasFrozenScenarioDecision = false;
        _frozenScenarioDecision = default;
    }

    /// <summary>The exclusive control mode chosen on the most recent neural think.</summary>
    public NeuralControlMode LastControlMode { get; private set; } = NeuralControlMode.FreeTraversal;

    /// <summary>True when the programmatic settle guard is actively holding neutral posture.</summary>
    public bool IsSettleGuardEngaged => _settleGuardEngaged;

    /// <summary>
    /// Count of thinks where the programmatic settle guard actively suppressed a non-neutral policy move,
    /// jump, camera turn, or weapon request while settled (Wave 7 F9 evaluation telemetry).
    /// </summary>
    public long SettleGuardInterventions { get; private set; }

    /// <summary>Count of thinks spent with the programmatic settle guard engaged.</summary>
    public long SettleGuardEngagedThinks { get; private set; }

    // Reusable per-brain ribbon buffers for live composite cross-leg sampling (zero per-think allocations).
    private readonly Vector3[] _liveRibbonPoints = new Vector3[NeuralObservation.RouteSamples];
    private readonly float[] _liveRibbonHazards = new float[NeuralObservation.RouteSamples];

    internal void ResetSettleGuardState()
    {
        _settleGuardEngaged = false;
        _settleStableSince = -1f;
        _settleGoal = Vector3.Zero;
        LastControlMode = NeuralControlMode.FreeTraversal;
    }

    internal void ResetSettleGuardCounters()
    {
        SettleGuardInterventions = 0;
        SettleGuardEngagedThinks = 0;
    }

    /// <summary>
    /// Health plus armour at or below which the policy loses the weapon for movement.
    ///
    /// <para>60 of a 100 baseline: enough of a margin that a blaster pop's self-damage cannot finish the
    /// bot, without disabling weapon movement so early that the skill never shows up in play.</para>
    /// </summary>
    public const float WeaponMovementMinHealth = 60f;

    /// <summary>Health plus armour, matching what the training reward's damage term counts.</summary>
    private static float Vitality(Player p) => p.Health + p.GetResource(ResourceType.Armor);

    // ---- the live route: a Dijkstra flood over the baked field, per goal ----
    private Vector3 _routeGoal;
    private NavDistanceField? _routeField;
    private float _routeBuiltTime;
    private System.Threading.Tasks.Task? _routeBuild;
    private int _routeEpoch;

    // ---- live geodesic no-progress watchdog (replaces stale _goals[0] Nav.CheckGoalProgress) ----
    private Vector3 _neuralProgressGoal;
    private float _neuralBestRouteDist = float.MaxValue;
    private float _neuralNoProgressSince;

    /// <summary>Drop every neural routing artifact derived from a superseded directed destination.</summary>
    private void NeuralHardRetarget(Vector3 goal)
    {
        System.Threading.Interlocked.Increment(ref _routeEpoch);
        _routeGoal = goal;
        _routeField = null;
        _routeBuiltTime = 0f;
        _routeBuild = null;
        _neuralBestRouteDist = float.MaxValue;
        _neuralNoProgressSince = 0f;
        Locomotor?.SnapGoal(goal);
    }

    /// <summary>
    /// The distance field for <paramref name="goal"/>, rebuilt asynchronously when the goal moves.
    /// </summary>
    private NavDistanceField? RouteFor(NavField field, Vector3 goal, float now)
    {
        if (_routeField is not null && (goal - _routeGoal).LengthSquared() < 96f * 96f) return _routeField;
        if (_routeBuild is { IsCompleted: false }) return _routeField;
        Vector3 target = goal;
        float requestTime = now;
        int epoch = System.Threading.Volatile.Read(ref _routeEpoch);
        _routeBuild = System.Threading.Tasks.Task.Run(() =>
        {
            NavDistanceField built = NavDistanceField.Build(field, target);
            if (epoch != System.Threading.Volatile.Read(ref _routeEpoch))
                return; // a HERE retarget superseded this in-flight build
            // Goal + timestamp first, field second: a reader that sees the new field sees its goal and age too.
            _routeGoal = target;
            _routeBuiltTime = requestTime;
            _routeField = built;
        });
        return _routeField;
    }

    /// <summary>
    /// Read the active weapon slot's fire-ready and switch-pending flags from <see cref="WeaponSlotState"/>.
    /// Shared with <see cref="TrainingEnv"/> so training and live play feed identical semantics.
    /// </summary>
    internal static void ReadWeaponSlotTiming(Player bot, float now, out bool fireReady, out bool switchPending)
    {
        WeaponSlotState st = bot.WeaponState(new WeaponSlot(0));
        switchPending = st.State is WeaponFireState.Drop or WeaponFireState.Raise
            || (bot.SwitchWeaponId >= 0 && st.CurrentWeaponId >= 0 && bot.SwitchWeaponId != st.CurrentWeaponId)
            || (st.SwitchWeaponId >= 0 && st.CurrentWeaponId >= 0 && st.SwitchWeaponId != st.CurrentWeaponId)
            || (bot.ActiveWeaponId >= 0 && st.CurrentWeaponId >= 0 && bot.ActiveWeaponId != st.CurrentWeaponId);
        fireReady = !switchPending
            && !st.Reloading
            && (st.State == WeaponFireState.Ready || (st.State == WeaponFireState.Clear && bot.ActiveWeaponId >= 0))
            && now >= st.AttackFinished;
    }

    /// <summary>
    /// The weapon ACTUALLY equipped in weapon slot 0 (as opposed to <see cref="Inventory.CurrentWeapon"/>,
    /// which mirrors the requested target immediately on <see cref="Inventory.SwitchWeapon"/> before the
    /// drop/raise sequence finishes). Used by Wave 7 F6 to gate movement attacks on true slot ownership.
    /// </summary>
    public static Weapon? ActualEquippedWeapon(Player bot)
    {
        WeaponSlotState st = bot.WeaponState(new WeaponSlot(0));
        if (st.CurrentWeaponId >= 0 && st.CurrentWeaponId < Registry<Weapon>.Count)
            return Registry<Weapon>.ById(st.CurrentWeaponId);
        return Inventory.CurrentWeapon(bot);
    }

    private bool HasClearCombatLine(Entity enemy)
    {
        if (CurrentShotSpeed() > 0f && CurrentWeaponIsLobbed())
            return true;
        Aim.UpdateShotVectors(Bot.Origin);
        Vector3 enemyCenter = (enemy.AbsMin != enemy.AbsMax)
            ? (enemy.AbsMin + enemy.AbsMax) * 0.5f
            : enemy.Origin + enemy.ViewOfs;
        return LineOfFireClear(enemyCenter, enemy);
    }

    private static bool WouldStandHitCeiling(Player bot)
    {
        if (Api.Services is null) return false;
        Vector3 standMins = SpawnSystem.PlayerMins;
        Vector3 standMaxs = SpawnSystem.PlayerMaxs;
        TraceResult tr = Api.Trace.Trace(bot.Origin, standMins, standMaxs, bot.Origin, MoveFilter.NoMonsters, bot);
        return tr.StartSolid || tr.AllSolid;
    }

    private bool UpdateSettleGuard(Player bot, in MoveIntent intent, float now)
    {
        bool guardEligible = SettleGuardEnabled
            && intent.StopAtGoal
            && intent.ArrivalMode != ArrivalSemantic.PassThrough;

        if (!guardEligible)
        {
            _settleGuardEngaged = false;
            _settleStableSince = -1f;
            return false;
        }

        if ((intent.GoalPos - _settleGoal).LengthSquared() > 16f * 16f)
        {
            _settleGoal = intent.GoalPos;
            _settleGuardEngaged = false;
            _settleStableSince = -1f;
        }

        Vector3 delta = bot.Origin - intent.GoalPos;
        float horizDistSq = delta.X * delta.X + delta.Y * delta.Y;
        float dz = MathF.Abs(delta.Z);
        float horizSpeedSq = bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y;
        bool hasThreat = intent.DangerUrgency > 0.25f;

        if (_settleGuardEngaged)
        {
            // Prevent stranding in the 32-64 qu band: if a displaced bot comes to rest outside
            // SettleInnerRadius, release the latch so nonzero recovery urgency recenters it inside 32 qu.
            bool strandedOutsideInner = horizDistSq > SettleInnerRadius * SettleInnerRadius
                && horizSpeedSq < SettleSpeedThreshold * SettleSpeedThreshold;
            if (!bot.OnGround || hasThreat
                || horizDistSq > SettleExitRadius * SettleExitRadius
                || dz > SettleMaxVerticalDelta
                || strandedOutsideInner)
            {
                _settleGuardEngaged = false;
                _settleStableSince = -1f;
                return false;
            }
            return true;
        }

        bool settledCriteria = bot.OnGround
            && !hasThreat
            && horizDistSq <= SettleInnerRadius * SettleInnerRadius
            && dz <= SettleMaxVerticalDelta
            && horizSpeedSq < SettleSpeedThreshold * SettleSpeedThreshold;

        if (settledCriteria)
        {
            if (_settleStableSince < 0f)
                _settleStableSince = now;
            if (now - _settleStableSince >= SettleStableDuration)
            {
                _settleGuardEngaged = true;
                return true;
            }
        }
        else
        {
            _settleStableSince = -1f;
        }
        return false;
    }

    private static bool CanFireMovementWeapon(Player bot, in MoveIntent intent, float now, float thinkDt)
    {
        if (!intent.WeaponMovementAllowed)
            return false;
        WeaponSlotState st = bot.WeaponState(new WeaponSlot(0));
        ReadWeaponSlotTiming(bot, now, out bool fireReady, out bool switchPending);
        if (switchPending || st.Reloading)
            return false;
        if (!NeuralObservation.IsMovementWeapon(ActualEquippedWeapon(bot)))
            return false;
        return fireReady || (st.State == WeaponFireState.InUse && st.AttackFinished <= now + thinkDt);
    }

    private void ApplyMovementWeaponRequest(Player bot, in MoveIntent intent, NeuralLocomotor loco,
        in MovementInput input, float now)
    {
        if (!intent.WeaponMovementAllowed)
            return;
        if (loco.RequestedWeapon() is not { } wanted || !bot.OwnedWeaponSet.Has(wanted))
            return;

        // Wave 7 F6: Start a movement commitment ONLY on a genuine weapon switch or newly accepted
        // movement maneuver (never blindly refresh the commit deadline while switching or when already held).
        Weapon? invWeapon = Inventory.CurrentWeapon(bot);
        bool genuineSwitch = !ReferenceEquals(wanted, invWeapon);
        bool newManeuver = !IsWeaponCommitActive(now) && (input.ButtonAttack1 || input.ButtonAttack2);

        if (genuineSwitch)
        {
            ChosenWeapon = wanted;
            Inventory.SwitchWeapon(bot, wanted);
            _neuralWeaponCommitUntil = now + WeaponCommitDuration;
        }
        else if (newManeuver)
        {
            _neuralWeaponCommitUntil = now + WeaponCommitDuration;
        }
    }

    /// <summary>
    /// Geodesic route-distance progress watchdog for live neural bots. Replaces <see cref="BotNavigation.CheckGoalProgress"/>
    /// because neural bots never pop intermediate waypoint nodes via <see cref="BotNavigation.Steer"/>.
    /// </summary>
    private void UpdateNeuralGoalProgress(Player bot, float now)
    {
        if (!Nav.HasGoal)
        {
            _neuralBestRouteDist = float.MaxValue;
            _neuralNoProgressSince = 0f;
            if (!_pendingGoalSet && !_strategyForced)
                _strategyForced = true;
            return;
        }

        Vector3 finalGoal = Nav.FinalGoal ?? bot.Origin;

        // Wave 7 F9: Stop/Hold goals (directed HERE markers, defensive holds) stay active through 64 qu so
        // the bot settles smoothly into the 32 qu inner radius instead of discarding the goal at 48-64 qu.
        bool isStopGoal = DirectedGoalProvider is not null || Nav.StopMovingTimeout > now;

        // Reached a pass-through final destination: clear route and force a fresh strategy rating immediately.
        if (!isStopGoal && (bot.Origin - finalGoal).LengthSquared() <= SettleExitRadius * SettleExitRadius)
        {
            Nav.ClearRoute();
            _strategyForced = true;
            _neuralBestRouteDist = float.MaxValue;
            _neuralNoProgressSince = 0f;
            return;
        }

        if (isStopGoal || Nav.StopMovingTimeout > now)
            return;

        if ((_neuralProgressGoal - finalGoal).LengthSquared() > 64f * 64f)
        {
            _neuralProgressGoal = finalGoal;
            _neuralBestRouteDist = float.MaxValue;
            _neuralNoProgressSince = 0f;
        }

        float dist = float.MaxValue;
        NavDistanceField? rf = _routeField;
        if (rf is not null && (_routeGoal - finalGoal).LengthSquared() < 96f * 96f)
        {
            float d = rf.DistanceAt(bot.Origin);
            if (d < NavDistanceField.Unreachable)
                dist = d;
        }
        if (dist >= NavDistanceField.Unreachable)
            dist = (bot.Origin - finalGoal).Length();

        if (dist < _neuralBestRouteDist - 16f || _neuralBestRouteDist == float.MaxValue)
        {
            _neuralBestRouteDist = dist;
            _neuralNoProgressSince = 0f;
        }
        else if (_neuralNoProgressSince == 0f)
        {
            _neuralNoProgressSince = now;
        }
        else if (now - _neuralNoProgressSince > 1.2f)
        {
            Nav.ClearRoute();
            _strategyForced = true;
            _neuralBestRouteDist = float.MaxValue;
            _neuralNoProgressSince = 0f;
        }
    }

    /// <summary>
    /// Scan incoming <see cref="Entity.BotDodge"/> projectiles/hazards (and hurt volumes if standing inside one)
    /// to populate the tactical evasion vector, urgency, and time-to-impact for live play.
    /// </summary>
    private static void SampleLiveDanger(Player bot, MapFeatures? features,
        out Vector3 dangerDir, out float urgency, out float timeToImpact)
    {
        dangerDir = Vector3.Zero;
        urgency = 0f;
        timeToImpact = 0f;

        IReadOnlyList<Entity>? all = Api.Entities.All;
        if (all is not null)
        {
            Vector3 origin = bot.Origin;
            for (int i = 0; i < all.Count; i++)
            {
                Entity head = all[i];
                if (head.IsFreed || !head.BotDodge) continue;
                if (ReferenceEquals(head.Owner, bot)) continue;

                float rating = head.BotDodgeRating > 0f ? head.BotDodgeRating : 100f;
                float vl = head.Velocity.Length();
                if (vl > 120f)
                {
                    Vector3 n = head.Velocity / vl;
                    Vector3 toBot = origin - head.Origin;
                    float along = Vector3.Dot(toBot, n);
                    if (along <= -rating || along >= vl * 2.0f + rating) continue;

                    Vector3 lateral = toBot - n * along;
                    float latDist = lateral.Length();
                    float radius = MathF.Max(rating, 120f);
                    if (latDist >= radius) continue;

                    float tti = MathF.Max(0f, along / vl);
                    float prox = 1f - latDist / radius;
                    float timeFactor = Math.Clamp(1f - tti / 2f, 0f, 1f);
                    float u = Math.Clamp(prox * (0.35f + 0.65f * timeFactor) * MathF.Min(rating / 40f, 1.5f), 0f, 1f);
                    if (u > urgency)
                    {
                        urgency = u;
                        timeToImpact = tti;
                        Vector3 evade = new(lateral.X, lateral.Y, 0f);
                        dangerDir = evade.LengthSquared() > 1f
                            ? Vector3.Normalize(evade)
                            : new Vector3(-n.Y, n.X, 0f);
                    }
                }
                else
                {
                    Vector3 away = origin - head.Origin;
                    float dist = away.Length();
                    float radius = MathF.Max(rating * 2f, 160f);
                    if (dist >= radius) continue;

                    float u = Math.Clamp(1f - dist / radius, 0f, 1f);
                    if (u > urgency)
                    {
                        urgency = u;
                        timeToImpact = 0.25f;
                        Vector3 evade = new(away.X, away.Y, 0f);
                        dangerDir = evade.LengthSquared() > 1e-4f ? Vector3.Normalize(evade) : Vector3.UnitX;
                    }
                }
            }
        }

        // If no projectile threat is present, report immediate escape direction when inside a hurt volume.
        if (urgency <= 0f && features is not null
            && features.TryFind(bot.Origin, MapFeatureKind.Hurt, out MapFeature hurt))
        {
            Vector3 away = new(bot.Origin.X - hurt.Centre.X, bot.Origin.Y - hurt.Centre.Y, 0f);
            dangerDir = away.LengthSquared() > 1e-4f ? Vector3.Normalize(away) : Vector3.UnitX;
            urgency = 1f;
            timeToImpact = 0f;
        }
    }

    private MovementInput NeuralThinkProduce(Player bot, float dt, float now, bool jumpHeld)
    {
        using var _scope = VortexArena.Common.Diagnostics.Prof.Sample("bot.nn");

        NeuralLocomotor loco = Locomotor!;
        NeuralBotService svc = Neural!;

        // Refresh moving platform bounds/phases at most once per sim tick across all bots.
        svc.RefreshFeatures(now);

        float thinkDt = _neuralPrevThink > 0f ? Math.Clamp(now - _neuralPrevThink, 1f / 144f, 0.5f) : dt;
        _neuralPrevThink = now;

        // ---- Fast path for training / eval (IntentOverride is set, O1) ----
        // Skips RouteFor ThreadPool floods, discarded PointAlongRoute walks, live enemy/aim lead, and live
        // danger scans because the environment supplies the authoritative MoveIntent directly.
        if (IntentOverride is not null)
        {
            ReadWeaponSlotTiming(bot, now, out bool trFireReady, out bool trSwitchPending);
            var ovIntent = new MoveIntent
            {
                WeaponMovementAllowed = true,
                HullMins = Nav.Mins,
                HullMaxs = Nav.Maxs,
                EffectiveJumpHeld = jumpHeld,
                WeaponFireReady = trFireReady,
                WeaponSwitchPending = trSwitchPending,
                WeaponCommitActive = now < _neuralWeaponCommitUntil,
            };
            ovIntent = IntentOverride(ovIntent);

            bool ovSettled = UpdateSettleGuard(bot, in ovIntent, now);
            bool ovExpertAim = ovIntent.AimRequired && ExpertAimOwnershipEnabled;
            Vector3 ovPreTurnView = Aim.ViewAngles;
            Vector3? ovViewOverride = null;

            if (ovExpertAim)
            {
                ovIntent.WeaponMovementAllowed = false;
                Aim.TurnTowardDesired(ovIntent.RequiredAimAngles, Skill, hasEnemy: true, deltaTOverride: thinkDt);
                ovViewOverride = Aim.ViewAngles;
                LastControlMode = NeuralControlMode.CombatTracking;
            }
            else if (ovSettled)
            {
                ovIntent.WeaponMovementAllowed = false;
                ovViewOverride = Aim.ViewAngles;
                LastControlMode = NeuralControlMode.SettledHold;
            }
            else
            {
                LastControlMode = NeuralControlMode.FreeTraversal;
            }

            MovementInput ovInput = loco.Think(bot, ovIntent, svc.Field, svc.Features,
                ovPreTurnView, now, thinkDt, Nav.MaxSpeed, traceFan: Cvars.Bool("bot_neural_tracefan"),
                finalViewOverride: ovViewOverride);

            Aim.ViewAngles = ovInput.ViewAngles;

            if (ovSettled)
            {
                SettleGuardEngagedThinks++;
                NeuralAction raw = loco.RawRequestedAction;
                if (raw.MoveForward != 0f || raw.MoveRight != 0f || raw.Jump
                    || MathF.Abs(raw.YawDelta) > 0.1f || MathF.Abs(raw.PitchDelta) > 0.1f
                    || raw.Attack1 || raw.Attack2 || raw.WeaponSelect >= 0)
                {
                    SettleGuardInterventions++;
                }
                _jumpTime = float.NegativeInfinity;
                bool holdCrouch = bot.IsDucked && WouldStandHitCeiling(bot);
                return Emit(bot, Vector3.Zero, jump: false, crouch: holdCrouch, attack: false, attack2: false, dt);
            }

            ApplyMovementWeaponRequest(bot, in ovIntent, loco, in ovInput, now);

            bool ovAttack1 = false, ovAttack2 = false;
            if (CanFireMovementWeapon(bot, in ovIntent, now, thinkDt))
            {
                ovAttack1 = ovInput.ButtonAttack1;
                ovAttack2 = ovInput.ButtonAttack2;
            }

            if (Cvars.Bool("bot_nofire") || Cvars.Bool("_independent_players"))
            {
                ovAttack1 = false;
                ovAttack2 = false;
            }

            bool ovJump = ovInput.ButtonJump || jumpHeld;
            if (ovInput.ButtonJump)
                _jumpTime = now;
            if (ovAttack1 || ovAttack2)
            {
                _lastAttackTime = now;
                LastFiredWeapon = ActualEquippedWeapon(bot) ?? ChosenWeapon;
            }

            return Emit(bot, ovInput.MoveValues, ovJump, ovInput.ButtonCrouch, ovAttack1, ovAttack2, dt);
        }

        // ---- 1. geodesic no-progress watchdog & authoritative live/frozen decision ----
        FrozenScenarioDecision decision;
        if (_hasFrozenScenarioDecision)
        {
            decision = _frozenScenarioDecision;
            _hasFrozenScenarioDecision = false;
        }
        else
        {
            if (ScenarioDestinationProvider is null)
                UpdateNeuralGoalProgress(bot, now);
            decision = BuildLiveNeuralDecision(bot, svc, now, jumpHeld);
        }

        MoveIntent intent = decision.Intent;
        Entity? enemy = decision.Enemy;
        Vector3 fireDir = decision.FireDir;
        float maxDev = decision.MaxDev;
        bool losClear = decision.LosClear;
        bool combatTracking = decision.CombatTracking;
        bool settled = decision.Settled;

        // ---- 3b. Resolve exclusive control mode & final camera BEFORE policy projection (F4, F5, F9) ----
        Vector3 preTurnView = Aim.ViewAngles;
        Vector3? finalViewOverride = null;

        if (combatTracking)
        {
            // Expert owns view angles and combat weapon; turn ONE skill step toward RequiredAimAngles.
            Aim.TurnTowardDesired(intent.RequiredAimAngles, Skill, hasEnemy: true);
            finalViewOverride = Aim.ViewAngles;
            intent.WeaponMovementAllowed = false;
            LastControlMode = settled ? NeuralControlMode.SettledHold : NeuralControlMode.CombatTracking;
        }
        else if (settled)
        {
            // Settled hold: hold current view steady, deny movement weapons.
            finalViewOverride = Aim.ViewAngles;
            intent.WeaponMovementAllowed = false;
            LastControlMode = NeuralControlMode.SettledHold;
        }
        else
        {
            LastControlMode = NeuralControlMode.FreeTraversal;
        }

        // ---- 4. run the policy (ToMoveValues projects into finalViewOverride when expert/guard owns view) ----
        MovementInput input = loco.Think(bot, intent, svc.Field, svc.Features,
            preTurnView, now, thinkDt, Nav.MaxSpeed, traceFan: Cvars.Bool("bot_neural_tracefan"),
            finalViewOverride: finalViewOverride);

        // Adopt final view (identical to Aim.ViewAngles when expert/guard owned the camera; neural view otherwise).
        Aim.ViewAngles = input.ViewAngles;

        // ---- 5. policy movement-weapon request (only in FreeTraversal when permitted) ----
        if (!combatTracking && !settled)
            ApplyMovementWeaponRequest(bot, in intent, loco, in input, now);

        // ---- 6. deterministic combat fire gate against the FINAL view ----
        bool wantAttack = false, wantAttack2 = false;
        if (enemy is { IsFreed: false, DeadState: DeadFlag.No } liveEnemy)
        {
            Aim.ArmFireTimer(fireDir, bot.Origin, Skill, now, maxDev);
            ReadWeaponSlotTiming(bot, now, out _, out bool combatSwitchPending);

            // Suppress firing while dropping an outgoing weapon during a combat handoff (Wave 7 F6 / C4).
            if (!combatSwitchPending)
            {
                wantAttack = losClear && Aim.ShouldFire(now);

                if (wantAttack && ChosenWeapon is { } w)
                {
                    _botAimState.Random01 = (float)_rng.NextDouble();
                    _botAimState.Actor = bot;
                    if (w.BotWantsSecondary((liveEnemy.Origin - bot.Origin).Length(), Skill, ref _botAimState))
                    {
                        wantAttack = false;
                        wantAttack2 = true;
                    }
                }
                if (ChosenWeapon is { } dw
                    && dw.BotWantsDetonate(bot, new WeaponSlot(0), Skill, Players(), ShouldAttack))
                {
                    wantAttack = false;
                    wantAttack2 = true;
                }
                if (ChosenWeapon is { } fw && fw.BotForbidsFire((liveEnemy.Origin - bot.Origin).Length(), Skill))
                {
                    wantAttack = false;
                    wantAttack2 = false;
                }
            }
        }

        // ---- 7. movement-weapon fire gate on ACTUAL equipped slot & readiness (Wave 7 F6) ----
        if (!combatTracking && !settled && CanFireMovementWeapon(bot, in intent, now, thinkDt))
        {
            wantAttack |= input.ButtonAttack1;
            wantAttack2 |= input.ButtonAttack2;
        }

        // ---- 8. global fire prohibitions at FINAL command arbitration AFTER any movement-weapon OR (F6) ----
        if (Cvars.Bool("bot_nofire") || Cvars.Bool("_independent_players"))
        {
            wantAttack = false;
            wantAttack2 = false;
        }

        // ---- 9. settled hold posture enforcement (Wave 7 F9) ----
        Vector3 finalMove = input.MoveValues;
        bool finalJump;
        bool finalCrouch;

        if (settled)
        {
            SettleGuardEngagedThinks++;
            NeuralAction raw = loco.RawRequestedAction;
            if (raw.MoveForward != 0f || raw.MoveRight != 0f || raw.Jump
                || (!combatTracking && (MathF.Abs(raw.YawDelta) > 0.1f || MathF.Abs(raw.PitchDelta) > 0.1f))
                || raw.Attack1 || raw.Attack2 || raw.WeaponSelect >= 0)
            {
                SettleGuardInterventions++;
            }

            finalMove = Vector3.Zero;
            _jumpTime = float.NegativeInfinity;
            finalJump = false;
            finalCrouch = bot.IsDucked && WouldStandHitCeiling(bot);
        }
        else
        {
            finalJump = input.ButtonJump || jumpHeld;
            if (input.ButtonJump)
                _jumpTime = now;
            finalCrouch = input.ButtonCrouch;
        }

        if (wantAttack || wantAttack2)
        {
            _lastAttackTime = now;
            LastFiredWeapon = ActualEquippedWeapon(bot) ?? ChosenWeapon;
        }

        return Emit(bot, finalMove, finalJump, finalCrouch, wantAttack, wantAttack2, dt);
    }

    /// <summary>
    /// TRAINING / SCENARIO ONLY (Stages 9–12, Finding #2): run enemy selection, combat weapon preemption,
    /// <see cref="BuildLiveNeuralDecision"/>, and freeze ONE authoritative decision BEFORE the observation is
    /// written for the upcoming policy step. The subsequent <see cref="ThinkProduce"/> consumes this exact
    /// frozen decision once so observation offset 41 (<c>AimRequired</c>) and offset 26 (<c>WeaponPermit</c>)
    /// have 0 nonterminal mismatches against the control mode executed.
    /// </summary>
    internal MoveIntent PrepareScenarioDecision(float now)
    {
        Player bot = Bot;
        NeuralBotService svc = Neural
            ?? throw new InvalidOperationException("PrepareScenarioDecision requires an active NeuralBotService");

        svc.RefreshFeatures(now);

        if (bot.ViewAngles != Vector3.Zero)
            Aim.ViewAngles = bot.ViewAngles;

        Aim.AggresSkill = bot.BotAggresSkill;
        Aim.AimSkill = bot.BotAimSkill;
        Aim.OffsetSkill = bot.BotOffsetSkill;
        Aim.MouseSkill = bot.BotMouseSkill;
        Aim.ThinkSkill = bot.BotThinkSkill;
        Nav.MoveSkill = bot.BotMoveSkill;

        // Run authoritative enemy detection & combat weapon preemption ONCE prior to observation build.
        ChooseEnemy(now);

        bool combatWeaponClaim = false;
        if (bot.Enemy is { IsFreed: false } combatTarget && ShouldAttack(bot, combatTarget))
        {
            combatWeaponClaim = ExpertAimOwnershipEnabled || HasClearCombatLine(combatTarget);
            if (combatWeaponClaim && _neuralWeaponCommitUntil > now)
            {
                _neuralWeaponCommitUntil = 0f;
                _chooseWeaponTime = 0f;
            }
        }

        if (now >= _chooseWeaponTime && (combatWeaponClaim || now >= _neuralWeaponCommitUntil))
        {
            _chooseWeaponTime = now + ChooseWeaponIntervalLive;
            ChooseWeapon(bot.Enemy);
        }

        bool jumpHeld = !bot.IsDead && now < _jumpTime + 0.2f;
        FrozenScenarioDecision decision = BuildLiveNeuralDecision(bot, svc, now, jumpHeld);
        if (decision.CombatTracking || decision.Settled)
            decision.Intent.WeaponMovementAllowed = false;

        _frozenScenarioDecision = decision;
        _hasFrozenScenarioDecision = true;
        return decision.Intent;
    }

    private FrozenScenarioDecision BuildLiveNeuralDecision(Player bot, NeuralBotService svc, float now, bool jumpHeld)
    {
        // ---- 2. where combat wants the crosshair, and may it shoot ----
        ReadWeaponSlotTiming(bot, now, out bool fireReady, out bool switchPending);
        bool directedStop = DirectedGoalProvider is not null;
        bool navStop = directedStop || Nav.StopMovingTimeout > now;
        var intent = new MoveIntent
        {
            WeaponMovementAllowed = true,
            HullMins = Nav.Mins,
            HullMaxs = Nav.Maxs,
            EffectiveJumpHeld = jumpHeld,
            WeaponFireReady = fireReady,
            WeaponSwitchPending = switchPending,
            GoalVelocity = Nav.GoalEntity is { IsFreed: false } ge ? ge.Velocity : Vector3.Zero,
            StopAtGoal = navStop,
            ArrivalMode = directedStop ? ArrivalSemantic.Hold
                : (Nav.StopMovingTimeout > now ? ArrivalSemantic.Stop : ArrivalSemantic.PassThrough),
            WeaponCommitActive = now < _neuralWeaponCommitUntil,
        };

        Entity? enemy = bot.Enemy is { IsFreed: false } eCandidate && ShouldAttack(bot, eCandidate)
            ? eCandidate : null;
        bool expertAimOwnership = ExpertAimOwnershipEnabled;
        Aim.UpdateShotVectors(bot.Origin);
        if (now >= _aimTime)
            _aimTime = now + AimInterval;

        Vector3 fireDir = Vector3.Zero;
        float maxDev = 0f;
        bool losClear = false;
        bool combatTracking = false;

        if (enemy is not null)
        {
            Vector3 enemyCenter = (enemy.AbsMin != enemy.AbsMax)
                ? (enemy.AbsMin + enemy.AbsMax) * 0.5f
                : enemy.Origin + enemy.ViewOfs;

            float shotSpeed = CurrentShotSpeed();
            Vector3 lead = Aim.ShotLead(enemyCenter, enemy.Velocity, shotSpeed);
            fireDir = lead - Aim.ShotOrigin;
            bool lobbed = shotSpeed > 0f && CurrentWeaponIsLobbed();
            if (lobbed)
                fireDir = Aim.BallisticArc(lead, shotSpeed, ProjectileGravity());

            maxDev = Aim.MaxFireDeviation(lead, Skill, ChosenWeapon?.BotAimAccurate() ?? true);
            // Execute ComputeDesiredAngles ONCE per think (Wave 7 F4).
            intent.RequiredAimAngles = Aim.ComputeDesiredAngles(fireDir, Skill, now, hasEnemy: true);
            intent.AimRequired = true;
            losClear = lobbed || LineOfFireClear(enemyCenter, enemy);
            intent.AimWeight = losClear ? 1f : 0.35f;

            if (expertAimOwnership)
            {
                combatTracking = true;
                intent.WeaponMovementAllowed = false;
                _neuralWeaponCommitUntil = 0f;
                intent.WeaponCommitActive = false;
            }
            else
            {
                intent.WeaponMovementAllowed = !losClear;
                if (losClear)
                {
                    _neuralWeaponCommitUntil = 0f;
                    intent.WeaponCommitActive = false;
                }
            }
        }
        else
        {
            intent.AimRequired = false;
            intent.AimWeight = 0f;
            intent.WeaponMovementAllowed = DirectedGoalProvider is null
                || Cvars.Bool("bot_directed_weapon_movement");
            if (DirectedGoalProvider is null && ScenarioDestinationProvider is null)
                IdleReload(bot, now);
        }

        if (Vitality(bot) <= WeaponMovementMinHealth)
            intent.WeaponMovementAllowed = false;

        // ---- 2b. live tactical danger perception ----
        SampleLiveDanger(bot, svc.Features, out intent.DangerDir, out intent.DangerUrgency, out intent.DangerTimeToImpact);

        // ---- 3. the destination (live tactician, expert route plan, or scenario provider) ----
        if (ScenarioDestinationProvider is not null)
        {
            bool savedAimRequired = intent.AimRequired;
            Vector3 savedRequiredAim = intent.RequiredAimAngles;
            float savedAimWeight = intent.AimWeight;
            bool savedCombatWeaponDeny = combatTracking || (enemy is not null && losClear)
                || Vitality(bot) <= WeaponMovementMinHealth;

            intent = ScenarioDestinationProvider(intent);

            // Preserve live expert combat aim and combat weapon denials over scenario defaults.
            if (savedAimRequired)
            {
                intent.AimRequired = true;
                intent.RequiredAimAngles = savedRequiredAim;
                intent.AimWeight = savedAimWeight;
            }
            if (savedCombatWeaponDeny)
                intent.WeaponMovementAllowed = false;
        }
        else if (NeuralPlan is { HasCurrent: true } plan)
        {
            RouteLeg curLeg = plan.Current;
            intent.GoalPos = curLeg.GoalPos;
            intent.GoalEntity = curLeg.GoalEntity;
            intent.ArrivalMode = curLeg.Arrival;
            intent.StopAtGoal = curLeg.Arrival != ArrivalSemantic.PassThrough;

            NavDistanceField? route = plan.CurrentField
                ?? (svc.Field is { } fieldForPlan ? RouteFor(fieldForPlan, curLeg.GoalPos, now) : null);
            NavDistanceField? nextRoute = plan.LookaheadNextField;
            intent.Route = route;
            intent.NextRoute = nextRoute;
            intent.RouteAgeSeconds = route is not null ? MathF.Max(0f, now - _routeBuiltTime) : 0f;

            if (intent.StopAtGoal)
            {
                Vector3 toGoal = curLeg.GoalPos - bot.Origin;
                float dGoal = MathF.Sqrt(toGoal.X * toGoal.X + toGoal.Y * toGoal.Y);
                float dzGoal = MathF.Abs(toGoal.Z);
                bool validLocalLos = TrainingEnv.HasLocalStopLos(bot.Origin, curLeg.GoalPos, svc.Field);
                intent.WeaponMovementAllowed = false;
                if (dGoal <= SettleInnerRadius && dzGoal <= SettleMaxVerticalDelta && validLocalLos)
                {
                    intent.Urgency = 0f;
                    intent.ArrivalMode = ArrivalSemantic.Hold;
                }
                else if (dGoal <= 256f && dzGoal <= SettleMaxVerticalDelta && validLocalLos)
                {
                    intent.Urgency = Math.Clamp(dGoal / 192f, 0.2f, 0.75f);
                    intent.ArrivalMode = ArrivalSemantic.Stop;
                }
                else
                {
                    intent.Urgency = ResolveUrgency(enemy);
                    intent.ArrivalMode = ArrivalSemantic.Stop;
                }
            }
            else
            {
                intent.Urgency = ResolveUrgency(enemy);
            }

            PopulateLiveCorridor(bot.Origin, curLeg.GoalPos, route, nextRoute, svc.Field, ref intent);
        }
        else
        {
            bool hasGoal = Nav.HasGoal || directedStop;
            Vector3 goal = Nav.FinalGoal ?? (directedStop ? _directedGoal : bot.Origin);
            intent.GoalPos = goal;
            intent.GoalEntity = Nav.GoalEntity;
            NavDistanceField? route = hasGoal && svc.Field is { } fieldForRoute ? RouteFor(fieldForRoute, goal, now) : null;
            intent.Route = route;
            intent.RouteAgeSeconds = route is not null ? MathF.Max(0f, now - _routeBuiltTime) : 0f;

            if (!hasGoal)
            {
                // Wave 7 §5 fix: goalless bots must hold calm with Urgency=0 and movement weapons off,
                // never firing rockets or bouncing in place at urgency 0.45.
                intent.Urgency = 0f;
                intent.StopAtGoal = true;
                intent.ArrivalMode = ArrivalSemantic.Hold;
                intent.WeaponMovementAllowed = false;
            }
            else if (intent.StopAtGoal)
            {
                Vector3 toGoal = goal - bot.Origin;
                float dGoal = MathF.Sqrt(toGoal.X * toGoal.X + toGoal.Y * toGoal.Y);
                float dzGoal = MathF.Abs(toGoal.Z);
                bool validLocalLos = TrainingEnv.HasLocalStopLos(bot.Origin, goal, svc.Field);
                bool allowDirectedWeap = directedStop && Cvars.Bool("bot_directed_weapon_movement")
                    && !(dGoal <= 256f && dzGoal <= SettleMaxVerticalDelta && validLocalLos);
                if (!allowDirectedWeap)
                    intent.WeaponMovementAllowed = false;

                if (dGoal <= SettleInnerRadius && dzGoal <= SettleMaxVerticalDelta && validLocalLos)
                {
                    intent.Urgency = 0f;
                    intent.ArrivalMode = ArrivalSemantic.Hold;
                }
                else if (dGoal <= 256f && dzGoal <= SettleMaxVerticalDelta && validLocalLos)
                {
                    intent.Urgency = Math.Clamp(dGoal / 192f, 0.2f, 0.75f);
                    intent.ArrivalMode = ArrivalSemantic.Stop;
                }
                else
                {
                    intent.Urgency = directedStop
                        ? Math.Clamp(dGoal / 256f, 0.45f, 0.85f)
                        : ResolveUrgency(enemy);
                    intent.ArrivalMode = ArrivalSemantic.Stop;
                }
            }
            else
            {
                intent.Urgency = ResolveUrgency(enemy);
            }

            PopulateLiveCorridor(bot.Origin, goal, route, nextRoute: null, svc.Field, ref intent);
        }

        bool settled = UpdateSettleGuard(bot, in intent, now);
        return new FrozenScenarioDecision
        {
            Intent = intent,
            Enemy = enemy,
            FireDir = fireDir,
            MaxDev = maxDev,
            LosClear = losClear,
            CombatTracking = combatTracking,
            Settled = settled,
        };
    }

    private void PopulateLiveCorridor(Vector3 origin, Vector3 goal, NavDistanceField? route,
        NavDistanceField? nextRoute, NavField? field, ref MoveIntent intent)
    {
        if (route is not null)
        {
            if (nextRoute is not null)
            {
                route.SampleCompositeCorridorAndRibbon(
                    origin, nextRoute, 320f, NeuralObservation.RouteSpacing,
                    _liveRibbonPoints, _liveRibbonHazards,
                    out intent.CorridorA, out intent.CorridorB, out intent.PrecomputedDistanceHere);
                intent.PrecomputedRibbonPoints = _liveRibbonPoints;
                intent.PrecomputedRibbonHazards = _liveRibbonHazards;
                intent.HasPrecomputedDistanceHere = true;
            }
            else
            {
                intent.CorridorA = route.PointAlongRoute(origin, 320f);
                intent.CorridorB = route.PointAlongRoute(intent.CorridorA, 320f);
            }
        }
        else
        {
            intent.CorridorA = Nav.RouteNode(1, goal);
            intent.CorridorB = Nav.RouteNode(2, intent.CorridorA);
        }

        // Inside the unobstructed local brake region, aim CorridorA/CorridorB directly at exact GoalPos
        // so quantized navfield span centers do not pull a braking/settling bot off-center.
        if (intent.StopAtGoal)
        {
            Vector3 toGoal = goal - origin;
            float horizDist = MathF.Sqrt(toGoal.X * toGoal.X + toGoal.Y * toGoal.Y);
            float dz = MathF.Abs(toGoal.Z);
            if (horizDist <= 256f && dz <= SettleMaxVerticalDelta
                && TrainingEnv.HasLocalStopLos(origin, goal, field))
            {
                intent.CorridorA = goal;
                intent.CorridorB = goal;
            }
        }
    }

    private bool LineOfFireClear(Vector3 enemyCenter, Entity enemy)
    {
        int savedMask = Bot.DpHitContentsMask;
        Bot.DpHitContentsMask = BotAimHitContentsMask;
        TraceResult tr;
        try
        {
            tr = Api.Trace.Trace(Aim.ShotOrigin, Vector3.Zero, Vector3.Zero, enemyCenter, MoveFilter.Normal, Bot);
        }
        finally
        {
            Bot.DpHitContentsMask = savedMask;
        }
        return tr.Fraction >= 1f || ReferenceEquals(tr.Ent, enemy)
               || (tr.Ent is not null && ShouldAttack(Bot, tr.Ent));
    }

    private float ResolveUrgency(Entity? enemy)
    {
        if (Nav.GoalEntity is Player) return 1f;
        if (enemy is not null) return 0.75f;
        if (Nav.RouteLength > 6) return 0.6f;
        return 0.45f;
    }
}

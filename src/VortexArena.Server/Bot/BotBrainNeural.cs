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
            || (st.SwitchWeaponId >= 0 && st.CurrentWeaponId >= 0 && st.SwitchWeaponId != st.CurrentWeaponId);
        fireReady = !switchPending
            && !st.Reloading
            && (st.State == WeaponFireState.Ready || (st.State == WeaponFireState.Clear && bot.ActiveWeaponId >= 0))
            && now >= st.AttackFinished;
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

        // Reached the final destination: clear route and force a fresh strategy rating immediately.
        if ((bot.Origin - finalGoal).LengthSquared() <= 64f * 64f)
        {
            Nav.ClearRoute();
            _strategyForced = true;
            _neuralBestRouteDist = float.MaxValue;
            _neuralNoProgressSince = 0f;
            return;
        }

        if (Nav.StopMovingTimeout > now)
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

            MovementInput ovInput = loco.Think(bot, ovIntent, svc.Field, svc.Features,
                Aim.ViewAngles, now, thinkDt, Nav.MaxSpeed, traceFan: Cvars.Bool("bot_neural_tracefan"));

            bool ovWeaponRequested = false;
            if (ovIntent.WeaponMovementAllowed && loco.RequestedWeapon() is { } ovWanted
                && bot.OwnedWeaponSet.Has(ovWanted))
            {
                ovWeaponRequested = true;
                _neuralWeaponCommitUntil = now + WeaponCommitDuration;
                if (!ReferenceEquals(ovWanted, Inventory.CurrentWeapon(bot)))
                {
                    ChosenWeapon = ovWanted;
                    Inventory.SwitchWeapon(bot, ovWanted);
                }
            }

            Aim.ViewAngles = ovInput.ViewAngles;
            bool ovAttack1 = false, ovAttack2 = false;
            if (ovIntent.WeaponMovementAllowed
                && (NeuralObservation.IsMovementWeapon(Inventory.CurrentWeapon(bot)) || ovWeaponRequested))
            {
                ovAttack1 = ovInput.ButtonAttack1;
                ovAttack2 = ovInput.ButtonAttack2;
            }

            bool ovJump = ovInput.ButtonJump || jumpHeld;
            if (ovInput.ButtonJump)
                _jumpTime = now;
            if (ovAttack1 || ovAttack2)
            {
                _lastAttackTime = now;
                LastFiredWeapon = ChosenWeapon;
            }

            return Emit(bot, ovInput.MoveValues, ovJump, ovInput.ButtonCrouch, ovAttack1, ovAttack2, dt);
        }

        // ---- 1. geodesic no-progress watchdog (live play) ----
        UpdateNeuralGoalProgress(bot, now);

        // ---- 2. where combat wants the crosshair, and may it shoot ----
        ReadWeaponSlotTiming(bot, now, out bool fireReady, out bool switchPending);
        var intent = new MoveIntent
        {
            WeaponMovementAllowed = true,
            HullMins = Nav.Mins,
            HullMaxs = Nav.Maxs,
            EffectiveJumpHeld = jumpHeld,
            WeaponFireReady = fireReady,
            WeaponSwitchPending = switchPending,
            GoalVelocity = Nav.GoalEntity is { IsFreed: false } ge ? ge.Velocity : Vector3.Zero,
            StopAtGoal = DirectedGoalProvider is not null || Nav.StopMovingTimeout > now,
            WeaponCommitActive = now < _neuralWeaponCommitUntil,
        };

        Entity? enemy = bot.Enemy is { IsFreed: false } ? bot.Enemy : null;
        Aim.UpdateShotVectors(bot.Origin);
        if (now >= _aimTime)
            _aimTime = now + AimInterval;

        Vector3 fireDir = Vector3.Zero;
        float maxDev = 0f;
        bool losClear = false;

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
            intent.RequiredAimAngles = Aim.ComputeDesiredAngles(fireDir, Skill, now, hasEnemy: true);
            intent.AimRequired = true;
            losClear = lobbed || LineOfFireClear(enemyCenter, enemy);
            intent.AimWeight = losClear ? 1f : 0.35f;
            intent.WeaponMovementAllowed = !losClear;

            // Combat has a clear shot: drop any movement-weapon commit so ChooseWeapon can reclaim immediately.
            if (losClear)
            {
                _neuralWeaponCommitUntil = 0f;
                intent.WeaponCommitActive = false;
            }
        }
        else
        {
            intent.AimRequired = false;
            intent.AimWeight = 0f;
            intent.WeaponMovementAllowed = DirectedGoalProvider is null
                || Cvars.Bool("bot_directed_weapon_movement");
            if (DirectedGoalProvider is null)
                IdleReload(bot, now);
        }

        if (Vitality(bot) <= WeaponMovementMinHealth)
            intent.WeaponMovementAllowed = false;

        // ---- 2b. live tactical danger perception ----
        SampleLiveDanger(bot, svc.Features, out intent.DangerDir, out intent.DangerUrgency, out intent.DangerTimeToImpact);

        // ---- 3. the destination ----
        Vector3 goal = Nav.FinalGoal ?? bot.Origin;
        intent.GoalPos = goal;
        intent.GoalEntity = Nav.GoalEntity;
        NavDistanceField? route = svc.Field is { } fieldForRoute ? RouteFor(fieldForRoute, goal, now) : null;
        intent.Route = route;
        intent.RouteAgeSeconds = route is not null ? MathF.Max(0f, now - _routeBuiltTime) : 0f;
        if (route is not null)
        {
            intent.CorridorA = route.PointAlongRoute(bot.Origin, 320f);
            intent.CorridorB = route.PointAlongRoute(intent.CorridorA, 320f);
        }
        else
        {
            intent.CorridorA = Nav.RouteNode(1, goal);
            intent.CorridorB = Nav.RouteNode(2, intent.CorridorA);
        }
        intent.Urgency = ResolveUrgency(enemy);

        // ---- 4. run the policy ----
        MovementInput input = loco.Think(bot, intent, svc.Field, svc.Features,
            Aim.ViewAngles, now, thinkDt, Nav.MaxSpeed, traceFan: Cvars.Bool("bot_neural_tracefan"));

        // ---- 5. the policy's weapon request ----
        bool movementWeaponRequested = false;
        if (intent.WeaponMovementAllowed && loco.RequestedWeapon() is { } wanted
            && bot.OwnedWeaponSet.Has(wanted))
        {
            movementWeaponRequested = true;
            _neuralWeaponCommitUntil = now + WeaponCommitDuration;
            if (!ReferenceEquals(wanted, Inventory.CurrentWeapon(bot)))
            {
                ChosenWeapon = wanted;
                Inventory.SwitchWeapon(bot, wanted);
            }
        }

        // ---- 6. adopt the policy's view, then run the deterministic fire gate against it ----
        Aim.ViewAngles = input.ViewAngles;
        bool wantAttack = false, wantAttack2 = false;
        if (enemy is not null)
        {
            Aim.ArmFireTimer(fireDir, bot.Origin, Skill, now, maxDev);
            wantAttack = losClear && Aim.ShouldFire(now);

            if (wantAttack && ChosenWeapon is { } w)
            {
                _botAimState.Random01 = (float)_rng.NextDouble();
                _botAimState.Actor = bot;
                if (w.BotWantsSecondary((enemy.Origin - bot.Origin).Length(), Skill, ref _botAimState))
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
            if (Cvars.Bool("bot_nofire") || Cvars.Bool("_independent_players"))
            {
                wantAttack = false;
                wantAttack2 = false;
            }
            if (ChosenWeapon is { } fw && fw.BotForbidsFire((enemy.Origin - bot.Origin).Length(), Skill))
            {
                wantAttack = false;
                wantAttack2 = false;
            }
        }

        // Guard movement attacks: only pass through policy trigger presses when the currently held weapon
        // is actually one of NeuralObservation.MovementWeapons (or a movement weapon switch was requested),
        // preventing accidental floor-firing of a leftover combat gun (e.g. Vortex) when combat releases permit.
        if (intent.WeaponMovementAllowed
            && (NeuralObservation.IsMovementWeapon(Inventory.CurrentWeapon(bot)) || movementWeaponRequested))
        {
            wantAttack |= input.ButtonAttack1;
            wantAttack2 |= input.ButtonAttack2;
        }

        bool jump = input.ButtonJump || jumpHeld;
        if (input.ButtonJump)
            _jumpTime = now;
        if (wantAttack || wantAttack2)
        {
            _lastAttackTime = now;
            LastFiredWeapon = ChosenWeapon;
        }

        return Emit(bot, input.MoveValues, jump, input.ButtonCrouch, wantAttack, wantAttack2, dt);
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

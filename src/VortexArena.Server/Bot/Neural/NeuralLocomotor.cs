using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Physics;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// The learned locomotor: one bot's instance of the observation buffers, the network scratch, and the
/// goal-direction slew limiter. Consumes a <see cref="MoveIntent"/>, produces a <see cref="MovementInput"/>.
///
/// <para>One of these per bot. The <see cref="PolicyNetwork"/> it evaluates is shared by every bot on the
/// server; only the per-caller state lives here.</para>
/// </summary>
public sealed class NeuralLocomotor
{
    private readonly NeuralObservation _obs = new();
    private readonly float[] _observation;
    private readonly float[] _output;
    private readonly bool[] _weaponReady = new bool[NeuralObservation.MovementWeapons.Length];
    private PolicyNetwork.Scratch _scratch;
    private PolicyNetwork _net;
    private int _observationSize;
    private bool _observationSizeExplicit;
    private TraversalState _traversal;
    internal CourseGenerator.Stage AdvancedStage;
    internal MovementWeaponController MovementWeapons;
    internal MoveIntent WeaponIntent;
    internal BotMovementGrade WeaponGrade;
    internal bool LiveGaze;
    internal bool WeaponGaze;
    internal bool GazeOn => LiveGaze || AdvancedStage != 0 || WeaponGaze || TraversalController.GazeEnabled;
    private bool _lastJumpArcUnsafe;
    private bool _lastWeaponAttackRequested;

    /// <summary>Read-only view of the Wave 15 per-locomotor value-type traversal controller state.</summary>
    public ref readonly TraversalState Traversal => ref _traversal;

    /// <summary>
    /// Optional 5-grade live movement profile (Basic .. Speedrunner) injected by <see cref="BotBrain"/> on
    /// live matches. Null during training and benchmarks.
    /// </summary>
    public BotMovementTuning? LiveMovementTuning { get; set; }

    internal void AdoptMovementWeaponView(Vector3 view)
    {
        _traversal.LastPitch = view.X;
        _traversal.LastYaw = view.Y;
        _traversal.PitchRate = 0;
    }

    /// <summary>True when the safety check vetoed an optional speed hop.</summary>
    public bool LastUnsafeHopCancelled => _traversal.UnsafeHopCancelled;

    // The optional-hop veto runs before the movement controller validates a mandatory launch.
    internal bool CancelFinalJump => LastUnsafeHopCancelled && !MovementWeapons.Claimed;

    /// <summary>True when W22-F3a landing-validated climb-restricted stagnant recovery engaged on the most recent decision.</summary>
    public bool LastClimbRecoveryActive => _traversal.ClimbRecoveryActive;

    /// <summary>When true, excludes F4 pro-strafe wish refinement for this agent (e.g. Stage 12 ArrivalHold).</summary>
    public bool ExcludeProStrafe;

    /// <summary>Mean normalized tick yaw acceleration across the ticks of the most recent decision (for F4 gaze reward).</summary>
    public float TraversalDecisionMeanYawAccelNorm =>
        _traversal.DecisionYawAccelNormCount > 0
            ? _traversal.DecisionYawAccelNormSum / _traversal.DecisionYawAccelNormCount
            : 0f;

    /// <summary>Mark that a guarded recenter overrode the tick-0 movement command so repeat ticks preserve it.</summary>
    internal void MarkRecenterOverride()
    {
        _traversal.AllowRepeatProjection = false;
        _traversal.ProStrafeDecisionEligible = false;
        _traversal.StrafeOffset = 0f;
        _traversal.StrafeSide = 0;
        _traversal.SideTicks = 0;
    }

    /// <summary>The slewed goal position the policy actually sees. See <see cref="SlewGoal"/>.</summary>
    private Vector3 _smoothedGoal;
    private bool _goalPrimed;

    /// <summary>The last ownership-masked action emitted by the locomotor.</summary>
    public NeuralAction LastAction { get; private set; } = NeuralAction.Neutral;

    /// <summary>
    /// The raw policy action decoded BEFORE expert camera/weapon ownership masking or settle-guard overrides.
    /// Used by diagnostics, smoothness telemetry, and deterministic ownership tests (Wave 7 C1/M1-M3).
    /// </summary>
    public NeuralAction RawRequestedAction { get; private set; } = NeuralAction.Neutral;

    /// <summary>Total number of <see cref="Think"/> invocations performed by this locomotor (for cadence verification).</summary>
    public long ThinkCount { get; private set; }

    /// <summary>True when Wave 11 R4 immediate grounded braking engaged on the most recent <see cref="Think"/>.</summary>
    public bool LastEarlyBrakeActive { get; private set; }

    /// <summary>True when Wave 11 R4 immediate grounded braking neutralized a non-neutral move or jump on the most recent <see cref="Think"/>.</summary>
    public bool LastEarlyBrakeSuppressed { get; private set; }

    /// <summary>Cumulative thinks where Wave 11 R4 immediate grounded braking was active (strictly gated on SettleGuardEnabled).</summary>
    public long EarlyBrakeThinks { get; private set; }

    /// <summary>Cumulative thinks where Wave 11 R4 immediate grounded braking suppressed non-neutral move or jump.</summary>
    public long EarlyBrakeSuppressions { get; private set; }

    /// <summary>The goal-frame forward used for the last decision, needed to project the wishmove.</summary>
    private Vector3 _lastFrame = Vector3.UnitX;

    /// <summary>The goal-frame forward locked by <see cref="BuildObservationOnly"/> for deferred action decoding.</summary>
    private Vector3 _deferredFrame = Vector3.UnitX;
    private bool _hasDeferredFrame;

    /// <summary>Reference frame used to project the most recently decoded action.</summary>
    public Vector3 LastFrame => _lastFrame;

    /// <summary>Reference frame that built the most recent observation.</summary>
    public Vector3 LastObservationFrame => _hasDeferredFrame ? _deferredFrame : _lastFrame;

    /// <summary>
    /// TRAINING ONLY. When true, <see cref="Think"/> still builds the observation but takes its action from
    /// <see cref="PendingExternalAction"/> instead of evaluating the network.
    ///
    /// <para>This is how the trainer keeps the policy in Python: the environment runs the real observation
    /// builder, the real physics and the real weapon pipeline, and the sampling happens on the other side of
    /// the socket. Running the network here as well would mean keeping two copies of the weights in step
    /// mid-run, which is the classic way to train against a policy that is not the one you ship.</para>
    /// </summary>
    public bool UseExternalAction;

    /// <summary>The action to use this think when <see cref="UseExternalAction"/> is set.</summary>
    public NeuralAction PendingExternalAction;

    /// <summary>
    /// TRAINING ONLY, and only with <see cref="UseExternalAction"/>: skip the observation build inside the
    /// think and let the environment build it once, after the physics for the step has run.
    ///
    /// <para><b>Why this exists.</b> Without it the think rebuilds the observation and applies the pending
    /// action in the same call, so the action the trainer chose from the observation returned at the END of
    /// step N is applied against a freshly built observation at the START of step N+1 — a one-think lag that
    /// the live server does not have, because there the observation and the action come from the same
    /// forward pass. Measured on one network, one seed, stage 3: <b>41.2% arrivals evaluated in-locomotor,
    /// 9.3% through the lagged path</b>. Training through the worse of the two teaches the policy to
    /// compensate for a delay that will not be there, and stage 3 is jump timing, where 55 ms is the whole
    /// problem.</para>
    /// </summary>
    public bool DeferObservationBuild;

    /// <summary>
    /// The observation built by the most recent <see cref="Think"/> or <see cref="BuildObservationOnly"/>
    /// (sliced to <see cref="ObservationSize"/>: 322, 576, or 608).
    /// </summary>
    public ReadOnlySpan<float> LastObservation => _observation.AsSpan(0, _observationSize);

    /// <summary>Active observation width built by this locomotor (322, 576, or 608).</summary>
    public int ObservationSize => _observationSize;

    /// <summary>Live GRU hidden state for recurrent v2 policies (empty for v1 feed-forward policies).</summary>
    public ReadOnlySpan<float> HiddenState => _scratch.HiddenState;

    public NeuralLocomotor(PolicyNetwork net)
    {
        _net = net;
        _observation = new float[NeuralObservation.Size];
        _output = new float[ActionSpace.Size];
        _scratch = new PolicyNetwork.Scratch(net);
        _observationSize = NeuralLayoutDescriptor.IsSupportedInputSize(net.InputSize)
            ? net.InputSize
            : NeuralObservation.Size;
    }

    /// <summary>
    /// Explicitly configure the active observation width built by this locomotor (322, 576, or 608).
    /// Must be at least <c>_net.InputSize</c> when running in-locomotor inference.
    /// </summary>
    public void SetObservationSize(int obsSize)
    {
        if (!NeuralLayoutDescriptor.IsSupportedInputSize(obsSize))
            throw new ArgumentOutOfRangeException(
                nameof(obsSize), obsSize,
                $"Unsupported observation size {obsSize}; expected {NeuralObservation.LegacySize}, {NeuralObservation.V2Size}, or {NeuralObservation.Size}.");
        _observationSize = obsSize;
        _observationSizeExplicit = true;
    }

    /// <summary>Swap in a newly loaded network (a <c>bot_neural_weights</c> change mid-match).</summary>
    public void SetNetwork(PolicyNetwork net)
    {
        _net = net;
        _scratch = new PolicyNetwork.Scratch(net);
        if (!_observationSizeExplicit)
        {
            _observationSize = NeuralLayoutDescriptor.IsSupportedInputSize(net.InputSize)
                ? net.InputSize
                : NeuralObservation.Size;
        }
        else if (net.InputSize > _observationSize && NeuralLayoutDescriptor.IsSupportedInputSize(net.InputSize))
        {
            _observationSize = net.InputSize;
        }
    }

    /// <summary>
    /// Build the observation for the current state without producing an action. The training environment
    /// calls this once per step, after the physics, so the observation it returns is exactly the state the
    /// next action will be applied to. When <paramref name="dt"/> &gt; 0, advances <see cref="SlewGoal"/>
    /// identically to <see cref="Think"/> and caches the resulting reference frame so the subsequent deferred
    /// <see cref="Think"/> decodes the external action against the EXACT frame that built this observation.
    /// See <see cref="DeferObservationBuild"/>.
    /// </summary>
    public void BuildObservationOnly(Player bot, in MoveIntent intent, NavField? field, MapFeatures? features,
        Vector3 currentView, float now, bool traceFan, float dt = 0f)
    {
        Vector3 goal;
        if (dt > 0f)
        {
            goal = SlewGoal(intent.GoalPos, dt);
        }
        else if (!_goalPrimed)
        {
            _smoothedGoal = intent.GoalPos;
            _goalPrimed = true;
            goal = intent.GoalPos;
        }
        else
        {
            goal = _smoothedGoal;
        }

        MoveIntent seen = intent;
        seen.GoalPos = goal;
        _deferredFrame = ResolveFrame(bot, goal, currentView, intent.CorridorA);
        _hasDeferredFrame = true;
        _obs.Build(bot, seen, field, features, currentView, now, traceFan, _observation.AsSpan(0, _observationSize));
    }

    /// <summary>Clear the per-bot observation history and recurrent GRU hidden state on spawn, death, or new episode.</summary>
    public void Reset(Player bot, float now)
    {
        _obs.Reset(bot.Velocity, bot.OnGround, now);
        _scratch.Reset();
        _goalPrimed = false;
        _hasDeferredFrame = false;
        _lastFrame = Vector3.UnitX;
        _deferredFrame = Vector3.UnitX;
        LastAction = NeuralAction.Neutral;
        RawRequestedAction = NeuralAction.Neutral;
        LastEarlyBrakeActive = false;
        LastEarlyBrakeSuppressed = false;
        _lastJumpArcUnsafe = false;
        _lastWeaponAttackRequested = false;
        TraversalController.Reset(ref _traversal, bot);
        MovementWeapons = default;
        WeaponIntent = default;
        WeaponGrade = default;
        WeaponGaze = false;
    }

    /// <summary>Adopt an externally replaced destination immediately instead of slewing from the stale one.</summary>
    public void SnapGoal(Vector3 goal)
    {
        _smoothedGoal = goal;
        _goalPrimed = true;
        _hasDeferredFrame = false;
    }

    /// <summary>
    /// How fast the goal the policy sees may chase the goal the strategist picked, in qu/s. The strategist
    /// re-rates on a 5.5 to 7 second clock and a re-rate can swing the target across the map; without a
    /// limiter the whole observation's goal section steps discontinuously and the bot visibly flinches.
    ///
    /// <para>This is only half the smoothing. The other half, and the one that actually produces smooth
    /// motion, is the jerk penalty in the reward plus feeding the previous action back in as an input. Input
    /// smoothing alone yields a policy that snaps as soon as the smoothed signal arrives.</para>
    /// </summary>
    public const float GoalSlewRate = 2600f;

    /// <summary>
    /// Express the shared observation/action frame along the corridor look-ahead rather than at the final
    /// target. Changes what every action index MEANS, so it is fixed for a policy's lifetime: flipping it
    /// under a policy trained the other way scrambles that policy rather than degrading it.
    ///
    /// <para>A property rather than a <c>static readonly</c>, and that is not a style choice. A static
    /// initialiser latches on first touch of this type, which happens before anything has had a chance to
    /// set the cvar -- and <see cref="Cvars.Set"/> is itself a silent no-op until <c>Api.Services</c>
    /// exists. Latched, this read the fallback forever: an A/B across it compared a configuration against
    /// itself and looked exactly like a cleanly rejected hypothesis.</para>
    /// </summary>
    public static bool UseCorridorFrame => Cvars.FloatOr("bot_neural_corridor_frame", 0f) != 0f;

    /// <summary>
    /// Run one think. <paramref name="dt"/> is the time since the previous think (not the tick length), so
    /// the slew limiter and the view delta scale correctly under the skill-varying think throttle.
    /// When <paramref name="finalViewOverride"/> is supplied (Wave 7 F4/F5: expert combat tracking or settled
    /// hold), neural view deltas are masked to zero and wishmove is projected into that final view yaw.
    /// </summary>
    public MovementInput Think(Player bot, in MoveIntent intent, NavField? field, MapFeatures? features,
        Vector3 currentView, float now, float dt, float maxSpeed, bool traceFan = true,
        Vector3? finalViewOverride = null, float tickDt = 0f,
        bool isCombatTracking = false, bool isSettledHold = false, bool recenterActive = false,
        bool jumpHeld = false)
    {
        if (DeferObservationBuild && _hasDeferredFrame)
        {
            // Decode the external action against the EXACT reference frame that built the deferred
            // observation at the step boundary (eliminating post-observation goal-slew mismatch).
            _lastFrame = _deferredFrame;
            _hasDeferredFrame = false;
        }
        else
        {
            Vector3 goal = SlewGoal(intent.GoalPos, dt);

            MoveIntent seen = intent;
            seen.GoalPos = goal;

            // The frame everything is expressed in, recomputed here so the action projection at the end uses
            // exactly the frame the observation was built in.
            _lastFrame = ResolveFrame(bot, goal, currentView, intent.CorridorA);

            // The environment builds the observation itself when it is driving the step boundary; see
            // DeferObservationBuild.
            if (!DeferObservationBuild)
            {
                int buildLen = Math.Max(_observationSize, _net.InputSize);
                if (buildLen > _observation.Length) buildLen = _observation.Length;
                _obs.Build(bot, seen, field, features, currentView, now, traceFan, _observation.AsSpan(0, buildLen));
            }
        }

        NeuralAction rawAction;
        if (UseExternalAction)
        {
            rawAction = PendingExternalAction;
        }
        else
        {
            _net.Evaluate(_observation.AsSpan(0, _net.InputSize), _scratch, _output);
            if (!DeferObservationBuild)
            {
                for (int i = 0; i < _weaponReady.Length; i++)
                    _weaponReady[i] = _observation[NeuralObservation.OffWeapon + 8 + i] > 0.5f;
            }
            else
            {
                for (int i = 0; i < _weaponReady.Length; i++)
                    _weaponReady[i] = NeuralObservation.MovementWeaponReady(bot, i);
            }
            // Capture raw policy decode before ownership masking for telemetry/diagnostics.
            rawAction = ActionSpace.Decode(_output, weaponAllowed: true, _weaponReady);
        }

        RawRequestedAction = rawAction;

        // Apply hard ownership masks (Wave 7 F4/F10):
        // - When WeaponMovementAllowed is false (combat tracking, low vitality, settled hold), mask attacks and weapon select.
        // - When expert or guard owns the camera (finalViewOverride.HasValue), neutralize neural yaw/pitch deltas.
        NeuralAction action = rawAction;
        if (!intent.WeaponMovementAllowed)
        {
            action.Attack1 = false;
            action.Attack2 = false;
            action.WeaponSelect = -1;
        }
        if (finalViewOverride.HasValue)
        {
            action.YawDelta = 0f;
            action.PitchDelta = 0f;
        }

        // Wave 11 R4: immediate grounded braking inside the valid inner stop zone (strictly gated on
        // BotBrain.SettleGuardEnabled so RAW guard=0 stays 100% unassisted). Preserves RawRequestedAction,
        // neutralizes wishmove & jump BEFORE LastAction and _obs.NoteAction, and retains the 0.2 s stability
        // requirement for the full settle latch.
        bool earlyBrakeActive = BotBrain.SettleGuardEnabled
            && intent.StopAtGoal
            && bot.OnGround
            && intent.DangerUrgency <= 0.25f
            && MathF.Abs(bot.Origin.Z - intent.GoalPos.Z) <= 48f
            && Vector2.Distance(
                new(bot.Origin.X, bot.Origin.Y),
                new(intent.GoalPos.X, intent.GoalPos.Y)) <= 32f
            && TrainingEnv.HasLocalStopLos(bot.Origin, intent.GoalPos, field);

        LastEarlyBrakeActive = earlyBrakeActive;
        LastEarlyBrakeSuppressed = false;
        if (earlyBrakeActive)
        {
            EarlyBrakeThinks++;
            if (action.MoveForward != 0f || action.MoveRight != 0f || action.Jump)
            {
                LastEarlyBrakeSuppressed = true;
                EarlyBrakeSuppressions++;
            }
            action.MoveForward = 0f;
            action.MoveRight = 0f;
            action.Jump = false;
        }

        ThinkCount++;
        LastAction = action;
        _obs.NoteAction(action);
        float jumpArcScore = _observationSize >= NeuralObservation.Size
            ? _observation[NeuralObservation.OffLanding + 12]
            : 1f;
        _lastJumpArcUnsafe = jumpArcScore <= -0.5f;
        _lastWeaponAttackRequested = action.Attack1 || action.Attack2;

        // Resolve FINAL view angles BEFORE projecting wishmove (Wave 7 F5).
        Vector3 view;
        if (finalViewOverride is Vector3 expertView)
        {
            view = new Vector3(Math.Clamp(expertView.X, -90f, 90f), expertView.Y, 0f);
            view.Y -= MathF.Floor(view.Y / 360f) * 360f;
        }
        else
        {
            view = currentView;
            view.Y += action.YawDelta;
            view.X = Math.Clamp(view.X + action.PitchDelta, -90f, 90f);
            view.Z = 0f;
            view.Y -= MathF.Floor(view.Y / 360f) * 360f;
        }

        Vector3 move = ActionSpace.ToMoveValues(action, _lastFrame, view.Y, maxSpeed);

        // Wave 15 F3/F4: shared tick-rate traversal gaze & bounded pro-strafejump execution.
        // Training stays on its original path with all three controls off. Guarded live bots opt in directly.
        bool buttonJump = action.Jump;
        bool gazeOn = GazeOn;
        bool strafeOn = LiveMovementTuning is BotMovementTuning mtThink
            ? (mtThink.EnableProStrafe || TraversalController.ProStrafeEnabled)
            : TraversalController.ProStrafeEnabled;
        bool shadowOn = TraversalController.ShadowEnabled;
        if (gazeOn || strafeOn || shadowOn || LiveMovementTuning.HasValue)
        {
            TraversalController.BeginDecision(
                ref _traversal,
                bot,
                in intent,
                in action,
                _lastFrame,
                currentView,
                field,
                now,
                maxSpeed,
                hasFinalViewOverride: finalViewOverride.HasValue,
                isCombatTracking: isCombatTracking,
                isSettledHold: isSettledHold,
                earlyBrakeActive: earlyBrakeActive,
                recenterActive: recenterActive,
                excludeProStrafe: ExcludeProStrafe,
                features: features,
                jumpArcScore: jumpArcScore,
                forwardClearance: _observationSize >= NeuralObservation.Size
                    ? _observation[NeuralObservation.OffLanding + 26] : 0f,
                continueScore: _observationSize >= NeuralObservation.Size
                    ? _observation[NeuralObservation.OffLanding] : 0f,
                movementTuning: LiveMovementTuning);

            float effTickDt = tickDt > 0f ? tickDt : dt;
            bool traversalOwnsView = _traversal.OwnerMode is not (TraversalOwnerMode.ExpertCombat or TraversalOwnerMode.Inactive);
            bool preserveMasked = (finalViewOverride.HasValue && !intent.SmoothAimConstraint)
                || earlyBrakeActive || recenterActive;

            if (gazeOn && traversalOwnsView)
            {
                // Integrate from currentView (never adding legacy raw YawDelta/PitchDelta on top).
                view = new Vector3(
                    Math.Clamp(commonSignedPitch(currentView.X), -90f, 90f),
                    TraversalController.WrapAngle360(currentView.Y),
                    0f);
            }

            bool effectiveJump = action.Jump || jumpHeld;
            TraversalController.AdvanceTick(
                ref _traversal,
                bot,
                field,
                effTickDt,
                now,
                maxSpeed,
                gazeEnabled: gazeOn,
                proStrafeEnabled: strafeOn,
                shadowEnabled: shadowOn,
                preserveMaskedMove: preserveMasked,
                ref view,
                ref move,
                ref effectiveJump,
                features: features,
                movementTuning: LiveMovementTuning,
                weaponPitchLimit: MovementWeapons.PitchLimit);

            if (!_traversal.UnsafeHopCancelled
                && ShouldVetoHighSpeedMovementWeaponHop(
                    bot, field, features, strafeOn, effectiveJump, preserveMasked, _lastWeaponAttackRequested))
            {
                _traversal.UnsafeHopCancelled = true;
                effectiveJump = false;
            }

            if (_traversal.UnsafeHopCancelled)
                buttonJump = false;
            else if (LiveMovementTuning.HasValue)
                buttonJump = effectiveJump;
            else if (strafeOn && !preserveMasked && effectiveJump && bot.OnGround
                && (_traversal.ChainHop || (_traversal.ClimbRecoveryActive && _traversal.ClimbRecoveryJump)))
                buttonJump = true;
        }
        else
        {
            _traversal.UnsafeHopCancelled = false;
        }

        return new MovementInput
        {
            ViewAngles = view,
            MoveValues = move,
            FrameTime = dt,
            ButtonJump = buttonJump,
            ButtonCrouch = action.Crouch,
            ButtonAttack1 = action.Attack1,
            ButtonAttack2 = action.Attack2,
        };
    }

    private static float commonSignedPitch(float pitch) => QMath.NormalizeSignedAngle(pitch);

    /// <summary>
    /// Wave 20 W20-F2 + Wave 22 W22-F3b: unified cached-channel (<c>obs[588] &lt;= -0.5f</c>) unsafe optional-hop
    /// veto under <see cref="TraversalOwnerMode.MovementWeapon"/> camera ownership for horizontal speeds strictly
    /// above <see cref="TraversalController.MovementWeaponHopVetoMinSpeed"/> (default 320 qu/s).
    /// At ALL speeds above the threshold (including &gt; 560 qu/s), strictly honors <c>!RouteRequiresJumpOrTransit</c>,
    /// <c>!RouteRequiresGapJump</c>, <c>!RouteRequiresImminentClimb</c>,
    /// <see cref="TraversalState.ImmediateEdgesOrdinaryWalkOrRamp"/>, <c>!ValidatedWeaponGapActive</c>,
    /// <c>!Attack1</c>/<c>!Attack2</c>, <c>!ExcludedProStrafe</c>, and non-validated-transit checks.
    /// Zero extra raycasts and zero heap allocations.
    /// </summary>
    private bool ShouldVetoHighSpeedMovementWeaponHop(
        Player bot,
        NavField? field,
        MapFeatures? features,
        bool strafeOn,
        bool buttonJump,
        bool preserveMaskedMove,
        bool attackRequested)
    {
        if (!strafeOn || !buttonJump || preserveMaskedMove || attackRequested)
            return false;
        if (_traversal.ExcludedProStrafe)
            return false;
        if (_traversal.OwnerMode != TraversalOwnerMode.MovementWeapon)
            return false;
        if (_traversal.ValidatedWeaponGapActive)
            return false;
        if (bot.IsDead || bot.Health <= 0f || !bot.OnGround || bot.WaterLevel != 0
            || bot.LadderEntity is not null || bot.UsingJetpack || bot.JumpPadCount != 0)
            return false;
        if (!_lastJumpArcUnsafe)
            return false;
        float minSpeed = TraversalController.MovementWeaponHopVetoMinSpeed;
        float vx = bot.Velocity.X, vy = bot.Velocity.Y;
        float speedSq = vx * vx + vy * vy;
        if (speedSq <= minSpeed * minSpeed)
            return false;
        if (_traversal.RouteRequiresJumpOrTransit
            || _traversal.RouteRequiresGapJump
            || _traversal.RouteRequiresImminentClimb
            || !_traversal.ImmediateEdgesOrdinaryWalkOrRamp)
            return false;
        if (features is not null && field is not null
            && NavDistanceField.IsInsideValidatedTransit(field, bot.Origin, features))
            return false;
        return true;
    }

    /// <summary>
    /// Wave 15 F3/F4 + Wave 18 W18-C + Wave 20 W20-F2 repeat-tick update (ticks 1..3 of a 4-tick neural step):
    /// integrates camera motion, projects authorized/refined wishmove, and enforces unsafe optional hop
    /// cancellation on every simulation tick without re-running the neural network.
    /// </summary>
    public void AdvanceRepeatTick(Player bot, NavField? field, float tickDt, float now, float maxSpeed,
        bool preserveMaskedMove, ref MovementInput repeat, MapFeatures? features = null)
    {
        Vector3 view = repeat.ViewAngles;
        Vector3 move = repeat.MoveValues;
        bool buttonJump = repeat.ButtonJump;
        bool strafeOn = LiveMovementTuning is BotMovementTuning mtRep
            ? (mtRep.EnableProStrafe || TraversalController.ProStrafeEnabled)
            : TraversalController.ProStrafeEnabled;
        TraversalController.AdvanceTick(
            ref _traversal,
            bot,
            field,
            tickDt,
            now,
            maxSpeed,
            gazeEnabled: GazeOn,
            proStrafeEnabled: strafeOn,
            shadowEnabled: TraversalController.ShadowEnabled,
            preserveMaskedMove: preserveMaskedMove,
            ref view,
            ref move,
            ref buttonJump,
            features: features,
            movementTuning: LiveMovementTuning,
            weaponPitchLimit: MovementWeapons.PitchLimit);
        if (!_traversal.UnsafeHopCancelled
            && ShouldVetoHighSpeedMovementWeaponHop(
                bot, field, features, strafeOn, buttonJump, preserveMaskedMove,
                _lastWeaponAttackRequested || repeat.ButtonAttack1 || repeat.ButtonAttack2))
        {
            _traversal.UnsafeHopCancelled = true;
            buttonJump = false;
        }
        repeat.ViewAngles = view;
        repeat.MoveValues = move;
        repeat.ButtonJump = buttonJump;
    }

    /// <summary>
    /// Reproject <see cref="LastAction"/>'s goal-frame wishmove into a refreshed view yaw (Wave 7 F7:
    /// preserves movement continuity when incoming damage shakes <c>bot.ViewAngles</c> on a throttled tick).
    /// </summary>
    public Vector3 ProjectLastActionMove(float viewYaw, float maxSpeed)
        => ActionSpace.ToMoveValues(LastAction, _lastFrame, viewYaw, maxSpeed);

    /// <summary>
    /// The weapon the policy asked to hold this think, or null for "keep the current one". The caller
    /// performs the switch, because inventory changes belong to the brain rather than the locomotor.
    /// </summary>
    public Weapon? RequestedWeapon() => NeuralObservation.MovementWeaponAt(LastAction.WeaponSelect);

    /// <summary>
    /// Move the observed goal toward the real one at a bounded rate. A goal further than one slew step away
    /// is approached; a nearby one is adopted outright.
    /// </summary>
    private Vector3 SlewGoal(Vector3 target, float dt)
    {
        if (!_goalPrimed) { _smoothedGoal = target; _goalPrimed = true; return target; }
        Vector3 delta = target - _smoothedGoal;
        float dist = delta.Length();
        float step = GoalSlewRate * MathF.Max(dt, 1e-3f);
        _smoothedGoal = dist <= step ? target : _smoothedGoal + delta * (step / dist);
        return _smoothedGoal;
    }

    /// <summary>
    /// The horizontal frame the observation and action share: toward the goal, falling back to the velocity
    /// and then to the view when the bot is stationary and goalless.
    ///
    /// <para>When <c>bot_neural_corridor_frame</c> is set, the frame points along the corridor look-ahead
    /// instead of at the final target. The two agree in open space and diverge at every corner, which is
    /// exactly where a real arena route differs from a generated one -- see the note on
    /// <paramref name="corridor"/>.</para>
    /// </summary>
    /// <param name="corridor">
    /// The corridor look-ahead, walked from the distance field, or a zero vector when there is none.
    ///
    /// <para>Why this is a candidate frame at all: the action's "forward" is whatever direction the frame
    /// names, so the frame decides what the policy's most-used action MEANS. Pointed at the final target it
    /// means "toward the target through whatever wall is in the way", and the policy has to learn to convert
    /// the route direction into target-relative coordinates -- a rotation that changes at every corner.
    /// Pointed along the corridor it means "the way to go", and that conversion disappears.</para>
    /// </param>
    private static Vector3 ResolveFrame(Player bot, Vector3 goal, Vector3 view, Vector3 corridor)
    {
        if (UseCorridorFrame)
        {
            Vector3 c = corridor - bot.Origin;
            c.Z = 0f;
            if (c.LengthSquared() >= 64f) return QMath.Normalize(c);
        }

        Vector3 f = goal - bot.Origin;
        f.Z = 0f;
        if (f.LengthSquared() >= 1f) return QMath.Normalize(f);

        f = new Vector3(bot.Velocity.X, bot.Velocity.Y, 0f);
        if (f.LengthSquared() >= 1f) return QMath.Normalize(f);

        QMath.AngleVectors(view, out Vector3 fwd, out _, out _);
        f = new Vector3(fwd.X, fwd.Y, 0f);
        return f.LengthSquared() >= 1e-6f ? QMath.Normalize(f) : Vector3.UnitX;
    }
}

using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Math;
using VortexArena.Common.Services;

namespace VortexArena.Server.Bot;

/// <summary>
/// Per-bot aiming state + logic — the C# port of server/bot/default/aim.qc (bot_aimdir, bot_shotlead,
/// the fire-decision half of bot_aim) and the relevant fields from havocbot.qh.
///
/// The model: each frame the brain hands <see cref="AimAt"/> a desired aim *direction* (already
/// lead-compensated via <see cref="ShotLead"/>). The aimer turns the current view angles toward it,
/// rate-limited and error-injected by skill, mutating <see cref="ViewAngles"/> in place. A separate
/// <see cref="ShouldFire"/> gate decides whether the bot may pull the trigger this frame, mirroring QC's
/// <c>bot_firetimer</c> + max-fire-deviation cone.
///
/// One instance per bot, owned by <see cref="BotBrain"/>. Holds the higher-order aim filters
/// (bot_*_order_aimfilter) that smooth/anticipate target motion the way the QC bot does.
/// </summary>
public sealed class BotAim
{
    // ---- tuning defaults (QC autocvar_bot_ai_aimskill_*, defaults from xonotic-server.cfg) ----
    // These are the FALLBACKS only; the live values are read each AimAt frame from the
    // bot_ai_aimskill_* cvars (QC reads autocvar_* every frame), so server-side aim retuning
    // via those cvars takes effect. Defaults below match stock xonotic-server.cfg.
    private const float OffsetDefault = 1.8f;      // bot_ai_aimskill_offset — magnitude of injected aim error
    private const float ThinkDefault = 1f;         // bot_ai_aimskill_think — aiming velocity (<1 = slower)
    private const float MouseDefault = 1f;         // bot_ai_aimskill_mouse — how much of the filters apply
    private const float FixedRateDefault = 15f;    // bot_ai_aimskill_fixedrate — distance-scaled turn rate
    private const float BlendRateDefault = 2f;     // bot_ai_aimskill_blendrate — floor turn rate
    private const float Mix1Default = 0.01f, Mix2Default = 0.075f, Mix3Default = 0.01f, Mix4Default = 0.0375f, Mix5Default = 0.01f;
    private const float Filt1Default = 0.2f, Filt2Default = 0.2f, Filt3Default = 0.1f, Filt4Default = 0.2f, Filt5Default = 0.25f;

    private struct AimCvarCache
    {
        public ICvarService? Store;
        public int Version;
        public float Offset, Think, Mouse, FixedRate, BlendRate;
        public float Mix1, Mix2, Mix3, Mix4, Mix5;
        public float Filt1, Filt2, Filt3, Filt4, Filt5;
        public bool FireTolerance;
    }

    [ThreadStatic] private static AimCvarCache t_cvarCache;

    private static AimCvarCache ReadAimCvars()
    {
        ICvarService? cv = Api.Services?.Cvars;
        if (cv is null)
        {
            return new AimCvarCache
            {
                Offset = OffsetDefault,
                Think = ThinkDefault,
                Mouse = MouseDefault,
                FixedRate = FixedRateDefault,
                BlendRate = BlendRateDefault,
                Mix1 = Mix1Default,
                Mix2 = Mix2Default,
                Mix3 = Mix3Default,
                Mix4 = Mix4Default,
                Mix5 = Mix5Default,
                Filt1 = Filt1Default,
                Filt2 = Filt2Default,
                Filt3 = Filt3Default,
                Filt4 = Filt4Default,
                Filt5 = Filt5Default,
                FireTolerance = true,
            };
        }
        int ver = cv.ChangeVersion;
        if (ver != 0 && ReferenceEquals(t_cvarCache.Store, cv) && t_cvarCache.Version == ver)
            return t_cvarCache;

        var c = new AimCvarCache
        {
            Store = cv,
            Version = ver,
            Offset = Cvars.FloatOr("bot_ai_aimskill_offset", OffsetDefault),
            Think = Cvars.FloatOr("bot_ai_aimskill_think", ThinkDefault),
            Mouse = Cvars.FloatOr("bot_ai_aimskill_mouse", MouseDefault),
            FixedRate = Cvars.FloatOr("bot_ai_aimskill_fixedrate", FixedRateDefault),
            BlendRate = Cvars.FloatOr("bot_ai_aimskill_blendrate", BlendRateDefault),
            Mix1 = Cvars.FloatOr("bot_ai_aimskill_order_mix_1st", Mix1Default),
            Mix2 = Cvars.FloatOr("bot_ai_aimskill_order_mix_2nd", Mix2Default),
            Mix3 = Cvars.FloatOr("bot_ai_aimskill_order_mix_3th", Mix3Default),
            Mix4 = Cvars.FloatOr("bot_ai_aimskill_order_mix_4th", Mix4Default),
            Mix5 = Cvars.FloatOr("bot_ai_aimskill_order_mix_5th", Mix5Default),
            Filt1 = Cvars.FloatOr("bot_ai_aimskill_order_filter_1st", Filt1Default),
            Filt2 = Cvars.FloatOr("bot_ai_aimskill_order_filter_2nd", Filt2Default),
            Filt3 = Cvars.FloatOr("bot_ai_aimskill_order_filter_3th", Filt3Default),
            Filt4 = Cvars.FloatOr("bot_ai_aimskill_order_filter_4th", Filt4Default),
            Filt5 = Cvars.FloatOr("bot_ai_aimskill_order_filter_5th", Filt5Default),
            FireTolerance = Cvars.Bool("bot_ai_aimskill_firetolerance"),
        };
        if (ver != 0)
            t_cvarCache = c;
        return c;
    }

    /// <summary>
    /// QC bot_ai_aimskill_firetolerance: gate fire on the deviation cone (vs a flat 0.2s timer).
    /// Live value is read from the bot_ai_aimskill_firetolerance cvar each frame (default on = true);
    /// set this field to force a value when running headless without the cvar service.
    /// </summary>
    public bool FireTolerance = true;

    /// <summary>QC SUPERBOT (skill &gt; 100): perfect, instant, error-free aim.</summary>
    public const float SuperbotSkill = 100f;

    /// <summary>
    /// QC <c>.bot_aggresskill</c> (server/bot/default/bot.qc:282): the per-bot aggression modifier the brain
    /// stamps each think. Added to <c>skill</c> in the fire decision (aim.qc:325-328) so an aggressive bot fires
    /// more eagerly at long range and recovers faster between shots. Default 0 (stock READSKILL reward 0).
    /// </summary>
    public float AggresSkill;

    /// <summary>
    /// QC <c>.bot_aimskill</c> (server/bot/default/bot.qc:285): the per-bot aiming modifier the brain stamps
    /// each think. Added to <c>skill</c> in the max-fire-deviation formula (aim.qc:372) so a higher-aim bot
    /// requires a tighter aim before shooting. Default 0 (stock READSKILL reward 0).
    /// </summary>
    public float AimSkill;

    /// <summary>QC <c>.bot_offsetskill</c> (aim.qc:197): scales the injected aim error for this bot.</summary>
    public float OffsetSkill;

    /// <summary>QC <c>.bot_mouseskill</c> (aim.qc:294): scales this bot's view turn rate.</summary>
    public float MouseSkill;

    /// <summary>QC <c>.bot_thinkskill</c> (aim.qc:263-264): shifts this bot's aim-think (mouse commit) clock.</summary>
    public float ThinkSkill;

    /// <summary>
    /// Current view angles in degrees (pitch X, yaw Y, roll Z) — QC <c>.v_angle</c>. The brain copies this
    /// into the per-frame MovementInput.ViewAngles. Pitch uses Quake convention (down-positive).
    /// </summary>
    public Vector3 ViewAngles;

    // An old vertical lock must not survive a change to a level combat target.
    internal static float TrackingPitch(float pitch, float height, float horizontalDistance, float maxPitch = 58f)
    {
        // Bound derivative spikes on a target swap by the actual elevation plus lead allowance.
        float slope = MathF.Atan2(height, MathF.Max(1f, horizontalDistance)) * (180f / MathF.PI);
        float up = height > 16f ? MathF.Max(22f, slope + 10f) : 22f;
        float down = MathF.Max(22f, 10f - slope);
        return QMath.Clamp(QMath.NormalizeSignedAngle(pitch), -MathF.Min(up, maxPitch), MathF.Min(down, maxPitch));
    }

    /// <summary>Eye offset added to origin to get the shot origin (QC <c>.view_ofs</c>).</summary>
    public Vector3 ViewOffset = new(0f, 0f, 24f);

    /// <summary>Last computed shot origin (QC global <c>shotorg</c>): origin + view offset.</summary>
    public Vector3 ShotOrigin;

    /// <summary>Last computed shot direction (QC global <c>shotdir</c>): forward from <see cref="ViewAngles"/>.</summary>
    public Vector3 ShotDir;

    // QC aim-filter / timing state (havocbot.qh fields, prefixed bot_)
    private Vector3 _olddesiredang;
    private Vector3 _mouseaim;
    private Vector3 _f1, _f2, _f3, _f4, _f5;       // bot_*_order_aimfilter
    private float _badAimTime;
    private Vector3 _badAimOffset;
    private float _aimThinkTime;
    private float _prevAimTime;
    private float _fireTimer;
    private bool _initialized;
    private bool _filterSeeded;

    /// <summary>
    /// The <c>deltaT</c> the last <see cref="ComputeDesiredAngles"/> pass measured. <see cref="AimAt"/>'s
    /// turn needs it, and cannot recompute it because <see cref="_prevAimTime"/> has already advanced.
    /// </summary>
    private float _lastDeltaT = 1e-4f;

    private Random _rng;

    public BotAim(int seed = 0) => _rng = seed == 0 ? new Random() : new Random(seed);

    public void Reseed(int seed) => _rng = seed == 0 ? new Random() : new Random(seed);

    private float Random01() => (float)_rng.NextDouble();
    private float RandomCentered() => (float)(_rng.NextDouble() * 2.0 - 1.0); // QC crandom()
    private Vector3 RandomVec() => new(RandomCentered(), RandomCentered(), RandomCentered());

    /// <summary>
    /// Reset aim state to the current view (QC bot_aim_reset). Call when the bot (re)spawns or teleports so
    /// the filters don't carry stale motion across a discontinuity.
    /// </summary>
    public void Reset(float now)
    {
        _mouseaim = ViewAngles;
        _olddesiredang = ViewAngles;
        _badAimTime = 0f;
        _aimThinkTime = now;
        _prevAimTime = now;
        _f1 = _f2 = _f3 = _f4 = _f5 = Vector3.Zero;
        _fireTimer = 0f;
        _initialized = true;
        _filterSeeded = false;
    }

    /// <summary>
    /// Predict where to aim to hit a moving target (QC bot_shotlead): lead the target by the projectile
    /// travel time. <paramref name="shotSpeed"/> &lt;= 0 means hitscan (no lead). For a ballistic (lobbed)
    /// weapon, combine this with <see cref="BallisticArc"/> to also raise the aim for gravity drop.
    /// </summary>
    public Vector3 ShotLead(Vector3 targetOrigin, Vector3 targetVelocity, float shotSpeed, float shotDelay = 0f)
    {
        if (shotSpeed <= 0f)
            return targetOrigin; // hitscan: aim straight at it
        float travel = shotDelay + (targetOrigin - ShotOrigin).Length() / shotSpeed;
        return targetOrigin + targetVelocity * travel;
    }

    /// <summary>
    /// Two-iteration moving-target intercept lead scaled by <paramref name="leadFactor"/> (0..1) for the
    /// 5-grade Weapon Skill system. At <c>leadFactor == 1</c> (Grade 5 Aimbot) solves the moving intercept
    /// cleanly for fast strafing targets; at lower grades under-leads like a novice player.
    /// </summary>
    public Vector3 IterativeShotLead(
        Vector3 targetOrigin, Vector3 targetVelocity, float shotSpeed,
        float leadFactor = 1f, bool iterative = true, float shotDelay = 0f)
    {
        if (shotSpeed <= 0f || leadFactor <= 0f)
            return targetOrigin;
        float invSpeed = 1f / shotSpeed;
        float t = shotDelay + (targetOrigin - ShotOrigin).Length() * invSpeed;
        Vector3 p = targetOrigin + targetVelocity * (t * leadFactor);
        if (iterative)
        {
            float t2 = shotDelay + (p - ShotOrigin).Length() * invSpeed;
            p = targetOrigin + targetVelocity * (t2 * leadFactor);
        }
        return p;
    }

    /// <summary>
    /// Smooth, skill-scaled 64 Hz combat tracking for the 5-grade Weapon Skill system. Replaces the
    /// slow 175 deg/s traversal gaze choke during active combat so Grade 5 (Aimbot / Unhuman / Godlike)
    /// locks onto fast-strafing opponents with near-aimbot accuracy while Grade 1 (Novice) tracks slowly
    /// with human-like sway and reaction delay. Zero heap allocations.
    /// </summary>
    public void AdvanceCombatTrack(
        Vector3 desiredDir,
        Vector3 origin,
        in BotWeaponTuning tuning,
        float skill,
        float dt,
        float now,
        float maxFireDeviation,
        ref float yawRate,
        ref float pitchRate,
        float targetAcquiredTime,
        Entity? enemy)
    {
        if (!_initialized) Reset(now);
        ViewAngles.Y -= MathF.Floor(ViewAngles.Y / 360f) * 360f;
        ViewAngles.Z = 0f;

        if (desiredDir == Vector3.Zero)
        {
            UpdateShotVectors(origin);
            return;
        }

        Vector3 normDir = QMath.Normalize(desiredDir);
        Vector3 exact = QMath.VecToAngles(normDir);
        exact.X = QMath.Clamp(-QMath.NormalizeSignedAngle(exact.X), -tuning.MaxCombatPitchDeg, tuning.MaxCombatPitchDeg);
        exact.Z = 0f;

        // Superbot (skill > 100): exact zero-error snap and immediate fire (unless explicit bot_weapon_skill overrides it).
        if (skill > SuperbotSkill && !BotDifficultyProfile.HasExplicitWeaponOverride)
        {
            ViewAngles = exact;
            yawRate = 0f;
            pitchRate = 0f;
            UpdateShotVectors(origin);
            _fireTimer = now + 0.05f;
            return;
        }

        // Smoothly drifting aim error scaled strictly by Weapon Skill grade (6.5 deg Novice -> 0.08 deg Aimbot).
        // When an explicit weapon override is set, keep noise strictly on the grade's scale (no legacy skill leakage).
        float effSkill = BotDifficultyProfile.HasExplicitWeaponOverride
            ? BotDifficultyProfile.EffectiveSkillForWeapon(tuning.Grade)
            : skill;
        if (now >= _badAimTime)
        {
            float refresh = tuning.Grade >= BotWeaponGrade.Expert ? 0.14f : 0.25f;
            _badAimTime = now + refresh + 0.15f * Random01();
            _badAimOffset = new Vector3(
                RandomCentered() * tuning.AimErrorDeg * 0.65f,
                RandomCentered() * tuning.AimErrorDeg,
                0f);
        }

        // Reaction-delay damping when a brand-new enemy enters sight (0.35s Novice -> 0.00s Aimbot).
        float sinceAcquire = now - targetAcquiredTime;
        float reactionScale = tuning.ReactionDelaySec > 1e-4f
            ? QMath.Clamp(sinceAcquire / tuning.ReactionDelaySec, 0.15f, 1f)
            : 1f;

        Vector3 targetAng = new(
            QMath.Clamp(exact.X + _badAimOffset.X, -tuning.MaxCombatPitchDeg, tuning.MaxCombatPitchDeg),
            Neural.TraversalController.WrapAngle360(exact.Y + _badAimOffset.Y),
            0f);

        if (enemy is { IsFreed: false, DeadState: DeadFlag.No })
        {
            Vector3 offset = enemy.Origin - origin;
            targetAng.X = TrackingPitch(targetAng.X, offset.Z, new Vector2(offset.X, offset.Y).Length(), tuning.MaxCombatPitchDeg);
        }

        float yawErr = Neural.TraversalController.WrapAngle180(targetAng.Y - ViewAngles.Y);
        float curPitch = Neural.TraversalController.WrapAngle180(ViewAngles.X);
        float pitchErr = targetAng.X - curPitch;

        float effYawRate = tuning.MaxYawRateDegPerSec * reactionScale;
        float effPitchRate = tuning.MaxPitchRateDegPerSec * reactionScale;
        float effYawAccel = tuning.MaxYawAccelDegPerSec2 * reactionScale;
        float effPitchAccel = tuning.MaxPitchAccelDegPerSec2 * reactionScale;

        // Smooth critically-damped tracking across all 5 grades (eliminates instantaneous velocity snaps
        // and robotic camera jerk while keeping Grade 5 Aimbot dead-locked on strafing opponents).
        float dyaw = Neural.TraversalController.AdvanceAxis(
            yawErr, ref yawRate, dt, effYawRate, effYawAccel, tuning.TrackingGain, precision: true);
        float dpitch = Neural.TraversalController.AdvanceAxis(
            pitchErr, ref pitchRate, dt, effPitchRate, effPitchAccel, tuning.TrackingGain, precision: true);
        ViewAngles = new Vector3(
            QMath.Clamp(curPitch + dpitch, -tuning.MaxCombatPitchDeg, tuning.MaxCombatPitchDeg),
            Neural.TraversalController.WrapAngle360(ViewAngles.Y + dyaw),
            0f);

        UpdateShotVectors(origin);
        if (maxFireDeviation <= 0f)
            return;

        // Live 64 Hz trigger gate scaled by Weapon Skill grade.
        float scaledCone = MathF.Min(90f, maxFireDeviation * tuning.FireConeScale);
        Vector3 deviation = WrapPitchYaw(exact - ViewAngles);
        if (MathF.Abs(deviation.X) <= scaledCone && MathF.Abs(deviation.Y) <= scaledCone)
        {
            if (tuning.Grade >= BotWeaponGrade.Expert)
            {
                // Expert / Aimbot pulls the trigger immediately when aligned — zero artificial hesitation.
                _fireTimer = now + 0.08f;
            }
            else
            {
                ArmFireTimer(normDir, origin, effSkill, now, scaledCone);
            }
        }
    }

    /// <summary>
    /// Compute an aim DIRECTION that arcs a gravity-affected projectile onto <paramref name="leadPoint"/>
    /// (QC findtrajectorywithleading for the mortar/nade lob). Solves the ballistic launch elevation for the
    /// given <paramref name="shotSpeed"/>, <paramref name="gravity"/>, and optional upward launch bias
    /// (<paramref name="launchUpSpeed"/>, e.g. Mortar's <c>SpeedUp = 200</c>) so the shot drops onto the target.
    /// Falls back to the straight-line direction if the target is out of ballistic range.
    /// </summary>
    public Vector3 BallisticArc(Vector3 leadPoint, float shotSpeed, float gravity, float launchUpSpeed = 0f)
    {
        Vector3 delta = leadPoint - ShotOrigin;
        var flat = new Vector3(delta.X, delta.Y, 0f);
        float flatDist = flat.Length();
        Vector3 straight = QMath.Normalize(delta);
        if (shotSpeed <= 0f || gravity <= 0f || flatDist < 1f)
            return straight;

        // flight time to cover the horizontal distance at the projectile's horizontal speed.
        float flightTime = flatDist / shotSpeed;
        // Compensate gravity drop MINUS any inherent upward velocity bias (Mortar SpeedUp adds v_up * t).
        float drop = 0.5f * gravity * flightTime * flightTime - launchUpSpeed * flightTime;
        Vector3 aimPoint = leadPoint + new Vector3(0f, 0f, drop);
        Vector3 dir = QMath.Normalize(aimPoint - ShotOrigin);

        // out-of-range guard: if even a 45° launch can't reach (g*d > v^2), just aim straight.
        if (gravity * flatDist > shotSpeed * shotSpeed)
            return straight;
        return dir == Vector3.Zero ? straight : dir;
    }

    /// <summary>
    /// Turn the view toward direction <paramref name="dir"/> (QC bot_aimdir). Mutates <see cref="ViewAngles"/>.
    /// <paramref name="skill"/> scales error, turn rate and smoothing; at <see cref="SuperbotSkill"/> the aim
    /// snaps exactly onto the target. <paramref name="maxFireDeviation"/> (degrees) arms the fire timer when
    /// the view is within the cone (pass 0 to skip the fire decision, e.g. when only steering).
    /// </summary>
    public void AimAt(Vector3 dir, Vector3 origin, float skill, float dt, float now, float maxFireDeviation, bool hasEnemy)
    {
        if (!_initialized) Reset(now);

        // keep yaw sane
        ViewAngles.Y -= MathF.Floor(ViewAngles.Y / 360f) * 360f;
        ViewAngles.Z = 0f;

        // SUPERBOT: exact aim, fire next tick
        if (skill > SuperbotSkill)
        {
            var ang = QMath.VecToAngles(QMath.Normalize(dir));
            ang.X = QMath.Clamp(-QMath.NormalizeSignedAngle(ang.X), -90f, 90f);
            ang.Z = 0f;
            ViewAngles = ang;
            UpdateShotVectors(origin);
            _fireTimer = now + 0.001f;
            return;
        }

        if (dir == Vector3.Zero) return; // invalid (bot overlaps target)

        Vector3 desiredang = ComputeDesiredAngles(dir, skill, now, hasEnemy);
        TurnTowardDesired(desiredang, skill, hasEnemy);
        ArmFireTimer(dir, origin, skill, now, maxFireDeviation);
    }

    /// <summary>
    /// Turn <see cref="ViewAngles"/> one skill-dependent, rate-limited step toward an already-computed
    /// <paramref name="desiredang"/> (produced by <see cref="ComputeDesiredAngles"/>). Extracted from
    /// <see cref="AimAt"/> so the neural locomotor's expert combat-tracking mode can execute
    /// <see cref="ComputeDesiredAngles"/> exactly once per think and apply the identical skill turn step
    /// before late movement projection (<c>ActionSpace.ToMoveValues</c>).
    /// </summary>
    /// <param name="desiredang">Target angles in degrees (Quake convention, pitch down-positive).</param>
    /// <param name="skill">Bot skill level; above <see cref="SuperbotSkill"/> snaps directly.</param>
    /// <param name="hasEnemy">True when tracking a combat target; false applies the gentler walking floor.</param>
    /// <param name="deltaTOverride">Optional elapsed time override when <see cref="ComputeDesiredAngles"/> was not invoked (e.g. synthetic training aim targets).</param>
    public void TurnTowardDesired(Vector3 desiredang, float skill, bool hasEnemy, float? deltaTOverride = null)
    {
        // keep yaw sane
        ViewAngles.Y -= MathF.Floor(ViewAngles.Y / 360f) * 360f;
        ViewAngles.Z = 0f;

        if (skill > SuperbotSkill)
        {
            float pitch = QMath.NormalizeSignedAngle(desiredang.X);
            ViewAngles = new Vector3(QMath.Clamp(pitch, -90f, 90f), desiredang.Y, 0f);
            ViewAngles.Y -= MathF.Floor(ViewAngles.Y / 360f) * 360f;
            return;
        }

        // final turn toward desiredang, rate-limited by skill
        AimCvarCache cv = ReadAimCvars();
        float mouseCvar = cv.Mouse;
        float fixedRate = cv.FixedRate;
        float blendRate = cv.BlendRate;
        float effSkill = hasEnemy ? skill : MathF.Max(4f, skill);
        float dt = deltaTOverride is float ov ? MathF.Max(1e-4f, ov) : _lastDeltaT;

        Vector3 diffang = WrapPitchYaw(desiredang - ViewAngles);
        float dist = diffang.Length();

        float fixedrate = fixedRate / QMath.Bound(1f, dist, 1000f);
        float r = MathF.Max(fixedrate, blendRate);
        r = QMath.Bound(dt, r * dt * (2f + MathF.Pow(effSkill + MouseSkill, 3f) * 0.005f - Random01()), 1f); // QC aim.qc:294
        ViewAngles += diffang * (r + (1f - r) * QMath.Clamp(1f - mouseCvar, 0f, 1f));
        ViewAngles.X = QMath.Clamp(ViewAngles.X, -90f, 90f);
        ViewAngles.Z = 0f;
        ViewAngles.Y -= MathF.Floor(ViewAngles.Y / 360f) * 360f;
    }

    /// <summary>
    /// The first half of <see cref="AimAt"/>: work out the angle the bot is *trying* to hold, complete with
    /// this bot's skill-driven aim error and the higher-order anticipation filters, WITHOUT turning the view.
    ///
    /// <para>Split out for the neural locomotor, which owns the mouse. The deterministic side still decides
    /// where the crosshair should end up (projectile lead, hitscan straight-line, and the skill degradation
    /// that makes a low-skill bot miss); the policy decides the path the crosshair takes to get there. Aim
    /// skill therefore never has to be learned.</para>
    ///
    /// <para>Mutates the filter state, so it must run exactly once per think on either path. At
    /// <see cref="SuperbotSkill"/> it returns the exact angle with no error injected.</para>
    /// </summary>
    public Vector3 ComputeDesiredAngles(Vector3 dir, float skill, float now, bool hasEnemy)
    {
        if (!_initialized) Reset(now);
        if (dir == Vector3.Zero) return ViewAngles;

        if (skill > SuperbotSkill)
        {
            var exact = QMath.VecToAngles(QMath.Normalize(dir));
            exact.X = QMath.Clamp(-QMath.NormalizeSignedAngle(exact.X), -90f, 90f);
            exact.Z = 0f;
            return exact;
        }

        // Live aim-skill tuning (QC reads autocvar_bot_ai_aimskill_* every frame). Cached per thread on
        // ICvarService.ChangeVersion so 10 bots × 64 Hz avoid 20,000+ cvar dictionary lookups/sec.
        AimCvarCache cv = ReadAimCvars();
        float offsetCvar = cv.Offset;
        float thinkCvar = cv.Think;
        float mouseCvar = cv.Mouse;
        float fixedRate = cv.FixedRate;
        float blendRate = cv.BlendRate;
        float mix1 = cv.Mix1;
        float mix2 = cv.Mix2;
        float mix3 = cv.Mix3;
        float mix4 = cv.Mix4;
        float mix5 = cv.Mix5;
        float filt1 = cv.Filt1;
        float filt2 = cv.Filt2;
        float filt3 = cv.Filt3;
        float filt4 = cv.Filt4;
        float filt5 = cv.Filt5;

        // walking (no enemy) gets a gentler minimum skill so turns look natural
        float effSkill = hasEnemy ? skill : MathF.Max(4f, skill);

        // periodic aim-error offset (QC bot_badaimoffset)
        if (now >= _badAimTime)
        {
            _badAimTime = MathF.Max(_badAimTime + 0.2f + 0.3f * Random01(), now);
            float f = QMath.Clamp(1f - 0.1f * (effSkill + OffsetSkill), 0f, 1f);   // QC aim.qc:197
            _badAimOffset = RandomVec() * f * offsetCvar;
            _badAimOffset.X *= 0.7f; // less vertical error
        }
        float enemyFactor = hasEnemy ? 5f : 2f;

        var desiredang = QMath.VecToAngles(dir) + _badAimOffset * enemyFactor;
        desiredang.X = QMath.Clamp(-QMath.NormalizeSignedAngle(desiredang.X), -90f, 90f);
        desiredang.Z = ViewAngles.Z;

        // higher-order filters anticipate the coming aim direction.
        // On the first sample after Reset (or if now has not advanced yet), seed _olddesiredang without
        // injecting a 1/1e-4 Dirac derivative spike into the 1st..5th order anticipation filters.
        float deltaT;
        if (!_filterSeeded)
        {
            _filterSeeded = true;
            _olddesiredang = desiredang;
            _prevAimTime = now;
            deltaT = 1f / 64f;
        }
        else
        {
            var diffang = WrapPitchYaw(desiredang - _olddesiredang);
            _olddesiredang = desiredang;

            deltaT = MathF.Max(1f / 144f, now - _prevAimTime);
            _prevAimTime = now;
            _f1 += (diffang * (1f / deltaT) - _f1) * QMath.Clamp(filt1, 0f, 1f);
            _f2 += (_f1 - _f2) * QMath.Clamp(filt2, 0f, 1f);
            _f3 += (_f2 - _f3) * QMath.Clamp(filt3, 0f, 1f);
            _f4 += (_f3 - _f4) * QMath.Clamp(filt4, 0f, 1f);
            _f5 += (_f4 - _f5) * QMath.Clamp(filt5, 0f, 1f);
        }

        // QC aim.qc:242 is bound(0, skill + bot_aimskill, 10) — the port applied bot_aimskill to the fire
        // CONE but not here, which is worse than not applying it at all: a good-aim bot got a tightened cone
        // without the matching lead, so its shots at a moving target fell outside the very cone its aimskill
        // had narrowed.
        float blend = QMath.Clamp(effSkill + AimSkill, 0f, 10f) * 0.1f;
        desiredang += blend * (_f1 * mix1 + _f2 * mix2 + _f3 * mix3 + _f4 * mix4 + _f5 * mix5);
        desiredang.X = QMath.Clamp(desiredang.X, -90f, 90f);

        // mouse-think: jitter the intermediate aim target on a slower clock
        var mouseDiff = WrapPitchYaw(desiredang - _mouseaim);
        if (now >= _aimThinkTime)
        {
            _aimThinkTime = MathF.Max(_aimThinkTime + 0.5f - 0.05f * (effSkill + ThinkSkill), now); // QC aim.qc:263
            _mouseaim += mouseDiff * (1f - Random01() * 0.1f * QMath.Bound(1f, 10f - (effSkill + ThinkSkill), 10f));
        }

        mouseDiff = WrapPitchYaw(_mouseaim - desiredang);
        desiredang += mouseDiff * QMath.Clamp(thinkCvar, 0f, 1f);

        // The turn rate needs the same deltaT this pass measured. AimAt reads it back rather than
        // recomputing, because _prevAimTime has already advanced by the time it runs.
        _lastDeltaT = deltaT;
        _ = mouseCvar; _ = fixedRate; _ = blendRate;   // read by AimAt's turn, kept here so one place owns the cvar names
        return desiredang;
    }

    /// <summary>
    /// The second half of <see cref="AimAt"/>: decide whether the trigger may be pulled, given where the
    /// view ACTUALLY ended up. Split out for the neural locomotor, which has to run this after the policy
    /// has moved the mouse rather than before.
    /// </summary>
    /// <param name="dir">The desired shot direction (the same one handed to <see cref="ComputeDesiredAngles"/>).</param>
    /// <param name="origin">Bot origin, for the shot-vector refresh.</param>
    /// <param name="skill">Bot skill, for the aggression term.</param>
    /// <param name="now">Sim time.</param>
    /// <param name="maxFireDeviation">The cone from <see cref="MaxFireDeviation"/>; 0 skips the decision.</param>
    public void ArmFireTimer(Vector3 dir, Vector3 origin, float skill, float now, float maxFireDeviation)
    {
        if (maxFireDeviation <= 0f)
            return;

        UpdateShotVectors(origin);

        if (skill > SuperbotSkill)
        {
            _fireTimer = now + 0.001f;
            return;
        }

        // QC: !autocvar_bot_ai_aimskill_firetolerance → flat 0.2s fire timer (no deviation cone).
        // Read the live cvar (default 1/on); fall back to the FireTolerance field when headless.
        bool fireTolerance = Api.Services is not null
            ? ReadAimCvars().FireTolerance
            : FireTolerance;
        if (!fireTolerance)
        {
            _fireTimer = now + 0.2f;
            return;
        }

        // fire only if the actual view direction is within the deviation cone of the wanted direction
        var deviation = WrapPitchYaw(QMath.VecToAngles(dir) - QMath.VecToAngles(ShotDir));
        if (MathF.Abs(deviation.X) < maxFireDeviation && MathF.Abs(deviation.Y) < maxFireDeviation)
        {
            // QC bot_aim fire gate (aim.qc:325-328), including the aggression term: always fire when the impact
            // point is near (close-range fast path, the range band scaling with skill+aggresskill), otherwise
            // the long-range fire chance rises with skill+aggresskill — a low-skill/timid bot hesitates at
            // distance (the Random01*Random01 vs the bound term is QC's random fire-delay at long range). The
            // fire-timer cooldown also shortens with skill+aggresskill.
            float aggr = skill + AggresSkill; // QC (skill + this.bot_aggresskill)
            var tr = Api.Trace.Trace(ShotOrigin, Vector3.Zero, Vector3.Zero,
                ShotOrigin + ShotDir * 1000f, MoveFilter.Normal, null);
            float hitDist = (tr.EndPos - ShotOrigin).Length();
            if (hitDist < 500f + 500f * QMath.Bound(0f, aggr, 10f)
                || Random01() * Random01() > QMath.Bound(0f, aggr * 0.05f, 1f))
            {
                _fireTimer = now + QMath.Bound(0.1f, 0.5f - aggr * 0.05f, 0.5f);
            }
        }
    }

    /// <summary>
    /// Compute the max fire deviation cone (degrees) for a shot at a target (QC bot_aim's
    /// distance-&gt;maxfiredeviation formula). Wider for closer targets / lower skill.
    /// </summary>
    public float MaxFireDeviation(Vector3 leadPoint, float skill, bool accurate)
    {
        float dist = MathF.Max(10f, (leadPoint - ShotOrigin).Length());
        float dev = 1000f / (dist - 9f) - 0.35f;
        float f = accurate ? 1f : 1.6f;
        // QC aim.qc:372: f += bound(0, (10 - (skill + this.bot_aimskill)) * 0.3, 3) — a higher aim skill
        // narrows the fire cone (tighter aim required before the bot will shoot).
        f += QMath.Bound(0f, (10f - (skill + AimSkill)) * 0.3f, 3f);
        return MathF.Min(90f, dev * f);
    }

    /// <summary>True if the fire timer is armed this frame (QC <c>time &gt; this.bot_firetimer</c> inverted).</summary>
    public bool ShouldFire(float now) => now <= _fireTimer;

    /// <summary>Recompute <see cref="ShotOrigin"/>/<see cref="ShotDir"/> from current view (QC makevectors block).</summary>
    public void UpdateShotVectors(Vector3 origin)
    {
        QMath.AngleVectors(ViewAngles, out var forward, out _, out _);
        ShotOrigin = origin + ViewOffset;
        ShotDir = forward;
    }

    /// <summary>Wrap an angle delta's pitch/yaw into (-180, 180] (QC diffang yaw wrap, extended to pitch).</summary>
    private static Vector3 WrapPitchYaw(Vector3 a)
    {
        a.Y -= MathF.Floor(a.Y / 360f) * 360f;
        if (a.Y >= 180f) a.Y -= 360f;
        while (a.X < -180f) a.X += 360f;
        while (a.X > 180f) a.X -= 360f;
        return a;
    }
}

using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Builds the policy's input vector, and owns its layout.
///
/// <para>This file is half of a contract with <c>va_neural/layout.py</c> in
/// <see href="https://github.com/VortexFPS/NeuralBotLab">VortexFPS/NeuralBotLab</see>. The two are
/// maintained by hand and reconciled by test, not generated: <see cref="NeuralLayoutDescriptor"/> turns the
/// constants below into a canonical string, both repositories assert the same literal, and the host reports
/// it at the trainer handshake. A silent layout skew would not crash anything — the network would keep
/// producing plausible actions from misread inputs, and the only symptom would be a policy that got worse
/// for no reason.</para>
///
/// <para><b>Everything is egocentric and frame-anchored on the direction of travel, not the view.</b> The
/// policy's view can be yanked anywhere by combat. If perception rotated with it, every observation during a
/// fight would come from a distribution the policy had barely trained on. Anchoring on the goal direction
/// keeps "a ledge on my left" meaning one thing whichever way the crosshair points, and it is what makes the
/// aim constraint learnable rather than destabilising.</para>
/// </summary>
public sealed class NeuralObservation
{
    // ---- section sizes ----

    /// <summary>
    /// Velocity(3), speed, onground, slope-underfoot, height-above-floor, clearance-overhead, airtime,
    /// ducked, waterlevel, health, armor, on-ladder, on-mover.
    ///
    /// <para>The three ground terms come out of the baked field, not a trace. There is no stored ground
    /// normal on the entity, and spending a trace per think to recover one would cost more than the whole
    /// geometry section put together.</para>
    /// </summary>
    public const int ProprioFloats = 15;

    /// <summary>Weapon one-hot (8) + movement-weapon ammo (3) + weapon-permit flag.</summary>
    public const int WeaponFloats = 12;

    /// <summary>Goal dir(3), log distance, corridor A dir(3), corridor B dir(3), urgency.</summary>
    public const int GoalFloats = 11;

    /// <summary>Required-aim delta from the current view (2), aim weight, aim-required flag.</summary>
    public const int AimFloats = 4;

    /// <summary>Two ticks of (velocity(3), onground) so the bunnyhop phase is observable.</summary>
    public const int HistoryFloats = 8;

    /// <summary>The previous action vector, which is what makes the jerk penalty learnable.</summary>
    public const int PrevActionFloats = 8;

    /// <summary>Points along the geodesic the route ribbon reports, and how far apart they are.</summary>
    public const int RouteSamples = 6;
    public const float RouteSpacing = 200f;

    /// <summary>Route ribbon: per sample, egocentric offset (2), relative height, and hazard.</summary>
    public const int RouteFloats = RouteSamples * 4;

    /// <summary>How far each fan ray reaches, in qu.</summary>
    public const float TraceFanReach = 224f;

    /// <summary>Short box sweeps for what the baked field cannot know: doors mid-travel, players, movers.</summary>
    public const int TraceFanRays = 6;
    public const int TraceFanFloats = TraceFanRays * 2;

    /// <summary>Relative view yaw (sin/cos), normalized pitch, and velocity-vs-view slip angle (sin/cos).</summary>
    public const int OrientationFloats = 5;

    /// <summary>Horizontal floor normal (2), effective jump held, fire ready, switch pending, route valid, route age.</summary>
    public const int PhysExtraFloats = 7;

    /// <summary>Danger evasion dir (2), urgency, time-to-impact, goal velocity (2), stop-at-goal, weapon-commit.</summary>
    public const int TacticalFloats = 8;

    /// <summary>Total observation length. The weight file carries the same number and load fails on a mismatch.</summary>
    public static int Size =>
        ProprioFloats + WeaponFloats + GoalFloats + AimFloats + HistoryFloats + PrevActionFloats
        + NavField.ProbeFloats + NavField.UpperProbeFloats + RouteFloats
        + MapFeatures.ObservationFloats + TraceFanFloats
        + OrientationFloats + PhysExtraFloats + TacticalFloats;

    // ---- section offsets, for the tests and the Python mirror ----
    public static int OffProprio => 0;
    public static int OffWeapon => OffProprio + ProprioFloats;
    public static int OffGoal => OffWeapon + WeaponFloats;
    public static int OffAim => OffGoal + GoalFloats;
    public static int OffHistory => OffAim + AimFloats;
    public static int OffPrevAction => OffHistory + HistoryFloats;
    public static int OffNavField => OffPrevAction + PrevActionFloats;
    public static int OffNavFieldUp => OffNavField + NavField.ProbeFloats;
    public static int OffRoute => OffNavFieldUp + NavField.UpperProbeFloats;
    public static int OffFeatures => OffRoute + RouteFloats;
    public static int OffTraceFan => OffFeatures + MapFeatures.ObservationFloats;
    public static int OffOrientation => OffTraceFan + TraceFanFloats;
    public static int OffPhysExtra => OffOrientation + OrientationFloats;
    public static int OffTactical => OffPhysExtra + PhysExtraFloats;

    /// <summary>The movement weapons the policy may select, in action-head order.</summary>
    public static readonly string[] MovementWeapons = { "blaster", "crylink", "devastator" };

    // Cached movement Weapon objects (O6): resolved lazily once the weapon registry is populated so the
    // per-think observation and action-decode paths avoid repeated dictionary lookups by string.
    private static Weapon?[]? _movementWeaponCache;

    // Precomputed trace-fan trigonometry and ledge-ray normalization (O6).
    private static readonly float[] TraceFanAngles = { 0f, 0.5f, -0.5f, 1.4f, -1.4f, 0f };
    private static readonly float[] TraceFanCos = BuildTraceFanCos();
    private static readonly float[] TraceFanSin = BuildTraceFanSin();
    private static readonly float LedgeInvLen = 1f / MathF.Sqrt(1f + 1.2f * 1.2f);
    private static readonly float LedgeZ = -1.2f * LedgeInvLen;

    private static float[] BuildTraceFanCos()
    {
        var a = new float[TraceFanRays];
        for (int i = 0; i < TraceFanRays; i++) a[i] = MathF.Cos(TraceFanAngles[i]);
        return a;
    }

    private static float[] BuildTraceFanSin()
    {
        var a = new float[TraceFanRays];
        for (int i = 0; i < TraceFanRays; i++) a[i] = MathF.Sin(TraceFanAngles[i]);
        return a;
    }

    // Per-bot history. One observation builder per bot.
    private Vector3 _velPrev1, _velPrev2;
    private float _groundPrev1, _groundPrev2;
    private readonly float[] _prevAction = new float[PrevActionFloats];
    private float _lastGroundTime;
    private bool _historyPrimed;

    /// <summary>Reset the history at a spawn or teleport, so the discontinuity is not read as motion.</summary>
    public void Reset(Vector3 velocity, bool onGround, float now)
    {
        _velPrev1 = _velPrev2 = velocity;
        _groundPrev1 = _groundPrev2 = onGround ? 1f : 0f;
        Array.Clear(_prevAction);
        _lastGroundTime = now;
        _historyPrimed = true;
    }

    /// <summary>Record the action the policy just produced, so the next observation carries it.</summary>
    public void NoteAction(in NeuralAction action)
    {
        _prevAction[0] = action.MoveForward;
        _prevAction[1] = action.MoveRight;
        _prevAction[2] = action.Jump ? 1f : 0f;
        _prevAction[3] = action.Crouch ? 1f : 0f;
        _prevAction[4] = action.YawDelta / NeuralAction.MaxYawRate;
        _prevAction[5] = action.PitchDelta / NeuralAction.MaxPitchRate;
        _prevAction[6] = action.Attack1 ? 1f : 0f;
        _prevAction[7] = action.Attack2 ? 1f : 0f;
    }

    /// <summary>
    /// Fill <paramref name="dest"/> (length <see cref="Size"/>) for this think.
    /// </summary>
    /// <param name="bot">The controlled player.</param>
    /// <param name="intent">What the tactician wants.</param>
    /// <param name="field">The baked navigation field, or null (the geometry section reads as "no data").</param>
    /// <param name="features">Map furniture, or null.</param>
    /// <param name="viewAngles">The bot's current view, which the aim delta is measured against.</param>
    /// <param name="now">Sim time, for the airtime clock.</param>
    /// <param name="traceFan">Whether to spend the six box sweeps this think.</param>
    public void Build(Player bot, in MoveIntent intent, NavField? field, MapFeatures? features,
        Vector3 viewAngles, float now, bool traceFan, Span<float> dest)
    {
        if (dest.Length < Size) throw new ArgumentException($"need {Size} floats", nameof(dest));
        dest[..Size].Clear();

        if (!_historyPrimed) Reset(bot.Velocity, bot.OnGround, now);

        // The frame everything egocentric is expressed in: horizontal direction to the goal, falling back to
        // the velocity and then to the view when the bot is stationary and goalless.
        Vector3 toGoal = intent.GoalPos - bot.Origin;
        Vector3 frame = new(toGoal.X, toGoal.Y, 0f);
        if (frame.LengthSquared() < 1f)
        {
            frame = new Vector3(bot.Velocity.X, bot.Velocity.Y, 0f);
            if (frame.LengthSquared() < 1f)
            {
                QMath.AngleVectors(viewAngles, out Vector3 fwd, out _, out _);
                frame = new Vector3(fwd.X, fwd.Y, 0f);
            }
        }
        float fx = frame.X, fy = frame.Y;
        float flen = MathF.Sqrt(fx * fx + fy * fy);
        if (flen < 1e-4f) { fx = 1f; fy = 0f; } else { fx /= flen; fy /= flen; }

        bool onGround = bot.OnGround;
        if (onGround) _lastGroundTime = now;

        // ---- proprioception ----
        int w = OffProprio;
        Vector3 vLocal = ToFrame(bot.Velocity, fx, fy);
        const float speedScale = 1f / 400f;   // a shade above sv_maxspeed, so ordinary running lands near 1
        dest[w++] = vLocal.X * speedScale;
        dest[w++] = vLocal.Y * speedScale;
        dest[w++] = vLocal.Z * speedScale;
        dest[w++] = bot.Velocity.Length() * speedScale;
        dest[w++] = onGround ? 1f : 0f;

        // Ground geometry from the baked field: slope, how far the feet are above the surface, and the
        // headroom. All three are array reads.
        if (field is not null && field.TrySampleBelow(bot.Origin, out FloorSpan under))
        {
            dest[w++] = under.SlopeDot / 255f;
            dest[w++] = Math.Clamp((bot.Origin.Z - under.FloorZ) / BotNavigation.StepHeight, -8f, 16f);
            dest[w++] = Math.Clamp(under.Clearance / (float)NavField.MinStandClearance, 0f, 4f);
        }
        else
        {
            dest[w++] = 1f;   // assume flat when the field has nothing to say
            dest[w++] = 0f;
            dest[w++] = 1f;
        }

        dest[w++] = MathF.Min(now - _lastGroundTime, 4f);           // airtime, saturating at 4 s
        dest[w++] = bot.IsDucked ? 1f : 0f;
        dest[w++] = bot.WaterLevel * 0.333f;
        dest[w++] = MathF.Min(bot.Health / 100f, 2f);
        dest[w++] = MathF.Min(bot.GetResource(ResourceType.Armor) / 100f, 2f);
        dest[w++] = bot.LadderEntity is not null ? 1f : 0f;
        dest[w++] = bot.GroundEntity is { IsFreed: false } ge && ge.ClassName.StartsWith("func_", StringComparison.Ordinal) ? 1f : 0f;

        // ---- weapon state ----
        w = OffWeapon;
        int weaponSlot = WeaponIndex(bot);
        if (weaponSlot >= 0 && weaponSlot < 8) dest[w + weaponSlot] = 1f;
        w += 8;
        for (int i = 0; i < MovementWeapons.Length; i++)
            dest[w++] = MovementWeaponReady(bot, i) ? 1f : 0f;
        dest[w++] = intent.WeaponMovementAllowed ? 1f : 0f;

        // ---- goal ----
        w = OffGoal;
        WriteDir(dest, ref w, toGoal, fx, fy);
        dest[w++] = MathF.Log(1f + toGoal.Length()) * 0.15f;
        WriteDir(dest, ref w, intent.CorridorA - bot.Origin, fx, fy);
        WriteDir(dest, ref w, intent.CorridorB - bot.Origin, fx, fy);
        dest[w++] = intent.Urgency;

        // ---- aim constraint ----
        // The delta is measured from the CURRENT view, in units of the per-think turn budget, so "1.0" means
        // "one think of turning gets you there". That framing is what lets the same policy work at any think
        // interval without relearning the scale.
        w = OffAim;
        if (intent.AimRequired)
        {
            Vector3 d = WrapPitchYaw(intent.RequiredAimAngles - viewAngles);
            dest[w++] = Math.Clamp(d.Y / NeuralAction.MaxYawRate, -8f, 8f);
            dest[w++] = Math.Clamp(d.X / NeuralAction.MaxPitchRate, -8f, 8f);
            dest[w++] = intent.AimWeight;
            dest[w++] = 1f;
        }
        else
        {
            w += 4;
        }

        // ---- motion history ----
        w = OffHistory;
        Vector3 h1 = ToFrame(_velPrev1, fx, fy);
        Vector3 h2 = ToFrame(_velPrev2, fx, fy);
        dest[w++] = h1.X * speedScale; dest[w++] = h1.Y * speedScale; dest[w++] = h1.Z * speedScale;
        dest[w++] = _groundPrev1;
        dest[w++] = h2.X * speedScale; dest[w++] = h2.Y * speedScale; dest[w++] = h2.Z * speedScale;
        dest[w++] = _groundPrev2;

        // ---- previous action ----
        for (int i = 0; i < PrevActionFloats; i++) dest[OffPrevAction + i] = _prevAction[i];

        // ---- baked geometry & surfaces overhead (fused single-pass 24-probe lookup) ----
        bool routeValid;
        float preDHere = intent.HasPrecomputedDistanceHere ? intent.PrecomputedDistanceHere : float.NaN;
        if (field is not null)
        {
            field.SampleRingsPreNormalized(bot.Origin, fx, fy,
                dest.Slice(OffNavField, NavField.ProbeFloats),
                dest.Slice(OffNavFieldUp, NavField.UpperProbeFloats),
                intent.Route, intent.GoalPos, preDHere, out routeValid);
        }
        else
        {
            FillNoField(dest.Slice(OffNavField, NavField.ProbeFloats));
            FillNoFieldAbove(dest.Slice(OffNavFieldUp, NavField.UpperProbeFloats));
            routeValid = intent.Route is not null
                && (intent.HasPrecomputedDistanceHere ? preDHere : intent.Route.DistanceAt(bot.Origin)) < NavDistanceField.Unreachable;
        }

        // ---- the route ribbon ----
        WriteRouteRibbon(bot.Origin, in intent, field, fx, fy, dest.Slice(OffRoute, RouteFloats));

        // ---- map furniture ----
        features?.WriteObservationNormalized(bot.Origin, fx, fy,
            dest.Slice(OffFeatures, MapFeatures.ObservationFloats), alreadyCleared: true);

        // ---- the live trace fan ----
        if (traceFan)
            WriteTraceFan(bot, intent, field, features, fx, fy, dest.Slice(OffTraceFan, TraceFanFloats));

        // ---- orientation (offsets 302..306) ----
        w = OffOrientation;
        float frameYaw = MathF.Atan2(fy, fx) * (180f / MathF.PI);
        float relViewYaw = (viewAngles.Y - frameYaw) * (MathF.PI / 180f);
        dest[w++] = MathF.Sin(relViewYaw);
        dest[w++] = MathF.Cos(relViewYaw);
        dest[w++] = Math.Clamp(viewAngles.X / 90f, -1f, 1f);
        float horizSpeedSq = bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y;
        if (horizSpeedSq >= 1f)
        {
            float velYaw = MathF.Atan2(bot.Velocity.Y, bot.Velocity.X);
            float viewYaw = viewAngles.Y * (MathF.PI / 180f);
            float slip = velYaw - viewYaw;
            dest[w++] = MathF.Sin(slip);
            dest[w++] = MathF.Cos(slip);
        }
        else
        {
            dest[w++] = 0f;
            dest[w++] = 1f;
        }

        // ---- phys_extra (offsets 307..313) ----
        w = OffPhysExtra;
        if (onGround && bot.GroundNormal != Vector3.Zero)
        {
            Vector3 gnLocal = ToFrame(bot.GroundNormal, fx, fy);
            dest[w++] = Math.Clamp(gnLocal.X, -1f, 1f);
            dest[w++] = Math.Clamp(gnLocal.Y, -1f, 1f);
        }
        else
        {
            dest[w++] = 0f;
            dest[w++] = 0f;
        }
        dest[w++] = intent.EffectiveJumpHeld ? 1f : 0f;
        dest[w++] = intent.WeaponFireReady ? 1f : 0f;
        dest[w++] = intent.WeaponSwitchPending ? 1f : 0f;
        dest[w++] = routeValid ? 1f : 0f;
        dest[w++] = Math.Clamp(intent.RouteAgeSeconds / 2f, 0f, 1f);

        // ---- tactical (offsets 314..321) ----
        w = OffTactical;
        float dangerHorizSq = intent.DangerDir.X * intent.DangerDir.X + intent.DangerDir.Y * intent.DangerDir.Y;
        if (dangerHorizSq > 1e-6f)
        {
            float invLen = 1f / MathF.Sqrt(dangerHorizSq);
            Vector3 dLocal = ToFrame(new Vector3(intent.DangerDir.X * invLen, intent.DangerDir.Y * invLen, 0f), fx, fy);
            dest[w++] = dLocal.X;
            dest[w++] = dLocal.Y;
        }
        else
        {
            dest[w++] = 0f;
            dest[w++] = 0f;
        }
        float dangerUrgency = Math.Clamp(intent.DangerUrgency, 0f, 1f);
        dest[w++] = dangerUrgency;
        dest[w++] = dangerUrgency > 0f ? Math.Clamp(1f - intent.DangerTimeToImpact / 2f, 0f, 1f) : 0f;
        Vector3 goalVelLocal = ToFrame(intent.GoalVelocity, fx, fy);
        dest[w++] = Math.Clamp(goalVelLocal.X * speedScale, -4f, 4f);
        dest[w++] = Math.Clamp(goalVelLocal.Y * speedScale, -4f, 4f);
        dest[w++] = intent.StopAtGoal ? 1f : 0f;
        dest[w++] = intent.WeaponCommitActive ? 1f : 0f;

        // roll the history AFTER the observation is built, so this think sees the previous two ticks.
        _velPrev2 = _velPrev1; _groundPrev2 = _groundPrev1;
        _velPrev1 = bot.Velocity; _groundPrev1 = onGround ? 1f : 0f;
    }

    /// <summary>
    /// What the geometry section reads when no field is baked: floor at foot level, full clearance, no
    /// hazard. Deliberately "flat open ground" rather than zeros, because a zeroed height field would read
    /// as a floor at exactly foot height with zero headroom, i.e. a bot buried in rock.
    /// </summary>
    private static void FillNoField(Span<float> dest)
    {
        for (int i = 0; i + 3 < dest.Length; i += 4)
        {
            dest[i] = 0f;
            dest[i + 1] = 1f;
            dest[i + 2] = -1f;
            dest[i + 3] = 0f;   // no route data either: neutral delta
        }
    }

    /// <summary>No field: open sky in every overhead probe.</summary>
    private static void FillNoFieldAbove(Span<float> dest)
    {
        for (int i = 0; i + 2 < dest.Length; i += 3)
        {
            dest[i] = 4f;
            dest[i + 1] = 0f;
            dest[i + 2] = 0f;
        }
    }

    /// <summary>
    /// The next <see cref="RouteSamples"/> points of the geodesic, as an egocentric strip: where the route
    /// goes, how it climbs, and what it crosses. This is the map-knowledge section. It is derived from the
    /// baked field's distance transform rather than from any authored waypoint data, so it exists on any
    /// map -- including ones that ship without waypoints -- and it can see around corners the straight
    /// goal direction cannot.
    /// </summary>
    private void WriteRouteRibbon(Vector3 origin, in MoveIntent intent, NavField? field,
        float fx, float fy, Span<float> dest)
    {
        int w = 0;
        if (intent.PrecomputedRibbonPoints is { Length: >= RouteSamples } prePts
            && intent.PrecomputedRibbonHazards is { Length: >= RouteSamples } preHaz)
        {
            for (int i = 0; i < RouteSamples; i++)
            {
                Vector3 p = prePts[i];
                Vector3 rel = ToFrame(p - origin, fx, fy);
                float norm = 1f / (RouteSpacing * (i + 1));
                dest[w++] = Math.Clamp(rel.X * norm, -2f, 2f);
                dest[w++] = Math.Clamp(rel.Y * norm, -2f, 2f);
                dest[w++] = Math.Clamp((p.Z - origin.Z) / 128f, -4f, 4f);
                dest[w++] = field is not null ? preHaz[i] : 0f;
            }
            return;
        }

        NavDistanceField? route = intent.Route;
        if (route is not null)
        {
            Span<Vector3> pts = stackalloc Vector3[RouteSamples];
            Span<float> haz = stackalloc float[RouteSamples];
            route.SampleRouteRibbon(origin, RouteSpacing, pts, haz);
            for (int i = 0; i < RouteSamples; i++)
            {
                Vector3 p = pts[i];
                Vector3 rel = ToFrame(p - origin, fx, fy);
                float norm = 1f / (RouteSpacing * (i + 1));
                dest[w++] = Math.Clamp(rel.X * norm, -2f, 2f);
                dest[w++] = Math.Clamp(rel.Y * norm, -2f, 2f);
                dest[w++] = Math.Clamp((p.Z - origin.Z) / 128f, -4f, 4f);
                dest[w++] = field is not null ? haz[i] : 0f;
            }
            return;
        }

        Vector3 cur = origin;
        for (int i = 0; i < RouteSamples; i++)
        {
            // Degraded but truthful: march the straight line toward the goal and stop there. The same
            // fallback the probe deltas use, so the two sections never disagree about the world.
            Vector3 to = intent.GoalPos - cur;
            float len = to.Length();
            cur = len <= RouteSpacing ? intent.GoalPos : cur + to * (RouteSpacing / len);

            Vector3 rel = ToFrame(cur - origin, fx, fy);
            float norm = 1f / (RouteSpacing * (i + 1));
            dest[w++] = Math.Clamp(rel.X * norm, -2f, 2f);
            dest[w++] = Math.Clamp(rel.Y * norm, -2f, 2f);
            dest[w++] = Math.Clamp((cur.Z - origin.Z) / 128f, -4f, 4f);
            dest[w++] = field is not null && field.TrySampleBelow(cur, out FloorSpan s)
                ? NavField.HazardScore(s) : 0f;
        }
    }

    /// <summary>
    /// Six short box sweeps at hull height: forward, forward-left, forward-right, left, right, and down-
    /// forward (the ledge probe). Each reports the sweep fraction and how walkable the surface hit was.
    ///
    /// <para>Budget: 6 sweeps per think, 20 Hz, 16 bots is 1,920 sweeps/s. At the 0.0266 ms a 256 qu box
    /// sweep costs (<c>TracePerfBench</c>) that is 51 ms/s, about 5% of a core. It stays inside the existing
    /// 96-traces-per-tick discipline in <see cref="BotTracewalk"/>.</para>
    /// </summary>
    /// <summary>
    /// True when <paramref name="probe"/> along an unobstructed open-air path from <paramref name="origin"/>
    /// lands over a genuine lethal hazard: open void/sky drop (&gt; 512 qu or <see cref="SuperContents.Sky"/>),
    /// lava/slime liquid, a <c>trigger_hurt</c> volume, or a baked <see cref="NavContent.Lethal"/>/<see cref="NavContent.Void"/>
    /// span. Never false-fires on solid walls or geometry blocking the path.
    /// </summary>
    internal static bool IsProjectedLandingHazardous(Vector3 origin, Vector3 probe, NavField? field, MapFeatures? features)
    {
        float floorZ = probe.Z;
        if (Api.Services is not null)
        {
            Vector3 start = new(origin.X, origin.Y, origin.Z + 16f);
            Vector3 horizEnd = new(probe.X, probe.Y, origin.Z + 16f);
            TraceResult horiz = Api.Trace.Trace(start, Vector3.Zero, Vector3.Zero, horizEnd, MoveFilter.NoMonsters, null);
            if (horiz.StartSolid || horiz.AllSolid || horiz.Fraction < 0.99f)
                return false;

            if ((Api.Trace.PointContents(horizEnd) & SuperContents.Solid) != 0)
                return false;

            Vector3 downEnd = new(probe.X, probe.Y, origin.Z - 512f);
            TraceResult down = Api.Trace.Trace(horizEnd, Vector3.Zero, Vector3.Zero, downEnd, MoveFilter.NoMonsters, null);
            if (down.StartSolid || down.AllSolid)
                return false;
            if (down.Fraction >= 1f || (down.DpHitContents & SuperContents.Sky) != 0)
                return true;

            floorZ = down.EndPos.Z;
            int pc = Api.Trace.PointContents(new Vector3(probe.X, probe.Y, floorZ + 8f));
            if ((pc & SuperContents.Lava) != 0)
                return true;
            if ((pc & SuperContents.Slime) != 0 && origin.Z - floorZ > 16f)
                return true;
        }

        if (features is not null)
        {
            if (features.TryFind(probe, MapFeatureKind.Hurt, out _)
                || features.TryFind(new Vector3(probe.X, probe.Y, floorZ + 8f), MapFeatureKind.Hurt, out _))
                return true;
        }

        if (field is not null
            && field.TrySampleBelow(new Vector3(probe.X, probe.Y, MathF.Max(origin.Z, probe.Z)), out FloorSpan span))
        {
            if (span.Has(NavContent.Lethal | NavContent.Void))
                return true;
            if (span.Has(NavContent.Harmful) && origin.Z - span.FloorZ > 32f)
                return true;
        }

        return false;
    }

    private static void WriteTraceFan(Player bot, in MoveIntent intent, NavField? field, MapFeatures? features,
        float fx, float fy, Span<float> dest)
    {
        const float reach = TraceFanReach;

        Vector3 mins = intent.HullMins, maxs = intent.HullMaxs;
        // Shrink the sweep box a little so it clears doorways the real hull squeezes through; a full-width
        // probe reports "blocked" on every gap exactly as wide as the player.
        mins = new Vector3(mins.X * 0.6f, mins.Y * 0.6f, mins.Z * 0.5f);
        maxs = new Vector3(maxs.X * 0.6f, maxs.Y * 0.6f, maxs.Z * 0.5f);

        Vector3 eye = bot.Origin + new Vector3(0f, 0f, 8f);
        Span<Vector3> ends = stackalloc Vector3[TraceFanRays];
        Span<float> fracs = stackalloc float[TraceFanRays];
        Span<float> normalZs = stackalloc float[TraceFanRays];

        for (int i = 0; i < TraceFanRays; i++)
        {
            float cs = TraceFanCos[i], sn = TraceFanSin[i];
            float dx = fx * cs - fy * sn;
            float dy = fx * sn + fy * cs;
            // The last ray is the ledge probe: forward and down, to catch a drop the baked field smooths over
            // when a ledge falls between lattice columns.
            Vector3 dir = i == TraceFanRays - 1
                ? new Vector3(dx * LedgeInvLen, dy * LedgeInvLen, LedgeZ)
                : new Vector3(dx, dy, 0f);
            ends[i] = eye + dir * reach;
        }

        Api.Trace.TraceBatchFromOrigin(eye, mins, maxs, ends, MoveFilter.Normal, bot, fracs, normalZs);

        for (int i = 0; i < TraceFanRays; i++)
        {
            dest[i * 2] = fracs[i];
            dest[i * 2 + 1] = normalZs[i];
        }

        // Wave 9 projected landing hazard check folded into ray 5's existing (frac, normalZ) slot:
        // warns on void drops, trigger_hurt pits, and lava along velocity without false-firing on walls or pads.
        if (bot.JumpPadCount == 0 && bot.Velocity.Z <= 260f)
        {
            int ledgeIdx = (TraceFanRays - 1) * 2;
            bool ledgeHaz = false;
            if (fracs[TraceFanRays - 1] < 0.99f)
            {
                Vector3 hitPos = eye + (ends[TraceFanRays - 1] - eye) * fracs[TraceFanRays - 1];
                ledgeHaz = IsProjectedLandingHazardous(bot.Origin, hitPos, field, features);
            }
            float vXY = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
            if (!ledgeHaz && vXY >= 60f && (field is not null || features is not null))
            {
                float mx = bot.Velocity.X / vXY;
                float my = bot.Velocity.Y / vXY;
                float projDist = Math.Clamp(vXY * 0.30f, 48f, 160f);
                float zProj = bot.OnGround ? bot.Origin.Z : bot.Origin.Z + bot.Velocity.Z * 0.30f - 36f;
                Vector3 midPt = new(bot.Origin.X + mx * (projDist * 0.5f), bot.Origin.Y + my * (projDist * 0.5f), bot.Origin.Z);
                Vector3 endPt = new(bot.Origin.X + mx * projDist, bot.Origin.Y + my * projDist, zProj);
                ledgeHaz = IsProjectedLandingHazardous(bot.Origin, midPt, field, features)
                    || IsProjectedLandingHazardous(bot.Origin, endPt, field, features);
            }
            if (ledgeHaz)
            {
                dest[ledgeIdx] = 1f;
                dest[ledgeIdx + 1] = -1f;
            }
        }
    }

    // ---- helpers ----

    /// <summary>
    /// Rotate a world vector into the goal frame: (forward, right, up). Right is (fy, -fx), the same
    /// handedness <c>QMath.AngleVectors</c> produces, so the observation's "right" and the action's
    /// <see cref="NeuralAction.MoveRight"/> mean the same thing.
    /// </summary>
    private static Vector3 ToFrame(Vector3 v, float fx, float fy)
        => new(v.X * fx + v.Y * fy, v.X * fy - v.Y * fx, v.Z);

    private static void WriteDir(Span<float> dest, ref int w, Vector3 delta, float fx, float fy)
    {
        const float scale = 1f / 512f;
        Vector3 l = ToFrame(delta, fx, fy);
        dest[w++] = Math.Clamp(l.X * scale, -4f, 4f);
        dest[w++] = Math.Clamp(l.Y * scale, -4f, 4f);
        dest[w++] = Math.Clamp(l.Z * scale, -4f, 4f);
    }

    private static Vector3 WrapPitchYaw(Vector3 a)
    {
        a.Y -= MathF.Floor(a.Y / 360f) * 360f;
        if (a.Y >= 180f) a.Y -= 360f;
        while (a.X < -180f) a.X += 360f;
        while (a.X > 180f) a.X -= 360f;
        return a;
    }

    /// <summary>
    /// The held weapon reduced to eight buckets. The policy does not need to distinguish a machinegun from
    /// an HLAC; it needs to know whether it is holding something it can move with, and how heavy the switch
    /// away would be.
    /// </summary>
    private static int WeaponIndex(Player bot)
    {
        Weapon? held = Inventory.CurrentWeapon(bot);
        if (held is null) return 0;
        return held.NetName switch
        {
            "blaster" => 1,
            "crylink" => 2,
            "devastator" => 3,
            "mortar" => 4,
            "electro" => 5,
            "vortex" or "vaporizer" => 6,
            _ => 7,
        };
    }

    /// <summary>Cached <see cref="Weapon"/> descriptor for movement weapon index <paramref name="index"/>.</summary>
    internal static Weapon? MovementWeaponAt(int index)
    {
        if ((uint)index >= (uint)MovementWeapons.Length) return null;
        Weapon?[]? cache = _movementWeaponCache;
        if (cache is not null && cache[index] is { } cached) return cached;
        Weapon? w = Weapons.ByName(MovementWeapons[index]);
        if (w is not null)
        {
            cache ??= new Weapon?[MovementWeapons.Length];
            cache[index] = w;
            _movementWeaponCache = cache;
        }
        return w;
    }

    /// <summary>True when <paramref name="held"/> is one of the policy's movement weapons.</summary>
    internal static bool IsMovementWeapon(Weapon? held)
    {
        if (held is null) return false;
        for (int i = 0; i < MovementWeapons.Length; i++)
            if (ReferenceEquals(held, MovementWeaponAt(i))) return true;
        return false;
    }

    /// <summary>True when the bot owns the indexed movement weapon and has the ammo to fire it.</summary>
    internal static bool MovementWeaponReady(Player bot, int index)
        => Inventory.ClientHasWeapon(bot, MovementWeaponAt(index), andAmmo: true, complain: false);

    /// <summary>True when the bot owns the named movement weapon and has the ammo to fire it.</summary>
    internal static bool MovementWeaponReady(Player bot, string weaponName)
        => Inventory.ClientHasWeapon(bot, Weapons.ByName(weaponName), andAmmo: true, complain: false);
}

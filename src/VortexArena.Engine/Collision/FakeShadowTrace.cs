using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;

namespace VortexArena.Engine.Collision;

/// <summary>
/// Pure, Godot-free ground-drop trace and caster filtering for <c>FakeShadowRenderer</c> (<c>r_fakeshadows</c>).
/// Rejects void / invisible / sky / caulk / clip / trigger / nomarks / noimpact / start-solid hits,
/// steps past thin invisible clip/nodraw overlays onto real floors beneath them, and traces with
/// <see cref="MoveFilter.NoMonsters"/> so shadows land on solid moving brushes (<c>func_plat</c>,
/// <c>func_door</c>, <c>func_train</c>) rather than falling through to void underneath.
/// </summary>
public static class FakeShadowTrace
{
    /// <summary>Surface flags that can never receive a projected shadow.</summary>
    public const int RejectedSurfaceFlags =
        Q3SurfaceFlags.Sky
        | Q3SurfaceFlags.NoImpact
        | Q3SurfaceFlags.NoMarks
        | Q3SurfaceFlags.NoDraw
        | Q3SurfaceFlags.NonSolid;

    /// <summary>Hard-stop flags where the trace must terminate with no shadow rather than stepping through.</summary>
    private const int HardStopSurfaceFlags =
        Q3SurfaceFlags.Sky
        | Q3SurfaceFlags.NoImpact;

    private const int MaxPassThroughSteps = 4;
    private const float PassThroughNudge = 1.0f;
    private const float MaxThinLayerThickness = 8.0f;

    public readonly record struct DropResult(
        bool Valid,
        float Fraction,
        Vector3 EndPos,
        Vector3 PlaneNormal,
        bool HitEntity);

    /// <summary>Players and pickups ground; everything else does not.</summary>
    public static bool IsCasterClass(string? className)
    {
        if (string.IsNullOrEmpty(className) || className.Length < 5)
            return false;
        return (className[0] | 0x20) switch
        {
            'p' => className.StartsWith("player", StringComparison.OrdinalIgnoreCase),
            'i' => className.StartsWith("item_", StringComparison.OrdinalIgnoreCase),
            'w' => className.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    /// <summary>
    /// True when <paramref name="entity"/> is a visible, shadow-casting player or pickup.
    /// Skips freed entities, <c>EF_NODRAW</c>, <c>EF_NOSHADOW</c>, negative alpha (<c>&lt; 0</c>),
    /// empty models, zero/negative bounds, and unavailable pickups when ghost items are disabled.
    /// </summary>
    public static bool IsValidCaster(Entity entity, bool drawUnavailableAsGhost)
    {
        if (entity is null || entity.IsFreed)
            return false;
        if (!IsCasterClass(entity.ClassName))
            return false;
        if ((entity.Effects & (EffectFlags.NoDraw | EffectFlags.NoShadow)) != 0)
            return false;
        if (entity.Alpha < 0f)
            return false;
        if (string.IsNullOrEmpty(entity.Model))
            return false;
        if (!entity.ItemAvailable && !drawUnavailableAsGhost)
            return false;
        Vector3 size = entity.Maxs - entity.Mins;
        return size.X > 0f && size.Z > 0f;
    }

    /// <summary>
    /// True when a hit surface should never receive a fake shadow (sky, void, caulk, nodraw, clip,
    /// trigger, hint, skip, noimpact, nomarks, nonsolid, etc.).
    /// </summary>
    public static bool IsRejectedSurface(int surfaceFlags, int hitContents, string? textureName)
    {
        if ((surfaceFlags & RejectedSurfaceFlags) != 0)
            return true;
        if ((hitContents & SuperContents.Sky) != 0)
            return true;
        return IsRejectedTextureName(textureName, out _);
    }

    /// <summary>
    /// Classifies <paramref name="textureName"/> (Q3/DarkPlaces shader path) as a rejected compiler/tool
    /// or void/sky shader. Sets <paramref name="hardStop"/> to true for sky/caulk/void/noimpact/nomarks
    /// surfaces where the trace must stop immediately instead of stepping past an invisible clip layer.
    /// </summary>
    public static bool IsRejectedTextureName(string? textureName, out bool hardStop)
    {
        hardStop = false;
        if (string.IsNullOrWhiteSpace(textureName))
            return false;

        ReadOnlySpan<char> span = textureName.AsSpan().Trim();
        // Normalize backslashes on stack for short shader names (QPath <= 64 chars typically).
        Span<char> normBuf = span.Length <= 128 ? stackalloc char[span.Length] : new char[span.Length];
        for (int i = 0; i < span.Length; i++)
            normBuf[i] = span[i] == '\\' ? '/' : span[i];
        ReadOnlySpan<char> path = normBuf;

        if (path.StartsWith("textures/", StringComparison.OrdinalIgnoreCase))
            path = path["textures/".Length..];

        // Skybox shader directories (e.g. skies/space_sky, common/sky).
        if (path.StartsWith("skies/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("sky/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("common/sky", StringComparison.OrdinalIgnoreCase))
        {
            hardStop = true;
            return true;
        }

        // Extract basename after the last '/' so both "common/caulk" and bare "caulk" match cleanly.
        int slash = path.LastIndexOf('/');
        ReadOnlySpan<char> baseName = slash >= 0 ? path[(slash + 1)..] : path;
        bool inCommon = path.StartsWith("common/", StringComparison.OrdinalIgnoreCase);

        // Hard-stop invisible void/sky/no-mark tool shaders.
        if (baseName.Equals("caulk", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("sky", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("void", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("noimpact", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("nomarks", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("nodrop", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("noshader", StringComparison.OrdinalIgnoreCase))
        {
            hardStop = true;
            return true;
        }

        // Invisible clip/nodraw/trigger/portal/hint tool shaders (never draw a shadow on them;
        // thin layers above a real floor may be stepped past).
        if (baseName.Equals("nodraw", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("nodrawnonsolid", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("nodrawsolid", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("clip", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("weapclip", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("full_clip", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("playerclip", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("monsterclip", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("botclip", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("metalclip", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("missileclip", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("vehicleclip", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("trigger", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("hint", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("hintskip", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("hintlocal", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("skip", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("antiportal", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("areaportal", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("clusterportal", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("origin", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("cushion", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("donotenter", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("do_not_enter", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("nolightmap", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("invisible", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (inCommon && baseName.StartsWith("nodraw", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static bool IsInvisibleEntity(Entity? ent)
        => ent is not null && ((ent.Effects & EffectFlags.NoDraw) != 0 || ent.Alpha < 0f || string.IsNullOrEmpty(ent.Model));

    /// <summary>
    /// Cast a shadow ray from <paramref name="start"/> along unit vector <paramref name="dir"/> for up to
    /// <paramref name="throwDist"/> units using <see cref="MoveFilter.NoMonsters"/> (world + solid moving
    /// brushes like <c>func_plat</c>/<c>func_door</c>/<c>func_train</c>, ignoring players/items/triggers).
    /// Rejects solid-start, sky, void, caulk, nomarks, noimpact, nodraw, nonsolid, and clip hits; steps past
    /// thin invisible clip/nodraw layers when a real floor lies underneath.
    /// </summary>
    public static DropResult TraceDrop(ITraceService tracer, Vector3 start, Vector3 dir, float throwDist)
    {
        if (tracer is null || throwDist <= 0f)
            return default;

        Vector3 targetEnd = start + dir * throwDist;
        float offset = 0f;

        for (int step = 0; step <= MaxPassThroughSteps; step++)
        {
            float remaining = throwDist - offset;
            if (remaining <= 0.01f)
                return default;

            Vector3 curStart = start + dir * offset;
            TraceResult tr = tracer.Trace(curStart, Vector3.Zero, Vector3.Zero, targetEnd, MoveFilter.NoMonsters, null);

            if (tr.StartSolid || tr.AllSolid)
                return default;
            if (tr.Fraction >= 1f)
                return default;

            float hitDist = offset + tr.Fraction * remaining;
            bool invisibleEnt = IsInvisibleEntity(tr.Ent);
            bool rejectedTex = IsRejectedTextureName(tr.DpHitTextureName, out bool texHardStop);
            int sf = tr.DpHitQ3SurfaceFlags;
            bool hardStop = (sf & HardStopSurfaceFlags) != 0
                || (tr.DpHitContents & SuperContents.Sky) != 0
                || texHardStop;

            if (hardStop)
                return default;

            bool isNoDrawOrNonSolid = (sf & (Q3SurfaceFlags.NoDraw | Q3SurfaceFlags.NonSolid)) != 0;
            bool isNoMarksOnly = (sf & Q3SurfaceFlags.NoMarks) != 0 && !isNoDrawOrNonSolid && !rejectedTex && !invisibleEnt;
            if (isNoMarksOnly)
                return default; // real opaque nomarks surface (e.g. liquid / nomarks floor): do not shadow or punch through

            if (!invisibleEnt && !rejectedTex && !isNoDrawOrNonSolid)
            {
                float totalFraction = Math.Clamp(hitDist / throwDist, 0f, 1f);
                return new DropResult(true, totalFraction, tr.EndPos, tr.PlaneNormal, tr.Ent is not null);
            }

            // Hit an invisible clip/nodraw/nonsolid layer or invisible brush entity: try to clear a thin layer
            // to reach a real floor underneath, while stopping if it is a thick void brush.
            if (step == MaxPassThroughSteps)
                return default;

            float nextOffset = hitDist + PassThroughNudge;
            if (!TryAdvanceOutOfThinLayer(tracer, start, dir, throwDist, ref nextOffset))
                return default;
            offset = nextOffset;
        }

        return default;
    }

    private static bool TryAdvanceOutOfThinLayer(
        ITraceService tracer, Vector3 start, Vector3 dir, float throwDist, ref float offset)
    {
        float probeLimit = MathF.Min(throwDist, offset + MaxThinLayerThickness);
        float probeStep = 1.0f;
        while (offset < probeLimit)
        {
            Vector3 probePos = start + dir * offset;
            TraceResult probe = tracer.Trace(probePos, Vector3.Zero, Vector3.Zero, probePos, MoveFilter.NoMonsters, null);
            if (!probe.StartSolid && !probe.AllSolid)
                return true;
            offset += probeStep;
        }
        return false;
    }
}

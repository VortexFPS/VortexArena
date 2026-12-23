using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public sealed partial class DecorFieldSampler
{
    internal float AvailableDrop(Vector3 point, float limit)
        => TraceRay(point, -Vector3.UnitZ, limit, out float distance, out _, out _) ? distance : limit;

    internal float AvailableRise(Vector3 point, float limit)
        => TraceRay(point, Vector3.UnitZ, limit, out float distance, out _, out _) ? distance : limit;

    // A sky portal immediately above the lip closes the BSP but has no
    // visible soffit or walkable deck. Only that case can carry tall crests.
    internal float AvailableCrest(Vector3 point)
    {
        float limit = DecorFairnessSettings.Default.MaxLowSoftPieceHeight;
        if (!TraceRay(point, Vector3.UnitZ, limit, out float distance, out bool sky, out _)) return limit;
        return sky && distance > 0 && distance <= 8 ? 96 : distance;
    }
}

public static partial class DecorSolver
{
    // Keep the original wall/slot key for overrides. Grow outwards only as far as the
    // contiguous supported ledge. A stair or painted exclusion trims the corresponding
    // side, instead of cancelling every strand on the other side of the anchor.
    private static bool FitHangingGrowth(RoomSolveContext ctx, DecorKitRule rule, DecorFieldSampler sampler,
        IReadOnlyList<DecorPaintedMaskChannel> masks, Vector3 normal, float slotWidth,
        float scale, int seed, bool web, bool pinned, ref Vector3 mount, out Vector2 size)
    {
        size = default;
        if (MathF.Abs(normal.Z) > .015f) return false;
        var rng = new DecorKitGeometry.DecorRng(seed ^ 0x7452);
        bool lush = rule.ProfileOrModuleId == "hanging_vines" && ctx.Theme.Joinery == "canopy_lab";
        float spread = rule.ProfileOrModuleId == "alien_tendrils" ? 1.80f : lush ? 1.52f : 1;
        float width = MathF.Min(MathF.Min(1024, slotWidth - 3), rule.Width * scale * spread * rng.Range(.41f, 1.35f));
        float drop = MathF.Min(300, rule.Height * scale * rng.Range(lush ? 1.01f : .79f, 1.63f));
        if (width < 24 || drop < 22) return false;

        float clearance = DecorFairnessSettings.Default.SoftHeadHeight + 2;
        var right = Vector3.Normalize(Vector3.Cross(normal, Vector3.UnitZ));
        var anchor = mount;
        bool Fits(float x)
        {
            var p = anchor + x * right;
            if (!sampler.HasBacking(p, normal)) return false;
            // Do not attach a curtain halfway down an uninterrupted wall just
            // because the source map splits it into separate material runs.
            if (!pinned && sampler.HasBacking(p + Vector3.UnitZ * 6, normal)) return false;
            float near = sampler.AvailableDrop(p + normal * 2, drop + clearance);
            float far = sampler.AvailableDrop(p + normal * 17, drop + clearance);
            if (lush || rule.ProfileOrModuleId == "alien_tendrils")
                far = Math.Min(far, sampler.AvailableDrop(p + normal * 27, drop + clearance));
            float h = MathF.Min(near, far) - clearance;
            if (h < 22) return false;
            if (web && !sampler.HasBacking(p - Vector3.UnitZ * h, normal)) return false;
            if (!pinned && masks.Count > 0)
            {
                for (float z = 0; z < h + 10; z += 10)
                {
                    var point = p - Vector3.UnitZ * MathF.Min(z, h);
                    if (EvaluateNoDecorationMask(masks, point, ctx.Room.Key) >= .35f ||
                        EvaluateNoDecorationMask(masks, point + normal * 18, ctx.Room.Key) >= .35f) return false;
                }
            }
            drop = MathF.Min(drop, h);
            return true;
        }
        if (!Fits(0)) return false;
        int probes = (int)MathF.Ceiling(width / 24);
        float step = width * .5f / probes;
        float left = 0, rightEdge = 0;
        for (int i = 1; i <= probes && Fits(-i * step); i++) left = -i * step;
        for (int i = 1; i <= probes && Fits(i * step); i++) rightEdge = i * step;
        if (rightEdge - left < 24) return false;
        mount += right * ((rightEdge + left) * .5f);
        size = new Vector2(rightEdge - left, drop);
        return true;
    }

    // A creeper may emerge over an open edge but never through a soffit, into
    // an artist's clear mask, or high enough to hide a player on the upper deck.
    private static float CrestClearance(RoomSolveContext ctx, DecorFieldSampler sampler,
        IReadOnlyList<DecorPaintedMaskChannel> masks, Vector3 mount, Vector3 normal, float width, bool pinned)
    {
        if (width < 60 || ctx.Theme.Joinery is not ("canopy_lab" or "jungle_ruin")) return 0;
        var right = Vector3.Normalize(Vector3.Cross(normal, Vector3.UnitZ));
        float rise = float.MaxValue;
        int count = (int)MathF.Ceiling(width / 16);
        for (int i = 0; i <= count; i++)
        {
            var p = mount + right * (width * (i / (float)count - .5f));
            for (int d = 2; d <= 26; d += 12)
            {
                var point = p + normal * d;
                rise = MathF.Min(rise, sampler.AvailableCrest(point));
                if (rise < 9) return 0;
                if (pinned || masks.Count == 0) continue;
                for (float h = 6; h < rise; h += 8)
                    if (EvaluateNoDecorationMask(masks, point + Vector3.UnitZ * h, ctx.Room.Key) >= .35f) return 0;
            }
        }
        return rise - 1;
    }
}

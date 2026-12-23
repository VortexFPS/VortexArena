using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    private readonly record struct Panel(InterpretedSurfaceRun Run, int Slot, Vector3 Center, Vector3 Right,
        Vector3 Up, float Width, float Height, float Depth, int Bays = 1, int Winding = 0, bool Focal = false);

    // Intersect a row with both ends of the inset band in the local plane of a convex brush
    // winding. A sloped edge reduces the available width. Never bridge distinct windings or holes.
    private static IEnumerable<Panel> PanelSites(RoomSolveContext ctx, InterpretedSurfaceRun run, DecorKitRule rule)
    {
        if (run.IsPatch || run.Class == SurfaceClass.Step || run.Area < 2400) yield break;
        Vector3 n = run.Normal;
        bool wall = run.Class == SurfaceClass.Wall;
        bool floor = n.Z > .45f;
        float depth = MathF.Min(rule.ReliefDepth, floor ? .84f : wall ? 7.5f : 6f);
        Vector3 r = Vector3.Normalize(Vector3.Cross(MathF.Abs(n.Z) > .995f ? Vector3.UnitY : Vector3.UnitZ, n));
        Vector3 u = Vector3.Normalize(Vector3.Cross(n, r));
        int slot = 0;
        int polygon = 0;
        foreach (var winding in run.Polygons)
        {
            polygon++;
            if (winding.Length < 3) continue;
            var origin = winding[0];
            var poly = new Vector2[winding.Length];
            for (int i = 0; i < poly.Length; i++)
            {
                var v = winding[i] - origin;
                poly[i] = new(Vector3.Dot(v, r), Vector3.Dot(v, u));
            }
            float bottom = poly.Min(v => v.Y) + (wall ? 15 : 5);
            float top = poly.Max(v => v.Y) - (wall ? 18 : 5);
            float minH = 42f;
            if (top - bottom < minH) continue;
            float targetHeight = Math.Max(72, rule.Height) * (floor ? 1.5f : 1);
            int rows = Math.Clamp((int)MathF.Round((top - bottom) / targetHeight), 1, 16);
            float step = (top - bottom) / rows;
            float height = Math.Min(step - 2, targetHeight * 1.5f);
            for (int row = 0; row < rows; row++)
            {
                float y = bottom + step * (row + .5f);
                float lo = float.NegativeInfinity, hi = float.PositiveInfinity;
                foreach (float cut in new[] { y - height * .5f, y + height * .5f })
                {
                    float left = float.PositiveInfinity, right = float.NegativeInfinity;
                    for (int i = 0; i < poly.Length; i++)
                    {
                        var a = poly[i];
                        var b = poly[(i + 1) % poly.Length];
                        if (MathF.Abs(b.Y - a.Y) < .0001f || (cut - a.Y) * (cut - b.Y) > 0) continue;
                        float x = a.X + (b.X - a.X) * ((cut - a.Y) / (b.Y - a.Y));
                        left = Math.Min(left, x);
                        right = Math.Max(right, x);
                    }
                    lo = Math.Max(lo, left + 6);
                    hi = Math.Min(hi, right - 6);
                }
                if (wall && ctx.FittedEnds.TryGetValue((run.Id, true), out var start))
                    lo = Math.Max(lo, Vector3.Dot(start - origin, r) + 6);
                if (wall && ctx.FittedEnds.TryGetValue((run.Id, false), out var end))
                    hi = Math.Min(hi, Vector3.Dot(end - origin, r) - 6);
                float minWidth = Math.Max(36, rule.MinSpan);
                if (hi - lo < minWidth) continue;
                float targetWidth = Math.Max(64, rule.Width) * (floor ? 1.5f : 1);
                int cols = Math.Clamp((int)MathF.Round((hi - lo) / targetWidth), 1, 24);
                float pitch = (hi - lo) / cols;
                float width = Math.Min(pitch - 3, targetWidth * 1.5f);
                if (width < minWidth - 3 || (rule.MaxSpan > 0 && width > rule.MaxSpan)) continue;
                for (int col = 0; col < cols; col++)
                {
                    Vector3 center = origin + r * (lo + pitch * (col + .5f)) + u * y;
                    yield return new(run, slot++, center, r, u, width, height, depth, Winding: polygon);
                }
            }
        }
    }

    // The existing panel slots are conservative rectangles on convex windings. Reclaim
    // only their known edge insets (1.5 per panel and 6 per winding), never an air gap.
    private static IEnumerable<Panel> AssemblePanels(IEnumerable<Panel> sites, RoomSolveContext ctx, DecorKitRule rule,
        DecorFieldSampler sampler, IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides)
    {
        var walls = new List<Panel>();
        foreach (var p in sites)
        {
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "panel", p.Run.Id, rule.ProfileOrModuleId,
                rule.Kind, subSlot: "face", slotIndex: p.Slot);
            if (p.Run.Class == SurfaceClass.Wall && Math.Abs(p.Run.Normal.Z) < .00001f
                && p.Height >= 68 && p.Width >= 58 && !overrides.ByAnchor.ContainsKey(anchor.AnchorKey)
                && EvaluateNoDecorationMask(masks, p.Center, ctx.Room.Key) < .35f)
                walls.Add(p);
            else yield return p;
        }
        var rows = new List<Panel>();
        static int Snap(float x) => (int)MathF.Round(x * 32);
        foreach (var row in walls.GroupBy(p => (Snap(p.Center.Z), Snap(p.Height), Snap(p.Run.Normal.X * 1024),
            Snap(p.Run.Normal.Y * 1024), Snap(Vector3.Dot(p.Run.Normal, p.Center)), p.Run.DominantMaterial)))
        {
            var sorted = row.OrderBy(p => Vector3.Dot(p.Center, p.Right)).ToArray();
            for (int i = 0; i < sorted.Length;)
            {
                var first = sorted[i];
                var last = first;
                int j = i + 1;
                float span = first.Width;
                while (j < sorted.Length)
                {
                    var next = sorted[j];
                    float gap = Vector3.Dot(next.Center - last.Center, first.Right) - (last.Width + next.Width) * .5f;
                    float allowance = last.Run == next.Run && last.Winding == next.Winding ? 3 : 15;
                    if (gap < 0 || gap > allowance + .015f
                        || (rule.MaxSpan > 0 && span + gap + next.Width > rule.MaxSpan)) break;
                    var joint = last.Center + first.Right * ((last.Width + gap) * .5f);
                    bool Valid(Vector3 point) => sampler.HasBacking(point, first.Run.Normal, first.Depth + 2)
                        && EvaluateNoDecorationMask(masks, point, ctx.Room.Key) < .35f;
                    var dy = first.Up * (.48f * first.Height);
                    if (!Valid(joint) || !Valid(joint + dy) || !Valid(joint - dy)) break;
                    span += gap + next.Width;
                    last = next;
                    j++;
                }
                rows.Add(first with
                {
                    Center = first.Center + first.Right * ((span - first.Width) * .5f),
                    Width = span,
                    Bays = j - i
                });
                i = j;
            }
        }

        // Remove the horizontal seam between identical courses on one winding.
        // A break, setback, masked joint or edited upper course ends the elevation.
        foreach (var column in rows.GroupBy(p => (p.Run.Id, p.Winding, Snap(p.Center.X), Snap(p.Center.Y), Snap(p.Width))))
        {
            var stack = column.OrderBy(p => p.Center.Z).ToArray();
            var field = stack[0];
            foreach (var next in stack.Skip(1))
            {
                float gap = next.Center.Z - field.Center.Z - (next.Height + field.Height) * .5f;
                var joint = field.Center + field.Up * ((field.Height + gap) * .5f);
                var key = DecorPieceAnchorId.Create(ctx.Room.Id, "panel", next.Run.Id, rule.ProfileOrModuleId,
                    rule.Kind, subSlot: "arcade", slotIndex: next.Slot);
                bool Supported()
                {
                    int probes = Math.Max(2, (int)MathF.Ceiling(field.Width / 64));
                    for (int i = 0; i <= probes; i++)
                    {
                        var point = joint + field.Right * (field.Width * ((float)i / probes - .5f));
                        if (!sampler.HasBacking(point, field.Run.Normal, field.Depth + 2) ||
                            EvaluateNoDecorationMask(masks, point, ctx.Room.Key) >= .35f) return false;
                    }
                    return true;
                }
                if (gap >= 0 && gap <= 2.02f && !overrides.ByAnchor.ContainsKey(key.AnchorKey) && Supported())
                    field = field with
                    {
                        Center = field.Center + field.Up * ((next.Height + gap) * .5f),
                        Height = field.Height + next.Height + gap,
                        Bays = Math.Max(2, field.Bays)
                    };
                else
                {
                    yield return field;
                    field = next;
                }
            }
            yield return field;
        }
    }

    // Cut each mounting interval against a stair flight BEFORE joining bays.
    // A stair ending a few units inside one end of a gallery must not clear
    // the entire wall. Use the conservative lane bounds, including a player
    // width of free space on both ends and the full depth of the relief.
    private static Panel? CutStairs(Panel p,InterpretedFeature[] flights)
    {
        foreach (var stair in flights)
        {
            var d = (stair.BoundsMin+stair.BoundsMax)*.5f-p.Center;
            var half = (stair.BoundsMax-stair.BoundsMin)*.5f+new Vector3(32,32,0);
            if (Math.Abs(d.Z)>=half.Z+p.Height*.5f) continue;
            var n = p.Run.Normal;
            float depth=Vector3.Dot(n,d);
            float across=Vector3.Dot(Vector3.Abs(n),half);
            if (depth+across<=0 || depth-across>=p.Depth) continue;
            float u=Vector3.Dot(d,p.Right);
            float radius=Vector3.Dot(Vector3.Abs(p.Right),half);
            float start=-p.Width*.5f, end=-start;
            if (u+radius<=start || u-radius>=end) continue;
            if (u>0) end=u-radius-.125f;
            else start=u+radius+.125f;
            if (end-start<58) return null;
            p=p with { Center=p.Center+p.Right*((end+start)*.5f), Width=end-start };
        }
        return p;
    }

    // Composition follows assembly. Reserve whole elevations before the density roll so
    // Detail can reveal more landmarks without shuffling the ones already present.
    private static IEnumerable<Panel> ComposeElevations(IEnumerable<Panel> assembled, RoomSolveContext ctx,
        DecorKitRule rule, DecorFieldSampler sampler, OverrideIndex overrides)
    {
        var candidates = new List<(Panel Site, float Priority, bool Explicit, bool Visible)>();
        var selected = new List<Panel>();
        var flights = sampler.Map.Features.Where(f => f.Kind == InterpretedFeatureKind.Stairs &&
            !f.Ignored && f.RoomId == ctx.Room.Id && f.StepCount >= 3).ToArray();
        foreach (var p in assembled)
        {
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "panel", p.Run.Id, rule.ProfileOrModuleId,
                rule.Kind, subSlot: p.Bays > 1 ? "arcade" : "face", slotIndex: p.Slot);
            bool edited = overrides.ByAnchor.ContainsKey(anchor.AnchorKey);
            // Floor plates compete with pickups. Ceiling medallions compete with the light kit.
            if (!edited && (p.Run.Class != SurfaceClass.Wall || p.Width < 78 || p.Height < 86 ||
                MathF.Abs(p.Run.Normal.Z) > .01f)) continue;
            if (!sampler.Map.Voxels.TryGetCell(p.Center + p.Run.Normal *
                Math.Max(12, sampler.Map.Voxels.CellSize * .75f), out var air) && !edited) continue;
            // Leave one player width beside a stair flight clear through the rise.
            // A screen mounted behind a stair stringer can otherwise look half buried.
            if (!edited && flights.Length != 0)
            {
                var extent = Vector3.Abs(p.Right) * (p.Width * .5f) + Vector3.UnitZ * (p.Height * .5f)
                    + new Vector3(32, 32, 0);
                var front = p.Center + p.Run.Normal * p.Depth;
                Vector3 lo = Vector3.Min(p.Center, front) - extent, hi = Vector3.Max(p.Center, front) + extent;
                if (flights.Any(f => lo.X < f.BoundsMax.X && lo.Y < f.BoundsMax.Y && lo.Z < f.BoundsMax.Z &&
                    hi.X > f.BoundsMin.X && hi.Y > f.BoundsMin.Y && hi.Z > f.BoundsMin.Z)) continue;
            }
            // Prefer broad upper fields above the local floor, including raised walkways.
            float exposure = sampler.Landmarks.Exposure(p.Center, p.Run.Normal, p.Right, p.Width);
            float score = Math.Min(p.Width, 480) * Math.Min(p.Height, 280) * (.22f + exposure);
            score *= air.FloorHeight < 86 ? .42f : air.FloorHeight > 380 ? .72f : 1;
            score *= .91f + .18f * DecorDeterministicHash.UnitFloat(ctx.Seed, p.Run.Id, $"field{p.Slot}");
            // An edit forces eligibility, while the original priority still determines
            // the motif. Pinning a focal screen must not turn it into a side screen.
            candidates.Add((p, score, edited, exposure > .1f));
        }
        foreach (var (p, _, edited, visible) in candidates.OrderByDescending(c => c.Priority))
        {
            bool Crowds(Panel other)
            {
                float dot = Vector3.Dot(other.Run.Normal, p.Run.Normal);
                if (dot < -.5f) return false;
                var delta = other.Center - p.Center;
                if (dot < .99f || Math.Abs(Vector3.Dot(delta, p.Run.Normal)) > 16)
                    return delta.LengthSquared() < 224 * 224;
                float gap = Math.Abs(Vector3.Dot(delta, p.Right)) - .5f * (p.Width + other.Width);
                // Allow independent fields across a doorway-sized break in the source.
                float separation = p.Run == other.Run ? 160 : 88;
                return gap < separation && Math.Abs(delta.Z) < 360;
            }
            if (!edited && selected.Any(Crowds)) continue;
            // One landmark per room. Secondary walls use the same structure, with
            // a quieter crown. Blind or narrow fragments never get the main motif.
            bool focal = visible && p.Width >= 150 && p.Height >= 100 && !selected.Any(s => s.Focal);
            var field = p with { Focal = focal };
            selected.Add(field);
            yield return field;
        }
    }

    // A high wall can terminate above several different platform heights.
    // Seat each pier on the skirting directly beneath it. Where no supported
    // path exists, return -1 for a cantilever knee with no dangling plinth.
    private static Vector2 FitPierDrops(Panel p, RoomSolveContext ctx, DecorFieldSampler sampler,
        IReadOnlyList<DecorPaintedMaskChannel> masks, DecorSolvedPiece[] skirts, DecorSolvedPiece[] fixtures)
    {
        if (p.Focal || p.Height < 86 || p.Width < 78 || p.Run.Normal.Z != 0 || skirts.Length == 0 ||
            (p.Height < 115 && p.Width > 210)) return default;
        float stock = DecorKitGeometry.PierStock(p.Width,p.Height);
        float Fit(int side)
        {
            var foot = p.Center - p.Up * (.5f*p.Height) + side * p.Right * (p.Width*.5f - stock*1.6f);
            float drop = float.PositiveInfinity;
            foreach (var strip in skirts)
            {
                if (Vector3.Dot(strip.AnchorNormal,p.Run.Normal) < .999f ||
                    Math.Abs(Vector3.Dot(strip.AnchorPos - foot,p.Run.Normal)) > 1 ||
                    foot.X < strip.BoundsMin.X-1 || foot.X > strip.BoundsMax.X+1 ||
                    foot.Y < strip.BoundsMin.Y-1 || foot.Y > strip.BoundsMax.Y+1) continue;
                float gap = foot.Z - strip.BoundsMax.Z;
                if (gap >= 0 && gap <= 224) drop = Math.Min(drop,gap);
            }
            if (!float.IsFinite(drop)) return foot.Z - p.Run.BoundsMin.Z < 22 ? 0 : -1;
            var radius = Vector3.Abs(p.Right) * (1.42f*stock) + Vector3.Abs(p.Run.Normal)*p.Depth;
            var lo = foot - radius - p.Up*drop;
            var hi = foot + radius;
            bool Overlaps(Vector3 a, Vector3 b) => lo.X < b.X && lo.Y < b.Y && lo.Z < b.Z
                && hi.X > a.X && hi.Y > a.Y && hi.Z > a.Z;
            if (fixtures.Any(f => Overlaps(f.BoundsMin,f.BoundsMax)) ||
                sampler.Map.Features.Any(f => f.Kind == InterpretedFeatureKind.Stairs && !f.Ignored
                    && f.StepCount >= 3 && Overlaps(f.BoundsMin - new Vector3(32,32,0),f.BoundsMax + new Vector3(32,32,0))))
                return -1;
            int intervals = Math.Max(1,(int)MathF.Ceiling(drop/8));
            for (int i=0; i<=intervals; i++)
            for (int j=-1; j<=1; j++)
            {
                var probe = foot - p.Up*(drop*i/intervals) + p.Right*(1.42f*stock*j);
                if (!sampler.HasBacking(probe,p.Run.Normal,p.Depth+2) ||
                    EvaluateNoDecorationMask(masks,probe,ctx.Room.Key) >= .35f) return -1;
            }
            return drop;
        }
        return new(Fit(-1),Fit(1));
    }

    // The deep projecting courses sit above the touch zone. Keep them separate
    // from the wall field so a post down at floor level never licenses an
    // oversized projection. Fit every seat to an existing upper sweep.
    private static void ApplyEaves(RoomSolveContext ctx, DecorKitRule rule, List<InterpretedSurfaceRun> surfaces,
        DecorFieldSampler sampler, IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides,
        List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        if (ctx.Theme.Joinery is not ("dojo" or "cathedral" or "canopy_lab")) return;
        const float projection=21;
        var seats = new List<(Vector3 A,Vector3 B,DecorModuleSpec Spec,DecorPieceAnchorId Anchor,
            DecorPieceOverride? Edit,bool Pinned)>();
        var heads = new HashSet<int>();
        foreach(var p in pieces)
            if (p.RoomId==ctx.Room.Id && p.TargetClass==DecorTargetClass.WallHead &&
                p.LayerKind==DecorKitRuleKind.Sweep && DecorPieceAnchorId.TryParse(p.PieceId,out var key) &&
                key.SubSlot=="head") heads.Add(key.AnchorIndex);
        foreach (var wall in surfaces)
        {
            // Short service walls already have a cornice. Reserve the projecting
            // roof silhouette for tall elevations or broad gallery overhangs.
            if (!heads.Contains(wall.Id) || wall.Class!=SurfaceClass.Wall || wall.Height<224 ||
                (wall.Height<288 && wall.SpanLength<440) ||
                wall.SpanLength<155 || wall.IsPatch || Math.Abs(wall.Normal.Z)>.0001f) continue;
            var n = wall.Normal;
            // Tall elevations have a deeper entablature terminating at the
            // display head. Refit the entire seat, including the lower edge.
            float height = wall.Height >= 300 && ctx.Theme.Joinery is "dojo" or "cathedral" ? 50 : 26;
            var z = wall.HeadStart.Z-height-1;
            var strips = height>26 ? DecorWallLayout.StackedStrips(wall,z,height) : DecorWallLayout.Strips(wall,z,height);
            for(int i=0;i<strips.Count;i++)
            {
                var (a,b)=strips[i];
                float length=Vector3.Distance(a,b);
                if (length<155) continue;
                var right=(b-a)/length;
                var root=(a+b)*.5f;
                var center=root+Vector3.UnitZ*(height*.5f);
                var anchor=DecorPieceAnchorId.Create(ctx.Room.Id,"wallrun",wall.Id,rule.ProfileOrModuleId,
                    rule.Kind,"eave",i);
                if (!EvaluateCandidateDecision(ctx,rule,anchor,center,masks,overrides,
                    out var ov,out _,out bool pinned,out bool swapped,connected:true) || swapped) continue;
                if (!pinned && ComputeMonotonicKeepProbability(ctx,rule,1)<=0) continue;
                // Hold each end clear of the perpendicular cornice and check
                // the full projection above platform landings and doorways.
                float width=length-2*(projection+1);
                int count=(int)MathF.Ceiling(width/18);
                bool Backed()
                {
                    for(int j=0;j<=count;j++)
                    {
                        var foot=root+right*(width*((float)j/count-.5f));
                        if (!sampler.ClearDrop(foot+n*(projection+1),104) ||
                            !sampler.ClearDrop(foot+n*4,104)) return false;
                        for(int k=0;k<=2;k++)
                        {
                            var p=foot+Vector3.UnitZ*(height*.5f*k);
                            if (!sampler.HasBacking(p,n,projection+2) ||
                                (!pinned && EvaluateNoDecorationMask(masks,p,ctx.Room.Key)>=.35f)) return false;
                        }
                    }
                    return true;
                }
                if (!Backed()) continue;
                var spec=new DecorModuleSpec(root,right,Vector3.UnitZ,n,width,height,projection,projection,
                    UvScale:ResolveUvScale(ctx,rule.MaterialRole));
                seats.Add((a,b,spec,anchor,ov,pinned));
            }
        }
        if (seats.Count == 0) return;
        ResolvePieceMaterial(ctx,rule.MaterialRole,out var mat,out var grade);
        foreach(var (a,b,spec,anchor,edit,pinned) in seats)
        {
            // Meet neighbouring sweeps at the intersection of their offset
            // planes. Only the long courses turn. Tiles and tails stop short.
            float? Join(Vector3 joint,int side)
            {
                if (edit!=null) return null;
                foreach(var other in seats)
                {
                    var end=side<0 ? other.B : other.A;
                    if (other.Edit!=null || other.Spec.Height!=spec.Height || Vector3.DistanceSquared(joint,end)>.01f) continue;
                    float cos=Vector3.Dot(spec.Normal,other.Spec.Normal);
                    if (cos<-.005f) continue;
                    var tangent=(spec.Normal+other.Spec.Normal)/(1+cos);
                    var outer=joint+tangent*projection-spec.Right*side;
                    if (!sampler.ClearDrop(outer,104) ||
                        EvaluateNoDecorationMask(masks,joint,ctx.Room.Key)>=.35f) continue;
                    return Vector3.Dot(tangent,spec.Right);
                }
                return null;
            }
            var mesh=DecorKitGeometry.GenerateEaves(ctx.Theme.Joinery,spec,mat,grade,Join(a,-1),Join(b,1));
            var center=spec.Origin+spec.Up*spec.Height*.5f;
            FinalizeAndAddPiece(ctx,rule,anchor,rule.ProfileOrModuleId,pinned,false,mesh,
                center,spec.Normal,pieces,lights);
        }
    }

    private static void ApplyPanels(RoomSolveContext ctx, DecorKitRule rule, List<InterpretedSurfaceRun> surfaces,
        DecorFieldSampler sampler, IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides,
        List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        if (rule.Kind != DecorKitRuleKind.Module || !DecorKitGeometry.IsPanel(rule.ProfileOrModuleId)) return;
        // An order turns its own corners and fills its own fields. One screen per hall is left to be the landmark.
        bool ordered = HasOrder(ctx);
        if (!ordered)
        {
            ApplyWallReturns(ctx, rule, surfaces, sampler, masks, overrides, pieces, lights);
            ApplyEaves(ctx, rule, surfaces, sampler, masks, overrides, pieces, lights);
        }
        var grid = sampler.Map.Voxels;
        IEnumerable<Panel> Candidates()
        {
            foreach (var run in surfaces)
            {
                if (ctx.KeepCustomTextures && !string.IsNullOrWhiteSpace(run.DominantMaterial)
                    && !VmapBrush.IsToolMaterial(run.DominantMaterial)) continue;
                if (run.Class != SurfaceClass.Wall && overrides.ByAnchor.Count == 0) continue;
                foreach (var p in PanelSites(ctx, run, rule))
                    if (grid.TryGetCell(p.Center + run.Normal * Math.Max(12, grid.CellSize * .75f), out var air) && !air.InLiquid)
                        yield return p;
            }
        }

        var fixtures = pieces.Where(p => p.RoomId == ctx.Room.Id && p.TargetClass is
            DecorTargetClass.WallBay or DecorTargetClass.Doorway or DecorTargetClass.Window
            && !p.IsSoft).ToArray();
        var skirts = pieces.Where(p => p.RoomId == ctx.Room.Id && p.TargetClass == DecorTargetClass.WallFoot
            && p.LayerKind == DecorKitRuleKind.Sweep).ToArray();
        var supported = new List<Panel>();
        var flights = sampler.Map.Features.Where(f => f.Kind==InterpretedFeatureKind.Stairs &&
            !f.Ignored && f.RoomId==ctx.Room.Id && f.StepCount>=3).ToArray();
        foreach (var p in Candidates())
        {
            var run = p.Run;
            var n = run.Normal;
            var center = p.Center;
            // Test the perimeter as well as the centre against intersecting brushes, recessed
            // trim and other layers. The fairness pass additionally checks door and route volumes.
            bool Supported(float x, float y) => sampler.HasBacking(center + p.Right * (p.Width * x)
                + p.Up * (p.Height * y), n, p.Depth + 2);
            if (!Supported(0, 0) || !Supported(-.49f, -.49f) || !Supported(.49f, -.49f)
                || !Supported(-.49f, .49f) || !Supported(.49f, .49f)
                || !Supported(-.49f, 0) || !Supported(.49f, 0) || !Supported(0, -.49f) || !Supported(0, .49f)) continue;
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "panel", run.Id, rule.ProfileOrModuleId,
                rule.Kind, subSlot: "face", slotIndex: p.Slot);
            if (run.Class == SurfaceClass.Wall && !overrides.ByAnchor.ContainsKey(anchor.AnchorKey))
            {
                bool Conflicts(DecorSolvedPiece item)
                {
                    if (Vector3.Dot(item.AnchorNormal, n) < .999f) return false;
                    var delta = (item.BoundsMax + item.BoundsMin) * .5f - center;
                    var half = (item.BoundsMax - item.BoundsMin) * .5f;
                    bool Overlaps(Vector3 axis, float extent) => Math.Abs(Vector3.Dot(delta, axis))
                        < extent + Vector3.Dot(half, Vector3.Abs(axis)) - .15f;
                    return Overlaps(n, p.Depth) && Overlaps(p.Right, p.Width * .5f) && Overlaps(p.Up, p.Height * .5f);
                }
                if (fixtures.Any(Conflicts)) continue;
                if (flights.Length>0)
                {
                    if (CutStairs(p,flights) is { } seat) supported.Add(seat);
                    continue;
                }
            }
            supported.Add(p);
        }

        // Budget whole elevations in sightline order. Cutting individual slots at
        // random first left holes in the most prominent gallery on dense maps.
        int budget = 2 + 3200 * surfaces.Count / Math.Max(1, sampler.Map.Surfaces.Count);
        var installed = new List<Panel>();
        var assembled = AssemblePanels(supported, ctx, rule, sampler, masks, overrides);
        foreach (var p in ComposeElevations(assembled, ctx, rule, sampler, overrides))
        {
            var run = p.Run;
            var n = run.Normal;
            var center = p.Center;
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "panel", run.Id, rule.ProfileOrModuleId, rule.Kind,
                subSlot: p.Bays > 1 ? "arcade" : "face", slotIndex: p.Slot);
            if (ordered && !p.Focal && !overrides.ByAnchor.ContainsKey(anchor.AnchorKey)) continue;
            if (budget <= 0 && !overrides.ByAnchor.ContainsKey(anchor.AnchorKey)) continue;
            budget -= p.Bays;
            float density = p.Focal ? 2.6f : n.Z > .45f ? .44f : n.Z < -.45f ? .82f : 1;
            if (!EvaluateCandidateDecision(ctx, rule, anchor, center, masks, overrides, out var ov,
                out string profile, out bool pinned, out bool swapped, density)) continue;
            if (!DecorKitGeometry.IsPanel(profile)) profile = rule.ProfileOrModuleId;
            var role = n.Z > .45f ? SurfaceRole.FloorTrim : rule.MaterialRole;
            ResolvePieceMaterial(ctx, role, out var mat, out var grade);
            var spec = new DecorModuleSpec(center - p.Up * (.5f * p.Height), p.Right, p.Up, n,
                p.Width, p.Height, p.Depth, p.Depth, 4, ResolveUvScale(ctx, role),
                DecorDeterministicHash.DerivePieceSeed(ctx.Seed, ctx.Room.Id, anchor.AnchorKey));
            int portalSide=0;
            if (p.Focal && ctx.Theme.Joinery is "dojo" or "canopy_lab" or "cathedral")
                foreach(var opening in fixtures)
                {
                    if (opening.TargetClass!=DecorTargetClass.Doorway ||
                        !DecorPieceAnchorId.TryParse(opening.PieceId,out var key) ||
                        key.AnchorType!="wallrun" || key.AnchorIndex!=run.Id) continue;
                    float lateral=Vector3.Dot(opening.AnchorPos-center,p.Right);
                    float reach=Vector3.Dot(Vector3.Abs(p.Right),opening.BoundsMax-opening.BoundsMin)*.5f;
                    if (Math.Abs(lateral)-reach-p.Width*.5f>44 || opening.BoundsMax.Z>center.Z+p.Height*.5f-64)
                        continue;
                    portalSide=Math.Sign(lateral);
                    break;
                }
            var mesh = run.Class == SurfaceClass.Wall && !swapped && p.Height >= 86 && p.Width >= 78
                ? DecorKitGeometry.GenerateFeatureScreen(profile, spec, mat, grade, p.Focal,
                    sampler.Landmarks.Silhouette(ctx.Room.Id), rule.LightColor,
                    FitPierDrops(p,ctx,sampler,masks,skirts,fixtures), ctx.Theme.Joinery,
                    sampler.Landmarks.PrincipalRoom == ctx.Room.Id,portalSide)
                : p.Bays > 1 ? DecorKitGeometry.GenerateArcade(profile, spec, Math.Min(4, p.Bays), mat, grade)
                : DecorKitGeometry.GenerateModule(profile, spec, mat, grade);
            // A deliberately quiet wall has no structural piece to reserve.
            // Respect an explicitly pinned panel even at that scale.
            if (mesh.IsEmpty && pinned) mesh = DecorKitGeometry.GenerateModule(profile,spec,mat,grade);
            if (mesh.IsEmpty) continue;
            for (int i = 0; i < mesh.Colors.Count; i++)
                if (mesh.Colors[i].W == 0) mesh.Colors[i] = new(rule.LightColor, 0);
            if (ordered && ctx.District(ctx.DistrictOf(run)) is { } area) Dress(mesh, area);
            if (FinalizeAndAddPiece(ctx,rule,anchor,profile,pinned,swapped,mesh,center,n,pieces,lights)!=null)
                installed.Add(p);
        }
        if (!ordered && ctx.Theme.Joinery is "dojo" or "canopy_lab" or "cathedral")
            CompleteElevation(ctx,rule,surfaces,sampler,masks,overrides,pieces,lights,skirts,fixtures,flights,installed);
    }

    // A centrepiece is built of the stone and the metal of the area it hangs in. Only what it is mostly made of changes:
    // lacquer, inlays and glass keep the colour they were drawn in, and light stays light beside dark.
    private static void Dress(DecorMeshData mesh, DecorDistrict area)
    {
        for (int i = 0; i < mesh.Colors.Count; i++) mesh.Colors[i] = DecorTeams.Cloth(mesh.Colors[i], area);
        static float Luma(Vector3 c) => Vector3.Dot(c, new(.2126f, .7152f, .0722f));
        static Vector3 Hue(Vector3 c) => c / MathF.Max(.01f, c.X + c.Y + c.Z);
        void Recolour(Func<float, bool> stock, Vector3 pigment, float near)
        {
            var parts = mesh.Colors.Where(c => stock(c.W)).Select(c => new Vector3(c.X, c.Y, c.Z)).ToArray();
            if (parts.Length == 0) return;
            var main = parts.GroupBy(c => (MathF.Round(Hue(c).X * 24), MathF.Round(Hue(c).Y * 24))).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().ToArray();
            float level = main.Average(Luma);
            var hue = Hue(main.Aggregate(Vector3.Zero, (a, b) => a + b));
            for (int i = 0; i < mesh.Colors.Count; i++)
            {
                var c = mesh.Colors[i];
                var rgb = new Vector3(c.X, c.Y, c.Z);
                if (!stock(c.W) || Vector3.Distance(Hue(rgb), hue) > near) continue;
                rgb = Vector3.Min(pigment * Math.Clamp(Luma(rgb) / MathF.Max(.004f, level), .35f, 1.9f), Vector3.One);
                mesh.Colors[i] = new(rgb, c.W);
            }
        }
        Recolour(w => w > .68f, area.Frame, .17f);
        Recolour(w => w is > .1f and < .375f, area.Metal, .4f);
    }

    // Secondary courses depend on measured, installed architecture. A continuous
    // strip carries the beam over a portal. A narrow line of support from cornice
    // to skirting licenses a pier. A short rail stays flush against a blind wall.
    private static void CompleteElevation(RoomSolveContext ctx,DecorKitRule rule,List<InterpretedSurfaceRun> surfaces,
        DecorFieldSampler sampler,IReadOnlyList<DecorPaintedMaskChannel> masks,OverrideIndex overrides,
        List<DecorSolvedPiece> pieces,List<DecorSolvedLight> lights,DecorSolvedPiece[] skirts,
        DecorSolvedPiece[] fixtures,InterpretedFeature[] flights,List<Panel> installed)
    {
        var seats = new Dictionary<int,List<DecorSolvedPiece>>();
        var cornices=pieces.Where(p=>p.RoomId==ctx.Room.Id && p.TargetClass==DecorTargetClass.Panel &&
            DecorPieceAnchorId.TryParse(p.PieceId,out var key) && key.SubSlot=="eave" && !p.IsPinned);
        foreach(var piece in skirts.Concat(fixtures).Concat(cornices))
        {
            if (!DecorPieceAnchorId.TryParse(piece.PieceId,out var key) || key.AnchorType!="wallrun") continue;
            if (!seats.TryGetValue(key.AnchorIndex,out var list)) seats.Add(key.AnchorIndex,list=[]);
            list.Add(piece);
        }
        foreach(var wall in surfaces)
        {
            if (wall.Class!=SurfaceClass.Wall || wall.IsPatch || Math.Abs(wall.Normal.Z)>.0001f ||
                wall.Height<151 || wall.SpanLength<114 || !seats.TryGetValue(wall.Id,out var mounts)) continue;
            if (ctx.KeepCustomTextures && !string.IsNullOrWhiteSpace(wall.DominantMaterial)
                && !VmapBrush.IsToolMaterial(wall.DominantMaterial)) continue;
            var r=Vector3.Normalize(Vector3.Cross(Vector3.UnitZ,wall.Normal));
            var n=wall.Normal;
            float depth=Math.Min(7.5f,rule.ReliefDepth);
            bool Place(string kind,int slot,Vector3 basePoint,float width,float height,int hand=1,Vector3? opening=null)
            {
                float minWidth=kind=="jamb" ? 20 : 48;
                if (width<minWidth || height<36) return false;
                var center=basePoint+Vector3.UnitZ*(height*.5f);
                var candidate=new Panel(wall,slot,center,r,Vector3.UnitZ,width,height,depth);
                if (CutStairs(candidate,flights) is not { } safe || safe.Width<minWidth) return false;
                if (kind is "dado" or "pocket")
                {
                    // Keep the longest fully supported interval along a skirting
                    // when a stair return or a buttress buries the far end.
                    int columns=(int)MathF.Ceiling(safe.Width/8);
                    int start=0, best=0, span=0;
                    for(int j=0;j<=columns;j++)
                    {
                        var root=safe.Center+r*(safe.Width*((float)j/columns-.5f));
                        bool valid=true;
                        for(int k=0;k<=8;k++)
                            if (!sampler.HasBacking(root+Vector3.UnitZ*(height*(k*.125f-.5f)),n,depth+1))
                            { valid=false; break; }
                        if (!valid) start=j+1;
                        if (j-start>span) { span=j-start; best=start; }
                    }
                    float step=safe.Width/columns;
                    hand=best>columns-best-span ? 1 : -1;
                    safe=safe with { Center=safe.Center+r*((best+span*.5f)*step-safe.Width*.5f),Width=span*step };
                    if (safe.Width<(kind=="pocket"?136:112)) return false;
                }
                else if (safe.Width!=width) return false;
                center=safe.Center;
                width=safe.Width;
                bool Overlap(Vector3 c,Vector3 half)
                {
                    var delta=Vector3.Abs(center-c);
                    var extent=half+Vector3.Abs(r)*(width*.5f)+Vector3.UnitZ*(height*.5f)+Vector3.Abs(n)*depth;
                    return delta.X<extent.X-.1f && delta.Y<extent.Y-.1f && delta.Z<extent.Z-.1f;
                }
                if (fixtures.Any(f=>Overlap((f.BoundsMin+f.BoundsMax)*.5f,(f.BoundsMax-f.BoundsMin)*.5f)) ||
                    installed.Any(p=>Overlap(p.Center,Vector3.Abs(p.Right)*(p.Width*.5f)+p.Up*(p.Height*.5f)
                        +Vector3.Abs(p.Run.Normal)*p.Depth))) return false;
                var anchor=DecorPieceAnchorId.Create(ctx.Room.Id,"wallrun",wall.Id,rule.ProfileOrModuleId,
                    rule.Kind,kind,slot);
                if(!EvaluateCandidateDecision(ctx,rule,anchor,center,masks,overrides,
                    out var ov,out var profile,out bool pinned,out bool swapped,connected:true) || swapped) return false;
                if (!pinned && ComputeMonotonicKeepProbability(ctx,rule,1)<=0) return false;
                int dx=(int)MathF.Ceiling(width/14),dy=(int)MathF.Ceiling(height/14);
                for(int j=0;j<=dx;j++)
                for(int k=0;k<=dy;k++)
                {
                    var point=center+r*(width*((float)j/dx-.5f))+Vector3.UnitZ*(height*((float)k/dy-.5f));
                    if (!sampler.HasBacking(point,n,depth+1) ||
                        (!pinned && EvaluateNoDecorationMask(masks,point,ctx.Room.Key)>=.35f)) return false;
                }
                ResolvePieceMaterial(ctx,rule.MaterialRole,out var mat,out var grade);
                var spec=new DecorModuleSpec(center-Vector3.UnitZ*(height*.5f),r,Vector3.UnitZ,n,width,
                    height,depth,depth,UvScale:ResolveUvScale(ctx,rule.MaterialRole));
                float axis=opening is Vector3 pointOnAxis ? Vector3.Dot(pointOnAxis-center,r) : 0;
                var mesh=DecorKitGeometry.GenerateWallSupport(ctx.Theme.Joinery,kind,spec,mat,grade,hand,axis);
                if (FinalizeAndAddPiece(ctx,rule,anchor,profile,pinned,false,mesh,center,n,pieces,lights)==null)
                    return false;
                installed.Add(safe);
                return true;
            }

            var main=installed.FirstOrDefault(p=>p.Run==wall && p.Focal);
            if (main.Run!=null)
            {
                int index=0;
                foreach(var opening in mounts.Where(p=>p.TargetClass==DecorTargetClass.Doorway))
                {
                    int side=Vector3.Dot(opening.AnchorPos-main.Center,r)>0 ? 1 : -1;
                    float top=main.Center.Z+main.Height*.5f;
                    float high=Math.Min(ctx.Theme.Joinery == "cathedral" ? 152 : ctx.Theme.Joinery == "dojo" ? 124 : 94,
                        top-opening.BoundsMax.Z-14);
                    if(high<50) continue;
                    var begin=(main.Center+r*(side*(main.Width*.5f+.2f))) with {Z=top-high};
                    foreach(var (a,b) in DecorWallLayout.StackedStrips(wall,top-high,high))
                    {
                        float u=side*Vector3.Dot(a-begin,r),v=side*Vector3.Dot(b-begin,r);
                        float length=Math.Max(u,v)-8;
                        if(Math.Min(u,v)>0 || length<high*1.85f || length>580) continue;
                        int slot=index++;
                        if (!Place("lintel",slot,begin+r*(side*length*.5f),length,high,side,opening.AnchorPos)) continue;
                        float radius=Math.Min(high,94)*.21f;
                        var foot=begin+r*(side*(length-1.18f*radius));
                        foreach(var trim in mounts.Where(p=>p.TargetClass==DecorTargetClass.WallFoot))
                        {
                            var pos=foot with {Z=trim.BoundsMax.Z};
                            if (Vector3.Distance(pos,Vector3.Clamp(pos,trim.BoundsMin,trim.BoundsMax))>1) continue;
                            if (Place("jamb",slot,pos,radius*2,foot.Z-pos.Z)) break;
                        }
                    }
                }
            }
            if (installed.Any(p=>p.Run==wall)) continue;
            // A suspended gallery can have a single solid cheek, with an
            // open passage across the remainder. Use only the solid interval
            // beneath its fitted cornice, from the base to the underside.
            if (ctx.Theme.Joinery is "dojo" or "cathedral" && wall.Height<300 && wall.SpanLength>420 &&
                mounts.All(m=>m.TargetClass==DecorTargetClass.Panel))
            {
                var cornice=mounts[0];
                float z=wall.BoundsMin.Z+.5f;
                float rise=cornice.BoundsMin.Z-z;
                foreach (var (a,b) in DecorWallLayout.StackedStrips(wall,z,rise))
                {
                    float span=Vector3.Distance(a,b);
                    if (span<84 || span>166 || rise<span*1.25f) continue;
                    var c=(a+b)*.5f;
                    float margin=Vector3.Dot(Vector3.Abs(r),cornice.BoundsMax-cornice.BoundsMin)*.5f
                        -Math.Abs(Vector3.Dot(c-cornice.AnchorPos,r));
                    float width=Math.Min(span-16,Math.Min(2*margin,rise*.60f));
                    if (width<73) continue;
                    // A projecting lower plinth can occlude the very base of
                    // this wall. Find its top and seat the post on that tread.
                    int step=0;
                    while (step<24 && !sampler.HasBacking(c+Vector3.UnitZ*step,n,depth+1)) step++;
                    var bed=c+Vector3.UnitZ*step;
                    if (step>0 && !sampler.HasTread(bed+n*(depth*.5f),1.5f)) continue;
                    if (Place("carrier",0,bed,width,rise-step)) break;
                }
            }
            int footIndex=0;
            foreach(var foot in mounts.Where(p=>p.TargetClass==DecorTargetClass.WallFoot))
            {
                int slot=footIndex++;
                var c=(foot.BoundsMin+foot.BoundsMax)*.5f;
                float width=Vector3.Dot(Vector3.Abs(r),foot.BoundsMax-foot.BoundsMin);
                float z=foot.BoundsMax.Z;
                float height=wall.HeadStart.Z-18-z;
                var basePoint=(c-n*Vector3.Dot(n,c-wall.FootStart)) with {Z=z};
                if (height>320 && width>=88 && width<=206)
                {
                    float available=Math.Min(123,width-19);
                    if (Place("pier",slot,basePoint,available,height)) break;
                }
                if (height<126 || width<244 || width>700 || wall.Height>357) continue;
                if (ctx.Theme.Joinery == "canopy_lab" && height>=160 && width>=212 &&
                    Place("pocket",slot,basePoint,width-16,Math.Min(height*.9f,205))) break;
                if (Place("dado",slot,basePoint,width-16,Math.Min(height*.41f,78))) break;
            }
        }
    }
}

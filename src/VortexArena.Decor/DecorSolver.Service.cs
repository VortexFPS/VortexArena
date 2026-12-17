using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    // A floor register belongs at the foot of a riser, facing the same
    // direction as its control box. Extend sideways only to a parallel run.
    // Never span a drop or climb the side of a step or a liquid surface.
    private static (Vector3 Origin, float Width, PipeMount? Adjacent)? FurnaceApron(PipeMount riser, Vector3 normal,
        Vector3 right, float radius, List<InterpretedSurfaceRun> runs, DecorFieldSampler sampler)
    {
        PipeMount? adjacent = null;
        float extension = 0;
        foreach (var run in runs)
        {
            if (!run.IsPatch || !sampler.Patches.TryGetValue(run.SourceFaces[0].FaceIndex, out var patch) ||
                !PipeMount.TryFit(run,patch,out var other) || other.Axis.Z < .999f) continue;
            var delta = other.Start - riser.Start;
            float x = Vector3.Dot(delta,right);
            if (Math.Abs(delta.Z) > 20 || Math.Abs(Vector3.Dot(delta,normal)) > 1 ||
                Math.Abs(Vector3.Distance(other.Start,other.Ring[0])-radius) > 1 ||
                Math.Abs(x) < 2*radius || Math.Abs(x) > radius*3.2f) continue;
            if (extension == 0 || Math.Abs(x) < Math.Abs(extension))
            {
                extension = x;
                adjacent = other;
            }
        }

        var foot = riser.Start + normal*(radius+10);
        var up = Vector3.UnitZ;
        bool Backed(Vector3 origin, float width)
        {
            int nx = (int)Math.Ceiling(width/5);
            for (int j=0; j<=10; j++)
            for (int i=0; i<=nx; i++)
            {
                var point = origin + right*(width*(i/(float)nx-.5f)) + normal*(4.8f*j);
                if (!sampler.HasTread(point,.22f) || !sampler.HasBacking(point,up,4)) return false;
            }
            return true;
        }

        float width = radius*2+8;
        var centre = foot+right*(extension*.5f);
        if (extension != 0 && Backed(centre,width+Math.Abs(extension)))
            return (centre,width+Math.Abs(extension),adjacent);
        return Backed(foot,width) ? (foot,width,null) : null;
    }

    private static void ApplyServiceDetails(RoomSolveContext ctx, DecorKitRule rule,
        List<InterpretedSurfaceRun> surfaces, DecorFieldSampler sampler,
        IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides,
        List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        string style = ctx.Theme.Id;
        if (ctx.KeepCustomTextures || rule.Kind != DecorKitRuleKind.Module || rule.ReliefDepth < 7.5f ||
            !DecorKitGeometry.IsPanel(rule.ProfileOrModuleId) ||
            style is not ("brassworks" or "installation" or "stone_keep" or "infernal" or "sun_temple" or "deco_tower" or "hive")) return;

        ResolvePieceMaterial(ctx, rule.MaterialRole, out string material, out var grade);
        bool Emit(string type, int id, string slot, Vector3 origin, Vector3 normal, Action<DecorMeshData, int> make)
        {
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, type, id, rule.ProfileOrModuleId, rule.Kind, slot);
            // A free-standing panel can't replace a fitted shell. As with
            // the doorway supports, suppress the fitting when it is swapped.
            if (!EvaluateCandidateDecision(ctx, rule, anchor, origin, masks, overrides, out var ov,
                out var profile, out var pinned, out var swapped, 1.4f) || swapped) return false;
            var mesh = new DecorMeshData { MaterialName = material, ColorGrade = grade };
            make(mesh, DecorDeterministicHash.DerivePieceSeed(ctx.Seed, ctx.Room.Id, anchor.AnchorKey));
            if (mesh.IsEmpty || (!pinned && masks.Count > 0 &&
                mesh.Vertices.Any(p => EvaluateNoDecorationMask(masks,p,ctx.Room.Key) >= .35f))) return false;
            return FinalizeAndAddPiece(ctx, rule, anchor, profile, ov, pinned, false, mesh, origin, normal, pieces, lights) != null;
        }

        var lintels = new HashSet<int>();
        bool gallery = false;
        foreach (var run in surfaces)
        {
            if (ServiceCurb.TryFit(run, sampler, out var curb))
            {
                gallery |= curb.Length >= 240;
                Emit("kerb", run.Id, "runner", run.Center, run.Normal, (mesh,_) =>
                    DecorKitGeometry.AddServiceRail(mesh, curb, style));
                if (curb.Toe > 0)
                    Emit("kerb", run.Id, "shoe", curb.Front, Vector3.UnitZ, (mesh,_) =>
                        DecorKitGeometry.AddServiceToe(mesh, curb, style));
                continue;
            }
            // One protected light channel on the actual thin fascia. Require
            // both exposed wall and a continuous deck under the rear flange.
            if (!run.IsPatch && run.Class == SurfaceClass.Wall && run.Height is >= 12 and <= 24 &&
                run.SpanLength is >= 240 and <= 1536 && run.Polygons.Count == 1 &&
                run.DominantMaterial.Contains("trim-metalsupp",StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(run.Normal.Z) < .001f)
            {
                foreach (var (a,b) in DecorWallLayout.Strips(run,run.FootStart.Z,run.Height))
                {
                    float length = Vector3.Distance(a,b);
                    if (length < 240) continue;
                    // A ramp ending flush with one end of the beam should
                    // truncate the rail, without silencing the entire deck.
                    int sections = (int)Math.Ceiling(length/12);
                    int start = 0, from = 0, to = 0;
                    for (int i=0; i<=sections; ++i)
                    {
                        var pt = Vector3.Lerp(a,b,(i+.5f)/sections);
                        if (i<sections && sampler.HasBacking(pt+Vector3.UnitZ*3,run.Normal,7) &&
                            sampler.HasBacking(pt+Vector3.UnitZ*(run.Height-3),run.Normal,7) &&
                            sampler.HasBacking(pt+Vector3.UnitZ*run.Height-run.Normal*3,Vector3.UnitZ,4)) continue;
                        if (i-start > to-from) (from,to) = (start,i);
                        start = i+1;
                    }
                    var left = Vector3.Lerp(a,b,(from == 0 ? 0 : from+.5f)/sections);
                    var right = Vector3.Lerp(a,b,(to == sections ? to : to-.5f)/sections);
                    if (Vector3.Distance(left,right) >= 240)
                        Emit("housing",run.Id,"beam",(left+right+Vector3.UnitZ*run.Height)*.5f,run.Normal,(mesh,_) =>
                            DecorKitGeometry.AddServiceBeam(mesh,left,right,run.Normal,run.Height,style));
                }
                continue;
            }
            if (!run.IsPatch || !sampler.Patches.TryGetValue(run.SourceFaces[0].FaceIndex, out var patch) ||
                !PipeMount.TryFit(run,patch,out var tube)) continue;
            if (style == "hive" && tube.Length < 94) continue;
            bool socket = tube.Length < 60;
            bool top = false;
            if (socket)
            {
                // The liquid itself is never changed or covered. Only light a
                // solid socket abutting a matching translucent pipe segment.
                bool Touches(Vector3 at) => sampler.Patches.Values.Any(p =>
                    p.Width == 9 && p.Height == 3 && p.IsValid && p.Material.Contains("flow_pipe",StringComparison.OrdinalIgnoreCase) &&
                    (Vector3.DistanceSquared((p.Controls[0]+p.Controls[4])*.5f,at) < .1f ||
                     Vector3.DistanceSquared((p.Controls[^1]+p.Controls[^5])*.5f,at) < .1f));
                top = Touches(tube.Start);
                if (!top && !Touches(tube.Start+Vector3.UnitZ*tube.Length)) continue;
            }
            // A point on the host defines the tangent for lighting and the inspector.
            var normal = Vector3.Normalize(tube.Ring[0] - tube.Start);
            var center = tube.Ring[0] + tube.Axis * (tube.Length*.5f);
            // The broad outer case belongs on a tall riser set into a ribbed
            // mounting wall. Its front comes from the recess, never world X/Y.
            float radius = Vector3.Distance(tube.Start,tube.Ring[0]);
            Vector3 facing = default;
            float joint = 0;
            if (tube.Axis.Z > .999f && radius >= 23 && tube.Length >= 210)
            {
                foreach (var wall in surfaces)
                {
                    if (wall.IsPatch || wall.Class != SurfaceClass.Wall || Math.Abs(wall.Normal.Z) > .001f ||
                        !wall.DominantMaterial.Contains("wall-metalrib",StringComparison.OrdinalIgnoreCase)) continue;
                    float gap = Vector3.Dot(tube.Start-wall.Center,wall.Normal);
                    if (gap-radius is < 2 or > 12) continue;
                    var backing = run.Center-wall.Normal*gap;
                    var edge = Vector3.Cross(wall.Normal,Vector3.UnitZ)*radius;
                    if (!sampler.HasBacking(backing+edge,wall.Normal,2) || !sampler.HasBacking(backing-edge,wall.Normal,2) ||
                        Vector3.DistanceSquared(backing,Vector3.Clamp(backing,wall.BoundsMin,wall.BoundsMax))>.01f) continue;
                    facing = wall.Normal;
                    foreach (var seam in sampler.Map.Surfaces)
                    {
                        if (seam.IsPatch || seam.Ignored || seam.Class != SurfaceClass.Wall ||
                            seam.Height is < 12 or > 17 || Vector3.Dot(seam.Normal,facing)<.999f ||
                            !seam.DominantMaterial.Contains("base-metal",StringComparison.OrdinalIgnoreCase)) continue;
                        var delta = seam.Center-tube.Start;
                        if (delta.Z<14 || delta.Z>tube.Length-14 ||
                            Vector3.DistanceSquared(delta with { Z=0 },facing*(radius+2))>1) continue;
                        joint = delta.Z;
                        break;
                    }
                    break;
                }
            }
            Emit("fitting", patch.Id, "sleeve", center, normal, (mesh,seed) =>
            {
                if (style == "hive")
                    DecorKitGeometry.AddPipeGrowth(mesh,tube.Start,tube.Axis,tube.Ring,tube.Length,ctx.Greenery,seed);
                else
                    DecorKitGeometry.AddServiceSleeve(mesh,tube,style,ctx.MapSeed,socket,top,facing,joint);
            });
            if (ServiceLintel.TryFit(tube,surfaces,sampler,out var header) && lintels.Add(header.WallId))
            {
                var half = Vector3.Abs(header.Right)*(header.Width*.5f)+Vector3.Abs(header.Normal)*3.75f+
                    Vector3.UnitZ*(header.Height*.5f);
                var position = header.Origin+header.Normal*3.75f;
                if (!pieces.Any(q => q.RoomId == run.RoomId &&
                    Vector3.Min(q.BoundsMax,position+half)-Vector3.Max(q.BoundsMin,position-half) is
                        { X: > .05f, Y: > .05f, Z: > .05f }))
                    Emit("housing",header.WallId,"header",header.Origin,header.Normal,(mesh,_) =>
                        DecorKitGeometry.AddServiceLintel(mesh,header,style,ctx.Wear));
            }
            if (style == "hive" || tube.Axis.Z < .999f) continue;
            foreach (var wall in surfaces.Where(s => !s.IsPatch && s.Class == SurfaceClass.Wall &&
                Math.Abs(s.Normal.Z) < .001f))
            {
                var n = wall.Normal;
                var r = Vector3.Cross(n,Vector3.UnitZ);
                float depth = Vector3.Dot(tube.Start-wall.Center,n);
                // The original, square control casing around a vertical riser.
                float casingDepth = -depth-radius;
                if (wall.DominantMaterial.Contains("wall-metalb",StringComparison.OrdinalIgnoreCase) &&
                    wall.Height is >= 110 and <= 184 && wall.SpanLength is >= 48 and <= 72 &&
                    Math.Abs(wall.SpanLength-radius*2) < .1f && casingDepth is >= 3 and <= 9 &&
                    Math.Abs(Vector3.Dot(wall.Center-tube.Start,r)) < .1f &&
                    wall.BoundsMin.Z > tube.Start.Z && wall.BoundsMax.Z < tube.Start.Z+tube.Length &&
                    DecorWallLayout.Strips(wall,wall.BoundsMin.Z,wall.Height)
                        .Any(s => Vector3.Distance(s.A,s.B) >= wall.SpanLength-.1f))
                {
                    bool mounted = Emit("housing",wall.Id,"pump",wall.Center,n,(mesh,_) =>
                        DecorKitGeometry.AddServiceDrum(mesh,wall.Center,r,n,wall.SpanLength,wall.Height,style,ctx.Wear));
                    if (mounted && style is ("installation" or "brassworks" or "sun_temple" or "deco_tower") &&
                        FurnaceApron(tube,n,r,radius,surfaces,sampler) is { } rack)
                    {
                        if (style == "installation")
                            Emit("housing",wall.Id,"well",rack.Origin,Vector3.UnitZ,(mesh,_) =>
                                DecorKitGeometry.AddCableWell(mesh,rack.Origin,r,n,rack.Width));
                        if (rack.Adjacent is { Length: >= 48 and < 60 } foot)
                        {
                            var cap = foot.Start+foot.Axis*foot.Length;
                            if (surfaces.Any(s => s.IsPatch && Math.Abs(s.BoundsMin.Z-cap.Z)<.1f &&
                                s.DominantMaterial.Contains("trim-",StringComparison.OrdinalIgnoreCase) &&
                                Vector3.DistanceSquared(s.Center,cap)<100))
                                Emit("fitting",wall.Id,"plinth",foot.Ring[0],n,(mesh,_) =>
                                    DecorKitGeometry.AddServiceSleeve(mesh,foot,style,ctx.MapSeed,false,false));
                        }
                    }
                    if (mounted && style is ("stone_keep" or "infernal") &&
                        FurnaceApron(tube,n,r,radius,surfaces,sampler) is { } grate &&
                        Emit("housing",wall.Id,"hearth",grate.Origin,Vector3.UnitZ,(mesh,seed) =>
                            DecorKitGeometry.AddFurnaceApron(mesh,grate.Origin,r,n,grate.Width,seed)) &&
                        grate.Adjacent is { Length: >= 48 and < 60 } stub)
                    {
                        // A short stub with its own foot and metal rim above it
                        // has no long sleeve. Keep the registration local and
                        // leave glazed sockets to their own coupler.
                        var rim = stub.Start+stub.Axis*stub.Length;
                        if (surfaces.Any(s => s.IsPatch && Math.Abs(s.BoundsMin.Z-rim.Z)<.1f &&
                            s.DominantMaterial.Contains("trim-",StringComparison.OrdinalIgnoreCase) &&
                            Vector3.DistanceSquared(s.Center,rim)<100))
                            Emit("fitting",wall.Id,"ferrule",stub.Ring[0],Vector3.Normalize(stub.Ring[0]-stub.Start),
                                (mesh,_) => DecorKitGeometry.AddServiceSleeve(mesh,stub,style,ctx.MapSeed,false,false));
                    }
                }
                // Two grounded struts flank a glass valve. A ribbed back wall
                // must be present behind the entire length of each shoe.
                if (!socket || !top || depth < radius+7.5f || depth > radius+26 ||
                    !wall.DominantMaterial.Contains("wall-bigrib",StringComparison.OrdinalIgnoreCase)) continue;
                foreach (int sign in new[]{-1,1})
                {
                    var foot = tube.Start - n*depth + r*(sign*radius*2) - Vector3.UnitZ*(3*radius-1);
                    float height = radius*8;
                    // Stop below any pipe crossing the wall. A support still
                    // needs a useful grounded span to carry the coupler.
                    float step = height/24;
                    for (int j=0; j<=24; ++j)
                    {
                        bool clear = true;
                        for (int k=-1; k<=1; ++k)
                        {
                            var p = foot+Vector3.UnitZ*(step*j)+r*(k*8.9f);
                            if (Vector3.DistanceSquared(Vector3.Clamp(p,wall.BoundsMin,wall.BoundsMax),p) > .001f ||
                                !sampler.HasBacking(p,n,7.5f)) { clear = false; break; }
                        }
                        if (!clear) { height = (j-2)*step; break; }
                    }
                    if (height >= radius*5)
                        Emit("housing",patch.Id,sign < 0 ? "left" : "right",foot+Vector3.UnitZ*height*.5f,n,(mesh,_) =>
                            DecorKitGeometry.AddSocketStrut(mesh,foot,r,n,height,style));
                }
            }
        }
        if (!surfaces.Any(s => DecorElevation.PipeAxis(s) != 0)) return;
        if (gallery)
        {
            foreach (var roof in surfaces.Where(s => s.Class == SurfaceClass.Ceiling && !s.IsPatch &&
                s.Normal.Z < -.999f && s.DominantMaterial.Contains("base-metal",StringComparison.OrdinalIgnoreCase) &&
                s.Area>160000))
            foreach (var wall in surfaces.Where(s => s.Class == SurfaceClass.Wall && !s.IsPatch &&
                s.SpanLength>=380 && s.DominantMaterial.Contains("panel-rs",StringComparison.OrdinalIgnoreCase)))
            {
                float z = roof.Center.Z;
                if (z-wall.BoundsMin.Z<128 || wall.BoundsMax.Z-z<40) continue;
                var (a,b) = DecorWallLayout.Strips(wall,z+1,38).DefaultIfEmpty()
                    .MaxBy(s => Vector3.DistanceSquared(s.A,s.B));
                if (Vector3.DistanceSquared(a,b)<380*380 ||
                    Vector3.DistanceSquared(Vector3.Clamp((a+b)*.5f,roof.BoundsMin,roof.BoundsMax),(a+b)*.5f)>2) continue;
                Emit("housing",wall.Id,"canopy",(a+b)*.5f,wall.Normal,(mesh,_) =>
                    DecorKitGeometry.AddServiceCanopy(mesh,a-Vector3.UnitZ,b-Vector3.UnitZ,wall.Normal,sampler,style));
            }
        }
        if (style == "hive") return;

        // One service opening per mechanical room, on a real backing plate.
        // A mask removes the selected site rather than moving the damage to
        // another partition. No painted or cut face is removed from the map.
        var supports = surfaces.Where(w => !w.IsPatch && w.Class == SurfaceClass.Wall &&
            Math.Abs(w.Normal.Z) < .001f && w.Height >= 120 && w.SpanLength >= 108 &&
            (w.DominantMaterial.Contains("wall-bigrib",StringComparison.OrdinalIgnoreCase) ||
             w.DominantMaterial.Contains("wall-metalrib",StringComparison.OrdinalIgnoreCase) ||
             w.DominantMaterial.Contains("panel-q20",StringComparison.OrdinalIgnoreCase)));
        Panel? best = null;
        float greatest = 0;
        foreach (var run in supports)
        foreach (var p in PanelSites(ctx,run,rule))
        {
            if (p.Width < 96 || p.Height < 84 || p.Width > 240 || p.Height > 252) continue;
            var n = run.Normal;
            var half = Vector3.Abs(p.Right)*(p.Width*.5f)+Vector3.UnitZ*(p.Height*.5f)+Vector3.Abs(n)*4;
            var center = p.Center+n*4;
            if (pieces.Any(q => q.RoomId == run.RoomId &&
                Vector3.Min(q.BoundsMax,center+half) - Vector3.Max(q.BoundsMin,center-half) is
                    { X: > .05f, Y: > .05f, Z: > .05f })) continue;
            bool supported = true;
            for (int j=-1; j<=1; ++j)
            for (int i=-1; i<=1; ++i)
                if (!sampler.HasBacking(p.Center+p.Right*(i*p.Width*.49f)+p.Up*(j*p.Height*.49f),n,9))
                    supported = false;
            if (!supported) continue;
            float score = sampler.Landmarks.Exposure(p.Center,n,p.Right,p.Width)*MathF.Sqrt(p.Width*p.Height);
            if (score <= greatest) continue;
            greatest = score;
            best = p;
        }
        if (best is { } site)
            Emit("housing",site.Run.Id,"grille",site.Center,site.Run.Normal,(mesh,seed) =>
                DecorKitGeometry.AddServiceGrille(mesh,site.Center,site.Right,site.Run.Normal,
                    site.Width,site.Height,style,ctx.Wear,seed));
    }
}

// A BSP panel marked as a pipe may instead be a wall return, taper, elbow
// or open trough. Only a closed, convex translation of one ring is a carrier.
internal readonly record struct PipeMount(Vector3 Start, Vector3 Axis, float Length, Vector3[] Ring)
{
    internal static bool TryFit(InterpretedSurfaceRun run, VmapPatch patch, out PipeMount mount)
    {
        mount = default;
        int component = DecorElevation.PipeAxis(run)-1;
        if (component < 0)
        {
            // A short valve socket is often wider than it is tall. Infer its
            // direction from the duplicated seam, never from an elbow's AABB.
            var material = run.DominantMaterial.AsSpan(run.DominantMaterial.LastIndexOf('/')+1);
            if (!(material.StartsWith("panel-",StringComparison.OrdinalIgnoreCase) ||
                material.StartsWith("wall-bigrib",StringComparison.OrdinalIgnoreCase))) return false;
            if (patch.Width != 9 && patch.Height != 9) return false;
            var d = Vector3.Abs(patch.Controls[^1]-patch.Controls[0]);
            component = d.X > Math.Max(d.Y,d.Z) ? 0 : d.Y > d.Z ? 1 : 2;
        }
        var span = run.BoundsMax - run.BoundsMin;
        float length = span[component];
        float diameter = span[(component+1)%3];
        if (diameter is < 28 or > 84 || length is < 31.95f or > 1800 ||
            Math.Abs(span[(component+2)%3]-diameter) > .05f ||
            (length < 60 && (component != 2 || diameter < 40))) return false;
        var axis = component == 0 ? Vector3.UnitX : component == 1 ? Vector3.UnitY : Vector3.UnitZ;
        var start = run.Center - axis * (.5f * length);
        bool across = Math.Abs(patch.Controls[patch.Width-1][component] - patch.Controls[0][component]) < .01f;
        int count = across ? patch.Width : patch.Height;
        int rows = across ? patch.Height : patch.Width;
        if (count != 9 || rows < 3) return false;
        Vector3 At(int i, int j) => patch.Controls[across ? i + j * patch.Width : j + i * patch.Width];
        int first = At(0,0)[component] < At(0,rows-1)[component] ? 0 : rows-1;
        if (Vector3.DistanceSquared(At(0,first), At(count-1,first)) > .0001f) return false;
        float last = -1;
        for (int row = 0; row < rows; row++)
        {
            int j = first == 0 ? row : rows-1-row;
            float t = At(0,j)[component] - start[component];
            if (t < last || (row == 0 && Math.Abs(t) > .01f) ||
                (row == rows-1 && Math.Abs(t-length) > .01f)) return false;
            last = t;
            for (int i = 0; i < count; i++)
                if (Vector3.DistanceSquared(At(i,j), At(i,first)+t*axis) > .001f) return false;
        }
        // Match the actual quadratic cross section, including the diagonal
        // bulge that a circular approximation leaves poking through the shoe.
        var ring = new Vector3[4 * VmapGeometryBuilder.DefaultPatchSubdivisions];
        float winding = 0;
        for (int i = 0; i <= ring.Length; i++)
        {
            float u = i / (float)ring.Length;
            var p = across ? DecorMaskFrame.SamplePatch(patch,u,first == 0 ? 0 : 1).Position
                : DecorMaskFrame.SamplePatch(patch,first == 0 ? 0 : 1,u).Position;
            var r = p - start;
            if (Math.Abs(Vector3.Dot(r,axis)) > .02f || r.Length()/diameter is < .47f or > .54f) return false;
            if (i > 0)
            {
                var a = ring[i-1] - start;
                float angle = MathF.Atan2(Vector3.Dot(Vector3.Cross(a,r),axis), Vector3.Dot(a,r));
                if (Math.Abs(angle) is < .05f or > .36f || angle*winding < 0) return false;
                winding += angle;
            }
            if (i < ring.Length) ring[i] = p;
        }
        if (Math.Abs(Math.Abs(winding)-MathF.Tau) > .01f) return false;
        if (winding < 0) Array.Reverse(ring,1,ring.Length-1);
        mount = new(start,axis,length,ring);
        return true;
    }

    // The painted collar datum in decor_weather, converted from Godot xyz
    // back into Quake coordinates. Preserve the pitch over contiguous tubes.
    internal IEnumerable<float> Collars(int seed)
    {
        float shift = Axis.X != 0 ? seed & 1023 : Axis.Y != 0 ? -((seed >> 20) & 1023) : (seed >> 10) & 1023;
        float datum = 58.5f - (Vector3.Dot(Start, Axis) + shift * 3.73f);
        float first = datum + 139f * MathF.Ceiling((14 - datum) / 139f);
        for (float z = first; z < Length - 14; z += 139) yield return z;
    }
}

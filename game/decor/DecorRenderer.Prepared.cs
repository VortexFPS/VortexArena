using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    /// <summary>
    /// Everything about a solution that is arithmetic rather than scene building: skins, merged meshes, contact
    /// and reflection tracing, material patterns. It creates no engine object and reads no renderer state, so a
    /// preview computes it on its worker and the main thread only uploads. On a large map this is seconds.
    /// </summary>
    internal sealed class Prepared
    {
        public required DecorSolution Solution { get; init; }
        public required MapLighting Lighting { get; init; }
        public DecorSkinBatch[] Skins { get; private set; } = [];
        public SkinArrays?[] SkinMeshes { get; private set; } = [];
        public HashSet<int> SunlitRooms { get; } = new();
        public DecorContactVolume? Contact { get; private set; }
        public required WallFinishes Walls { get; init; }
        public Kits Kits { get; private set; } = Kits.Empty;

        /// <summary>Brushes made from decorations, drawn like decorations.</summary>
        public IReadOnlyList<DecorSolvedPiece> Former { get; private set; } = [];
        public List<ScatterPage> Scatter { get; } = new();
        public Dictionary<DecorMaterialSet, DecorMaterials> Materials { get; } = new();
        public DecorRadiance? Surroundings { get; private set; }
        public bool SurroundingsBaked { get; private set; }
        public bool HasSurroundings { get; private set; }
        public LightTrace? Air { get; private set; }

        /// <summary>The faces that filter the sun through leaves, for a theme that has them.</summary>
        public (Vector3[] Points, int[] Indices)? Skylights { get; private set; }

        /// <summary>Set for previews only: a match uploads its decoration once.</summary>
        public ContentKeys? Keys { get; private set; }

        private bool Enhanced => Lighting.Path == LightingPath.Enhanced;

        /// <param name="surroundings">Whether the renderer will show traced reflections.</param>
        /// <param name="background">Running on a worker: record no load phases, and prepare the map's own
        /// ray tree too, which the renderer otherwise builds only when a window needs it.</param>
        public static Prepared Build(DecorSolution solution, VmapDocument? doc, MapLighting lighting, bool surroundings,
            VmapBakedCache? baked = null, bool background = false)
        {
            LoadTimeline.Handle Phase(string name) => background ? default : LoadTimeline.Phase(name);
            var result = new Prepared { Solution = solution, Lighting = lighting, Walls = new WallFinishes(solution) };

            // Reuse the skin atlas for mounted objects before building their materials.
            using (Phase("decor.skin.atlas"))
            {
                System.Numerics.Vector3? towardSun = null;
                if (result.Enhanced && doc is not null && lighting.Shadows > 0)
                {
                    var v = solution.EffectiveVariant;
                    float rawSunMax = MathF.Max(v.SunColor.X, MathF.Max(v.SunColor.Y, v.SunColor.Z));
                    if (rawSunMax > 1e-4f)
                    {
                        var dir = v.SunDirection;
                        towardSun = dir.LengthSquared() > 1e-4f
                            ? System.Numerics.Vector3.Normalize(dir)
                            : System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(0.5f, -0.3f, 0.81f));
                    }
                }
                result.Skins = doc is null ? [] : DecorSkinBatcher.Build(doc, solution.Surfaces, towardSun, result.SunlitRooms).ToArray();
                result.SkinMeshes = result.Skins.Select(b => SkinArrays.Build(b.Skin)).ToArray();
            }
            using (Phase("decor.contact"))
                if (result.Enhanced && result.Skins.Length > 0 && solution.Pieces.Count != 0)
                    result.Contact = DecorContactVolume.Build(result.Skins);
            using (Phase("decor.kit.batch"))
            {
                result.Former = DecorFormerPieces.Build(doc, solution);
                var pieces = solution.Pieces.Concat(result.Former).ToArray();
                result.Kits = Kits.Build(DecorMeshBatcher.BatchPieces(pieces), result.Walls, PiecesById(pieces), solution.Joinery, result.Enhanced);
            }
            using (Phase("decor.scatter"))
                result.Scatter.AddRange(ScatterPage.Build(solution));
            using (Phase("decor.material.generate"))
                foreach (var set in result.Skins.SelectMany(b => MapsFor(b.Runs[0].Finish))
                    .Concat(result.Kits.Finishes.SelectMany(MapsFor)).Distinct())
                    if (!MaterialMaps.ContainsKey(set)) result.Materials[set] = DecorMaterials.Generate(set);
            using (Phase("decor.reflections"))
                if (surroundings && result.Enhanced)
                {
                    int quality = result.Lighting.Quality;
                    result.Surroundings = DecorRadiance.Read(baked, result.Skins, solution, quality);
                    result.SurroundingsBaked = result.Surroundings != null;
                    result.Surroundings ??= DecorRadiance.Build(result.Skins, solution, quality);
                    result.HasSurroundings = true;
                }
            using (Phase("decor.skylights"))
                if (result.Enhanced && doc != null && SkylightRoof(solution, doc, lighting) != 0)
                    result.Skylights = SkylightFaces(doc);
            if (background && result.Enhanced && doc != null)
                result.Air = AirTraces.GetValue(doc, d => new LightTrace(LightTrace.World(d)));
            if (background) result.Keys = ContentKeys.Of(result);
            return result;
        }

        // Every theme tried on one map reads the same snapshot.
        private static readonly ConditionalWeakTable<VmapDocument, LightTrace> AirTraces = new();

        /// <summary>The pattern maps a finish binds, including the metal that stands in for patina on fittings.</summary>
        private static IEnumerable<DecorMaterialSet> MapsFor(DecorFinish finish)
        {
            if (finish.Detail <= 0 || finish.Material == DecorMaterialSet.None) yield break;
            yield return finish.Material == DecorMaterialSet.Soil ? DecorMaterialSet.Rock : finish.Material;
            if (finish.Material is DecorMaterialSet.Rock or DecorMaterialSet.Soil) yield return DecorMaterialSet.Soil;
            if (finish.Material == DecorMaterialSet.Verdigris) yield return DecorMaterialSet.Alloy;
        }
    }

    /// <summary>Vertex arrays of one painted surface page, in the engine's axes.</summary>
    internal sealed record SkinArrays(Vector3[] Points, Vector3[] Normals, Vector2[] Uv1, Vector2[] Uv2,
        Color[]? Attributes, float[]? Plan, int[] Indices)
    {
        public static SkinArrays? Build(DecorSurfaceSkinMesh skin)
        {
            int vc = skin.VerticesQuake.Count;
            int ic = skin.Indices.Count;
            if (vc == 0 || ic < 3)
                return null;

            var gPos = new Vector3[vc];
            var gNorm = new Vector3[vc];
            var gUv1 = new Vector2[vc];
            var gUv2 = new Vector2[vc];
            for (int i = 0; i < vc; i++)
            {
                gPos[i] = Coords.ToGodot(skin.VerticesQuake[i]);
                gNorm[i] = Coords.ToGodot(skin.NormalsQuake[i]).Normalized();
                gUv1[i] = new Vector2(skin.Uv1[i].X, skin.Uv1[i].Y);
                gUv2[i] = new Vector2(skin.Uv2[i].X, skin.Uv2[i].Y);
            }

            float[]? plan = null;
            if (skin.Plan.Count == vc)
            {
                plan = new float[vc * 4];
                for (int i = 0; i < vc; i++) skin.Plan[i].CopyTo(plan, i * 4);
            }
            var attributes = skin.SurfaceAttributes.Count == vc
                ? skin.SurfaceAttributes.Select(q => new Color(q.X,q.Y,q.Z,q.W)).ToArray() : null;
            return new(gPos, gNorm, gUv1, gUv2, attributes, plan, skin.Indices.ToArray());
        }
    }

    /// <summary>Batches of fittings, each with its wall finish and vertex arrays.</summary>
    internal sealed record Kits(IReadOnlyList<DecorMeshBatch> Batches, DecorFinish[] Finishes, KitArrays?[] Meshes)
    {
        public static readonly Kits Empty = new([], [], []);

        public static Kits Build(DecorMeshBatchResult source, WallFinishes walls,
            IReadOnlyDictionary<string, DecorSolvedPiece> pieces, string? joinery, bool casters)
        {
            var batches = source.Batches;
            var result = new Kits(batches, new DecorFinish[batches.Count], new KitArrays?[batches.Count]);
            for (int i = 0; i < batches.Count; i++)
            {
                var batch = batches[i];
                var finish = result.Finishes[i] = walls.Of(batch);
                if (batch.MergedMesh.IsEmpty) continue;
                var kit = KitArrays.Build(batch, finish.Levels.X, pieces, joinery);
                if (casters && kit is { Sways: false } && !batch.IsGlass && !batch.IsSoft)
                    CollectCasters(batch, pieces, kit);
                result.Meshes[i] = kit;
            }
            return result;
        }
    }

    /// <summary>Vertex arrays of one batch of fittings, with the part of it that casts a shadow.</summary>
    internal sealed record KitArrays(Vector3[] Points, Vector3[] Normals, Vector2[] Uv1, Vector2[] Uv2,
        Color[] Colors, int[] Indices, bool Sways)
    {
        public Dictionary<CasterBlock, CasterPart> Casters { get; } = new();

        public static KitArrays? Build(DecorMeshBatch batch, float ground,
            IReadOnlyDictionary<string, DecorSolvedPiece> pieces, string? joinery)
        {
            bool sways = false;
            batch.BuildGodotSpaceBuffers(
                out System.Numerics.Vector3[] pos,
                out System.Numerics.Vector3[] norm,
                out System.Numerics.Vector2[] uvs,
                out System.Numerics.Vector4[] cols,
                out int[] idx);

            if (pos.Length == 0 || idx.Length < 3)
                return null;

            var gPos = new Vector3[pos.Length];
            var gNorm = new Vector3[pos.Length];
            var gUv = new Vector2[pos.Length];
            var gUv2 = new Vector2[pos.Length];
            var gCol = new Color[pos.Length];

            for (int i = 0; i < pos.Length; i++)
            {
                gPos[i] = new Vector3(pos[i].X, pos[i].Y, pos[i].Z);
                gNorm[i] = new Vector3(norm[i].X, norm[i].Y, norm[i].Z);
                gUv[i] = new Vector2(uvs[i].X, uvs[i].Y);
                gCol[i] = new Color(cols[i].X, cols[i].Y, cols[i].Z, cols[i].W);
            }

            // Kit meshes have no painted mask. Encode flexibility in UV2.x and the
            // foliage flag in UV2.y per piece, even when batched alongside other props.
            foreach (var range in batch.PieceRanges)
            {
                if (!pieces.TryGetValue(range.PieceId, out var piece)) continue;
                if (piece.TargetClass is DecorTargetClass.Panel or DecorTargetClass.WallFoot
                    or DecorTargetClass.WallHead or DecorTargetClass.Doorway or DecorTargetClass.Window
                    or DecorTargetClass.WallField)
                {
                    // Sub-half values mark rigid parts. Carry the finish through every
                    // miter, ramp and round, including a change of support polygon.
                    bool hearth = piece.AnchorKey.Contains(":hearth:",StringComparison.Ordinal);
                    bool clutch = joinery == "hive" && piece.AnchorKey.Contains(":sleeve:",StringComparison.Ordinal);
                    float trim = piece.TargetClass switch
                    {
                        DecorTargetClass.WallHead => -.25f,
                        DecorTargetClass.WallFoot => .25f,
                        DecorTargetClass.Doorway => -.125f,
                        _ => 0,
                    };
                    // The whole opening shares a crop and glass aspect, including
                    // the areas between physical mullions. Positive X is unused on rigid trim.
                    var size = piece.BoundsMax-piece.BoundsMin;
                    if (piece.TargetClass == DecorTargetClass.WallField)
                    {
                        // A bay holds more than its window: wainscot, sill and planting.
                        System.Numerics.Vector3 low = new(float.MaxValue), high = new(float.MinValue);
                        for (int i = range.VertexStart; i < range.VertexStart + range.VertexCount; i++)
                            if (Math.Abs(cols[i].W-.4375f)<.001f)
                            {
                                low = System.Numerics.Vector3.Min(low,batch.MergedMesh.Vertices[i]);
                                high = System.Numerics.Vector3.Max(high,batch.MergedMesh.Vertices[i]);
                            }
                        if (high.X >= low.X) size = high-low;
                    }
                    float aspect = Math.Clamp(Math.Max(size.X,size.Y)/Math.Max(1,size.Z),.38f,7f);
                    int phase = ((int)Math.Round(piece.AnchorPos.X*.07f + piece.AnchorPos.Y*.23f + piece.AnchorPos.Z*.19f)) & 31;
                    // Vary the view by height in the building, never by draw order.
                    if (piece.BoundsMin.Z < ground + 180f) phase += 32;
                    // Negative X on rigid trim carries proximity to the mounting surface.
                    // Keep fixture, lens and foliage semantics distinct in the same batch.
                    for (int i = range.VertexStart; i < range.VertexStart + range.VertexCount; i++)
                    {
                        if (clutch && gUv[i].X >= DecorKitGeometry.PodUvOffset)
                        {
                            bool skin = gUv[i].X >= DecorKitGeometry.MembraneUvOffset;
                            gUv[i].X -= skin ? DecorKitGeometry.MembraneUvOffset : DecorKitGeometry.PodUvOffset;
                            gUv2[i] = new Vector2(0,skin ? 4 : 3);
                            continue;
                        }
                        float depth = System.Numerics.Vector3.Dot(batch.MergedMesh.Vertices[i]-piece.AnchorPos, piece.AnchorNormal);
                        if (piece.TargetClass is DecorTargetClass.Panel or DecorTargetClass.WallField && Math.Abs(cols[i].W-.4375f)<.001f)
                        {
                            gUv2[i] = new Vector2(phase*8+aspect,0);
                            continue;
                        }
                        gUv2[i] = cols[i].W == 0 && piece.TargetClass == DecorTargetClass.Panel
                            ? new Vector2(1.1f,hearth ? -3f : -1f) : new Vector2(-Math.Clamp(1-depth/4,0,1),trim);
                    }
                }
                if (piece.EmitsLight && piece.LayerKind == DecorKitRuleKind.LightFixture)
                {
                    // Fixture meshes use bright vertex colours for the lens, muted ones for the housing.
                    for (int i = range.VertexStart; i < range.VertexStart + range.VertexCount; i++)
                    {
                        var c = cols[i];
                        if (piece.ProfileOrModuleId=="bio_pod_lamp")
                        {
                            if (gUv[i].X>=DecorKitGeometry.PodUvOffset)
                            {
                                gUv[i].X-=DecorKitGeometry.PodUvOffset;
                                gUv2[i]=new Vector2(0,3);
                            }
                            continue;
                        }
                        if (MathF.Max(c.X, MathF.Max(c.Y, c.Z)) < 0.76f) continue;
                        var hue = piece.LightColor;
                        if (piece.ProfileOrModuleId == "ceiling_pendant" && joinery is
                            "dojo" or "cathedral" or "stone_keep" or "infernal" or "sun_temple" or "brassworks")
                            hue *= new System.Numerics.Vector3(1,.66f,.36f);
                        // Broad diffusers are painted darker than bare flames and bulbs, and glow less.
                        hue *= MathF.Min(1, MathF.Max(c.X, MathF.Max(c.Y, c.Z)));
                        gCol[i] = new Color(hue.X, hue.Y, hue.Z);
                        gUv2[i] = new Vector2(Math.Min(piece.LightIntensity, 2f), -2);
                    }
                }
                if (DecorKitGeometry.IsScatterProp(piece.ProfileOrModuleId))
                {
                    // Placement and picking use the true brush. The visible skin is a
                    // fraction higher and otherwise clips the base of curled leaves.
                    float kind = piece.ProfileOrModuleId switch
                    {
                        "workshop_spill" => 1,
                        "spore_litter" => 2,
                        _ => 0,
                    };
                    for (int i = range.VertexStart; i < range.VertexStart + range.VertexCount; i++)
                    {
                        gPos[i].Y += DecorSurfaceSkinBuilder.DefaultNormalOffset + .025f;
                        if (kind == 2 && gUv[i].X >= DecorKitGeometry.PodUvOffset)
                        {
                            gUv[i].X -= DecorKitGeometry.PodUvOffset;
                            gUv2[i] = new Vector2(0, 3);
                        }
                        else gUv2[i] = new Vector2(kind, .5f);
                    }
                    continue;
                }
                if (!DecorKitGeometry.IsOrganicProp(piece.ProfileOrModuleId)) continue;
                // The root line of a curtain can extend hundreds of units from its anchor.
                // Its wind weight depends on drop, independent of the width of the ledge.
                bool fixedGrowth = piece.ProfileOrModuleId is "moss_clump" or "spore_cluster" or "spider_web";
                bool vertical = piece.ProfileOrModuleId is "hanging_vines" or "alien_tendrils" or "grass_tuft";
                var span = piece.BoundsMax - piece.BoundsMin;
                float reach = MathF.Max(1f, vertical ? span.Z : span.Length());
                for (int i = range.VertexStart; i < range.VertexStart + range.VertexCount; i++)
                {
                    var offset = batch.MergedMesh.Vertices[i] - piece.AnchorPos;
                    float distance = vertical ? MathF.Abs(offset.Z) : offset.Length();
                    float weight = fixedGrowth ? 0f : Math.Clamp(distance / reach, 0, 1);
                    if (piece.ProfileOrModuleId is "hanging_vines" or "moss_clump" &&
                        gUv[i].X >= DecorKitGeometry.BarkUvOffset)
                    {
                        // A woody aerial root has a rigid trunk. Wind only moves
                        // the individual sprays attached along its length.
                        gUv[i].X -= DecorKitGeometry.BarkUvOffset;
                        gUv2[i] = new Vector2(0, 5f);
                        continue;
                    }
                    if (piece.ProfileOrModuleId == "alien_tendrils" && gUv[i].X >= DecorKitGeometry.MembraneUvOffset)
                    {
                        gUv[i].X -= DecorKitGeometry.MembraneUvOffset;
                        gUv2[i] = new Vector2(weight * weight, 4f);
                        continue;
                    }
                    if (piece.ProfileOrModuleId is "alien_tendrils" or "spore_cluster" &&
                        gUv[i].X >= DecorKitGeometry.PodUvOffset)
                    {
                        gUv[i].X -= DecorKitGeometry.PodUvOffset;
                        gUv2[i] = new Vector2(weight * weight, 3f);
                        continue;
                    }
                    bool blade = piece.ProfileOrModuleId is "hanging_vines" or "ivy_patch" or "fern_cluster" or "moss_clump"
                        && gUv[i].X >= DecorKitGeometry.LeafUvOffset;
                    if (blade) gUv[i].X -= DecorKitGeometry.LeafUvOffset;
                    gUv2[i] = new Vector2(weight * weight, blade ? 2f : 1f);
                }
            }

            // The same test as the vertex stage of the shader.
            foreach (var flex in gUv2) sways |= flex.X != 0 && flex.Y is > .75f and < 4.5f;

            return new(gPos, gNorm, gUv, gUv2, gCol, idx, sways);
        }
    }

    /// <summary>One texture page of floor shadows under scattered props.</summary>
    internal sealed record ScatterPage(DecorSolvedPiece[] Pieces, int Columns, byte[] Pixels)
    {
        public static IEnumerable<ScatterPage> Build(DecorSolution solution)
        {
            const int size = DecorScatterContact.Size;
            var clusters = solution.Pieces.Where(p => DecorKitGeometry.IsScatterProp(p.ProfileOrModuleId) && !p.Mesh.IsEmpty);
            foreach (var group in clusters.Chunk(256))
            {
                int cols = (int)Math.Ceiling(Math.Sqrt(group.Length));
                int stride = size * cols;
                var pixels = new byte[stride * stride];
                for (int i = 0; i < group.Length; i++)
                    DecorScatterContact.Rasterize(group[i].Mesh, pixels.AsSpan((i / cols * stride + i % cols) * size), stride);
                yield return new(group, cols, pixels);
            }
        }
    }

    /// <summary>A block of a room's shadow. <paramref name="Far"/> is false for shallow pieces, whose shadow is lost
    /// in the distance.</summary>
    internal readonly record struct CasterBlock(bool Far, Vector3I Cell);

    /// <summary>What one batch adds to a block. <paramref name="Ranges"/> tells which points belong to which piece.</summary>
    internal sealed record CasterPart(List<Vector3> Points, List<int> Indices, List<(string Id, int Start, int Count)> Ranges);

    /// <summary>Add the pieces of a batch that stand far enough off their surface to throw a visible shadow.
    /// The bake and the contact pass already shade the lines beside flatter ones.</summary>
    private static void CollectCasters(DecorMeshBatch batch,
        IReadOnlyDictionary<string, DecorSolvedPiece> pieces, KitArrays kit)
    {
        const float shallow = 2f, slight = 12f;
        // Bold casters (depth > 12u) merge into coarse cross-room blocks; shallow trim casters (2..12u,
        // 75-90% of caster triangles) keep 768u cross-room blocks so VisibilityRangeEnd stays tight and
        // distant trim still culls out of outer sun cascades.
        const float farBlockXY = 1536f, farBlockZ = 2048f;
        const float nearBlockXY = 768f, nearBlockZ = 768f;
        var source = batch.MergedMesh;
        foreach (var range in batch.PieceRanges)
        {
            int last = range.VertexStart + range.VertexCount;
            bool far = true;
            if (pieces.TryGetValue(range.PieceId, out var piece) && piece.AnchorNormal.LengthSquared() > .5f)
            {
                float depth = 0;
                for (int i = range.VertexStart; i < last; i++)
                    depth = Math.Max(depth, Math.Abs(System.Numerics.Vector3.Dot(source.Vertices[i] - piece.AnchorPos, piece.AnchorNormal)));
                if (depth < shallow) continue;
                far = depth > slight;
            }
            float bxy = far ? farBlockXY : nearBlockXY;
            float bz = far ? farBlockZ : nearBlockZ;
            var middle = (range.BoundsMinQuake + range.BoundsMaxQuake) * .5f;
            var key = new CasterBlock(far, new(
                Mathf.FloorToInt(middle.X / bxy),
                Mathf.FloorToInt(middle.Y / bxy),
                Mathf.FloorToInt(middle.Z / bz)));
            if (!kit.Casters.TryGetValue(key, out var caster)) kit.Casters[key] = caster = new([], [], []);
            var (points, indices, ranges) = caster;
            ranges.Add((range.PieceId, points.Count, range.VertexCount));
            int shift = points.Count - range.VertexStart;
            for (int i = range.VertexStart; i < last; i++) points.Add(Coords.ToGodot(source.Vertices[i]));
            for (int i = range.IndexStart; i < range.IndexStart + range.IndexCount; i++) indices.Add(source.Indices[i] + shift);
        }
    }

    private static Dictionary<string, DecorSolvedPiece> PiecesById(IEnumerable<DecorSolvedPiece> source)
    {
        var pieces = new Dictionary<string, DecorSolvedPiece>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in source)
            if (p is not null && !string.IsNullOrEmpty(p.PieceId))
                pieces[p.PieceId] = p;
        return pieces;
    }

    /// <summary>The wall finish that a batch of fittings takes its material from.</summary>
    internal sealed class WallFinishes
    {
        private readonly Dictionary<(int Room, int District), DecorFinish> _rooms = new();
        private readonly Dictionary<int, DecorFinish> _districts = new();

        public WallFinishes(DecorSolution? solution)
        {
            foreach (var run in solution?.Surfaces ?? [])
                if (run.Finish.Material is not (DecorMaterialSet.None or DecorMaterialSet.Rock or DecorMaterialSet.Soil) && run.SurfaceRole is
                    SurfaceRole.WallMain or SurfaceRole.WallLower or SurfaceRole.WallUpper)
                {
                    _rooms.TryAdd((run.RoomId, run.Finish.District), run.Finish);
                    _districts.TryAdd(run.Finish.District, run.Finish);
                }
        }

        public DecorFinish Of(DecorMeshBatch batch)
        {
            // A piece may stand in a district that has no wall in its own room.
            if (!_rooms.TryGetValue((batch.RoomId, batch.Key.District), out var finish)
                && _districts.TryGetValue(batch.Key.District, out finish))
                finish = finish with { Levels = _rooms.FirstOrDefault(f => f.Key.Room == batch.RoomId, new(default, finish)).Value.Levels };
            return finish;
        }
    }
}

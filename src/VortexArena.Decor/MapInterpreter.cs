using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Pure Godot-free, 100% deterministic map reader (backlog D9, overhaul plan §11.1).
///
/// Works uniformly on hand-built <c>.vmap</c> brushes, imported <c>.bsp</c>/<c>.map</c> documents, and
/// <see cref="VmapBlockLayer"/> builds (consuming <see cref="VmapBlockConvert.ExtractBlockSemanticRegions"/>
/// directly when blocks are present):
/// <list type="number">
///   <item>Adaptive playable-air voxel flood seeded from spawns (with interior fallback).</item>
///   <item>Horizontal Euclidean distance-field watershed segmentation into named rooms + adjacency portals.</item>
///   <item>Boundary surface classification and coplanar merging into Floor/Wall/Ceiling/Slope/Step runs.</item>
///   <item>Architectural feature recognition (pillars, stairs, ramps, doorways, windows, bays, alcoves, vaults).</item>
///   <item>Gameplay entity attachment with clearance radii.</item>
///   <item>Low-confidence ambiguity questions + re-application of persistent <see cref="VmapDocument.Decor"/> corrections.</item>
/// </list>
/// </summary>
public static class MapInterpreter
{
    public const float VoxelSize = PlayableAirVoxelGrid.DefaultCellSize;
    public const float MaxStepHeight = 31f;
    public const float MinWalkableNormalZ = 0.70710678f; // 45 degrees
    public const float FlatFloorNormalZ = 0.9961947f;    // ~5 degrees

    private const int ContentsSolid = 0x00000001;
    private const int ContentsLava = 0x00000008;
    private const int ContentsSlime = 0x00000010;
    private const int ContentsWater = 0x00000020;
    private const int ContentsTranslucent = 0x20000000;
    private const int SurfaceSky = VmapGeometryBuilder.SurfaceSky;
    private const int SurfaceNoDraw = VmapGeometryBuilder.SurfaceNoDraw;

    private const int MaxGridCells = 1_600_000;
    private const int MaxQuestions = 12;

    private const byte OccAir = 0;
    private const byte OccSolid = 1;
    private const byte OccSky = 2;
    private const byte OccGlass = 3;
    private const byte OccLiquid = 4;

    private static readonly Vector3 DefaultFocusOffset = new(-144f, -112f, 72f);

    private static readonly (int Dx, int Dy, int Dz)[] Offsets6 =
    {
        ( 1,  0,  0), (-1,  0,  0),
        ( 0,  1,  0), ( 0, -1,  0),
        ( 0,  0,  1), ( 0,  0, -1),
    };

    private static readonly (int Dx, int Dy)[] Offsets4Horiz =
    {
        ( 1,  0), (-1,  0),
        ( 0,  1), ( 0, -1),
    };

    private sealed class SolidRecord
    {
        public int BrushId;
        public bool FromBlockLayer;
        public bool IsSky;
        public bool IsGlass;
        public bool Detached;
        public VmapBrush Brush = null!;
        public Vector3[][] Windings = Array.Empty<Vector3[]>();
        public Vector3 BoundsMin;
        public Vector3 BoundsMax;
        public Vector3 Size => BoundsMax - BoundsMin;
    }

    private sealed class CandidateFace
    {
        public int BrushId;
        public int FaceIndex;
        public bool FromBlockLayer;
        public int RoomId;
        public SurfaceClass Class;
        public Vector3 Normal;
        public float PlaneDist;
        public Vector3 BoundsMin;
        public Vector3 BoundsMax;
        public Vector3[] Vertices = Array.Empty<Vector3>();
        public float Area;
        public string Material = string.Empty;
    }

    /// <summary>Analyse <paramref name="doc"/> and produce a deterministic <see cref="InterpretedMap"/>.</summary>
    public static InterpretedMap Interpret(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);

        // 0. Extract unified solid geometry from brushes + block layer + semantic block regions.
        IReadOnlyList<BlockSemanticRegion> blockRegions = doc.Blocks.TotalBlockCount > 0
            ? VmapBlockConvert.ExtractBlockSemanticRegions(doc.Blocks)
            : Array.Empty<BlockSemanticRegion>();

        ExtractGeometry(doc, out List<SolidRecord> solids, out List<(Vector3 Min, Vector3 Max)> liquidBoxes);

        if (solids.Count == 0)
        {
            return new InterpretedMap
            {
                BlockRegions = blockRegions,
                UsedSpawnSeeds = false,
            };
        }

        // 1. Adaptive playable-air voxel flood.
        VoxelGridData grid = BuildVoxelGridAndFlood(doc, solids, liquidBoxes, out bool usedSpawnSeeds);

        // 2. Horizontal distance-field watershed room segmentation & portal extraction.
        SegmentRoomsWatershed(grid, out List<InterpretedRoom> rooms, out List<InterpretedPortal> portals);

        // Build public PlayableAirVoxelGrid snapshot.
        PlayableAirVoxelGrid publicVoxels = BuildPublicVoxelGrid(grid);

        // 3. Boundary surface classification & coplanar merging.
        List<InterpretedSurfaceRun> surfaces = ExtractAndMergeSurfaces(solids, grid, publicVoxels, out List<CandidateFace> candidateFaces);

        // 4. Gameplay entity attachment (runs before final room role refinement so SpawnRoom is informed).
        List<InterpretedEntityAttachment> entities = AttachGameplayEntities(doc, publicVoxels, rooms, surfaces);

        // Refine room roles & human-readable names now that portals, sky exposure, liquids, and spawns are known.
        AssignRoomRolesAndNames(rooms, portals, entities);

        // 5. Architectural feature recognition (pillars, stairs, ramps, doorways, windows, bays, alcoves, vaults).
        var questions = new List<MapInterpretationQuestion>();
        if (!usedSpawnSeeds && rooms.Count > 0)
        {
            InterpretedRoom main = rooms[0];
            questions.Add(new MapInterpretationQuestion(
                Id: "q:nospawn",
                TargetKey: main.Key,
                Prompt: "No player spawns found — is this the playable interior?",
                WorldPos: main.Center,
                FocusTargetPos: main.Center + DefaultFocusOffset,
                Confidence: 0.4f,
                CorrectionOptions: new[]
                {
                    new MapCorrectionOption("Yes — keep as playable", RoomRole: main.Role.ToString()),
                    new MapCorrectionOption("Mark as Arena", RoomRole: nameof(RoomRole.Arena)),
                    new MapCorrectionOption("Ignore this room", Ignore: true),
                }));
        }

        List<InterpretedFeature> features = RecognizeFeatures(
            doc, solids, blockRegions, grid, publicVoxels, rooms, portals, surfaces, candidateFaces, questions);

        // Retain existing correction and anchor keys even when a guessed door turns out
        // to be open air. Newly measured openings are appended after the numbered features.
        if (rooms.Count > 0)
        {
            var fields = new DecorFieldSampler(doc, new InterpretedMap { Voxels = publicVoxels });
            fields.ClassifyOpenings(features, surfaces);
        }

        // Curves are skinned in their own parameterization, never used as planar module anchors.
        AppendPatchRuns(doc, publicVoxels, surfaces);
        DecorGround.Survey(surfaces);

        // 6. Apply persistent user corrections from doc.Decor.Corrections and suppress answered questions.
        ApplyPersistentCorrections(doc.Decor, rooms, surfaces, features, questions);

        // Deterministic sort of questions (lowest confidence first, then Id) and cap count.
        questions.Sort(static (a, b) =>
        {
            int c = a.Confidence.CompareTo(b.Confidence);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.Id, b.Id);
        });
        if (questions.Count > MaxQuestions)
            questions.RemoveRange(MaxQuestions, questions.Count - MaxQuestions);

        return new InterpretedMap
        {
            Voxels = publicVoxels,
            Rooms = rooms,
            Portals = portals,
            Surfaces = surfaces,
            Features = features,
            Entities = entities,
            Questions = questions,
            BlockRegions = blockRegions,
            Passages = DecorPassage.Find(doc),
            UsedSpawnSeeds = usedSpawnSeeds,
        };
    }

    // =============================================================================================
    //  Stage 0 — Unified Geometry Extraction (Brushes + Block Layer)
    // =============================================================================================

    private static void ExtractGeometry(
        VmapDocument doc,
        out List<SolidRecord> solids,
        out List<(Vector3 Min, Vector3 Max)> liquidBoxes)
    {
        solids = new List<SolidRecord>(doc.Brushes.Count + 64);
        liquidBoxes = new List<(Vector3, Vector3)>();

        var entities = new DecorEntityBrushes(doc);

        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush b = doc.Brushes[i];
            if (entities.Absent(b) || b.Faces.Count < 4)
                continue;
            AddBrushRecord(b, fromBlockLayer: false, solids, liquidBoxes, entities.Detached(b));
        }

        if (doc.Blocks.TotalBlockCount > 0)
        {
            int synthId = -1;
            List<VmapBrush> blockBrushes = VmapBlockConvert.BuildBrushes(doc.Blocks, () => synthId--);
            for (int i = 0; i < blockBrushes.Count; i++)
                AddBrushRecord(blockBrushes[i], fromBlockLayer: true, solids, liquidBoxes);
        }

        // Deterministic sort: real brushes ascending by Id, then block brushes by BoundsMin.
        solids.Sort(static (a, b) =>
        {
            int c = a.FromBlockLayer.CompareTo(b.FromBlockLayer);
            if (c != 0) return c;
            if (!a.FromBlockLayer)
                return a.BrushId.CompareTo(b.BrushId);
            c = a.BoundsMin.Z.CompareTo(b.BoundsMin.Z);
            if (c != 0) return c;
            c = a.BoundsMin.Y.CompareTo(b.BoundsMin.Y);
            if (c != 0) return c;
            return a.BoundsMin.X.CompareTo(b.BoundsMin.X);
        });
    }

    private static void AddBrushRecord(
        VmapBrush b,
        bool fromBlockLayer,
        List<SolidRecord> solids,
        List<(Vector3 Min, Vector3 Max)> liquidBoxes,
        bool detached = false)
    {
        bool isLiquid = (b.ContentFlags & (ContentsWater | ContentsSlime | ContentsLava)) != 0
            && (b.ContentFlags & ContentsSolid) == 0;

        bool isSky = IsSkyBrush(b);
        if (!isLiquid && b.IsToolBrush && !isSky)
            return;

        if (!isLiquid && !isSky && b.ContentFlags != 0 && (b.ContentFlags & ContentsSolid) == 0)
            return;

        Vector3[][] windings = VmapWinding.BuildBrushWindings(b);
        if (!TryComputeBounds(windings, out Vector3 lo, out Vector3 hi))
            return;

        if (isLiquid)
        {
            liquidBoxes.Add((lo, hi));
            return;
        }

        bool isGlass = !isSky && IsGlassBrush(b);
        solids.Add(new SolidRecord
        {
            BrushId = b.Id,
            FromBlockLayer = fromBlockLayer,
            IsSky = isSky,
            IsGlass = isGlass,
            Detached = detached,
            Brush = b,
            Windings = windings,
            BoundsMin = lo,
            BoundsMax = hi,
        });
    }

    private static bool IsSkyBrush(VmapBrush b)
    {
        for (int i = 0; i < b.Faces.Count; i++)
        {
            VmapFace f = b.Faces[i];
            if ((f.SurfaceFlags & SurfaceSky) != 0)
                return true;
            if (!string.IsNullOrEmpty(f.Material)
                && (f.Material.Contains("skies/", StringComparison.OrdinalIgnoreCase)
                    || f.Material.Contains("/sky", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static bool IsGlassBrush(VmapBrush b)
    {
        int visible = 0;
        int glass = 0;
        for (int i = 0; i < b.Faces.Count; i++)
        {
            VmapFace f = b.Faces[i];
            if ((f.SurfaceFlags & SurfaceNoDraw) != 0 || VmapBrush.IsToolMaterial(f.Material))
                continue;
            visible++;
            if (IsGlassMaterial(f.Material) || (f.ContentFlags & ContentsTranslucent) != 0)
                glass++;
        }
        return visible > 0 && glass == visible;
    }

    /// <summary>
    /// True for splatters, scorch marks, logos and stencils that the original map lays over its walls. They belong to
    /// the paint underneath, so they go when a theme repaints it. So do films of light laid right over a wall, which are
    /// named after the wall. Marks that show the way stay.
    /// </summary>
    public static bool IsPaintedMark(string? material)
    {
        if (string.IsNullOrEmpty(material) || material.EndsWith("wing", StringComparison.OrdinalIgnoreCase)) return false;
        string name = material.Replace('\\', '/');
        return name.Contains("/logos/", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("decal", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith("_mesh", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsGlassMaterial(string? material)
    {
        if (string.IsNullOrEmpty(material))
            return false;
        return material.Contains("glass", StringComparison.OrdinalIgnoreCase)
            || material.Contains("window", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryComputeBounds(Vector3[][] windings, out Vector3 lo, out Vector3 hi)
    {
        lo = new Vector3(float.MaxValue);
        hi = new Vector3(float.MinValue);
        bool any = false;
        for (int f = 0; f < windings.Length; f++)
        {
            Vector3[] w = windings[f];
            for (int v = 0; v < w.Length; v++)
            {
                lo = Vector3.Min(lo, w[v]);
                hi = Vector3.Max(hi, w[v]);
                any = true;
            }
        }
        if (!any)
        {
            lo = hi = Vector3.Zero;
            return false;
        }
        return true;
    }

    // =============================================================================================
    //  Stage 1 — 16u Playable-Air Voxel Flood
    // =============================================================================================

    private sealed class VoxelGridData
    {
        public float CellSize;
        public int MinX, MinY, MinZ;
        public int Nx, Ny, Nz;
        public int GeoMinX, GeoMinY, GeoMinZ;
        public int GeoMaxX, GeoMaxY, GeoMaxZ;
        public byte[] Occ = Array.Empty<byte>();
        public bool[] Playable = Array.Empty<bool>();
        public int[] RoomId = Array.Empty<int>();
        public float[] WallDist = Array.Empty<float>();
        public float[] FloorHeight = Array.Empty<float>();
        public float[] ClearanceHeight = Array.Empty<float>();
        public bool[] SkyVisible = Array.Empty<bool>();
        public List<int> PlayableIndices = new();

        public int Index(int lx, int ly, int lz) => (lz * Ny + ly) * Nx + lx;

        public void FromIndex(int idx, out int lx, out int ly, out int lz)
        {
            int xy = Nx * Ny;
            lz = idx / xy;
            int rem = idx - lz * xy;
            ly = rem / Nx;
            lx = rem - ly * Nx;
        }

        public bool InBounds(int lx, int ly, int lz)
            => (uint)lx < (uint)Nx && (uint)ly < (uint)Ny && (uint)lz < (uint)Nz;

        public Vector3 LocalCenter(int lx, int ly, int lz) => new(
            (MinX + lx + 0.5f) * CellSize,
            (MinY + ly + 0.5f) * CellSize,
            (MinZ + lz + 0.5f) * CellSize);

        public bool WorldToLocal(Vector3 p, out int lx, out int ly, out int lz)
        {
            lx = (int)MathF.Floor(p.X / CellSize) - MinX;
            ly = (int)MathF.Floor(p.Y / CellSize) - MinY;
            lz = (int)MathF.Floor(p.Z / CellSize) - MinZ;
            return InBounds(lx, ly, lz);
        }
    }

    private static VoxelGridData BuildVoxelGridAndFlood(
        VmapDocument doc,
        List<SolidRecord> solids,
        List<(Vector3 Min, Vector3 Max)> liquidBoxes,
        out bool usedSpawnSeeds)
    {
        Vector3 geoMin = solids[0].BoundsMin;
        Vector3 geoMax = solids[0].BoundsMax;
        for (int i = 1; i < solids.Count; i++)
        {
            geoMin = Vector3.Min(geoMin, solids[i].BoundsMin);
            geoMax = Vector3.Max(geoMax, solids[i].BoundsMax);
        }
        for (int i = 0; i < liquidBoxes.Count; i++)
        {
            geoMin = Vector3.Min(geoMin, liquidBoxes[i].Min);
            geoMax = Vector3.Max(geoMax, liquidBoxes[i].Max);
        }

        // Bound memory, never the part of the level we inspect. Only room inference is
        // quantized. Brush windings, detail and gameplay anchors stay at source precision.
        float cell = VoxelSize;
        int gMinX, gMinY, gMinZ, gMaxX, gMaxY, gMaxZ;
        while (true)
        {
            gMinX = (int)MathF.Floor(geoMin.X / cell);
            gMinY = (int)MathF.Floor(geoMin.Y / cell);
            gMinZ = (int)MathF.Floor(geoMin.Z / cell);
            gMaxX = Math.Max(gMinX, (int)MathF.Ceiling(geoMax.X / cell) - 1);
            gMaxY = Math.Max(gMinY, (int)MathF.Ceiling(geoMax.Y / cell) - 1);
            gMaxZ = Math.Max(gMinZ, (int)MathF.Ceiling(geoMax.Z / cell) - 1);
            double countPadded = (gMaxX - (double)gMinX + 3) * (gMaxY - (double)gMinY + 3) * (gMaxZ - (double)gMinZ + 3);
            if (countPadded <= MaxGridCells)
                break;
            cell += MathF.Max(4, MathF.Floor(cell / 16) * 4);
        }
        int minX = gMinX - 1, minY = gMinY - 1, minZ = gMinZ - 1;
        int maxX = gMaxX + 1, maxY = gMaxY + 1, maxZ = gMaxZ + 1;

        int nx = maxX - minX + 1;
        int ny = maxY - minY + 1;
        int nz = maxZ - minZ + 1;
        int count = nx * ny * nz;

        var grid = new VoxelGridData
        {
            CellSize = cell,
            MinX = minX,
            MinY = minY,
            MinZ = minZ,
            Nx = nx,
            Ny = ny,
            Nz = nz,
            GeoMinX = gMinX - minX,
            GeoMinY = gMinY - minY,
            GeoMinZ = gMinZ - minZ,
            GeoMaxX = gMaxX - minX,
            GeoMaxY = gMaxY - minY,
            GeoMaxZ = gMaxZ - minZ,
            Occ = new byte[count],
            Playable = new bool[count],
            RoomId = new int[count],
            WallDist = new float[count],
            FloorHeight = new float[count],
            ClearanceHeight = new float[count],
            SkyVisible = new bool[count],
        };

        // Rasterize liquid boxes first (so solid walls override overlapping liquid edges).
        for (int i = 0; i < liquidBoxes.Count; i++)
        {
            (Vector3 lo, Vector3 hi) = liquidBoxes[i];
            int x0 = Math.Clamp((int)MathF.Floor(lo.X / grid.CellSize) - minX, 0, nx - 1);
            int y0 = Math.Clamp((int)MathF.Floor(lo.Y / grid.CellSize) - minY, 0, ny - 1);
            int z0 = Math.Clamp((int)MathF.Floor(lo.Z / grid.CellSize) - minZ, 0, nz - 1);
            int x1 = Math.Clamp((int)MathF.Ceiling(hi.X / grid.CellSize) - 1 - minX, 0, nx - 1);
            int y1 = Math.Clamp((int)MathF.Ceiling(hi.Y / grid.CellSize) - 1 - minY, 0, ny - 1);
            int z1 = Math.Clamp((int)MathF.Ceiling(hi.Z / grid.CellSize) - 1 - minZ, 0, nz - 1);
            for (int lz = z0; lz <= z1; lz++)
            for (int ly = y0; ly <= y1; ly++)
            for (int lx = x0; lx <= x1; lx++)
            {
                Vector3 c = grid.LocalCenter(lx, ly, lz);
                if (c.X >= lo.X && c.X <= hi.X && c.Y >= lo.Y && c.Y <= hi.Y && c.Z >= lo.Z && c.Z <= hi.Z)
                    grid.Occ[grid.Index(lx, ly, lz)] = OccLiquid;
            }
        }

        // Rasterize all solid convex records into the occupancy grid.
        var joints = new Dictionary<int, (byte Corners, byte Tag)>();
        for (int i = 0; i < solids.Count; i++)
        {
            SolidRecord s = solids[i];
            byte tag = s.IsSky ? OccSky : (s.IsGlass ? OccGlass : OccSolid);
            Vector3 size = s.Size;
            bool isThin = size.X < grid.CellSize - 0.5f || size.Y < grid.CellSize - 0.5f || size.Z < grid.CellSize - 0.5f;
            float coreHalf = isThin ? MathF.Max(4f, (grid.CellSize - MathF.Min(size.X, MathF.Min(size.Y, size.Z))) * 0.5f) : 0f;
            float[]? lean = isThin ? null : LeaningSlack(s, grid.CellSize);

            int x0 = Math.Clamp((int)MathF.Floor(s.BoundsMin.X / grid.CellSize) - minX, 0, nx - 1);
            int y0 = Math.Clamp((int)MathF.Floor(s.BoundsMin.Y / grid.CellSize) - minY, 0, ny - 1);
            int z0 = Math.Clamp((int)MathF.Floor(s.BoundsMin.Z / grid.CellSize) - minZ, 0, nz - 1);
            int x1 = Math.Clamp((int)MathF.Floor((s.BoundsMax.X - 0.01f) / grid.CellSize) - minX, 0, nx - 1);
            int y1 = Math.Clamp((int)MathF.Floor((s.BoundsMax.Y - 0.01f) / grid.CellSize) - minY, 0, ny - 1);
            int z1 = Math.Clamp((int)MathF.Floor((s.BoundsMax.Z - 0.01f) / grid.CellSize) - minZ, 0, nz - 1);

            for (int lz = z0; lz <= z1; lz++)
            for (int ly = y0; ly <= y1; ly++)
            for (int lx = x0; lx <= x1; lx++)
            {
                Vector3 c = grid.LocalCenter(lx, ly, lz);
                if (PointOrCoreInBrush(s.Brush, c, coreHalf, lean))
                {
                    int idx = grid.Index(lx, ly, lz);
                    // Opaque solid takes precedence over sky/glass if overlapping.
                    if (grid.Occ[idx] != OccSolid || tag == OccSolid)
                        grid.Occ[idx] = tag;
                }
                else if (!isThin && CornersInBrush(s.Brush, c) is not 0 and var corners)
                {
                    int idx = grid.Index(lx, ly, lz);
                    var seen = joints.GetValueOrDefault(idx);
                    joints[idx] = ((byte)(seen.Corners | corners), seen.Corners == 0 || tag == OccSolid ? tag : seen.Tag);
                }
            }
        }
        // A centre on the joint of two brushes is inside neither, and would leave a gap in the wall for a room to run through.
        foreach (var (idx, joint) in joints)
            if (joint.Corners == 0xFF && !IsBlockingOcc(grid.Occ[idx])) grid.Occ[idx] = joint.Tag;

        // Compute per-column floor-below & ceiling-above masks plus 4-direction horizontal wall enclosure so
        // open-top courtyards stay cleanly inside their walls without spilling over rooflines onto adjacent roofs.
        var hasSolidBelow = new bool[count];
        var hasSolidAbove = new bool[count];
        var horizEnclosed = new byte[count];

        for (int ly = 0; ly < ny; ly++)
        for (int lx = 0; lx < nx; lx++)
        {
            bool seenBelow = false;
            for (int lz = 0; lz < nz; lz++)
            {
                int idx = grid.Index(lx, ly, lz);
                hasSolidBelow[idx] = seenBelow;
                if (IsBlockingOcc(grid.Occ[idx]))
                    seenBelow = true;
            }
            bool seenAbove = false;
            for (int lz = nz - 1; lz >= 0; lz--)
            {
                int idx = grid.Index(lx, ly, lz);
                hasSolidAbove[idx] = seenAbove;
                if (IsBlockingOcc(grid.Occ[idx]))
                    seenAbove = true;
            }
        }

        for (int lz = 0; lz < nz; lz++)
        {
            for (int ly = 0; ly < ny; ly++)
            {
                bool seenW = false;
                for (int lx = 0; lx < nx; lx++)
                {
                    int idx = grid.Index(lx, ly, lz);
                    if (seenW) horizEnclosed[idx]++;
                    if (IsBlockingOcc(grid.Occ[idx])) seenW = true;
                }
                bool seenE = false;
                for (int lx = nx - 1; lx >= 0; lx--)
                {
                    int idx = grid.Index(lx, ly, lz);
                    if (seenE) horizEnclosed[idx]++;
                    if (IsBlockingOcc(grid.Occ[idx])) seenE = true;
                }
            }
            for (int lx = 0; lx < nx; lx++)
            {
                bool seenS = false;
                for (int ly = 0; ly < ny; ly++)
                {
                    int idx = grid.Index(lx, ly, lz);
                    if (seenS) horizEnclosed[idx]++;
                    if (IsBlockingOcc(grid.Occ[idx])) seenS = true;
                }
                bool seenN = false;
                for (int ly = ny - 1; ly >= 0; ly--)
                {
                    int idx = grid.Index(lx, ly, lz);
                    if (seenN) horizEnclosed[idx]++;
                    if (IsBlockingOcc(grid.Occ[idx])) seenN = true;
                }
            }
        }

        bool IsEligibleAir(int lx, int ly, int lz)
        {
            if (lx < grid.GeoMinX || lx > grid.GeoMaxX
                || ly < grid.GeoMinY || ly > grid.GeoMaxY
                || lz < grid.GeoMinZ || lz > grid.GeoMaxZ)
                return false;
            int idx = grid.Index(lx, ly, lz);
            if (IsBlockingOcc(grid.Occ[idx]))
                return false;
            if (hasSolidAbove[idx])
                return true;
            return hasSolidBelow[idx] && horizEnclosed[idx] >= 3;
        }

        // Collect flood seeds (spawns -> interior entities -> largest interior cavity fallback).
        var seedIndices = new List<int>();
        usedSpawnSeeds = false;

        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity e = doc.Entities[i];
            if (e.IsBrushEntity || !IsPlayerSpawn(e.ClassName))
                continue;
            if (TryFindEligibleSeedNear(grid, e.Origin(), IsEligibleAir, out int sIdx))
            {
                seedIndices.Add(sIdx);
                usedSpawnSeeds = true;
            }
        }

        if (seedIndices.Count == 0)
        {
            for (int i = 0; i < doc.Entities.Count; i++)
            {
                VmapEntity e = doc.Entities[i];
                if (e.IsBrushEntity || string.Equals(e.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TryFindEligibleSeedNear(grid, e.Origin(), IsEligibleAir, out int sIdx))
                    seedIndices.Add(sIdx);
            }
        }

        if (seedIndices.Count == 0)
        {
            // Fallback: pick largest 6-connected interior cavity resting on a floor.
            int bestSeed = FindLargestInteriorCavitySeed(grid, IsEligibleAir);
            if (bestSeed >= 0)
                seedIndices.Add(bestSeed);
        }

        // 6-connected BFS playable-air flood. It goes on behind glass and grates, which a player looks through, but the
        // panes themselves are no part of a room.
        var queue = new Queue<int>(4096);
        var panes = new HashSet<int>();
        seedIndices.Sort();
        for (int i = 0; i < seedIndices.Count; i++)
        {
            int idx = seedIndices[i];
            if (!grid.Playable[idx])
            {
                grid.Playable[idx] = true;
                queue.Enqueue(idx);
            }
        }

        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            if (grid.Playable[cur]) grid.PlayableIndices.Add(cur);
            grid.FromIndex(cur, out int lx, out int ly, out int lz);

            for (int d = 0; d < Offsets6.Length; d++)
            {
                int nx2 = lx + Offsets6[d].Dx;
                int ny2 = ly + Offsets6[d].Dy;
                int nz2 = lz + Offsets6[d].Dz;
                if (!grid.InBounds(nx2, ny2, nz2))
                    continue;
                int nIdx = grid.Index(nx2, ny2, nz2);
                if (grid.Playable[nIdx])
                    continue;
                if (grid.Occ[nIdx] == OccGlass)
                {
                    if (panes.Add(nIdx)) queue.Enqueue(nIdx);
                    continue;
                }
                if (!IsEligibleAir(nx2, ny2, nz2))
                    continue;
                grid.Playable[nIdx] = true;
                queue.Enqueue(nIdx);
            }
        }

        grid.PlayableIndices.Sort();

        // Compute exact 2D horizontal Euclidean wall distance per Z slice + vertical clearance & sky visibility.
        ComputeWallDistances2D(grid);
        ComputeVerticalMetrics(grid);

        return grid;
    }

    private static bool IsBlockingOcc(byte occ) => occ is OccSolid or OccSky or OccGlass;

    /// <summary>
    /// How far each face of a brush has to be pushed out for the brush to stop a flood through the grid, or null when it does already.
    /// A thin wall that leans or runs at an angle has a deep bounding box and still slips between the centres of the cells.
    /// </summary>
    private static float[]? LeaningSlack(SolidRecord s, float cell)
    {
        float[]? slack = null;
        for (int i = 0; i < s.Brush.Faces.Count; i++)
        {
            if (s.Windings[i].Length < 3) continue;
            var plane = s.Brush.Faces[i].Plane;
            var n = plane.Normal;
            float most = MathF.Max(MathF.Abs(n.X), MathF.Max(MathF.Abs(n.Y), MathF.Abs(n.Z)));
            // Square to the grid, the bounds have already answered.
            if (most > .999f) continue;
            float deep = 0;
            foreach (var w in s.Windings) foreach (var v in w) deep = MathF.Max(deep, -plane.Distance(v));
            // The flood moves along one axis at a time, so a slab this deep has a cell in every step across it.
            float missing = cell * most - deep;
            if (missing <= 0) continue;
            if (slack == null) Array.Fill(slack = new float[s.Brush.Faces.Count], -0.05f);
            slack[i] = missing * .5f + .1f;
        }
        return slack;
    }

    private static bool PointOrCoreInBrush(VmapBrush brush, Vector3 center, float coreHalf, float[]? lean)
    {
        for (int i = 0; i < brush.Faces.Count; i++)
        {
            VmapPlane p = brush.Faces[i].Plane;
            float slack = coreHalf > 0f
                ? (MathF.Abs(p.Normal.X) + MathF.Abs(p.Normal.Y) + MathF.Abs(p.Normal.Z)) * coreHalf
                : lean?[i] ?? -0.05f;
            if (p.Distance(center) > slack)
                return false;
        }
        return true;
    }

    // Which of the eight directions around a point on a brush's surface lie in the brush: a bit for each.
    private static byte CornersInBrush(VmapBrush brush, Vector3 center)
    {
        int corners = 0xFF;
        foreach (var f in brush.Faces)
        {
            float d = f.Plane.Distance(center);
            if (d > 0.05f) return 0;
            if (d <= -0.05f) continue;
            var n = f.Plane.Normal;
            for (int i = 0; i < 8; i++)
                if (((i & 1) != 0 ? n.X : -n.X) + ((i & 2) != 0 ? n.Y : -n.Y) + ((i & 4) != 0 ? n.Z : -n.Z) > 0) corners &= ~(1 << i);
        }
        return (byte)corners;
    }

    private static bool TryFindEligibleSeedNear(
        VoxelGridData grid,
        Vector3 worldPos,
        Func<int, int, int, bool> isEligible,
        out int seedIdx)
    {
        seedIdx = -1;
        if (!grid.WorldToLocal(worldPos, out int bx, out int by, out int bz))
            return false;

        ReadOnlySpan<(int Dx, int Dy, int Dz)> probes =
        [
            (0, 0, 0), (0, 0, 1), (0, 0, -1), (0, 0, 2),
            (1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0),
            (1, 0, 1), (-1, 0, 1), (0, 1, 1), (0, -1, 1),
        ];
        for (int i = 0; i < probes.Length; i++)
        {
            int lx = bx + probes[i].Dx;
            int ly = by + probes[i].Dy;
            int lz = bz + probes[i].Dz;
            if (grid.InBounds(lx, ly, lz) && isEligible(lx, ly, lz))
            {
                seedIdx = grid.Index(lx, ly, lz);
                return true;
            }
        }
        return false;
    }

    private static int FindLargestInteriorCavitySeed(VoxelGridData grid, Func<int, int, int, bool> isEligible)
    {
        var visited = new bool[grid.Occ.Length];
        var q = new Queue<int>(1024);
        int bestSeed = -1;
        int bestSize = 0;

        for (int lz = grid.GeoMinZ; lz <= grid.GeoMaxZ; lz++)
        for (int ly = grid.GeoMinY; ly <= grid.GeoMaxY; ly++)
        for (int lx = grid.GeoMinX; lx <= grid.GeoMaxX; lx++)
        {
            int idx = grid.Index(lx, ly, lz);
            if (visited[idx] || !isEligible(lx, ly, lz))
                continue;
            // Prefer cells standing directly over solid floor.
            if (lz <= 0 || !IsBlockingOcc(grid.Occ[grid.Index(lx, ly, lz - 1)]))
                continue;

            visited[idx] = true;
            q.Clear();
            q.Enqueue(idx);
            int size = 0;
            while (q.Count > 0 && size < MaxGridCells)
            {
                int cur = q.Dequeue();
                size++;
                grid.FromIndex(cur, out int cx, out int cy, out int cz);
                for (int d = 0; d < Offsets6.Length; d++)
                {
                    int nx2 = cx + Offsets6[d].Dx;
                    int ny2 = cy + Offsets6[d].Dy;
                    int nz2 = cz + Offsets6[d].Dz;
                    if (!grid.InBounds(nx2, ny2, nz2))
                        continue;
                    int nIdx = grid.Index(nx2, ny2, nz2);
                    if (visited[nIdx] || !isEligible(nx2, ny2, nz2))
                        continue;
                    visited[nIdx] = true;
                    q.Enqueue(nIdx);
                }
            }

            if (size > bestSize)
            {
                bestSize = size;
                bestSeed = idx;
            }
        }

        return bestSeed;
    }

    /// <summary>
    /// Exact O(Nx*Ny) separable 2D Euclidean distance transform (Meijster's algorithm) per Z slice so every
    /// playable air voxel knows its exact horizontal distance to the nearest wall/boundary in world units.
    /// </summary>
    private static void ComputeWallDistances2D(VoxelGridData grid)
    {
        int nx = grid.Nx;
        int ny = grid.Ny;
        int nz = grid.Nz;
        int inf = nx + ny + 1;

        var g = new int[nx * ny];
        var s = new int[Math.Max(nx, ny)];
        var t = new int[Math.Max(nx, ny)];

        for (int lz = 0; lz < nz; lz++)
        {
            bool sliceHasPlayable = false;
            int sliceBase = lz * nx * ny;
            for (int k = 0; k < nx * ny; k++)
            {
                if (grid.Playable[sliceBase + k])
                {
                    sliceHasPlayable = true;
                    break;
                }
            }
            if (!sliceHasPlayable)
                continue;

            // Pass 1: vertical distance in Y for each column X.
            for (int x = 0; x < nx; x++)
            {
                g[x] = grid.Playable[sliceBase + x] ? inf : 0;
                for (int y = 1; y < ny; y++)
                {
                    int off = y * nx + x;
                    g[off] = grid.Playable[sliceBase + off] ? Math.Min(inf, g[off - nx] + 1) : 0;
                }
                for (int y = ny - 2; y >= 0; y--)
                {
                    int off = y * nx + x;
                    int down = g[off + nx] + 1;
                    if (down < g[off])
                        g[off] = down;
                }
            }

            // Pass 2: exact squared Euclidean lower envelope across X for each row Y.
            for (int y = 0; y < ny; y++)
            {
                int rowOff = y * nx;
                int q = 0;
                s[0] = 0;
                t[0] = 0;

                for (int u = 1; u < nx; u++)
                {
                    int gu = g[rowOff + u];
                    while (q >= 0 && DistSq(t[q], s[q], g[rowOff + s[q]]) > DistSq(t[q], u, gu))
                        q--;

                    if (q < 0)
                    {
                        q = 0;
                        s[0] = u;
                        t[0] = 0;
                    }
                    else
                    {
                        long w = 1L + Sep(s[q], u, g[rowOff + s[q]], gu);
                        if (w < nx)
                        {
                            q++;
                            s[q] = u;
                            t[q] = (int)w;
                        }
                    }
                }

                for (int u = nx - 1; u >= 0; u--)
                {
                    int d2 = DistSq(u, s[q], g[rowOff + s[q]]);
                    int idx = sliceBase + rowOff + u;
                    if (grid.Playable[idx])
                        grid.WallDist[idx] = MathF.Sqrt(d2) * grid.CellSize;
                    if (u == t[q])
                        q--;
                }
            }
        }
    }

    private static int DistSq(int x, int i, int gi)
    {
        long dx = x - i;
        long d = dx * dx + (long)gi * gi;
        return d > int.MaxValue ? int.MaxValue : (int)d;
    }

    private static long Sep(int i, int u, int gi, int gu)
    {
        long num = (long)u * u - (long)i * i + (long)gu * gu - (long)gi * gi;
        long den = 2L * (u - i);
        // Floor division matching Meijster's formulation for non-negative integers.
        return num >= 0 ? num / den : -((-num + den - 1) / den);
    }

    private static void ComputeVerticalMetrics(VoxelGridData grid)
    {
        int nz = grid.Nz;
        for (int i = 0; i < grid.PlayableIndices.Count; i++)
        {
            int idx = grid.PlayableIndices[i];
            grid.FromIndex(idx, out int lx, out int ly, out int lz);

            // Distance down to nearest solid floor cell.
            int zFloor = -1;
            for (int z = lz - 1; z >= 0; z--)
            {
                if (IsBlockingOcc(grid.Occ[grid.Index(lx, ly, z)]))
                {
                    zFloor = z;
                    break;
                }
            }
            float floorH = zFloor >= 0 ? (lz - zFloor - 0.5f) * grid.CellSize : (lz + 0.5f) * grid.CellSize;
            grid.FloorHeight[idx] = MathF.Max(0f, floorH);

            // Upward clearance & sky check.
            int zCeil = nz;
            bool hitsSky = true;
            for (int z = lz + 1; z < nz; z++)
            {
                byte occ = grid.Occ[grid.Index(lx, ly, z)];
                if (occ == OccSky)
                {
                    zCeil = z;
                    hitsSky = true;
                    break;
                }
                if (occ == OccSolid)
                {
                    zCeil = z;
                    hitsSky = false;
                    break;
                }
                if (occ == OccGlass)
                {
                    // Glass skylight still transmits sky visibility, while capping physical clearance.
                    zCeil = z;
                    hitsSky = true;
                    for (int z2 = z + 1; z2 < nz; z2++)
                    {
                        if (grid.Occ[grid.Index(lx, ly, z2)] == OccSolid)
                        {
                            hitsSky = false;
                            break;
                        }
                    }
                    break;
                }
            }

            grid.SkyVisible[idx] = hitsSky;
            int openCells = Math.Max(1, zCeil - (zFloor + 1));
            grid.ClearanceHeight[idx] = openCells * grid.CellSize;
        }
    }

    // =============================================================================================
    //  Stage 2 — Distance-Field Watershed Room Segmentation & Portals
    // =============================================================================================

    private static void SegmentRoomsWatershed(
        VoxelGridData grid,
        out List<InterpretedRoom> rooms,
        out List<InterpretedPortal> portals)
    {
        rooms = new List<InterpretedRoom>();
        portals = new List<InterpretedPortal>();
        if (grid.PlayableIndices.Count == 0)
            return;

        // 1-pass gentle XY smoothing on WallDist among playable voxels to eliminate 1-voxel stair ripples.
        var smooth = new float[grid.Occ.Length];
        for (int i = 0; i < grid.PlayableIndices.Count; i++)
        {
            int idx = grid.PlayableIndices[i];
            grid.FromIndex(idx, out int lx, out int ly, out int lz);
            float sum = grid.WallDist[idx] * 2f;
            float wt = 2f;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0)
                    continue;
                int nx2 = lx + dx, ny2 = ly + dy;
                if (!grid.InBounds(nx2, ny2, lz))
                    continue;
                int nIdx = grid.Index(nx2, ny2, lz);
                if (!grid.Playable[nIdx])
                    continue;
                sum += grid.WallDist[nIdx];
                wt += 1f;
            }
            smooth[idx] = sum / wt;
        }

        // Sort playable cells in descending smoothed distance (deterministic tie-break by cell index).
        int[] order = grid.PlayableIndices.ToArray();
        Array.Sort(order, (a, b) =>
        {
            int c = smooth[b].CompareTo(smooth[a]);
            return c != 0 ? c : a.CompareTo(b);
        });

        // Descending topological persistence watershed using Union-Find.
        var cellBasin = new int[grid.Occ.Length];
        var parent = new List<int> { 0 };     // 1-based basin ids
        var peakDist = new List<float> { 0f };
        var basinSize = new List<int> { 0 };

        int Find(int b)
        {
            while (parent[b] != b)
            {
                parent[b] = parent[parent[b]];
                b = parent[b];
            }
            return b;
        }

        Span<int> neighborRoots = stackalloc int[6];

        for (int oi = 0; oi < order.Length; oi++)
        {
            int idx = order[oi];
            float dHere = smooth[idx];
            grid.FromIndex(idx, out int lx, out int ly, out int lz);

            int rootCount = 0;
            for (int d = 0; d < Offsets6.Length; d++)
            {
                int nx2 = lx + Offsets6[d].Dx;
                int ny2 = ly + Offsets6[d].Dy;
                int nz2 = lz + Offsets6[d].Dz;
                if (!grid.InBounds(nx2, ny2, nz2))
                    continue;
                int nb = cellBasin[grid.Index(nx2, ny2, nz2)];
                if (nb == 0)
                    continue;
                int r = Find(nb);
                bool dup = false;
                for (int k = 0; k < rootCount; k++)
                {
                    if (neighborRoots[k] == r)
                    {
                        dup = true;
                        break;
                    }
                }
                if (!dup)
                    neighborRoots[rootCount++] = r;
            }

            if (rootCount == 0)
            {
                int newId = parent.Count;
                parent.Add(newId);
                peakDist.Add(dHere);
                basinSize.Add(1);
                cellBasin[idx] = newId;
            }
            else if (rootCount == 1)
            {
                int r = neighborRoots[0];
                cellBasin[idx] = r;
                basinSize[r]++;
            }
            else
            {
                // Pick the most prominent neighbor root as dominant.
                int best = neighborRoots[0];
                for (int k = 1; k < rootCount; k++)
                {
                    int cand = neighborRoots[k];
                    if (peakDist[cand] > peakDist[best]
                        || (peakDist[cand] == peakDist[best] && basinSize[cand] > basinSize[best])
                        || (peakDist[cand] == peakDist[best] && basinSize[cand] == basinSize[best] && cand < best))
                    {
                        best = cand;
                    }
                }

                // Persistence test: merge shallow / non-pinched basins into best; keep genuine doorway pinches separate.
                for (int k = 0; k < rootCount; k++)
                {
                    int other = Find(neighborRoots[k]);
                    best = Find(best);
                    if (other == best)
                        continue;

                    float minPeak = MathF.Min(peakDist[best], peakDist[other]);
                    float pinchRatio = minPeak > 1e-3f ? dHere / minPeak : 1f;
                    float drop = minPeak - dHere;
                    int smallerSize = Math.Min(basinSize[best], basinSize[other]);

                    bool shouldMerge =
                        pinchRatio > 0.72f
                        || drop < 20f
                        || (smallerSize < 24 && pinchRatio > 0.50f);

                    if (shouldMerge)
                    {
                        parent[other] = best;
                        peakDist[best] = MathF.Max(peakDist[best], peakDist[other]);
                        basinSize[best] += basinSize[other];
                    }
                }

                best = Find(best);
                cellBasin[idx] = best;
                basinSize[best]++;
            }
        }

        // Resolve final roots and absorb tiny stray pockets (< 32 voxels) into their most-connected neighbor.
        var finalCounts = new Dictionary<int, int>();
        for (int i = 0; i < grid.PlayableIndices.Count; i++)
        {
            int idx = grid.PlayableIndices[i];
            int r = Find(cellBasin[idx]);
            cellBasin[idx] = r;
            finalCounts[r] = finalCounts.TryGetValue(r, out int c) ? c + 1 : 1;
        }

        if (finalCounts.Count > 1)
        {
            bool changed = true;
            while (changed)
            {
                changed = false;
                var smallRoots = finalCounts.Where(kv => kv.Value < 32).OrderBy(kv => kv.Key).Select(kv => kv.Key).ToList();
                foreach (int small in smallRoots)
                {
                    if (!finalCounts.ContainsKey(small) || finalCounts.Count <= 1)
                        break;

                    // A pocket behind a grate touches no room: it belongs to the one that looks into it.
                    var contact = new Dictionary<int, int>();
                    for (int reach = 1; reach <= 4 && contact.Count == 0; reach++)
                    for (int i = 0; i < grid.PlayableIndices.Count; i++)
                    {
                        int idx = grid.PlayableIndices[i];
                        if (cellBasin[idx] != small)
                            continue;
                        grid.FromIndex(idx, out int lx, out int ly, out int lz);
                        for (int d = 0; d < Offsets6.Length; d++)
                        {
                            int nIdx = idx;
                            bool open = true;
                            for (int k = 1; k <= reach && open; k++)
                            {
                                open = k == 1 || grid.Occ[nIdx] == OccGlass;
                                int nx2 = lx + Offsets6[d].Dx * k, ny2 = ly + Offsets6[d].Dy * k, nz2 = lz + Offsets6[d].Dz * k;
                                open &= grid.InBounds(nx2, ny2, nz2);
                                if (open) nIdx = grid.Index(nx2, ny2, nz2);
                            }
                            if (!open || !grid.Playable[nIdx])
                                continue;
                            int nb = cellBasin[nIdx];
                            if (nb != small && nb > 0)
                                contact[nb] = contact.TryGetValue(nb, out int cnt) ? cnt + 1 : 1;
                        }
                    }

                    if (contact.Count == 0)
                        continue;

                    int target = contact.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
                    for (int i = 0; i < grid.PlayableIndices.Count; i++)
                    {
                        int idx = grid.PlayableIndices[i];
                        if (cellBasin[idx] == small)
                            cellBasin[idx] = target;
                    }
                    finalCounts[target] += finalCounts[small];
                    finalCounts.Remove(small);
                    changed = true;
                }
            }
        }

        // Gather stats per surviving root to assign deterministic 1..K room ids.
        var stats = new Dictionary<int, RoomAccum>();
        for (int i = 0; i < grid.PlayableIndices.Count; i++)
        {
            int idx = grid.PlayableIndices[i];
            int r = cellBasin[idx];
            if (!stats.TryGetValue(r, out RoomAccum? acc))
            {
                acc = new RoomAccum();
                stats[r] = acc;
            }
            grid.FromIndex(idx, out int lx, out int ly, out int lz);
            var cellMin = new Vector3((grid.MinX + lx) * grid.CellSize, (grid.MinY + ly) * grid.CellSize, (grid.MinZ + lz) * grid.CellSize);
            var cellMax = cellMin + new Vector3(grid.CellSize);
            acc.Min = Vector3.Min(acc.Min, cellMin);
            acc.Max = Vector3.Max(acc.Max, cellMax);
            acc.VoxelCount++;
            acc.FloorColumns.Add((lx, ly));
            acc.HeightSum += grid.ClearanceHeight[idx];
            if (grid.SkyVisible[idx])
                acc.SkyCount++;
            if (grid.Occ[idx] == OccLiquid)
                acc.LiquidCount++;
            // Track lowest floor-touching Z for accurate FloorZ.
            if (lz > 0 && IsBlockingOcc(grid.Occ[grid.Index(lx, ly, lz - 1)]))
                acc.FloorZMin = MathF.Min(acc.FloorZMin, cellMin.Z);
        }

        // Deterministic sort: descending VoxelCount, then centroid X, Y, Z.
        List<KeyValuePair<int, RoomAccum>> orderedRooms = stats.ToList();
        orderedRooms.Sort(static (a, b) =>
        {
            int c = b.Value.VoxelCount.CompareTo(a.Value.VoxelCount);
            if (c != 0) return c;
            Vector3 ca = (a.Value.Min + a.Value.Max) * 0.5f;
            Vector3 cb = (b.Value.Min + b.Value.Max) * 0.5f;
            c = ca.X.CompareTo(cb.X);
            if (c != 0) return c;
            c = ca.Y.CompareTo(cb.Y);
            if (c != 0) return c;
            return ca.Z.CompareTo(cb.Z);
        });

        var rootToRoomId = new Dictionary<int, int>(orderedRooms.Count);
        for (int i = 0; i < orderedRooms.Count; i++)
            rootToRoomId[orderedRooms[i].Key] = i + 1;

        for (int i = 0; i < grid.PlayableIndices.Count; i++)
        {
            int idx = grid.PlayableIndices[i];
            grid.RoomId[idx] = rootToRoomId[cellBasin[idx]];
        }

        // Extract adjacency portals between distinct rooms.
        ExtractRoomPortals(grid, orderedRooms.Count, portals, out Dictionary<int, List<int>> roomPortals, out Dictionary<int, SortedSet<int>> roomAdj);

        for (int i = 0; i < orderedRooms.Count; i++)
        {
            int id = i + 1;
            RoomAccum acc = orderedRooms[i].Value;
            float floorZ = acc.FloorZMin < float.MaxValue * 0.5f ? acc.FloorZMin : acc.Min.Z;
            float avgH = acc.VoxelCount > 0 ? acc.HeightSum / acc.VoxelCount : (acc.Max.Z - acc.Min.Z);

            rooms.Add(new InterpretedRoom
            {
                Id = id,
                Key = $"room:{id}",
                Name = $"Room {id}",
                Role = RoomRole.Hall,
                BoundsMin = acc.Min,
                BoundsMax = acc.Max,
                FloorZ = floorZ,
                CeilingZ = acc.Max.Z,
                AverageHeight = avgH,
                FootprintArea = acc.FloorColumns.Count * grid.CellSize * grid.CellSize,
                SkyExposureFraction = acc.VoxelCount > 0 ? (float)acc.SkyCount / acc.VoxelCount : 0f,
                LiquidFraction = acc.VoxelCount > 0 ? (float)acc.LiquidCount / acc.VoxelCount : 0f,
                VoxelCount = acc.VoxelCount,
                AdjacentRoomIds = roomAdj.TryGetValue(id, out SortedSet<int>? adj) ? adj.ToArray() : Array.Empty<int>(),
                PortalIds = roomPortals.TryGetValue(id, out List<int>? pIds) ? pIds.ToArray() : Array.Empty<int>(),
            });
        }
    }

    private sealed class RoomAccum
    {
        public Vector3 Min = new(float.MaxValue);
        public Vector3 Max = new(float.MinValue);
        public float FloorZMin = float.MaxValue;
        public float HeightSum;
        public int VoxelCount;
        public int SkyCount;
        public int LiquidCount;
        public HashSet<(int X, int Y)> FloorColumns = new();
    }

    private static void ExtractRoomPortals(
        VoxelGridData grid,
        int roomCount,
        List<InterpretedPortal> portals,
        out Dictionary<int, List<int>> roomPortals,
        out Dictionary<int, SortedSet<int>> roomAdj)
    {
        roomPortals = new Dictionary<int, List<int>>();
        roomAdj = new Dictionary<int, SortedSet<int>>();
        if (roomCount < 2)
            return;

        // Collect all directed boundary voxel pairs (a -> b) with RoomA < RoomB.
        var boundaryByPair = new Dictionary<(int A, int B), List<(int IdxA, int IdxB, Vector3 Dir)>>();

        for (int i = 0; i < grid.PlayableIndices.Count; i++)
        {
            int idx = grid.PlayableIndices[i];
            int rA = grid.RoomId[idx];
            if (rA <= 0)
                continue;
            grid.FromIndex(idx, out int lx, out int ly, out int lz);

            for (int d = 0; d < Offsets6.Length; d++)
            {
                int nx2 = lx + Offsets6[d].Dx;
                int ny2 = ly + Offsets6[d].Dy;
                int nz2 = lz + Offsets6[d].Dz;
                if (!grid.InBounds(nx2, ny2, nz2))
                    continue;
                int nIdx = grid.Index(nx2, ny2, nz2);
                int rB = grid.RoomId[nIdx];
                if (rB <= rA)
                    continue;

                var key = (rA, rB);
                if (!boundaryByPair.TryGetValue(key, out List<(int, int, Vector3)>? list))
                {
                    list = new List<(int, int, Vector3)>();
                    boundaryByPair[key] = list;
                }
                list.Add((idx, nIdx, new Vector3(Offsets6[d].Dx, Offsets6[d].Dy, Offsets6[d].Dz)));
            }
        }

        int nextPortalId = 1;
        foreach ((int rA, int rB) in boundaryByPair.Keys.OrderBy(k => k.A).ThenBy(k => k.B))
        {
            List<(int IdxA, int IdxB, Vector3 Dir)> entries = boundaryByPair[(rA, rB)];
            // Cluster boundary entries into 6-connected components on IdxA so multiple doorways between
            // the same room pair become separate portals.
            var entryByIdxA = new Dictionary<int, List<(int IdxB, Vector3 Dir)>>();
            for (int i = 0; i < entries.Count; i++)
            {
                if (!entryByIdxA.TryGetValue(entries[i].IdxA, out List<(int, Vector3)>? lst))
                {
                    lst = new List<(int, Vector3)>();
                    entryByIdxA[entries[i].IdxA] = lst;
                }
                lst.Add((entries[i].IdxB, entries[i].Dir));
            }

            var visited = new HashSet<int>();
            var queue = new Queue<int>();

            foreach (int seed in entryByIdxA.Keys.OrderBy(k => k))
            {
                if (!visited.Add(seed))
                    continue;

                Vector3 clearMin = new(float.MaxValue);
                Vector3 clearMax = new(float.MinValue);
                Vector3 dirSum = Vector3.Zero;
                bool hasFloorTouch = false;

                queue.Clear();
                queue.Enqueue(seed);
                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    grid.FromIndex(cur, out int lx, out int ly, out int lz);
                    var bMin = new Vector3((grid.MinX + lx) * grid.CellSize, (grid.MinY + ly) * grid.CellSize, (grid.MinZ + lz) * grid.CellSize);
                    var bMax = bMin + new Vector3(grid.CellSize);
                    clearMin = Vector3.Min(clearMin, bMin);
                    clearMax = Vector3.Max(clearMax, bMax);

                    if (grid.FloorHeight[cur] <= grid.CellSize * 1.5f)
                        hasFloorTouch = true;

                    foreach ((int idxB, Vector3 dir) in entryByIdxA[cur])
                    {
                        dirSum += dir;
                        grid.FromIndex(idxB, out int bx, out int by, out int bz);
                        var oMin = new Vector3((grid.MinX + bx) * grid.CellSize, (grid.MinY + by) * grid.CellSize, (grid.MinZ + bz) * grid.CellSize);
                        clearMin = Vector3.Min(clearMin, oMin);
                        clearMax = Vector3.Max(clearMax, oMin + new Vector3(grid.CellSize));
                        if (grid.FloorHeight[idxB] <= grid.CellSize * 1.5f)
                            hasFloorTouch = true;
                    }

                    // Check 26-neighbors in entryByIdxA so diagonal doorway jamb corners stay in one cluster.
                    for (int dz = -1; dz <= 1; dz++)
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0 && dz == 0)
                            continue;
                        int nx2 = lx + dx, ny2 = ly + dy, nz2 = lz + dz;
                        if (!grid.InBounds(nx2, ny2, nz2))
                            continue;
                        int nIdx = grid.Index(nx2, ny2, nz2);
                        if (entryByIdxA.ContainsKey(nIdx) && visited.Add(nIdx))
                            queue.Enqueue(nIdx);
                    }
                }

                Vector3 horizDir = new(dirSum.X, dirSum.Y, 0f);
                Vector3 normal = horizDir.LengthSquared() > 1e-4f
                    ? Vector3.Normalize(horizDir)
                    : (dirSum.LengthSquared() > 1e-4f ? Vector3.Normalize(dirSum) : Vector3.UnitX);

                // Measure clear width perpendicular to normal and vertical height.
                Vector3 size = clearMax - clearMin;
                float width = MathF.Abs(normal.X) >= MathF.Abs(normal.Y) ? size.Y : size.X;
                float height = size.Z;
                bool walkable = hasFloorTouch && width >= 32f && height >= 64f;

                int pid = nextPortalId++;
                portals.Add(new InterpretedPortal
                {
                    Id = pid,
                    RoomA = rA,
                    RoomB = rB,
                    Center = (clearMin + clearMax) * 0.5f,
                    ClearMin = clearMin,
                    ClearMax = clearMax,
                    Normal = normal,
                    Width = width,
                    Height = height,
                    IsWalkable = walkable,
                });

                AddRoomLink(roomAdj, roomPortals, rA, rB, pid);
                AddRoomLink(roomAdj, roomPortals, rB, rA, pid);
            }
        }
    }

    private static void AddRoomLink(
        Dictionary<int, SortedSet<int>> roomAdj,
        Dictionary<int, List<int>> roomPortals,
        int roomId,
        int otherRoomId,
        int portalId)
    {
        if (!roomAdj.TryGetValue(roomId, out SortedSet<int>? set))
        {
            set = new SortedSet<int>();
            roomAdj[roomId] = set;
        }
        set.Add(otherRoomId);

        if (!roomPortals.TryGetValue(roomId, out List<int>? list))
        {
            list = new List<int>();
            roomPortals[roomId] = list;
        }
        list.Add(portalId);
    }

    private static PlayableAirVoxelGrid BuildPublicVoxelGrid(VoxelGridData grid)
    {
        var cells = new Dictionary<VoxelCoord, PlayableAirCell>(grid.PlayableIndices.Count);
        Vector3 wMin = new(float.MaxValue);
        Vector3 wMax = new(float.MinValue);

        for (int i = 0; i < grid.PlayableIndices.Count; i++)
        {
            int idx = grid.PlayableIndices[i];
            grid.FromIndex(idx, out int lx, out int ly, out int lz);
            var coord = new VoxelCoord(grid.MinX + lx, grid.MinY + ly, grid.MinZ + lz);
            cells[coord] = new PlayableAirCell(
                RoomId: grid.RoomId[idx],
                WallDistance: grid.WallDist[idx],
                FloorHeight: grid.FloorHeight[idx],
                ClearanceHeight: grid.ClearanceHeight[idx],
                SkyVisible: grid.SkyVisible[idx],
                InLiquid: grid.Occ[idx] == OccLiquid);

            var lo = new Vector3(coord.X * grid.CellSize, coord.Y * grid.CellSize, coord.Z * grid.CellSize);
            wMin = Vector3.Min(wMin, lo);
            wMax = Vector3.Max(wMax, lo + new Vector3(grid.CellSize));
        }

        var solidCells = new HashSet<VoxelCoord>();
        for (int idx = 0; idx < grid.Occ.Length; idx++)
        {
            if (!IsBlockingOcc(grid.Occ[idx]))
                continue;
            grid.FromIndex(idx, out int lx, out int ly, out int lz);
            solidCells.Add(new VoxelCoord(grid.MinX + lx, grid.MinY + ly, grid.MinZ + lz));
        }

        if (cells.Count == 0)
            wMin = wMax = Vector3.Zero;

        return new PlayableAirVoxelGrid(grid.CellSize, wMin, wMax, cells, solidCells);
    }

    // =============================================================================================
    //  Stage 3 — Boundary Surface Classification & Coplanar Merging
    // =============================================================================================

    private static List<InterpretedSurfaceRun> ExtractAndMergeSurfaces(
        List<SolidRecord> solids,
        VoxelGridData grid,
        PlayableAirVoxelGrid publicVoxels,
        out List<CandidateFace> candidates)
    {
        candidates = new List<CandidateFace>(solids.Count * 4);
        Dictionary<(int, int, int), List<SolidRecord>>? index = null;
        AirCrawl? crawl = null;

        for (int sIdx = 0; sIdx < solids.Count; sIdx++)
        {
            SolidRecord s = solids[sIdx];
            if (s.IsSky || s.IsGlass || s.Detached)
                continue;

            for (int fIdx = 0; fIdx < s.Brush.Faces.Count; fIdx++)
            {
                VmapFace face = s.Brush.Faces[fIdx];
                if ((face.SurfaceFlags & (SurfaceNoDraw | SurfaceSky)) != 0)
                    continue;
                if (VmapBrush.IsToolMaterial(face.Material))
                    continue;

                Vector3[] verts = s.Windings[fIdx];
                if (verts.Length < 3)
                    continue;

                Vector3 n = face.Plane.Normal;
                float nLen = n.Length();
                if (nLen < 1e-5f)
                    continue;
                n /= nLen;
                float planeDist = face.Plane.Dist / nLen;

                float area = ComputePolygonArea(verts);
                if (area < 16f)
                    continue;

                ComputePolyBounds(verts, out Vector3 fMin, out Vector3 fMax, out Vector3 centroid);

                // Probe playable-air voxels along +normal to find owning RoomId.
                int roomId = VoteFaceRoomId(verts, centroid, n, grid);
                if (roomId <= 0)
                    roomId = VoteSmallFaceRoomId(verts, centroid, n, grid, solids, ref index, ref crawl);
                if (roomId <= 0)
                    continue;

                SurfaceClass cls = ClassifyNormal(n);
                candidates.Add(new CandidateFace
                {
                    BrushId = s.BrushId,
                    FaceIndex = fIdx,
                    FromBlockLayer = s.FromBlockLayer,
                    RoomId = roomId,
                    Class = cls,
                    Normal = n,
                    PlaneDist = planeDist,
                    BoundsMin = fMin,
                    BoundsMax = fMax,
                    Vertices = verts,
                    Area = area,
                    Material = face.Material ?? string.Empty,
                });
            }
        }

        // Merge coplanar, same-room, same-class touching faces via Union-Find.
        int count = candidates.Count;
        var parent = new int[count];
        for (int i = 0; i < count; i++)
            parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        // Bucket by (RoomId, Class) so merging is fast even on large maps.
        var buckets = new Dictionary<(int RoomId, SurfaceClass Class), List<int>>();
        for (int i = 0; i < count; i++)
        {
            var key = (candidates[i].RoomId, candidates[i].Class);
            if (!buckets.TryGetValue(key, out List<int>? list))
            {
                list = new List<int>();
                buckets[key] = list;
            }
            list.Add(i);
        }

        foreach (List<int> bucket in buckets.Values)
        {
            for (int a = 0; a < bucket.Count; a++)
            {
                int ia = bucket[a];
                CandidateFace fa = candidates[ia];
                for (int b = a + 1; b < bucket.Count; b++)
                {
                    int ib = bucket[b];
                    CandidateFace fb = candidates[ib];
                    if (Vector3.Dot(fa.Normal, fb.Normal) < 0.99999f)
                        continue;
                    if (MathF.Abs(fa.PlaneDist - fb.PlaneDist) > 0.25f)
                        continue;
                    if (!AabbOverlaps(fa.BoundsMin, fa.BoundsMax, fb.BoundsMin, fb.BoundsMax, pad: 0.25f))
                        continue;

                    int ra = Find(ia);
                    int rb = Find(ib);
                    if (ra != rb)
                        parent[rb] = ra;
                }
            }
        }

        var groups = new Dictionary<int, List<CandidateFace>>();
        for (int i = 0; i < count; i++)
        {
            int r = Find(i);
            if (!groups.TryGetValue(r, out List<CandidateFace>? list))
            {
                list = new List<CandidateFace>();
                groups[r] = list;
            }
            list.Add(candidates[i]);
        }

        var runs = new List<InterpretedSurfaceRun>(groups.Count);
        foreach (List<CandidateFace> grp in groups.Values)
        {
            Vector3 lo = grp[0].BoundsMin;
            Vector3 hi = grp[0].BoundsMax;
            Vector3 nSum = Vector3.Zero;
            float totalArea = 0f;
            bool anyBlock = false;
            var matArea = new Dictionary<string, float>(StringComparer.Ordinal);
            var brushIds = new SortedSet<int>();
            var faceRefs = new List<(int BrushId, int FaceIndex)>(grp.Count);

            for (int i = 0; i < grp.Count; i++)
            {
                CandidateFace cf = grp[i];
                lo = Vector3.Min(lo, cf.BoundsMin);
                hi = Vector3.Max(hi, cf.BoundsMax);
                nSum += cf.Normal * cf.Area;
                totalArea += cf.Area;
                anyBlock |= cf.FromBlockLayer;
                if (!cf.FromBlockLayer)
                    brushIds.Add(cf.BrushId);
                faceRefs.Add((cf.BrushId, cf.FaceIndex));
                matArea[cf.Material] = matArea.TryGetValue(cf.Material, out float ma) ? ma + cf.Area : cf.Area;
            }

            Vector3 normal = nSum.LengthSquared() > 1e-6f ? Vector3.Normalize(nSum) : grp[0].Normal;
            string domMat = matArea.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First().Key;
            faceRefs.Sort(static (a, b) =>
            {
                int c = a.BrushId.CompareTo(b.BrushId);
                return c != 0 ? c : a.FaceIndex.CompareTo(b.FaceIndex);
            });

            SurfaceClass cls = grp[0].Class;
            float spanLength;
            float height;
            Vector3 footStart = Vector3.Zero, footEnd = Vector3.Zero, headStart = Vector3.Zero, headEnd = Vector3.Zero;

            if (cls == SurfaceClass.Wall)
            {
                Vector3 horizNormal = new(normal.X, normal.Y, 0f);
                horizNormal = horizNormal.LengthSquared() > 1e-5f ? Vector3.Normalize(horizNormal) : Vector3.UnitX;
                Vector3 right = Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, horizNormal));

                float tMin = float.MaxValue, tMax = float.MinValue;
                float zMin = float.MaxValue, zMax = float.MinValue;
                float planeD = Vector3.Dot(horizNormal, (lo + hi) * 0.5f);
                for (int i = 0; i < grp.Count; i++)
                {
                    Vector3[] v = grp[i].Vertices;
                    for (int k = 0; k < v.Length; k++)
                    {
                        float t = Vector3.Dot(v[k], right);
                        if (t < tMin) tMin = t;
                        if (t > tMax) tMax = t;
                        if (v[k].Z < zMin) zMin = v[k].Z;
                        if (v[k].Z > zMax) zMax = v[k].Z;
                    }
                }
                spanLength = MathF.Max(0f, tMax - tMin);
                height = MathF.Max(0f, zMax - zMin);
                Vector3 baseOrigin = horizNormal * planeD;
                footStart = baseOrigin + right * tMin + new Vector3(0f, 0f, zMin);
                footEnd = baseOrigin + right * tMax + new Vector3(0f, 0f, zMin);
                headStart = baseOrigin + right * tMin + new Vector3(0f, 0f, zMax);
                headEnd = baseOrigin + right * tMax + new Vector3(0f, 0f, zMax);
            }
            else
            {
                Vector3 sz = hi - lo;
                spanLength = MathF.Max(sz.X, sz.Y);
                height = cls is SurfaceClass.Slope or SurfaceClass.Step ? sz.Z : MathF.Min(sz.X, sz.Y);
                footStart = new Vector3(lo.X, lo.Y, lo.Z);
                footEnd = new Vector3(hi.X, hi.Y, lo.Z);
                headStart = new Vector3(lo.X, lo.Y, hi.Z);
                headEnd = new Vector3(hi.X, hi.Y, hi.Z);
            }

            runs.Add(new InterpretedSurfaceRun
            {
                Class = cls,
                RoomId = grp[0].RoomId,
                Normal = normal,
                BoundsMin = lo,
                BoundsMax = hi,
                SpanLength = spanLength,
                Height = height,
                Area = totalArea,
                FootStart = footStart,
                FootEnd = footEnd,
                HeadStart = headStart,
                HeadEnd = headEnd,
                DominantMaterial = domMat,
                SourceBrushIds = brushIds.ToArray(),
                SourceFaces = faceRefs.ToArray(),
                Polygons = grp.Select(c => c.Vertices).ToArray(),
                FromBlockLayer = anyBlock,
            });
        }

        // Deterministic sort & stable id/key assignment.
        runs.Sort(static (a, b) =>
        {
            int c = a.RoomId.CompareTo(b.RoomId);
            if (c != 0) return c;
            c = a.Class.CompareTo(b.Class);
            if (c != 0) return c;
            c = a.BoundsMin.Z.CompareTo(b.BoundsMin.Z);
            if (c != 0) return c;
            c = a.BoundsMin.Y.CompareTo(b.BoundsMin.Y);
            if (c != 0) return c;
            return a.BoundsMin.X.CompareTo(b.BoundsMin.X);
        });

        var numbered = new List<InterpretedSurfaceRun>(runs.Count);
        for (int i = 0; i < runs.Count; i++)
        {
            InterpretedSurfaceRun r = runs[i];
            int id = i + 1;
            numbered.Add(new InterpretedSurfaceRun
            {
                Id = id,
                TargetKey = $"run:{r.Class.ToString().ToLowerInvariant()}:{id}",
                Class = r.Class,
                RoomId = r.RoomId,
                Normal = r.Normal,
                BoundsMin = r.BoundsMin,
                BoundsMax = r.BoundsMax,
                SpanLength = r.SpanLength,
                Height = r.Height,
                Area = r.Area,
                FootStart = r.FootStart,
                FootEnd = r.FootEnd,
                HeadStart = r.HeadStart,
                HeadEnd = r.HeadEnd,
                DominantMaterial = r.DominantMaterial,
                SourceBrushIds = r.SourceBrushIds,
                SourceFaces = r.SourceFaces,
                Polygons = r.Polygons,
                FromBlockLayer = r.FromBlockLayer,
            });
        }

        return numbered;
    }

    private static void AppendPatchRuns(VmapDocument doc, PlayableAirVoxelGrid voxels, List<InterpretedSurfaceRun> runs)
    {
        var owned = doc.Entities.Where(e => e.ClassName != "worldspawn").SelectMany(e => e.PatchIds).ToHashSet();
        foreach (VmapPatch patch in doc.Patches.OrderBy(p => p.Id))
        {
            if (!patch.IsValid || owned.Contains(patch.Id) || (patch.SurfaceFlags & (SurfaceNoDraw | SurfaceSky)) != 0
                || (patch.ContentFlags & (ContentsTranslucent | ContentsWater | ContentsSlime | ContentsLava)) != 0
                || VmapBrush.IsPassable(patch.SurfaceFlags, patch.ContentFlags)
                || VmapBrush.IsToolMaterial(patch.Material) || IsGlassMaterial(patch.Material))
                continue;
            Vector3 lo = patch.Controls[0], hi = lo, sum = Vector3.Zero;
            var votes = new Dictionary<int, int>();
            float area = 0;
            foreach (var point in patch.Controls)
            {
                lo = Vector3.Min(lo, point);
                hi = Vector3.Max(hi, point);
            }
            // A triangular infill can collapse whole rows of the control net to a point.
            // Integrate the actual oriented area with two Gauss nodes per axis per tile.
            // The derivatives returned by PatchDifferential are in tile coordinates.
            int cols = patch.Width / 2, rows = patch.Height / 2;
            for (int y = 0; y < rows * 2; y++)
            for (int x = 0; x < cols * 2; x++)
            {
                static float Node(int i) => i / 2 + ((i & 1) == 0 ? .21132487f : .78867513f);
                var (p, n) = DecorMaskFrame.PatchDifferential(patch, Node(x) / cols, Node(y) / rows);
                if (n.LengthSquared() < 1e-6f) continue;
                area += n.Length() * .25f;
                sum += n;
                int room = voxels.FindRoomIdNear(p + Vector3.Normalize(n) * (voxels.CellSize * .5f));
                if (room > 0) votes[room] = votes.GetValueOrDefault(room) + 1;
            }
            if (votes.Count == 0) continue;
            Vector3 normal = DecorKitGeometry.SafeNormalize(sum, Vector3.UnitX);
            runs.Add(new InterpretedSurfaceRun
            {
                Id = runs.Count + 1, TargetKey = $"patch:{patch.Id}",
                RoomId = votes.OrderByDescending(v => v.Value).ThenBy(v => v.Key).First().Key,
                Normal = normal, Class = ClassifyNormal(normal), Area = area,
                BoundsMin = lo, BoundsMax = hi, Height = hi.Z - lo.Z, SpanLength = (hi - lo).Length(),
                DominantMaterial = patch.Material, SourceFaces = [(0, patch.Id)],
            });
        }
    }

    private static int VoteFaceRoomId(Vector3[] verts, Vector3 centroid, Vector3 normal, VoxelGridData grid)
    {
        var votes = new Dictionary<int, int>();

        void Probe(Vector3 p)
        {
            Vector3 airPt = p + normal * (grid.CellSize * 0.5f);
            if (grid.WorldToLocal(airPt, out int lx, out int ly, out int lz))
            {
                int rid = grid.RoomId[grid.Index(lx, ly, lz)];
                if (rid > 0)
                {
                    votes[rid] = votes.TryGetValue(rid, out int c) ? c + 1 : 1;
                    return;
                }
            }
            // Fallback probe one full voxel out (for faces aligned on voxel boundaries).
            Vector3 airPt2 = p + normal * grid.CellSize;
            if (grid.WorldToLocal(airPt2, out int lx2, out int ly2, out int lz2))
            {
                int rid2 = grid.RoomId[grid.Index(lx2, ly2, lz2)];
                if (rid2 > 0)
                    votes[rid2] = votes.TryGetValue(rid2, out int c) ? c + 1 : 1;
            }
        }

        Probe(centroid);
        for (int i = 0; i < verts.Length; i++)
        {
            Probe(Vector3.Lerp(centroid, verts[i], 0.75f));
            Vector3 edgeMid = (verts[i] + verts[(i + 1) % verts.Length]) * 0.5f;
            Probe(Vector3.Lerp(centroid, edgeMid, 0.75f));
        }

        if (votes.Count == 0)
            return 0;

        int bestRoom = 0;
        int bestCount = -1;
        foreach ((int rid, int cnt) in votes)
        {
            if (cnt > bestCount || (cnt == bestCount && rid < bestRoom))
            {
                bestCount = cnt;
                bestRoom = rid;
            }
        }
        return bestRoom;
    }

    /// <summary>
    /// Finds the room of a face that is too close to other solids for the voxel grid to see the air in front of it: a stair
    /// riser, a ledge, the side of a sill. Walks from the exact front of the face through open air to the nearest known voxel.
    /// </summary>
    private static int VoteSmallFaceRoomId(Vector3[] verts, Vector3 centroid, Vector3 normal, VoxelGridData grid,
        List<SolidRecord> solids, ref Dictionary<(int, int, int), List<SolidRecord>>? index, ref AirCrawl? crawl)
    {
        const float Bin = 128;
        static int Cell(float v) => (int)MathF.Floor(v / Bin);
        if (index == null)
        {
            index = [];
            foreach (var s in solids)
            {
                if (s.Detached || s.IsGlass) continue;
                for (int x = Cell(s.BoundsMin.X); x <= Cell(s.BoundsMax.X); x++)
                for (int y = Cell(s.BoundsMin.Y); y <= Cell(s.BoundsMax.Y); y++)
                for (int z = Cell(s.BoundsMin.Z); z <= Cell(s.BoundsMax.Z); z++)
                {
                    if (!index.TryGetValue((x, y, z), out var list)) index[(x, y, z)] = list = [];
                    list.Add(s);
                }
            }
        }
        var bins = index;
        bool Open(Vector3 p)
        {
            foreach (var s in bins.GetValueOrDefault((Cell(p.X), Cell(p.Y), Cell(p.Z))) ?? [])
            {
                if (p.X < s.BoundsMin.X || p.Y < s.BoundsMin.Y || p.Z < s.BoundsMin.Z || p.X > s.BoundsMax.X || p.Y > s.BoundsMax.Y || p.Z > s.BoundsMax.Z) continue;
                bool inside = true;
                foreach (var f in s.Brush.Faces)
                    if (Vector3.Dot(f.Plane.Normal, p) > f.Plane.Dist) { inside = false; break; }
                if (inside) return false;
            }
            return true;
        }
        // Straight ahead first, then up over a tread, then down below a lip.
        ReadOnlySpan<(float Out, float Up)> steps = normal.Z > .7f || normal.Z < -.7f ? [(12, 0), (20, 0), (28, 0), (40, 0), (52, 0)]
            : [(12, 0), (20, 0), (12, 12), (20, 20), (12, 24), (28, 28), (12, -12), (20, -20)];
        var flat = normal with { Z = 0 };
        var votes = new Dictionary<int, int>();
        IEnumerable<Vector3> Samples()
        {
            yield return centroid;
            foreach (var v in verts) yield return Vector3.Lerp(centroid, v, .75f);
            // The side of a stringer or a kerb may show only as a row of slivers above the treads standing against it.
            for (int i = 0; votes.Count == 0 && i < verts.Length; i++)
            {
                Vector3 a = verts[i], b = verts[(i + 1) % verts.Length];
                var inward = DecorKitGeometry.SafeNormalize(Vector3.Cross(normal, b - a), Vector3.Zero);
                if (Vector3.Dot(inward, centroid - a) < 0) inward = -inward;
                int n = Math.Clamp((int)((b - a).Length() / 11), 1, 64);
                for (int k = 0; k < n; k++) yield return Vector3.Lerp(a, b, (k + .5f) / n) + inward * 1.5f;
            }
            // Most of a large floor may lie under other brushes, and a pit show a strip of it.
            for (int i = 2; votes.Count == 0 && i < verts.Length; i++)
            {
                Vector3 a = verts[i - 1] - verts[0], b = verts[i] - verts[0];
                int n = Math.Min(16, (int)(MathF.Max(a.Length(), b.Length()) / 48));
                for (int u = 0; u < n; u++)
                for (int v = 0; votes.Count == 0 && u + v < n; v++) yield return verts[0] + a * ((u + .4f) / n) + b * ((v + .4f) / n);
            }
        }
        foreach (var sample in Samples())
        {
            var start = sample + normal * 1.5f;
            if (!Open(start)) continue;
            foreach (var (ahead, up) in steps)
            {
                var q = up == 0 ? start + normal * ahead : start + flat * ahead + Vector3.UnitZ * up;
                if (!grid.WorldToLocal(q, out int x, out int y, out int z) || grid.RoomId[grid.Index(x, y, z)] is not (> 0 and var room)) continue;
                // Rise first and then go forward, as a foot does on a stair.
                var bend = up == 0 ? (start + q) * .5f : start + flat * 2 + Vector3.UnitZ * up;
                if (!Open(q) || !Open(bend) || !Open((start + bend) * .5f) || !Open((bend + q) * .5f)) continue;
                // The bottom of a pit may lie right under a deep grate.
                if (ahead > 28 && (!Open(start + normal * (ahead * .125f)) || !Open(start + normal * (ahead * .375f)) || !Open(start + normal * (ahead * .625f)) || !Open(start + normal * (ahead * .875f)))) continue;
                votes[room] = votes.GetValueOrDefault(room) + 1;
                break;
            }
            if (votes.Count > 0 || flat.LengthSquared() > .5f) continue;
            // The top of a kerb or a narrow ledge stands in the wall's own voxels: step off it sideways.
            for (int k = 0; k < 24; k++)
            {
                var (sin, cos) = MathF.SinCos(k % 8 * MathF.PI / 4);
                var bend = start + normal * 10;
                var q = bend + new Vector3(cos, sin, 0) * (12 + 10 * (k / 8));
                if (!grid.WorldToLocal(q, out int x, out int y, out int z) || grid.RoomId[grid.Index(x, y, z)] is not (> 0 and var room)
                    || !Open(q) || !Open(bend) || !Open((start + bend) * .5f) || !Open((bend + q) * .5f)) continue;
                votes[room] = 1;
                break;
            }
        }
        return votes.Count == 0 ? (crawl ??= new(grid, Open)).RoomOf(verts, centroid, normal) : votes.OrderByDescending(v => v.Value).ThenBy(v => v.Key).First().Key;
    }

    /// <summary>
    /// Finds the room of a face that looks across a shallow niche, under a lintel or along a slit, where the way out turns a corner:
    /// feels its way through the open air in short steps. Gives up after 48 units, so a face out in the void finds nothing.
    /// </summary>
    private sealed class AirCrawl(VoxelGridData grid, Func<Vector3, bool> open)
    {
        private const float Step = 8;
        private const int Reach = 6;

        // Points of a lattice over the map at even places and the ways between them at odd ones, shared by all faces.
        private readonly Dictionary<(int X, int Y, int Z), bool> _open = [];
        // The room found from a point, or 0 with the number of steps already searched around it in vain.
        private readonly Dictionary<(int X, int Y, int Z), (int Room, int Steps)> _known = [];

        private static Vector3 At((int X, int Y, int Z) p) => new Vector3(p.X, p.Y, p.Z) * (Step / 2) + new Vector3(Step / 2);

        private bool Open((int X, int Y, int Z) p)
        {
            if (!_open.TryGetValue(p, out bool air)) _open[p] = air = open(At(p));
            return air;
        }

        public int RoomOf(Vector3[] verts, Vector3 centroid, Vector3 normal)
        {
            for (int i = -1; i < verts.Length; i++)
            {
                var start = (i < 0 ? centroid : Vector3.Lerp(centroid, verts[i], .8f)) + normal * 3;
                if (!open(start)) continue;
                var low = (start - new Vector3(Step / 2)) / Step;
                for (int c = 0; c < 8; c++)
                {
                    var p = (2 * ((int)MathF.Floor(low.X) + (c & 1)), 2 * ((int)MathF.Floor(low.Y) + (c >> 1 & 1)), 2 * ((int)MathF.Floor(low.Z) + (c >> 2)));
                    if (Vector3.Dot(At(p) - start, normal) > -2.5f && Open(p) && open((At(p) + start) * .5f) && Search(p) is > 0 and var room) return room;
                }
            }
            return 0;
        }

        private int Search((int X, int Y, int Z) from)
        {
            if (_known.TryGetValue(from, out var known) && (known.Room > 0 || known.Steps >= Reach)) return known.Room;
            var seen = new Dictionary<(int X, int Y, int Z), int> { [from] = 0 };
            var queue = new Queue<(int X, int Y, int Z)>();
            queue.Enqueue(from);
            while (queue.TryDequeue(out var at))
            {
                int far = seen[at];
                int room = grid.WorldToLocal(At(at), out int x, out int y, out int z) ? grid.RoomId[grid.Index(x, y, z)] : 0;
                if (_known.TryGetValue(at, out var was))
                {
                    if (room <= 0) room = was.Room;
                    if (room <= 0 && was.Steps >= Reach - far) continue;
                }
                if (room > 0)
                {
                    _known[from] = (room, 0);
                    return room;
                }
                if (far == Reach) continue;
                foreach (var (dx, dy, dz) in Offsets6)
                {
                    var next = (at.X + 2 * dx, at.Y + 2 * dy, at.Z + 2 * dz);
                    if (!seen.ContainsKey(next) && Open((at.X + dx, at.Y + dy, at.Z + dz)) && Open(next))
                    {
                        seen[next] = far + 1;
                        queue.Enqueue(next);
                    }
                }
            }
            foreach (var (p, far) in seen)
                if (!_known.TryGetValue(p, out var was) || was.Room <= 0 && was.Steps < Reach - far) _known[p] = (0, Reach - far);
            return 0;
        }
    }

    internal static SurfaceClass ClassifyNormal(Vector3 n)
    {
        if (n.Z >= FlatFloorNormalZ)
            return SurfaceClass.Floor;
        if (n.Z >= MinWalkableNormalZ)
            return SurfaceClass.Slope;
        if (n.Z <= -MinWalkableNormalZ)
            return SurfaceClass.Ceiling;
        return SurfaceClass.Wall;
    }

    private static float ComputePolygonArea(Vector3[] verts)
    {
        if (verts.Length < 3)
            return 0f;
        Vector3 sum = Vector3.Zero;
        Vector3 p0 = verts[0];
        for (int i = 1; i + 1 < verts.Length; i++)
            sum += Vector3.Cross(verts[i] - p0, verts[i + 1] - p0);
        return sum.Length() * 0.5f;
    }

    private static void ComputePolyBounds(Vector3[] verts, out Vector3 lo, out Vector3 hi, out Vector3 centroid)
    {
        lo = verts[0];
        hi = verts[0];
        Vector3 sum = verts[0];
        for (int i = 1; i < verts.Length; i++)
        {
            lo = Vector3.Min(lo, verts[i]);
            hi = Vector3.Max(hi, verts[i]);
            sum += verts[i];
        }
        centroid = sum / verts.Length;
    }

    private static bool AabbOverlaps(Vector3 aMin, Vector3 aMax, Vector3 bMin, Vector3 bMax, float pad)
        => aMin.X - pad <= bMax.X && aMax.X + pad >= bMin.X
        && aMin.Y - pad <= bMax.Y && aMax.Y + pad >= bMin.Y
        && aMin.Z - pad <= bMax.Z && aMax.Z + pad >= bMin.Z;

    // =============================================================================================
    //  Stage 4 — Room Role Inference & Gameplay Entity Attachment
    // =============================================================================================

    private static List<InterpretedEntityAttachment> AttachGameplayEntities(
        VmapDocument doc,
        PlayableAirVoxelGrid voxels,
        List<InterpretedRoom> rooms,
        List<InterpretedSurfaceRun> surfaces)
    {
        var result = new List<InterpretedEntityAttachment>();
        if (doc.Entities.Count == 0)
            return result;

        // Precompute brush bounds for brush-entity gameplay volumes (trigger_push / trigger_teleport).
        var brushCenters = new Dictionary<int, Vector3>();
        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            if (VmapWinding.TryGetBounds(doc.Brushes[i], out Vector3 lo, out Vector3 hi))
                brushCenters[doc.Brushes[i].Id] = (lo + hi) * 0.5f;
        }

        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity e = doc.Entities[i];
            string cn = e.ClassName ?? string.Empty;
            if (cn.Length == 0
                || cn.Equals("worldspawn", StringComparison.OrdinalIgnoreCase)
                || cn.Equals("func_group", StringComparison.OrdinalIgnoreCase)
                || cn.Equals("info_null", StringComparison.OrdinalIgnoreCase)
                || cn.Equals("info_notnull", StringComparison.OrdinalIgnoreCase)
                // The light of a former decoration, which is left out like its brushes.
                || e.Fields.ContainsKey(FreezeDecorPieceOp.LightSourceField))
                continue;

            GameplayEntityKind kind = ClassifyEntityKind(cn, out float clearance);
            if (e.IsBrushEntity && kind is not (GameplayEntityKind.JumpPad or GameplayEntityKind.Teleporter))
                continue;

            Vector3 origin = e.Origin();
            if (e.IsBrushEntity && e.BrushIds.Count > 0)
            {
                Vector3 sum = Vector3.Zero;
                int n = 0;
                for (int b = 0; b < e.BrushIds.Count; b++)
                {
                    if (brushCenters.TryGetValue(e.BrushIds[b], out Vector3 c))
                    {
                        sum += c;
                        n++;
                    }
                }
                if (n > 0)
                    origin = sum / n;
            }

            int roomId = voxels.FindRoomIdNear(origin);
            if (roomId == 0 && rooms.Count > 0)
            {
                // Fallback to nearest room center.
                float bestD2 = float.MaxValue;
                for (int r = 0; r < rooms.Count; r++)
                {
                    float d2 = Vector3.DistanceSquared(origin, rooms[r].Center);
                    if (d2 < bestD2)
                    {
                        bestD2 = d2;
                        roomId = rooms[r].Id;
                    }
                }
            }

            int nearestFloor = 0;
            float bestFloorDist = float.MaxValue;
            float heightAboveFloor = 0f;
            int nearestWall = 0;
            float bestWallD2 = float.MaxValue;

            for (int s = 0; s < surfaces.Count; s++)
            {
                InterpretedSurfaceRun run = surfaces[s];
                if (roomId > 0 && run.RoomId != roomId)
                    continue;

                if (run.Class is SurfaceClass.Floor or SurfaceClass.Slope or SurfaceClass.Step)
                {
                    if (origin.X >= run.BoundsMin.X - 32f && origin.X <= run.BoundsMax.X + 32f
                        && origin.Y >= run.BoundsMin.Y - 32f && origin.Y <= run.BoundsMax.Y + 32f)
                    {
                        float dz = origin.Z - run.BoundsMax.Z;
                        if (dz >= -16f && MathF.Abs(dz) < bestFloorDist)
                        {
                            bestFloorDist = MathF.Abs(dz);
                            nearestFloor = run.Id;
                            heightAboveFloor = MathF.Max(0f, dz);
                        }
                    }
                }
                else if (run.Class == SurfaceClass.Wall)
                {
                    Vector3 clamped = Vector3.Clamp(origin, run.BoundsMin, run.BoundsMax);
                    float d2 = Vector3.DistanceSquared(origin, clamped);
                    if (d2 < bestWallD2)
                    {
                        bestWallD2 = d2;
                        nearestWall = run.Id;
                    }
                }
            }

            result.Add(new InterpretedEntityAttachment
            {
                EntityId = e.Id,
                ClassName = cn,
                Kind = kind,
                Origin = origin,
                RoomId = roomId,
                NearestFloorRunId = nearestFloor,
                NearestWallRunId = nearestWall,
                ClearanceRadius = clearance,
                HeightAboveFloor = heightAboveFloor,
            });
        }

        result.Sort(static (a, b) => a.EntityId.CompareTo(b.EntityId));
        return result;
    }

    internal static GameplayEntityKind ClassifyEntityKind(string className, out float clearanceRadius)
    {
        if (IsPlayerSpawn(className))
        {
            clearanceRadius = 48f;
            return GameplayEntityKind.Spawn;
        }
        if (className.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase))
        {
            clearanceRadius = 36f;
            return GameplayEntityKind.Weapon;
        }
        if (className.Contains("flag", StringComparison.OrdinalIgnoreCase))
        {
            clearanceRadius = 56f;
            return GameplayEntityKind.Flag;
        }
        if (className.StartsWith("item_", StringComparison.OrdinalIgnoreCase))
        {
            clearanceRadius = 36f;
            return GameplayEntityKind.Item;
        }
        if (className.Equals("trigger_push", StringComparison.OrdinalIgnoreCase))
        {
            clearanceRadius = 56f;
            return GameplayEntityKind.JumpPad;
        }
        if (className.Contains("teleport", StringComparison.OrdinalIgnoreCase))
        {
            clearanceRadius = 56f;
            return GameplayEntityKind.Teleporter;
        }
        if (className.Equals("light", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("light_", StringComparison.OrdinalIgnoreCase))
        {
            clearanceRadius = 24f;
            return GameplayEntityKind.Light;
        }
        clearanceRadius = 24f;
        return GameplayEntityKind.Other;
    }

    internal static bool IsPlayerSpawn(string? className)
    {
        if (string.IsNullOrEmpty(className))
            return false;
        return className.StartsWith("info_player_", StringComparison.OrdinalIgnoreCase)
            || className.Equals("team_ctf_redspawn", StringComparison.OrdinalIgnoreCase)
            || className.Equals("team_ctf_bluespawn", StringComparison.OrdinalIgnoreCase)
            || className.Equals("team_ctf_redplayer", StringComparison.OrdinalIgnoreCase)
            || className.Equals("team_ctf_blueplayer", StringComparison.OrdinalIgnoreCase);
    }

    private static void AssignRoomRolesAndNames(
        List<InterpretedRoom> rooms,
        List<InterpretedPortal> portals,
        List<InterpretedEntityAttachment> entities)
    {
        if (rooms.Count == 0)
            return;

        Vector3 mapCenter = Vector3.Zero;
        for (int i = 0; i < rooms.Count; i++)
            mapCenter += rooms[i].Center;
        mapCenter /= rooms.Count;

        var spawnCounts = new Dictionary<int, int>();
        for (int i = 0; i < entities.Count; i++)
            if (entities[i].Kind == GameplayEntityKind.Spawn && entities[i].RoomId > 0)
                spawnCounts[entities[i].RoomId] = spawnCounts.TryGetValue(entities[i].RoomId, out int c) ? c + 1 : 1;

        for (int i = 0; i < rooms.Count; i++)
        {
            InterpretedRoom r = rooms[i];
            float sx = r.Size.X;
            float sy = r.Size.Y;
            float minSpan = MathF.Min(sx, sy);
            float maxSpan = MathF.Max(sx, sy);
            float aspect = minSpan > 1f ? maxSpan / minSpan : 1f;
            int adj = r.AdjacentRoomIds.Count;
            bool hasSpawns = spawnCounts.TryGetValue(r.Id, out int sc) && sc > 0;

            RoomRole role;
            if (r.SkyExposureFraction >= 0.35f)
                role = RoomRole.Courtyard;
            else if (r.AverageHeight >= 256f && r.AverageHeight > maxSpan * 1.35f)
                role = RoomRole.Tower;
            else if (r.LiquidFraction >= 0.25f)
                role = RoomRole.Pit;
            else if (minSpan <= 192f && aspect >= 1.8f && adj >= 2)
                role = RoomRole.Corridor;
            else if (r.FootprintArea < 192f * 192f && adj <= 1 && !hasSpawns)
                role = RoomRole.Alcove;
            else if (hasSpawns && adj <= 1 && rooms.Count > 1 && r.FootprintArea < 384f * 384f)
                role = RoomRole.SpawnRoom;
            else if (r.FootprintArea >= 448f * 448f && adj >= 2)
                role = RoomRole.Arena;
            else
                role = RoomRole.Hall;

            r.Role = role;

            string roleLabel = role switch
            {
                RoomRole.Arena => "Arena",
                RoomRole.Hall => i == 0 ? "Main Hall" : "Hall",
                RoomRole.Corridor => "Corridor",
                RoomRole.Courtyard => "Courtyard",
                RoomRole.Alcove => "Alcove",
                RoomRole.Tower => "Tower",
                RoomRole.Pit => "Pit",
                RoomRole.SpawnRoom => "Spawn Room",
                _ => "Room",
            };

            if (rooms.Count == 1 || (i == 0 && role is RoomRole.Hall or RoomRole.Arena))
            {
                r.Name = $"Room {r.Id} — {roleLabel}";
            }
            else
            {
                string dir = CompassPrefix(r.Center - mapCenter);
                r.Name = string.IsNullOrEmpty(dir)
                    ? $"Room {r.Id} — {roleLabel}"
                    : $"Room {r.Id} — {dir} {roleLabel}";
            }
        }
    }

    private static string CompassPrefix(Vector3 delta)
    {
        if (delta.X * delta.X + delta.Y * delta.Y < 48f * 48f)
            return "Central";
        if (MathF.Abs(delta.Y) >= MathF.Abs(delta.X))
            return delta.Y >= 0f ? "North" : "South";
        return delta.X >= 0f ? "East" : "West";
    }

    // =============================================================================================
    //  Stage 5 — Architectural Feature Recognition
    // =============================================================================================

    private static List<InterpretedFeature> RecognizeFeatures(
        VmapDocument doc,
        List<SolidRecord> solids,
        IReadOnlyList<BlockSemanticRegion> blockRegions,
        VoxelGridData grid,
        PlayableAirVoxelGrid publicVoxels,
        List<InterpretedRoom> rooms,
        List<InterpretedPortal> portals,
        List<InterpretedSurfaceRun> surfaces,
        List<CandidateFace> candidateFaces,
        List<MapInterpretationQuestion> questions)
    {
        var rawFeatures = new List<InterpretedFeature>();
        var roomLookup = new Dictionary<int, InterpretedRoom>(rooms.Count);
        for (int i = 0; i < rooms.Count; i++)
            roomLookup[rooms[i].Id] = rooms[i];

        // 5a. Direct block-layer semantic features (Window, Lamp, Pillar, Stairs, Ramp, Arch).
        RecognizeBlockFeatures(doc.Blocks, blockRegions, publicVoxels, rawFeatures);

        // 5b. Brush/column Pillars (and ambiguous Pillar-vs-Cover questions).
        RecognizePillars(solids, grid, publicVoxels, roomLookup, rawFeatures, questions);

        // 5c. Brush Stairs & Ramps.
        RecognizeStairs(candidateFaces, surfaces, rawFeatures);
        RecognizeRamps(surfaces, rawFeatures);

        // 5d. Doorways from Room Portals + Windows from Glass Brushes & Exterior/Inter-Room Openings.
        RecognizeDoorwaysAndWindows(solids, grid, publicVoxels, roomLookup, portals, rawFeatures, questions);

        // 5e. Architectural Bays, Alcoves, & Ceiling Vaults.
        RecognizeBaysAlcovesAndVaults(rooms, surfaces, rawFeatures);

        // Deterministic sort & stable per-kind keys (feature:pillar:1, feature:doorway:1, ...).
        rawFeatures.Sort(static (a, b) =>
        {
            int c = a.Kind.CompareTo(b.Kind);
            if (c != 0) return c;
            c = a.RoomId.CompareTo(b.RoomId);
            if (c != 0) return c;
            c = a.BoundsMin.Z.CompareTo(b.BoundsMin.Z);
            if (c != 0) return c;
            c = a.BoundsMin.Y.CompareTo(b.BoundsMin.Y);
            if (c != 0) return c;
            return a.BoundsMin.X.CompareTo(b.BoundsMin.X);
        });

        var kindCounters = new Dictionary<InterpretedFeatureKind, int>();
        var numbered = new List<InterpretedFeature>(rawFeatures.Count);
        var keyRemap = new Dictionary<string, string>(StringComparer.Ordinal);

        for (int i = 0; i < rawFeatures.Count; i++)
        {
            InterpretedFeature f = rawFeatures[i];
            int kNum = kindCounters.TryGetValue(f.Kind, out int cur) ? cur + 1 : 1;
            kindCounters[f.Kind] = kNum;
            string stableKey = $"feature:{f.Kind.ToString().ToLowerInvariant()}:{kNum}";
            if (!string.IsNullOrEmpty(f.TargetKey))
                keyRemap[f.TargetKey] = stableKey;

            numbered.Add(new InterpretedFeature
            {
                Id = i + 1,
                TargetKey = stableKey,
                Kind = f.Kind,
                RoomId = f.RoomId,
                SecondaryRoomId = f.SecondaryRoomId,
                BoundsMin = f.BoundsMin,
                BoundsMax = f.BoundsMax,
                ClearMin = f.ClearMin,
                ClearMax = f.ClearMax,
                FacingNormal = f.FacingNormal,
                TangentRight = f.TangentRight,
                Width = f.Width,
                Height = f.Height,
                Depth = f.Depth,
                Confidence = f.Confidence,
                StepCount = f.StepCount,
                StepRise = f.StepRise,
                StepRun = f.StepRun,
                SlopeDegrees = f.SlopeDegrees,
                SourceBrushIds = f.SourceBrushIds,
                FromBlockLayer = f.FromBlockLayer,
            });
        }

        // Remap provisional feature question target keys to their final stable feature keys.
        for (int i = 0; i < questions.Count; i++)
        {
            MapInterpretationQuestion q = questions[i];
            if (keyRemap.TryGetValue(q.TargetKey, out string? mapped))
                questions[i] = q with { TargetKey = mapped };
        }

        return numbered;
    }

    private static void RecognizeBlockFeatures(
        VmapBlockLayer blocks,
        IReadOnlyList<BlockSemanticRegion> blockRegions,
        PlayableAirVoxelGrid publicVoxels,
        List<InterpretedFeature> features)
    {
        if (blocks.TotalBlockCount == 0)
            return;

        // 1. Semantic block regions: Windows & Lamps read directly without guesswork (backlog K7).
        for (int i = 0; i < blockRegions.Count; i++)
        {
            BlockSemanticRegion reg = blockRegions[i];
            if (reg.Meaning is BlockMeaning.Window or BlockMeaning.Glass)
            {
                int roomId = FindNearestRoomAroundBox(reg.WorldMin, reg.WorldMax, publicVoxels, out Vector3 facing);
                if (roomId <= 0)
                    continue;
                Vector3 sz = reg.Size;
                Vector3 right = ComputeHorizRight(facing);
                float width = MathF.Abs(right.X) > 0.5f ? sz.X : sz.Y;
                float depth = MathF.Abs(facing.X) > 0.5f ? sz.X : sz.Y;

                features.Add(new InterpretedFeature
                {
                    Kind = InterpretedFeatureKind.Window,
                    RoomId = roomId,
                    BoundsMin = reg.WorldMin,
                    BoundsMax = reg.WorldMax,
                    ClearMin = reg.WorldMin,
                    ClearMax = reg.WorldMax,
                    FacingNormal = facing,
                    TangentRight = right,
                    Width = width,
                    Height = sz.Z,
                    Depth = depth,
                    Confidence = 1f,
                    FromBlockLayer = true,
                });
            }
            else if (reg.Meaning == BlockMeaning.Lamp)
            {
                int roomId = FindNearestRoomAroundBox(reg.WorldMin, reg.WorldMax, publicVoxels, out Vector3 facing);
                if (roomId <= 0)
                    continue;
                Vector3 sz = reg.Size;
                features.Add(new InterpretedFeature
                {
                    Kind = InterpretedFeatureKind.LightFixture,
                    RoomId = roomId,
                    BoundsMin = reg.WorldMin,
                    BoundsMax = reg.WorldMax,
                    ClearMin = reg.WorldMin,
                    ClearMax = reg.WorldMax,
                    FacingNormal = facing,
                    TangentRight = ComputeHorizRight(facing),
                    Width = MathF.Max(sz.X, sz.Y),
                    Height = sz.Z,
                    Depth = MathF.Min(sz.X, sz.Y),
                    Confidence = 1f,
                    FromBlockLayer = true,
                });
            }
        }

        // 2. Explicit architectural block shapes (Pillar, Stairs, Ramp, Arch).
        int bs = blocks.BlockSize;
        var shapeCells = new Dictionary<BlockShape, List<(BlockCoord Coord, BlockCell Cell)>>();
        foreach (VmapBlockChunk chunk in blocks.Chunks.Values)
        {
            if (chunk.IsEmpty)
                continue;
            BlockCoord baseCoord = chunk.Coord.MinBlock;
            ReadOnlySpan<BlockCell> cells = chunk.Cells;
            for (int i = 0; i < cells.Length; i++)
            {
                BlockCell cell = cells[i];
                if (cell.IsEmpty || cell.Shape is BlockShape.Block or BlockShape.Slab)
                    continue;
                VmapBlockChunk.FromLinearIndex(i, out int lx, out int ly, out int lz);
                var coord = new BlockCoord(baseCoord.X + lx, baseCoord.Y + ly, baseCoord.Z + lz);
                if (!shapeCells.TryGetValue(cell.Shape, out List<(BlockCoord, BlockCell)>? list))
                {
                    list = new List<(BlockCoord, BlockCell)>();
                    shapeCells[cell.Shape] = list;
                }
                list.Add((coord, cell));
            }
        }

        foreach ((BlockShape shape, List<(BlockCoord Coord, BlockCell Cell)> list) in shapeCells.OrderBy(kv => kv.Key))
        {
            list.Sort(static (a, b) => a.Coord.CompareTo(b.Coord));
            var map = new Dictionary<BlockCoord, BlockCell>(list.Count);
            for (int i = 0; i < list.Count; i++)
                map[list[i].Coord] = list[i].Cell;

            var visited = new HashSet<BlockCoord>();
            var q = new Queue<BlockCoord>();
            for (int i = 0; i < list.Count; i++)
            {
                BlockCoord seed = list[i].Coord;
                if (!visited.Add(seed))
                    continue;

                byte rot = map[seed].NormalizedRotation;
                BlockCoord gMin = seed, gMax = seed;
                int count = 0;
                q.Clear();
                q.Enqueue(seed);
                while (q.Count > 0)
                {
                    BlockCoord cur = q.Dequeue();
                    count++;
                    gMin = BlockCoord.Min(gMin, cur);
                    gMax = BlockCoord.Max(gMax, cur);

                    // Group 6-connected (plus diagonal climb for stairs/ramps!) of same shape & rotation.
                    for (int dz = -1; dz <= 1; dz++)
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0 && dz == 0)
                            continue;
                        if (shape is BlockShape.Pillar or BlockShape.Arch && Math.Abs(dx) + Math.Abs(dy) + Math.Abs(dz) > 1)
                            continue;
                        if (Math.Abs(dx) + Math.Abs(dy) > 1)
                            continue;
                        var nxt = new BlockCoord(cur.X + dx, cur.Y + dy, cur.Z + dz);
                        if (visited.Contains(nxt) || !map.TryGetValue(nxt, out BlockCell nc))
                            continue;
                        if (shape != BlockShape.Pillar && nc.NormalizedRotation != rot)
                            continue;
                        visited.Add(nxt);
                        q.Enqueue(nxt);
                    }
                }

                Vector3 wMin = new(gMin.X * (float)bs, gMin.Y * (float)bs, gMin.Z * (float)bs);
                Vector3 wMax = new((gMax.X + 1) * (float)bs, (gMax.Y + 1) * (float)bs, (gMax.Z + 1) * (float)bs);
                Vector3 sz = wMax - wMin;
                int roomId = FindNearestRoomAroundBox(wMin, wMax, publicVoxels, out _);
                if (roomId <= 0)
                    continue;

                Vector3 facing = RotationToDir(rot);
                Vector3 right = ComputeHorizRight(facing);
                float width = MathF.Abs(right.X) > 0.5f ? sz.X : sz.Y;
                float depth = MathF.Abs(facing.X) > 0.5f ? sz.X : sz.Y;

                switch (shape)
                {
                    case BlockShape.Pillar:
                        features.Add(new InterpretedFeature
                        {
                            Kind = InterpretedFeatureKind.Pillar,
                            RoomId = roomId,
                            BoundsMin = wMin,
                            BoundsMax = wMax,
                            ClearMin = wMin,
                            ClearMax = wMax,
                            FacingNormal = Vector3.UnitY,
                            TangentRight = Vector3.UnitX,
                            Width = sz.X,
                            Height = sz.Z,
                            Depth = sz.Y,
                            Confidence = 1f,
                            FromBlockLayer = true,
                        });
                        break;

                    case BlockShape.Stairs:
                        int climbSteps = Math.Max(1, gMax.Z - gMin.Z + 1) * 4;
                        features.Add(new InterpretedFeature
                        {
                            Kind = InterpretedFeatureKind.Stairs,
                            RoomId = roomId,
                            BoundsMin = wMin,
                            BoundsMax = wMax,
                            ClearMin = wMin,
                            ClearMax = wMax,
                            FacingNormal = facing,
                            TangentRight = right,
                            Width = width,
                            Height = sz.Z,
                            Depth = depth,
                            Confidence = 1f,
                            StepCount = climbSteps,
                            StepRise = bs / 4f,
                            StepRun = bs / 4f,
                            FromBlockLayer = true,
                        });
                        break;

                    case BlockShape.Ramp:
                        features.Add(new InterpretedFeature
                        {
                            Kind = InterpretedFeatureKind.Ramp,
                            RoomId = roomId,
                            BoundsMin = wMin,
                            BoundsMax = wMax,
                            ClearMin = wMin,
                            ClearMax = wMax,
                            FacingNormal = facing,
                            TangentRight = right,
                            Width = width,
                            Height = sz.Z,
                            Depth = depth,
                            Confidence = 1f,
                            SlopeDegrees = 45f,
                            FromBlockLayer = true,
                        });
                        break;

                    case BlockShape.Arch:
                        features.Add(new InterpretedFeature
                        {
                            Kind = InterpretedFeatureKind.Doorway,
                            RoomId = roomId,
                            BoundsMin = wMin,
                            BoundsMax = wMax,
                            ClearMin = wMin,
                            ClearMax = wMax,
                            FacingNormal = facing,
                            TangentRight = right,
                            Width = width,
                            Height = sz.Z,
                            Depth = depth,
                            Confidence = 0.95f,
                            FromBlockLayer = true,
                        });
                        break;
                }
            }
        }
    }

    // A diagonal wall slice can have the same world bounds as a square column. Fit the
    // wrap in the frame of the broadest vertical face and verify all eight corners.
    private static bool TryColumnFrame(SolidRecord solid, Vector3 center, out Vector3 right,
        out Vector3 forward, out float width, out float depth)
    {
        right = forward = default;
        width = depth = 0;
        float largest = 0;
        for (int i = 0; i < solid.Windings.Length; i++)
        {
            Vector3 n = solid.Brush.Faces[i].Plane.Normal;
            if (MathF.Abs(n.Z) > 0.001f || solid.Windings[i].Length < 3) continue;
            float area = ComputePolygonArea(solid.Windings[i]);
            if (area <= largest) continue;
            largest = area;
            forward = Vector3.Normalize(n with { Z = 0 });
        }
        if (largest <= 0) return false;
        // Keep X as the width axis on unrotated boxes, irrespective of face order.
        if (MathF.Abs(forward.X) > MathF.Abs(forward.Y))
            forward = Vector3.Cross(Vector3.UnitZ, forward);
        if (forward.Y < 0) forward = -forward;
        right = Vector3.Cross(forward, Vector3.UnitZ);
        foreach (Vector3[] winding in solid.Windings)
        foreach (Vector3 vertex in winding)
        {
            width = MathF.Max(width, 2 * MathF.Abs(Vector3.Dot(vertex - center, right)));
            depth = MathF.Max(depth, 2 * MathF.Abs(Vector3.Dot(vertex - center, forward)));
        }
        // The box corner farthest along each outward plane normal has this signed
        // distance. Reject tapered posts and chamfers wider than the contact tolerance.
        foreach (var face in solid.Brush.Faces)
        {
            Vector3 n = face.Plane.Normal;
            float reach = MathF.Abs(Vector3.Dot(n, right)) * width
                + MathF.Abs(Vector3.Dot(n, forward)) * depth + MathF.Abs(n.Z) * solid.Size.Z;
            if (face.Plane.Distance(center) + reach * 0.5f > 0.75f) return false;
        }
        return true;
    }

    private static void RecognizePillars(
        List<SolidRecord> solids,
        VoxelGridData grid,
        PlayableAirVoxelGrid publicVoxels,
        Dictionary<int, InterpretedRoom> roomLookup,
        List<InterpretedFeature> features,
        List<MapInterpretationQuestion> questions)
    {
        for (int i = 0; i < solids.Count; i++)
        {
            SolidRecord s = solids[i];
            if (s.IsSky || s.IsGlass || s.Detached)
                continue;

            Vector3 sz = s.Size;
            if (sz.Z < 40f || sz.X > 182f || sz.Y > 182f) continue;
            Vector3 center = (s.BoundsMin + s.BoundsMax) * 0.5f;
            if (!TryColumnFrame(s, center, out var right, out var forward, out float width, out float depth))
                continue;
            float minH = MathF.Min(width, depth), maxH = MathF.Max(width, depth);
            if (minH < 12f || maxH > 128f || maxH / minH > 2.5f)
                continue;

            // Skip if already covered by an explicit BlockShape.Pillar feature.
            if (HasNearbyFeature(features, InterpretedFeatureKind.Pillar, center, 24f))
                continue;

            // Probe the actual four sides, including rotated columns.
            Vector3 across = right * (width * 0.5f + 12f);
            Vector3 along = forward * (depth * 0.5f + 12f);
            Vector3[] sideProbes =
            {
                center + across, center - across, center + along, center - along,
            };

            int airSides = 0;
            var roomVotes = new Dictionary<int, int>();
            for (int side = 0; side < 4; side++)
            {
                int rid = publicVoxels.FindRoomIdNear(sideProbes[side]);
                if (rid > 0)
                {
                    airSides++;
                    roomVotes[rid] = roomVotes.TryGetValue(rid, out int c) ? c + 1 : 1;
                }
            }

            if (airSides < 3 || roomVotes.Count == 0)
                continue;

            int roomId = roomVotes.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
            roomLookup.TryGetValue(roomId, out InterpretedRoom? room);
            bool reachesCeiling = room is not null && (room.CeilingZ - s.BoundsMax.Z <= 48f);
            bool tallEnough = sz.Z >= 80f && (sz.Z >= maxH * 1.1f || reachesCeiling);

            string tempKey = $"__pillar_probe:{i}";
            float confidence = tallEnough ? (airSides == 4 ? 0.95f : 0.85f) : 0.50f;
            features.Add(new InterpretedFeature
            {
                TargetKey = tempKey,
                Kind = InterpretedFeatureKind.Pillar,
                RoomId = roomId,
                BoundsMin = s.BoundsMin,
                BoundsMax = s.BoundsMax,
                ClearMin = s.BoundsMin,
                ClearMax = s.BoundsMax,
                FacingNormal = forward,
                TangentRight = right,
                Width = width,
                Height = sz.Z,
                Depth = depth,
                Confidence = confidence,
                SourceBrushIds = s.FromBlockLayer ? Array.Empty<int>() : new[] { s.BrushId },
                FromBlockLayer = s.FromBlockLayer,
            });

            if (!tallEnough)
            {
                questions.Add(new MapInterpretationQuestion(
                    Id: $"q:pillar:{roomId}:{i}",
                    TargetKey: tempKey,
                    Prompt: $"Room {roomId} — Is this freestanding block ({width:0}×{depth:0}×{sz.Z:0}u) a Pillar or Cover?",
                    WorldPos: center,
                    FocusTargetPos: center + DefaultFocusOffset,
                    Confidence: confidence,
                    CorrectionOptions: new[]
                    {
                        new MapCorrectionOption("Pillar", OverrideClass: nameof(InterpretedFeatureKind.Pillar)),
                        new MapCorrectionOption("Cover / Crate", OverrideClass: nameof(InterpretedFeatureKind.Cover)),
                        new MapCorrectionOption("Leave alone", Ignore: true),
                    }));
            }
        }
    }

    private static void RecognizeStairs(
        List<CandidateFace> candidateFaces,
        List<InterpretedSurfaceRun> surfaces,
        List<InterpretedFeature> features)
    {
        // Collect narrow horizontal upward faces (potential step treads) not already covered by block stairs.
        var treads = new List<CandidateFace>();
        for (int i = 0; i < candidateFaces.Count; i++)
        {
            CandidateFace cf = candidateFaces[i];
            if (cf.Class != SurfaceClass.Floor)
                continue;
            Vector3 sz = cf.BoundsMax - cf.BoundsMin;
            float minSpan = MathF.Min(sz.X, sz.Y);
            float maxSpan = MathF.Max(sz.X, sz.Y);
            if (minSpan < 6f || minSpan > 56f || maxSpan < 24f)
                continue;
            Vector3 center = (cf.BoundsMin + cf.BoundsMax) * 0.5f;
            if (HasNearbyFeature(features, InterpretedFeatureKind.Stairs, center, 24f))
                continue;
            treads.Add(cf);
        }

        if (treads.Count < 2)
            return;

        // Build adjacency among consecutive step treads along X or Y with riser 4..31u.
        int n = treads.Count;
        var parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Find(int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }

        for (int i = 0; i < n; i++)
        {
            CandidateFace a = treads[i];
            float az = a.BoundsMax.Z;
            for (int j = i + 1; j < n; j++)
            {
                CandidateFace b = treads[j];
                if (a.RoomId != b.RoomId)
                    continue;
                float dz = MathF.Abs(b.BoundsMax.Z - az);
                if (dz < 4f || dz > MaxStepHeight + 0.5f)
                    continue;

                // Adjacent along X with overlapping Y, OR adjacent along Y with overlapping X.
                bool touchX = TouchAxis(a.BoundsMin.X, a.BoundsMax.X, b.BoundsMin.X, b.BoundsMax.X, 6f)
                    && OverlapRatio(a.BoundsMin.Y, a.BoundsMax.Y, b.BoundsMin.Y, b.BoundsMax.Y) >= 0.5f;
                bool touchY = TouchAxis(a.BoundsMin.Y, a.BoundsMax.Y, b.BoundsMin.Y, b.BoundsMax.Y, 6f)
                    && OverlapRatio(a.BoundsMin.X, a.BoundsMax.X, b.BoundsMin.X, b.BoundsMax.X) >= 0.5f;

                if (touchX || touchY)
                {
                    int ra = Find(i), rb = Find(j);
                    if (ra != rb) parent[rb] = ra;
                }
            }
        }

        var clusters = new Dictionary<int, List<CandidateFace>>();
        for (int i = 0; i < n; i++)
        {
            int r = Find(i);
            if (!clusters.TryGetValue(r, out List<CandidateFace>? list))
            {
                list = new List<CandidateFace>();
                clusters[r] = list;
            }
            list.Add(treads[i]);
        }

        var stepBrushFaces = new HashSet<(int BrushId, int FaceIndex)>();

        foreach (List<CandidateFace> cluster in clusters.Values)
        {
            // Require >= 2 distinct elevation tiers.
            cluster.Sort(static (a, b) => a.BoundsMax.Z.CompareTo(b.BoundsMax.Z));
            int distinctLevels = 1;
            float riseSum = 0f;
            float prevZ = cluster[0].BoundsMax.Z;
            for (int i = 1; i < cluster.Count; i++)
            {
                float dz = cluster[i].BoundsMax.Z - prevZ;
                if (dz >= 3.5f)
                {
                    distinctLevels++;
                    riseSum += dz;
                    prevZ = cluster[i].BoundsMax.Z;
                }
            }
            if (distinctLevels < 2)
                continue;

            Vector3 lo = cluster[0].BoundsMin;
            Vector3 hi = cluster[0].BoundsMax;
            var brushIds = new SortedSet<int>();
            for (int i = 0; i < cluster.Count; i++)
            {
                lo = Vector3.Min(lo, cluster[i].BoundsMin);
                hi = Vector3.Max(hi, cluster[i].BoundsMax);
                if (!cluster[i].FromBlockLayer)
                    brushIds.Add(cluster[i].BrushId);
                stepBrushFaces.Add((cluster[i].BrushId, cluster[i].FaceIndex));
            }

            Vector3 lowCenter = (cluster[0].BoundsMin + cluster[0].BoundsMax) * 0.5f;
            Vector3 highCenter = (cluster[^1].BoundsMin + cluster[^1].BoundsMax) * 0.5f;
            Vector3 climbDir = new(highCenter.X - lowCenter.X, highCenter.Y - lowCenter.Y, 0f);
            Vector3 facing = climbDir.LengthSquared() > 1e-4f
                ? SnapCardinalHorizontal(climbDir)
                : Vector3.UnitX;
            Vector3 right = ComputeHorizRight(facing);
            Vector3 sz = hi - lo;
            float width = MathF.Abs(right.X) > 0.5f ? sz.X : sz.Y;
            float depth = MathF.Abs(facing.X) > 0.5f ? sz.X : sz.Y;
            float avgRise = riseSum / (distinctLevels - 1);
            float avgRun = depth / distinctLevels;

            features.Add(new InterpretedFeature
            {
                Kind = InterpretedFeatureKind.Stairs,
                RoomId = cluster[0].RoomId,
                BoundsMin = lo,
                BoundsMax = hi,
                ClearMin = lo,
                ClearMax = hi,
                FacingNormal = facing,
                TangentRight = right,
                Width = width,
                Height = MathF.Max(sz.Z, avgRise * distinctLevels),
                Depth = depth,
                Confidence = distinctLevels >= 3 ? 0.95f : 0.85f,
                StepCount = distinctLevels,
                StepRise = avgRise,
                StepRun = avgRun,
                SourceBrushIds = brushIds.ToArray(),
                FromBlockLayer = cluster[0].FromBlockLayer,
            });
        }

        // Re-tag surface runs belonging to recognised stairs as SurfaceClass.Step.
        if (stepBrushFaces.Count > 0)
        {
            for (int i = 0; i < surfaces.Count; i++)
            {
                InterpretedSurfaceRun run = surfaces[i];
                if (run.Class != SurfaceClass.Floor || run.SourceFaces.Count == 0)
                    continue;
                bool allSteps = true;
                for (int f = 0; f < run.SourceFaces.Count; f++)
                {
                    if (!stepBrushFaces.Contains(run.SourceFaces[f]))
                    {
                        allSteps = false;
                        break;
                    }
                }
                if (allSteps)
                    run.Class = SurfaceClass.Step;
            }
        }
    }

    private static void RecognizeRamps(
        List<InterpretedSurfaceRun> surfaces,
        List<InterpretedFeature> features)
    {
        for (int i = 0; i < surfaces.Count; i++)
        {
            InterpretedSurfaceRun run = surfaces[i];
            if (run.Class != SurfaceClass.Slope)
                continue;
            if (HasNearbyFeature(features, InterpretedFeatureKind.Ramp, run.Center, 32f))
                continue;

            Vector3 sz = run.BoundsMax - run.BoundsMin;
            float minHoriz = MathF.Min(sz.X, sz.Y);
            float maxHoriz = MathF.Max(sz.X, sz.Y);
            if (minHoriz < 16f || maxHoriz < 24f)
                continue;

            float slopeDeg = MathF.Acos(Math.Clamp(run.Normal.Z, -1f, 1f)) * (180f / MathF.PI);
            if (slopeDeg < 4.5f || slopeDeg > 46f)
                continue;

            // Uphill horizontal direction is opposite the slope normal's horizontal projection.
            Vector3 horiz = new(-run.Normal.X, -run.Normal.Y, 0f);
            Vector3 facing = horiz.LengthSquared() > 1e-5f ? Vector3.Normalize(horiz) : Vector3.UnitX;
            Vector3 right = ComputeHorizRight(facing);
            float width = MathF.Abs(right.X) > 0.5f ? sz.X : sz.Y;
            float depth = MathF.Abs(facing.X) > 0.5f ? sz.X : sz.Y;

            features.Add(new InterpretedFeature
            {
                Kind = InterpretedFeatureKind.Ramp,
                RoomId = run.RoomId,
                BoundsMin = run.BoundsMin,
                BoundsMax = run.BoundsMax,
                ClearMin = run.BoundsMin,
                ClearMax = run.BoundsMax,
                FacingNormal = facing,
                TangentRight = right,
                Width = width,
                Height = sz.Z,
                Depth = depth,
                Confidence = 0.95f,
                SlopeDegrees = slopeDeg,
                SourceBrushIds = run.SourceBrushIds,
                FromBlockLayer = run.FromBlockLayer,
            });
        }
    }

    private static void RecognizeDoorwaysAndWindows(
        List<SolidRecord> solids,
        VoxelGridData grid,
        PlayableAirVoxelGrid publicVoxels,
        Dictionary<int, InterpretedRoom> roomLookup,
        List<InterpretedPortal> portals,
        List<InterpretedFeature> features,
        List<MapInterpretationQuestion> questions)
    {
        // 1. Inter-room portals -> Doorways (walkable) or Interior Windows (raised sill >= 24u).
        for (int i = 0; i < portals.Count; i++)
        {
            InterpretedPortal p = portals[i];
            roomLookup.TryGetValue(p.RoomA, out InterpretedRoom? roomA);
            roomLookup.TryGetValue(p.RoomB, out InterpretedRoom? roomB);
            float floorRef = MathF.Min(roomA?.FloorZ ?? p.ClearMin.Z, roomB?.FloorZ ?? p.ClearMin.Z);
            float sillHeight = p.ClearMin.Z - floorRef;
            Vector3 right = ComputeHorizRight(p.Normal);
            Vector3 sz = p.ClearMax - p.ClearMin;
            float depth = MathF.Abs(p.Normal.X) >= MathF.Abs(p.Normal.Y) ? sz.X : sz.Y;

            if (p.IsWalkable && p.Width >= 32f && p.Width <= 288f && p.Height >= 64f && sillHeight < 24f)
            {
                if (!HasNearbyFeature(features, InterpretedFeatureKind.Doorway, p.Center, 36f))
                {
                    features.Add(new InterpretedFeature
                    {
                        Kind = InterpretedFeatureKind.Doorway,
                        RoomId = p.RoomA,
                        SecondaryRoomId = p.RoomB,
                        BoundsMin = p.ClearMin,
                        BoundsMax = p.ClearMax,
                        ClearMin = p.ClearMin,
                        ClearMax = p.ClearMax,
                        FacingNormal = p.Normal,
                        TangentRight = right,
                        Width = p.Width,
                        Height = p.Height,
                        Depth = depth,
                        Confidence = 0.95f,
                    });
                }
            }
            else if (sillHeight >= 24f && p.Width >= 24f && p.Height >= 24f)
            {
                bool ambiguous = sillHeight <= 40f && p.Width >= 32f && p.Height >= 64f;
                string tempKey = $"__portal_opening:{p.Id}";
                float conf = ambiguous ? 0.55f : 0.90f;

                features.Add(new InterpretedFeature
                {
                    TargetKey = tempKey,
                    Kind = InterpretedFeatureKind.Window,
                    RoomId = p.RoomA,
                    SecondaryRoomId = p.RoomB,
                    BoundsMin = p.ClearMin,
                    BoundsMax = p.ClearMax,
                    ClearMin = p.ClearMin,
                    ClearMax = p.ClearMax,
                    FacingNormal = p.Normal,
                    TangentRight = right,
                    Width = p.Width,
                    Height = p.Height,
                    Depth = depth,
                    Confidence = conf,
                });

                if (ambiguous)
                {
                    questions.Add(new MapInterpretationQuestion(
                        Id: $"q:opening:portal:{p.Id}",
                        TargetKey: tempKey,
                        Prompt: $"Room {p.RoomA} — Is this narrow opening ({p.Width:0}×{p.Height:0}u, sill {sillHeight:0}u) a Doorway or a Window?",
                        WorldPos: p.Center,
                        FocusTargetPos: p.Center - p.Normal * 144f + new Vector3(0f, 0f, 32f),
                        Confidence: conf,
                        CorrectionOptions: new[]
                        {
                            new MapCorrectionOption("Window", OverrideClass: nameof(InterpretedFeatureKind.Window)),
                            new MapCorrectionOption("Doorway", OverrideClass: nameof(InterpretedFeatureKind.Doorway)),
                            new MapCorrectionOption("Leave alone", Ignore: true),
                        }));
                }
            }
        }

        // 2. Glass brushes -> Windows (confidence 0.95).
        for (int i = 0; i < solids.Count; i++)
        {
            SolidRecord s = solids[i];
            // Compilers use the translucent content flag on grates, light strips and
            // decals too. They transmit light, but only actual glazing gets a frame.
            if (!s.IsGlass || s.Detached || (!s.FromBlockLayer
                && !s.Brush.Faces.Any(f => (f.SurfaceFlags & SurfaceNoDraw) == 0
                    && IsGlassMaterial(f.Material) && MathF.Abs(f.Plane.Normal.Z) < 0.25f)))
                continue;
            Vector3 center = (s.BoundsMin + s.BoundsMax) * 0.5f;
            if (HasNearbyFeature(features, InterpretedFeatureKind.Window, center, 24f))
                continue;

            int roomId = FindNearestRoomAroundBox(s.BoundsMin, s.BoundsMax, publicVoxels, out Vector3 facing);
            if (roomId <= 0)
                continue;

            Vector3 sz = s.Size;
            Vector3 right = ComputeHorizRight(facing);
            float width = MathF.Abs(right.X) > 0.5f ? sz.X : sz.Y;
            float depth = MathF.Abs(facing.X) > 0.5f ? sz.X : sz.Y;

            features.Add(new InterpretedFeature
            {
                Kind = InterpretedFeatureKind.Window,
                RoomId = roomId,
                BoundsMin = s.BoundsMin,
                BoundsMax = s.BoundsMax,
                ClearMin = s.BoundsMin,
                ClearMax = s.BoundsMax,
                FacingNormal = facing,
                TangentRight = right,
                Width = width,
                Height = sz.Z,
                Depth = depth,
                Confidence = 0.95f,
                SourceBrushIds = s.FromBlockLayer ? Array.Empty<int>() : new[] { s.BrushId },
                FromBlockLayer = s.FromBlockLayer,
            });
        }

        // 3. Unglazed exterior wall openings (playable air bordering exterior non-playable air in a wall plane).
        RecognizeExteriorWallOpenings(grid, roomLookup, features, questions);
    }

    private static void RecognizeExteriorWallOpenings(
        VoxelGridData grid,
        Dictionary<int, InterpretedRoom> roomLookup,
        List<InterpretedFeature> features,
        List<MapInterpretationQuestion> questions)
    {
        // For each horizontal direction d in {+X, -X, +Y, -Y}, collect playable air voxels whose neighbor
        // in direction d is exterior non-playable air (OccAir && !Playable) AND that sit under a solid header
        // (i.e. inside a wall cut-out rather than an open courtyard edge!).
        for (int dirIdx = 0; dirIdx < 4; dirIdx++)
        {
            (int dx, int dy) = Offsets4Horiz[dirIdx];
            var boundaryVoxels = new List<int>();
            var boundarySet = new HashSet<int>();

            for (int i = 0; i < grid.PlayableIndices.Count; i++)
            {
                int idx = grid.PlayableIndices[i];
                grid.FromIndex(idx, out int lx, out int ly, out int lz);
                int nx2 = lx + dx;
                int ny2 = ly + dy;
                if (!grid.InBounds(nx2, ny2, lz))
                    continue;
                int nIdx = grid.Index(nx2, ny2, lz);
                if (grid.Playable[nIdx] || grid.Occ[nIdx] != OccAir)
                    continue;

                // Must be framed by solid wall above (header/lintel) so open courtyard tops don't trigger!
                bool hasHeader = false;
                for (int z = lz + 1; z < grid.Nz; z++)
                {
                    if (grid.Occ[grid.Index(lx, ly, z)] == OccSolid)
                    {
                        hasHeader = true;
                        break;
                    }
                }
                if (!hasHeader)
                    continue;

                boundaryVoxels.Add(idx);
                boundarySet.Add(idx);
            }

            if (boundaryVoxels.Count == 0)
                continue;

            var visited = new HashSet<int>();
            var q = new Queue<int>();
            Vector3 outNormal = new(dx, dy, 0f);
            Vector3 inNormal = -outNormal;

            for (int i = 0; i < boundaryVoxels.Count; i++)
            {
                int seed = boundaryVoxels[i];
                if (!visited.Add(seed))
                    continue;

                Vector3 cMin = new(float.MaxValue);
                Vector3 cMax = new(float.MinValue);
                int roomId = grid.RoomId[seed];
                int voxelCount = 0;

                q.Clear();
                q.Enqueue(seed);
                while (q.Count > 0)
                {
                    int cur = q.Dequeue();
                    voxelCount++;
                    grid.FromIndex(cur, out int lx, out int ly, out int lz);
                    var bMin = new Vector3((grid.MinX + lx) * grid.CellSize, (grid.MinY + ly) * grid.CellSize, (grid.MinZ + lz) * grid.CellSize);
                    cMin = Vector3.Min(cMin, bMin);
                    cMax = Vector3.Max(cMax, bMin + new Vector3(grid.CellSize));

                    for (int d = 0; d < Offsets6.Length; d++)
                    {
                        int x2 = lx + Offsets6[d].Dx;
                        int y2 = ly + Offsets6[d].Dy;
                        int z2 = lz + Offsets6[d].Dz;
                        if (!grid.InBounds(x2, y2, z2))
                            continue;
                        int nIdx = grid.Index(x2, y2, z2);
                        if (boundarySet.Contains(nIdx) && visited.Add(nIdx))
                            q.Enqueue(nIdx);
                    }
                }

                if (voxelCount < 2 || roomId <= 0)
                    continue;

                Vector3 sz = cMax - cMin;
                float width = dx != 0 ? sz.Y : sz.X;
                float height = sz.Z;
                float depth = dx != 0 ? sz.X : sz.Y;
                if (width < 24f || height < 24f)
                    continue;

                Vector3 center = (cMin + cMax) * 0.5f;
                if (HasNearbyFeature(features, InterpretedFeatureKind.Window, center, 32f)
                    || HasNearbyFeature(features, InterpretedFeatureKind.Doorway, center, 32f))
                    continue;

                roomLookup.TryGetValue(roomId, out InterpretedRoom? room);
                float sillHeight = cMin.Z - (room?.FloorZ ?? cMin.Z);
                Vector3 right = ComputeHorizRight(inNormal);

                if (sillHeight >= 24f)
                {
                    bool ambiguous = sillHeight <= 36f && width >= 32f && height >= 64f;
                    string tempKey = $"__ext_opening:{dirIdx}:{seed}";
                    float conf = ambiguous ? 0.55f : 0.88f;

                    features.Add(new InterpretedFeature
                    {
                        TargetKey = tempKey,
                        Kind = InterpretedFeatureKind.Window,
                        RoomId = roomId,
                        BoundsMin = cMin,
                        BoundsMax = cMax,
                        ClearMin = cMin,
                        ClearMax = cMax,
                        FacingNormal = inNormal,
                        TangentRight = right,
                        Width = width,
                        Height = height,
                        Depth = depth,
                        Confidence = conf,
                    });

                    if (ambiguous)
                    {
                        questions.Add(new MapInterpretationQuestion(
                            Id: $"q:opening:ext:{dirIdx}:{seed}",
                            TargetKey: tempKey,
                            Prompt: $"Room {roomId} — Is this wall opening ({width:0}×{height:0}u, sill {sillHeight:0}u) a Window or a Doorway?",
                            WorldPos: center,
                            FocusTargetPos: center + inNormal * 144f + new Vector3(0f, 0f, 24f),
                            Confidence: conf,
                            CorrectionOptions: new[]
                            {
                                new MapCorrectionOption("Window", OverrideClass: nameof(InterpretedFeatureKind.Window)),
                                new MapCorrectionOption("Doorway", OverrideClass: nameof(InterpretedFeatureKind.Doorway)),
                                new MapCorrectionOption("Leave alone", Ignore: true),
                            }));
                    }
                }
                else if (width >= 32f && width <= 256f && height >= 64f)
                {
                    features.Add(new InterpretedFeature
                    {
                        Kind = InterpretedFeatureKind.Doorway,
                        RoomId = roomId,
                        BoundsMin = cMin,
                        BoundsMax = cMax,
                        ClearMin = cMin,
                        ClearMax = cMax,
                        FacingNormal = inNormal,
                        TangentRight = right,
                        Width = width,
                        Height = height,
                        Depth = depth,
                        Confidence = 0.88f,
                    });
                }
            }
        }
    }

    private static void RecognizeBaysAlcovesAndVaults(
        List<InterpretedRoom> rooms,
        List<InterpretedSurfaceRun> surfaces,
        List<InterpretedFeature> features)
    {
        var roomLookup = new Dictionary<int, InterpretedRoom>(rooms.Count);
        for (int i = 0; i < rooms.Count; i++)
            roomLookup[rooms[i].Id] = rooms[i];

        // Wall bays along substantial wall runs.
        for (int i = 0; i < surfaces.Count; i++)
        {
            InterpretedSurfaceRun run = surfaces[i];
            if (run.Class == SurfaceClass.Wall && run.SpanLength >= 160f && run.Height >= 96f)
            {
                int bayCount = Math.Clamp((int)MathF.Round(run.SpanLength / 192f), 1, 16);
                Vector3 spanVec = run.FootEnd - run.FootStart;
                float spanLen = spanVec.Length();
                if (spanLen < 1f)
                    continue;
                Vector3 right = spanVec / spanLen;
                float bayWidth = spanLen / bayCount;
                var supported = DecorWallLayout.Strips(run, run.FootStart.Z, run.Height);

                for (int b = 0; b < bayCount; b++)
                {
                    float t0 = b / (float)bayCount;
                    float t1 = (b + 1) / (float)bayCount;
                    Vector3 f0 = Vector3.Lerp(run.FootStart, run.FootEnd, t0);
                    Vector3 f1 = Vector3.Lerp(run.FootStart, run.FootEnd, t1);
                    Vector3 h0 = Vector3.Lerp(run.HeadStart, run.HeadEnd, t0);
                    Vector3 h1 = Vector3.Lerp(run.HeadStart, run.HeadEnd, t1);
                    Vector3 bMin = Vector3.Min(Vector3.Min(f0, f1), Vector3.Min(h0, h1));
                    Vector3 bMax = Vector3.Max(Vector3.Max(f0, f1), Vector3.Max(h0, h1));
                    Vector3 center = (bMin + bMax) * 0.5f;

                    if (!supported.Any(s => Vector3.Dot(f0 - s.A, right) >= -0.25f
                        && Vector3.Dot(s.B - f1, right) >= -0.25f)) continue;

                    // Don't place a decorative wall bay directly on top of a doorway or window.
                    if (HasNearbyFeature(features, InterpretedFeatureKind.Doorway, center, bayWidth * 0.45f)
                        || HasNearbyFeature(features, InterpretedFeatureKind.Window, center, bayWidth * 0.45f))
                        continue;

                    features.Add(new InterpretedFeature
                    {
                        Kind = InterpretedFeatureKind.Bay,
                        RoomId = run.RoomId,
                        BoundsMin = bMin,
                        BoundsMax = bMax,
                        ClearMin = bMin,
                        ClearMax = bMax,
                        FacingNormal = run.Normal,
                        TangentRight = right,
                        Width = bayWidth,
                        Height = run.Height,
                        Depth = 8f,
                        Confidence = 0.90f,
                        SourceBrushIds = run.SourceBrushIds,
                        FromBlockLayer = run.FromBlockLayer,
                    });
                }
            }
            else if (run.Class == SurfaceClass.Ceiling && run.Area >= 192f * 192f)
            {
                if (roomLookup.TryGetValue(run.RoomId, out InterpretedRoom? room)
                    && room.AverageHeight >= 144f
                    && room.Role is RoomRole.Hall or RoomRole.Arena or RoomRole.Corridor)
                {
                    Vector3 sz = run.BoundsMax - run.BoundsMin;
                    bool spanAlongX = sz.X <= sz.Y;
                    Vector3 facing = spanAlongX ? Vector3.UnitY : Vector3.UnitX;
                    Vector3 right = spanAlongX ? Vector3.UnitX : Vector3.UnitY;

                    features.Add(new InterpretedFeature
                    {
                        Kind = InterpretedFeatureKind.CeilingVault,
                        RoomId = run.RoomId,
                        BoundsMin = run.BoundsMin,
                        BoundsMax = run.BoundsMax,
                        ClearMin = run.BoundsMin,
                        ClearMax = run.BoundsMax,
                        FacingNormal = facing,
                        TangentRight = right,
                        Width = MathF.Min(sz.X, sz.Y),
                        Height = room.AverageHeight,
                        Depth = MathF.Max(sz.X, sz.Y),
                        Confidence = 0.90f,
                        SourceBrushIds = run.SourceBrushIds,
                        FromBlockLayer = run.FromBlockLayer,
                    });
                }
            }
        }

        // Alcove features from Alcove rooms.
        for (int i = 0; i < rooms.Count; i++)
        {
            InterpretedRoom r = rooms[i];
            if (r.Role != RoomRole.Alcove)
                continue;
            Vector3 sz = r.Size;
            features.Add(new InterpretedFeature
            {
                Kind = InterpretedFeatureKind.Alcove,
                RoomId = r.Id,
                BoundsMin = r.BoundsMin,
                BoundsMax = r.BoundsMax,
                ClearMin = r.BoundsMin,
                ClearMax = r.BoundsMax,
                FacingNormal = Vector3.UnitX,
                TangentRight = Vector3.UnitY,
                Width = MathF.Max(sz.X, sz.Y),
                Height = sz.Z,
                Depth = MathF.Min(sz.X, sz.Y),
                Confidence = 0.85f,
            });
        }
    }

    // =============================================================================================
    //  Stage 6 — Apply Persistent Corrections from VmapDocument.Decor
    // =============================================================================================

    private static void ApplyPersistentCorrections(
        VmapDecorState decor,
        List<InterpretedRoom> rooms,
        List<InterpretedSurfaceRun> surfaces,
        List<InterpretedFeature> features,
        List<MapInterpretationQuestion> questions)
    {
        if (decor.Corrections.Count == 0)
            return;

        var answeredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < decor.Corrections.Count; i++)
        {
            DecorCorrection c = decor.Corrections[i];
            if (string.IsNullOrWhiteSpace(c.TargetKey))
                continue;

            string key = c.TargetKey.Trim();
            answeredKeys.Add(key);

            // Match rooms by key ("room:1").
            for (int r = 0; r < rooms.Count; r++)
            {
                if (!string.Equals(rooms[r].Key, key, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(c.RoomName))
                    rooms[r].Name = c.RoomName;
                if (!string.IsNullOrEmpty(c.RoomRole) && Enum.TryParse(c.RoomRole, ignoreCase: true, out RoomRole parsedRole))
                    rooms[r].Role = parsedRole;
                rooms[r].Ignored = c.Ignore;
            }

            // Match surface runs by key ("run:wall:1").
            for (int s = 0; s < surfaces.Count; s++)
            {
                if (!string.Equals(surfaces[s].TargetKey, key, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(c.OverrideClass) && Enum.TryParse(c.OverrideClass, ignoreCase: true, out SurfaceClass parsedCls))
                    surfaces[s].Class = parsedCls;
                surfaces[s].Ignored = c.Ignore;
            }

            // Match features by key ("feature:pillar:1") or by source brush key ("brush:42").
            int? brushTargetId = null;
            if (key.StartsWith("brush:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(key.AsSpan(6), out int bid))
                brushTargetId = bid;

            for (int f = 0; f < features.Count; f++)
            {
                bool matches = string.Equals(features[f].TargetKey, key, StringComparison.OrdinalIgnoreCase)
                    || (brushTargetId.HasValue && features[f].SourceBrushIds.Contains(brushTargetId.Value));
                if (!matches)
                    continue;

                if (!string.IsNullOrEmpty(c.OverrideClass)
                    && Enum.TryParse(c.OverrideClass, ignoreCase: true, out InterpretedFeatureKind parsedKind))
                {
                    features[f].Kind = parsedKind;
                    features[f].Confidence = 1f;
                }
                features[f].Ignored = c.Ignore;
                answeredKeys.Add(features[f].TargetKey);
            }
        }

        // Remove any ambiguity question whose TargetKey has already been resolved by a saved correction.
        for (int i = questions.Count - 1; i >= 0; i--)
        {
            if (answeredKeys.Contains(questions[i].TargetKey))
                questions.RemoveAt(i);
        }
    }

    // =============================================================================================
    //  Small Geometry Helpers
    // =============================================================================================

    private static int FindNearestRoomAroundBox(
        Vector3 lo,
        Vector3 hi,
        PlayableAirVoxelGrid voxels,
        out Vector3 facingIntoRoom)
    {
        Vector3 center = (lo + hi) * 0.5f;
        Vector3[] probes =
        {
            new(hi.X + 12f, center.Y, center.Z),
            new(lo.X - 12f, center.Y, center.Z),
            new(center.X, hi.Y + 12f, center.Z),
            new(center.X, lo.Y - 12f, center.Z),
            new(center.X, center.Y, hi.Z + 12f),
            new(center.X, center.Y, lo.Z - 12f),
        };
        Vector3[] dirs =
        {
            Vector3.UnitX, -Vector3.UnitX,
            Vector3.UnitY, -Vector3.UnitY,
            Vector3.UnitZ, -Vector3.UnitZ,
        };

        for (int i = 0; i < probes.Length; i++)
        {
            int rid = voxels.FindRoomIdNear(probes[i]);
            if (rid > 0)
            {
                facingIntoRoom = dirs[i];
                return rid;
            }
        }

        int direct = voxels.FindRoomIdNear(center);
        facingIntoRoom = Vector3.UnitX;
        return direct;
    }

    private static bool HasNearbyFeature(
        List<InterpretedFeature> features,
        InterpretedFeatureKind kind,
        Vector3 pos,
        float maxDist)
    {
        float maxD2 = maxDist * maxDist;
        for (int i = 0; i < features.Count; i++)
        {
            if (features[i].Kind != kind)
                continue;
            Vector3 clamped = Vector3.Clamp(pos, features[i].BoundsMin, features[i].BoundsMax);
            if (Vector3.DistanceSquared(pos, clamped) <= maxD2)
                return true;
        }
        return false;
    }

    private static Vector3 ComputeHorizRight(Vector3 facing)
    {
        Vector3 h = new(facing.X, facing.Y, 0f);
        if (h.LengthSquared() < 1e-6f)
            return Vector3.UnitY;
        h = Vector3.Normalize(h);
        return Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, h));
    }

    private static Vector3 RotationToDir(byte rot) => (rot & 3) switch
    {
        1 => Vector3.UnitY,
        2 => -Vector3.UnitX,
        3 => -Vector3.UnitY,
        _ => Vector3.UnitX,
    };

    private static Vector3 SnapCardinalHorizontal(Vector3 v)
    {
        if (MathF.Abs(v.X) >= MathF.Abs(v.Y))
            return v.X >= 0f ? Vector3.UnitX : -Vector3.UnitX;
        return v.Y >= 0f ? Vector3.UnitY : -Vector3.UnitY;
    }

    private static bool TouchAxis(float a0, float a1, float b0, float b1, float tol)
    {
        // Either edges abut within tol or boxes overlap partially along the step travel axis.
        float gap = MathF.Max(b0 - a1, a0 - b1);
        return gap <= tol && MathF.Abs((a0 + a1) - (b0 + b1)) > 2f;
    }

    private static float OverlapRatio(float a0, float a1, float b0, float b1)
    {
        float lo = MathF.Max(a0, b0);
        float hi = MathF.Min(a1, b1);
        float overlap = MathF.Max(0f, hi - lo);
        float minLen = MathF.Min(a1 - a0, b1 - b0);
        return minLen > 1e-3f ? overlap / minLen : 0f;
    }
}

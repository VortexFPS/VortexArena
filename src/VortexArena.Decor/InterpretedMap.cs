using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using VortexArena.Formats;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>Auto-inferred architectural role of a segmented <see cref="InterpretedRoom"/> (backlog D9 / D10).</summary>
public enum RoomRole
{
    Arena = 0,
    Hall = 1,
    Corridor = 2,
    Courtyard = 3,
    Alcove = 4,
    Tower = 5,
    Pit = 6,
    SpawnRoom = 7,
}

/// <summary>Architectural orientation class of a boundary <see cref="InterpretedSurfaceRun"/> (backlog D9).</summary>
public enum SurfaceClass
{
    Floor = 0,
    Wall = 1,
    Ceiling = 2,
    Slope = 3,
    Step = 4,
}

/// <summary>Recognised architectural feature category emitted by <see cref="MapInterpreter"/> (backlog D9).</summary>
public enum InterpretedFeatureKind
{
    Pillar = 0,
    Stairs = 1,
    Ramp = 2,
    Doorway = 3,
    Window = 4,
    Bay = 5,
    Alcove = 6,
    CeilingVault = 7,
    Cover = 8,
    LightFixture = 9,
    Passage = 10,
    BlockedOpening = 11,
}

/// <summary>Gameplay entity category tracked for clearance protection and traffic wear (backlog D9 / D2 / D14).</summary>
public enum GameplayEntityKind
{
    Spawn = 0,
    Weapon = 1,
    Item = 2,
    Flag = 3,
    JumpPad = 4,
    Teleporter = 5,
    Light = 6,
    Other = 7,
}

/// <summary>Discrete integer coordinate on the adaptive playable-air voxel grid.</summary>
public readonly record struct VoxelCoord(int X, int Y, int Z) : IComparable<VoxelCoord>
{
    public int CompareTo(VoxelCoord other)
    {
        int c = Z.CompareTo(other.Z);
        if (c != 0) return c;
        c = Y.CompareTo(other.Y);
        if (c != 0) return c;
        return X.CompareTo(other.X);
    }

    public static VoxelCoord operator +(VoxelCoord a, VoxelCoord b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
}

/// <summary>Per-cell measurements stored on every reachable playable-air voxel (backlog D9 &amp; D14).</summary>
public readonly record struct PlayableAirCell(
    int RoomId,
    float WallDistance,
    float FloorHeight,
    float ClearanceHeight,
    bool SkyVisible,
    bool InLiquid);

/// <summary>
/// Sparse adaptive playable-air voxel flood produced by <see cref="MapInterpreter"/>.
/// Shared by D9 room segmentation, D2 spatial fields, and D14 fairness clearance checks.
/// </summary>
public sealed class PlayableAirVoxelGrid
{
    public const float DefaultCellSize = 16f;

    private readonly Dictionary<VoxelCoord, PlayableAirCell> _cells;
    private readonly HashSet<VoxelCoord> _solidCells;

    public PlayableAirVoxelGrid(
        float cellSize,
        Vector3 worldMin,
        Vector3 worldMax,
        Dictionary<VoxelCoord, PlayableAirCell> cells,
        HashSet<VoxelCoord> solidCells)
    {
        CellSize = cellSize > 0f ? cellSize : DefaultCellSize;
        WorldMin = worldMin;
        WorldMax = worldMax;
        _cells = cells ?? new Dictionary<VoxelCoord, PlayableAirCell>();
        _solidCells = solidCells ?? new HashSet<VoxelCoord>();
    }

    public float CellSize { get; }
    public Vector3 WorldMin { get; }
    public Vector3 WorldMax { get; }
    public int PlayableCellCount => _cells.Count;
    public int SolidCellCount => _solidCells.Count;

    public IReadOnlyDictionary<VoxelCoord, PlayableAirCell> Cells => _cells;
    public IReadOnlySet<VoxelCoord> SolidCells => _solidCells;

    public VoxelCoord WorldToVoxel(Vector3 p) => new(
        (int)MathF.Floor(p.X / CellSize),
        (int)MathF.Floor(p.Y / CellSize),
        (int)MathF.Floor(p.Z / CellSize));

    public Vector3 VoxelCenter(VoxelCoord c) => new(
        (c.X + 0.5f) * CellSize,
        (c.Y + 0.5f) * CellSize,
        (c.Z + 0.5f) * CellSize);

    public bool IsSolid(VoxelCoord c) => _solidCells.Contains(c);
    public bool IsPlayableAir(VoxelCoord c) => _cells.ContainsKey(c);

    public bool TryGetCell(VoxelCoord c, out PlayableAirCell cell) => _cells.TryGetValue(c, out cell);

    public bool TryGetCell(Vector3 worldPos, out PlayableAirCell cell)
        => _cells.TryGetValue(WorldToVoxel(worldPos), out cell);

    /// <summary>
    /// Find the room id at <paramref name="worldPos"/>, probing immediate 6-neighbours if the point lands right
    /// on a boundary voxel. Returns <c>0</c> if outside playable air.
    /// </summary>
    public int FindRoomIdNear(Vector3 worldPos)
    {
        VoxelCoord c = WorldToVoxel(worldPos);
        if (_cells.TryGetValue(c, out PlayableAirCell direct) && direct.RoomId > 0)
            return direct.RoomId;

        ReadOnlySpan<VoxelCoord> offsets =
        [
            new(0, 0, 1), new(0, 0, -1),
            new(1, 0, 0), new(-1, 0, 0),
            new(0, 1, 0), new(0, -1, 0),
            new(0, 0, 2),
        ];
        for (int i = 0; i < offsets.Length; i++)
        {
            if (_cells.TryGetValue(c + offsets[i], out PlayableAirCell neighbor) && neighbor.RoomId > 0)
                return neighbor.RoomId;
        }
        return 0;
    }
}

/// <summary>One segmented playable room produced by distance-field watershed partitioning (backlog D9).</summary>
public sealed class InterpretedRoom
{
    public int Id { get; init; }
    public string Key { get; init; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public RoomRole Role { get; set; } = RoomRole.Hall;

    public Vector3 BoundsMin { get; init; }
    public Vector3 BoundsMax { get; init; }
    public Vector3 Center => (BoundsMin + BoundsMax) * 0.5f;
    public Vector3 Size => BoundsMax - BoundsMin;

    public float FloorZ { get; init; }
    public float CeilingZ { get; init; }
    public float AverageHeight { get; init; }
    public float FootprintArea { get; init; }
    public float SkyExposureFraction { get; init; }
    public float LiquidFraction { get; init; }
    public int VoxelCount { get; init; }

    public IReadOnlyList<int> AdjacentRoomIds { get; init; } = Array.Empty<int>();
    public IReadOnlyList<int> PortalIds { get; init; } = Array.Empty<int>();
    public bool Ignored { get; set; }
}

/// <summary>A portal / choke opening connecting two adjacent <see cref="InterpretedRoom"/>s.</summary>
public sealed class InterpretedPortal
{
    public int Id { get; init; }
    public int RoomA { get; init; }
    public int RoomB { get; init; }
    public Vector3 Center { get; init; }
    public Vector3 ClearMin { get; init; }
    public Vector3 ClearMax { get; init; }
    public Vector3 Normal { get; init; }
    public float Width { get; init; }
    public float Height { get; init; }
    public bool IsWalkable { get; init; }
}

/// <summary>One merged flat boundary surface run bordering playable air (floor, wall, ceiling, slope, step).</summary>
public sealed class InterpretedSurfaceRun
{
    public int Id { get; init; }
    public string TargetKey { get; init; } = string.Empty;
    public SurfaceClass Class { get; set; }
    public int RoomId { get; init; }
    public Vector3 Normal { get; init; }
    public Vector3 BoundsMin { get; init; }
    public Vector3 BoundsMax { get; init; }
    public Vector3 Center => (BoundsMin + BoundsMax) * 0.5f;

    public float SpanLength { get; init; }
    public float Height { get; init; }
    public float Area { get; init; }

    /// <summary>Start point of the bottom wall-floor edge for D12 skirting sweeps.</summary>
    public Vector3 FootStart { get; init; }

    /// <summary>End point of the bottom wall-floor edge for D12 skirting sweeps.</summary>
    public Vector3 FootEnd { get; init; }

    /// <summary>Start point of the top wall-ceiling edge for D12 cornice sweeps.</summary>
    public Vector3 HeadStart { get; init; }

    /// <summary>End point of the top wall-ceiling edge for D12 cornice sweeps.</summary>
    public Vector3 HeadEnd { get; init; }

    public string DominantMaterial { get; init; } = string.Empty;
    /// <summary>Rock or soil on a surface nobody built, else <see cref="DecorMaterialSet.None"/>. See <see cref="DecorGround.Survey"/>.</summary>
    internal DecorMaterialSet Ground { get; set; }
    /// <summary>A cliff, a dune or a bank. It takes no paving, panels, mouldings or fittings.</summary>
    internal bool IsNatural => Ground != DecorMaterialSet.None;
    public IReadOnlyList<int> SourceBrushIds { get; init; } = Array.Empty<int>();
    public IReadOnlyList<(int BrushId, int FaceIndex)> SourceFaces { get; init; } = Array.Empty<(int, int)>();
    // Exact convex polygons for strip clipping. Source face (0, patchId) denotes a curved patch,
    // negative brush ids refer to synthetic block geometry.
    public IReadOnlyList<Vector3[]> Polygons { get; init; } = Array.Empty<Vector3[]>();
    public bool IsPatch => SourceFaces.Count == 1 && SourceFaces[0].BrushId == 0;
    public bool FromBlockLayer { get; init; }
    public bool Ignored { get; set; }

    /// <summary>Convenience 2-point polyline for D12 <see cref="DecorTargetClass.WallFoot"/> sweeps.</summary>
    public Vector3[] WallFootPolyline => new[] { FootStart, FootEnd };

    /// <summary>Convenience 2-point polyline for D12 <see cref="DecorTargetClass.WallHead"/> sweeps.</summary>
    public Vector3[] WallHeadPolyline => new[] { HeadStart, HeadEnd };
}

/// <summary>
/// One recognised architectural feature (pillar, stairs, ramp, doorway, window, bay, alcove, ceiling vault,
/// cover, or light fixture) emitted by <see cref="MapInterpreter"/> (backlog D9).
/// </summary>
public sealed class InterpretedFeature
{
    public int Id { get; init; }
    public string TargetKey { get; init; } = string.Empty;
    public InterpretedFeatureKind Kind { get; set; }
    public int RoomId { get; init; }
    public int SecondaryRoomId { get; init; }

    public Vector3 BoundsMin { get; init; }
    public Vector3 BoundsMax { get; init; }
    public Vector3 Center => (BoundsMin + BoundsMax) * 0.5f;

    /// <summary>Exact unobstructed opening bounds for <see cref="InterpretedFeatureKind.Doorway"/> and <see cref="InterpretedFeatureKind.Window"/>.</summary>
    public Vector3 ClearMin { get; init; }

    /// <summary>Exact unobstructed opening bounds for <see cref="InterpretedFeatureKind.Doorway"/> and <see cref="InterpretedFeatureKind.Window"/>.</summary>
    public Vector3 ClearMax { get; init; }

    public Vector3 FacingNormal { get; init; }
    public Vector3 TangentRight { get; init; }
    public float Width { get; init; }
    public float Height { get; init; }
    public float Depth { get; init; }
    public float Confidence { get; set; } = 1f;

    /// <summary>Number of steps for <see cref="InterpretedFeatureKind.Stairs"/>.</summary>
    public int StepCount { get; init; }

    /// <summary>Average step vertical rise in Quake units for <see cref="InterpretedFeatureKind.Stairs"/>.</summary>
    public float StepRise { get; init; }

    /// <summary>Average step horizontal tread depth in Quake units for <see cref="InterpretedFeatureKind.Stairs"/>.</summary>
    public float StepRun { get; init; }

    /// <summary>Inclination angle in degrees for <see cref="InterpretedFeatureKind.Ramp"/>.</summary>
    public float SlopeDegrees { get; init; }

    public IReadOnlyList<int> SourceBrushIds { get; init; } = Array.Empty<int>();
    public bool FromBlockLayer { get; init; }
    public bool Ignored { get; set; }
}

/// <summary>One gameplay entity attached to its owning room and nearest walkable/wall surfaces (backlog D9).</summary>
public sealed class InterpretedEntityAttachment
{
    public int EntityId { get; init; }
    public string ClassName { get; init; } = string.Empty;
    public GameplayEntityKind Kind { get; init; }
    public Vector3 Origin { get; init; }
    public int RoomId { get; init; }
    public int NearestFloorRunId { get; init; }
    public int NearestWallRunId { get; init; }
    public float ClearanceRadius { get; init; }
    public float HeightAboveFloor { get; init; }
}

/// <summary>One user-clickable answer to a <see cref="MapInterpretationQuestion"/>.</summary>
public sealed record MapCorrectionOption(
    string Label,
    string OverrideClass = "",
    string RoomRole = "",
    bool Ignore = false);

/// <summary>
/// A plain-English ambiguity question raised by <see cref="MapInterpreter"/> when classification confidence
/// is low (backlog D9 / D10, overhaul plan §11.1).
/// </summary>
public sealed record MapInterpretationQuestion(
    string Id,
    string TargetKey,
    string Prompt,
    Vector3 WorldPos,
    Vector3 FocusTargetPos,
    float Confidence,
    IReadOnlyList<MapCorrectionOption> CorrectionOptions);

/// <summary>
/// Complete architectural understanding of a <see cref="VmapDocument"/> produced deterministically by
/// <see cref="MapInterpreter.Interpret"/> (backlog D9). Pure Godot-free and shared across D2, D10, D12, D13, D14.
/// </summary>
public sealed class InterpretedMap
{
    public PlayableAirVoxelGrid Voxels { get; init; } = new(
        PlayableAirVoxelGrid.DefaultCellSize,
        Vector3.Zero,
        Vector3.Zero,
        new Dictionary<VoxelCoord, PlayableAirCell>(),
        new HashSet<VoxelCoord>());

    public IReadOnlyList<InterpretedRoom> Rooms { get; init; } = Array.Empty<InterpretedRoom>();
    public IReadOnlyList<InterpretedPortal> Portals { get; init; } = Array.Empty<InterpretedPortal>();
    public IReadOnlyList<InterpretedSurfaceRun> Surfaces { get; init; } = Array.Empty<InterpretedSurfaceRun>();
    public IReadOnlyList<InterpretedFeature> Features { get; init; } = Array.Empty<InterpretedFeature>();
    public IReadOnlyList<InterpretedEntityAttachment> Entities { get; init; } = Array.Empty<InterpretedEntityAttachment>();
    public IReadOnlyList<MapInterpretationQuestion> Questions { get; init; } = Array.Empty<MapInterpretationQuestion>();
    public IReadOnlyList<BlockSemanticRegion> BlockRegions { get; init; } = Array.Empty<BlockSemanticRegion>();

    /// <summary>Where the warpzones of the map lead.</summary>
    public IReadOnlyList<DecorPassage> Passages { get; init; } = Array.Empty<DecorPassage>();

    /// <summary>True when playable air was seeded from actual player spawn points; false when fallback seeding ran.</summary>
    public bool UsedSpawnSeeds { get; init; }

    public InterpretedRoom? FindRoom(int roomId)
    {
        for (int i = 0; i < Rooms.Count; i++)
            if (Rooms[i].Id == roomId)
                return Rooms[i];
        return null;
    }

    public InterpretedRoom? FindRoomAt(Vector3 worldPos)
    {
        int id = Voxels.FindRoomIdNear(worldPos);
        if (id > 0)
            return FindRoom(id);
        return null;
    }

    public IReadOnlyList<InterpretedFeature> FeaturesOfKind(InterpretedFeatureKind kind)
    {
        var list = new List<InterpretedFeature>();
        for (int i = 0; i < Features.Count; i++)
            if (Features[i].Kind == kind && !Features[i].Ignored)
                list.Add(Features[i]);
        return list;
    }

    public IReadOnlyList<InterpretedSurfaceRun> SurfacesInRoom(int roomId)
    {
        var list = new List<InterpretedSurfaceRun>();
        for (int i = 0; i < Surfaces.Count; i++)
            if (Surfaces[i].RoomId == roomId && !Surfaces[i].Ignored)
                list.Add(Surfaces[i]);
        return list;
    }

    /// <summary>
    /// Deterministic SHA-256 fingerprint of this entire architectural reading (rooms, portals, surface runs,
    /// features, entity attachments, and open questions) for cross-run / cross-platform determinism checks.
    /// </summary>
    public string ComputeFingerprint()
    {
        using var hasher = new BufferedHash();

        void WriteInt(int v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(b, v);
            hasher.AppendData(b);
        }

        void WriteFloat(float v)
        {
            if (v == 0f) v = 0f;
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(b, BitConverter.SingleToInt32Bits(v));
            hasher.AppendData(b);
        }

        void WriteVec3(Vector3 v) { WriteFloat(v.X); WriteFloat(v.Y); WriteFloat(v.Z); }

        void WriteStr(string? s)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s ?? string.Empty);
            WriteInt(bytes.Length);
            hasher.AppendData(bytes);
        }

        WriteInt(Voxels.PlayableCellCount);
        WriteInt(UsedSpawnSeeds ? 1 : 0);

        WriteInt(Rooms.Count);
        for (int i = 0; i < Rooms.Count; i++)
        {
            InterpretedRoom r = Rooms[i];
            WriteInt(r.Id);
            WriteStr(r.Key);
            WriteStr(r.Name);
            WriteInt((int)r.Role);
            WriteVec3(r.BoundsMin);
            WriteVec3(r.BoundsMax);
            WriteInt(r.VoxelCount);
            WriteInt(r.Ignored ? 1 : 0);
        }

        WriteInt(Portals.Count);
        for (int i = 0; i < Portals.Count; i++)
        {
            InterpretedPortal p = Portals[i];
            WriteInt(p.Id);
            WriteInt(p.RoomA);
            WriteInt(p.RoomB);
            WriteVec3(p.ClearMin);
            WriteVec3(p.ClearMax);
            WriteInt(p.IsWalkable ? 1 : 0);
        }

        WriteInt(Surfaces.Count);
        for (int i = 0; i < Surfaces.Count; i++)
        {
            InterpretedSurfaceRun s = Surfaces[i];
            WriteInt(s.Id);
            WriteStr(s.TargetKey);
            WriteInt((int)s.Class);
            WriteInt(s.RoomId);
            WriteVec3(s.Normal);
            WriteVec3(s.BoundsMin);
            WriteVec3(s.BoundsMax);
            WriteInt(s.Ignored ? 1 : 0);
        }

        WriteInt(Features.Count);
        for (int i = 0; i < Features.Count; i++)
        {
            InterpretedFeature f = Features[i];
            WriteInt(f.Id);
            WriteStr(f.TargetKey);
            WriteInt((int)f.Kind);
            WriteInt(f.RoomId);
            WriteInt(f.SecondaryRoomId);
            WriteVec3(f.BoundsMin);
            WriteVec3(f.BoundsMax);
            WriteVec3(f.ClearMin);
            WriteVec3(f.ClearMax);
            WriteVec3(f.TangentRight);
            WriteVec3(f.FacingNormal);
            WriteFloat(f.Width);
            WriteFloat(f.Depth);
            WriteFloat(f.Height);
            WriteFloat(f.Confidence);
            WriteInt(f.StepCount);
            WriteInt(f.Ignored ? 1 : 0);
        }

        WriteInt(Entities.Count);
        for (int i = 0; i < Entities.Count; i++)
        {
            InterpretedEntityAttachment e = Entities[i];
            WriteInt(e.EntityId);
            WriteStr(e.ClassName);
            WriteInt((int)e.Kind);
            WriteInt(e.RoomId);
            WriteVec3(e.Origin);
        }

        WriteInt(Questions.Count);
        for (int i = 0; i < Questions.Count; i++)
        {
            MapInterpretationQuestion q = Questions[i];
            WriteStr(q.Id);
            WriteStr(q.TargetKey);
            WriteStr(q.Prompt);
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }
}

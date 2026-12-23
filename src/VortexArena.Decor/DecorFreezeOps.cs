using System.Globalization;
using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Atomic, undoable "Make it mine" and material-baking edit ops converting procedural decoration into
/// ordinary user-owned <see cref="VmapDocument"/> geometry and face layers (backlog D13, plan §11.3 &amp; §11.7).
/// </summary>
public static class DecorFreezeOps
{
    private const int Q3ContentsSolid = 0x00000001;
    private const float MinBrushThickness = 2f;

    /// <summary>
    /// Build ONE atomic undoable op that converts a single solved piece into ordinary editable
    /// <see cref="VmapBrush"/>(es) (plus a <c>light</c> entity when <see cref="DecorSolvedPiece.EmitsLight"/>
    /// is true) AND marks <see cref="DecorSolvedPiece.PieceId"/> as <c>Removed</c> in
    /// <see cref="VmapDocument.Decor"/> so subsequent re-solves never duplicate it.
    /// </summary>
    public static FreezeDecorPieceOp BuildFreezePieceOp(VmapDocument doc, DecorSolvedPiece piece)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(piece);
        return new FreezeDecorPieceOp(piece);
    }

    /// <summary>
    /// Build ONE atomic undoable op that bakes solved role base textures, overlay <see cref="VmapFaceLayer"/>s,
    /// and D2 procedural RGBA blend masks directly onto matching map brush faces in <paramref name="doc"/>.
    /// </summary>
    public static BakeDecorMaterialsOp BuildBakeMaterialsToMapOp(VmapDocument doc, DecorSolution solution)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(solution);
        return new BakeDecorMaterialsOp(doc, solution);
    }

    internal static VmapBrush BuildConvexBoxBrush(int brushId, Vector3 min, Vector3 max, string material, bool isDetail = true)
    {
        Vector3 lo = Vector3.Min(min, max);
        Vector3 hi = Vector3.Max(min, max);

        // Enforce minimum thickness so the resulting brush is strictly convex and non-degenerate.
        if (hi.X - lo.X < MinBrushThickness)
        {
            float cx = (lo.X + hi.X) * 0.5f;
            lo.X = cx - MinBrushThickness * 0.5f;
            hi.X = cx + MinBrushThickness * 0.5f;
        }
        if (hi.Y - lo.Y < MinBrushThickness)
        {
            float cy = (lo.Y + hi.Y) * 0.5f;
            lo.Y = cy - MinBrushThickness * 0.5f;
            hi.Y = cy + MinBrushThickness * 0.5f;
        }
        if (hi.Z - lo.Z < MinBrushThickness)
        {
            float cz = (lo.Z + hi.Z) * 0.5f;
            lo.Z = cz - MinBrushThickness * 0.5f;
            hi.Z = cz + MinBrushThickness * 0.5f;
        }

        string mat = string.IsNullOrWhiteSpace(material) ? "textures/common/caulk" : material;
        var brush = new VmapBrush
        {
            Id = brushId,
            IsDetail = isDetail,
            ContentFlags = Q3ContentsSolid,
        };

        void AddFace(Vector3 n, float d) => brush.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = mat,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = Q3ContentsSolid,
        });

        AddFace(new Vector3(1f, 0f, 0f), hi.X);
        AddFace(new Vector3(-1f, 0f, 0f), -lo.X);
        AddFace(new Vector3(0f, 1f, 0f), hi.Y);
        AddFace(new Vector3(0f, -1f, 0f), -lo.Y);
        AddFace(new Vector3(0f, 0f, 1f), hi.Z);
        AddFace(new Vector3(0f, 0f, -1f), -lo.Z);

        brush.IsToolBrush = brush.ClassifyToolBrush();
        return brush;
    }

    internal static List<(Vector3 Min, Vector3 Max)> BuildPieceConvexBoxes(DecorSolvedPiece piece)
    {
        Vector3 lo = Vector3.Min(piece.BoundsMin, piece.BoundsMax);
        Vector3 hi = Vector3.Max(piece.BoundsMin, piece.BoundsMax);
        Vector3 sz = hi - lo;

        // Doorway & window frames surround an open center: freeze into 3 distinct jamb+lintel brushes
        // so "Make it mine" preserves the clear opening instead of creating a solid door plug.
        bool isOpenFrame = piece.TargetClass is DecorTargetClass.Doorway or DecorTargetClass.Window
            && !piece.IsGlass
            && piece.LayerKind == DecorKitRuleKind.Module
            && sz.Z >= 32f;

        if (isOpenFrame)
        {
            bool spanAlongX = sz.X >= sz.Y;
            float span = spanAlongX ? sz.X : sz.Y;
            if (span >= 40f)
            {
                float jambW = Math.Clamp(span * 0.16f, 6f, 20f);
                float lintelH = Math.Clamp(sz.Z * 0.18f, 8f, 28f);
                if (spanAlongX)
                {
                    return new List<(Vector3, Vector3)>(3)
                    {
                        (lo, new Vector3(lo.X + jambW, hi.Y, hi.Z - lintelH)),
                        (new Vector3(hi.X - jambW, lo.Y, lo.Z), new Vector3(hi.X, hi.Y, hi.Z - lintelH)),
                        (new Vector3(lo.X, lo.Y, hi.Z - lintelH), hi),
                    };
                }
                else
                {
                    return new List<(Vector3, Vector3)>(3)
                    {
                        (lo, new Vector3(hi.X, lo.Y + jambW, hi.Z - lintelH)),
                        (new Vector3(lo.X, hi.Y - jambW, lo.Z), new Vector3(hi.X, hi.Y, hi.Z - lintelH)),
                        (new Vector3(lo.X, lo.Y, hi.Z - lintelH), hi),
                    };
                }
            }
        }

        return new List<(Vector3, Vector3)>(1) { (lo, hi) };
    }

    internal static int WeightChannelFor(WeatheringChannel channel) => channel switch
    {
        WeatheringChannel.Dirt or WeatheringChannel.Grime or WeatheringChannel.Soot => 0,
        WeatheringChannel.Wear or WeatheringChannel.Rust => 1,
        WeatheringChannel.Damp or WeatheringChannel.Frost => 2,
        WeatheringChannel.Moss or WeatheringChannel.Vines => 3,
        _ => 0,
    };
}

/// <summary>
/// Atomic undoable op converting one <see cref="DecorSolvedPiece"/> into ordinary editable <see cref="VmapBrush"/>(es)
/// (and a <c>light</c> entity if emissive) while marking its <see cref="DecorSolvedPiece.PieceId"/> as removed
/// in <see cref="VmapDocument.Decor"/> (backlog D13 "Make it mine").
/// </summary>
public sealed class FreezeDecorPieceOp : IVmapDecorOp
{
    private readonly DecorSolvedPiece _piece;
    private readonly List<int> _createdBrushIds = new();
    private int _createdLightEntityId;
    private VmapDecorDelta? _lastDelta;

    public FreezeDecorPieceOp(DecorSolvedPiece piece)
    {
        _piece = piece ?? throw new ArgumentNullException(nameof(piece));
    }

    public string PieceId => _piece.PieceId;
    public IReadOnlyList<int> CreatedBrushIds => _createdBrushIds;
    public int CreatedLightEntityId => _createdLightEntityId;

    // Newly created brushes & entities are automatically detected by VmapEditSession for exact undo/redo.
    public IReadOnlyList<int> TouchedBrushIds => Array.Empty<int>();
    public VmapDecorDelta? LastDecorDelta => _lastDelta;

    public string Describe() => $"Make decoration '{_piece.ProfileOrModuleId}' mine ({_piece.PieceId})";

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (string.IsNullOrWhiteSpace(_piece.PieceId))
            return false;

        List<(Vector3 Min, Vector3 Max)> boxes = DecorFreezeOps.BuildPieceConvexBoxes(_piece);
        if (boxes.Count == 0)
            return false;

        // Validate every generated brush before mutating doc so the op remains strictly all-or-nothing.
        var builtBrushes = new List<VmapBrush>(boxes.Count);
        int nextId = doc.NextBrushId();
        string material = _piece.Mesh?.MaterialName ?? string.Empty;

        for (int i = 0; i < boxes.Count; i++)
        {
            VmapBrush b = DecorFreezeOps.BuildConvexBoxBrush(nextId + i, boxes[i].Min, boxes[i].Max, material, isDetail: true);
            if (!VmapWinding.TryGetBounds(b, out _, out _))
                return false;
            builtBrushes.Add(b);
        }

        VmapDecorState beforeDecor = doc.Decor.Clone();

        _createdBrushIds.Clear();
        for (int i = 0; i < builtBrushes.Count; i++)
        {
            doc.Brushes.Add(builtBrushes[i]);
            _createdBrushIds.Add(builtBrushes[i].Id);
        }

        _createdLightEntityId = 0;
        if (_piece.EmitsLight && _piece.LightIntensity > 0f)
        {
            int entId = doc.NextEntityId();
            var lightEnt = new VmapEntity
            {
                Id = entId,
                ClassName = "light",
            };
            lightEnt.Fields["classname"] = "light";
            lightEnt.SetOrigin(_piece.LightPos);
            float qLight = MathF.Round(MathF.Max(_piece.LightRadius, _piece.LightIntensity * 220f));
            lightEnt.Fields["light"] = qLight.ToString("0", CultureInfo.InvariantCulture);
            lightEnt.Fields["_color"] = string.Create(
                CultureInfo.InvariantCulture,
                $"{_piece.LightColor.X:0.###} {_piece.LightColor.Y:0.###} {_piece.LightColor.Z:0.###}");
            lightEnt.Fields["_decor_frozen_from"] = _piece.PieceId;

            doc.Entities.Add(lightEnt);
            _createdLightEntityId = entId;
        }

        // Mark piece removed in the recipe so subsequent solves never regenerate a duplicate. A piece added by hand just goes.
        bool placed = DecorPlacedPiece.IsPlacedId(_piece.PieceId);
        if (placed)
            doc.Decor.Recipe.PlacedPieces.RemoveAll(p => p.Id.Equals(_piece.PieceId, StringComparison.OrdinalIgnoreCase));
        DecorPieceOverride? existing = doc.Decor.FindPieceOverride(_piece.PieceId);
        if (existing is not null)
        {
            existing.Removed = true;
            existing.Pinned = false;
        }
        else if (!placed)
        {
            doc.Decor.Recipe.PieceOverrides.Add(new DecorPieceOverride
            {
                PieceId = _piece.PieceId,
                Removed = true,
            });
            doc.Decor.Recipe.PieceOverrides.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.PieceId, b.PieceId));
        }

        doc.Decor.BumpDecorVersion();
        _lastDelta = new VmapDecorDelta(beforeDecor, doc.Decor.Clone());
        return true;
    }
}

/// <summary>
/// Atomic undoable op that bakes solved decoration role materials, overlay layers, and D2 RGBA blend masks
/// directly onto the map's brush faces (backlog D13).
/// </summary>
public sealed class BakeDecorMaterialsOp : IVmapOp
{
    private readonly DecorSolution _solution;
    private readonly int[] _touchedBrushIds;
    private readonly VmapBlendRegion[] _touchedBlendRegions;

    public BakeDecorMaterialsOp(VmapDocument doc, DecorSolution solution)
    {
        ArgumentNullException.ThrowIfNull(doc);
        _solution = solution ?? throw new ArgumentNullException(nameof(solution));

        var brushSet = new SortedSet<int>();
        var blendSet = new SortedSet<int>();

        for (int i = 0; i < solution.Surfaces.Count; i++)
        {
            DecorSolvedSurface s = solution.Surfaces[i];
            if (s.PreservedCustomTexture || string.IsNullOrWhiteSpace(s.ResolvedMaterial.BaseTexture))
                continue;

            foreach ((int brushId, int faceIdx) in EnumerateTargetFaces(s))
            {
                VmapBrush? brush = doc.FindBrush(brushId);
                if (brush is null || faceIdx < 0 || faceIdx >= brush.Faces.Count)
                    continue;
                brushSet.Add(brushId);
                int bmId = brush.Faces[faceIdx].BlendMapId;
                if (bmId > 0)
                    blendSet.Add(bmId);
            }
        }

        _touchedBrushIds = brushSet.ToArray();
        _touchedBlendRegions = blendSet.Select(VmapBlendRegion.Whole).ToArray();
    }

    public int BakedFaceCount { get; private set; }
    public int BakedBlendMapCount { get; private set; }

    public IReadOnlyList<int> TouchedBrushIds => _touchedBrushIds;
    public IReadOnlyList<VmapBlendRegion> TouchedBlendRegions => _touchedBlendRegions;

    public string Describe() => $"Bake '{_solution.ThemeId}' decoration materials onto map faces";

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        BakedFaceCount = 0;
        BakedBlendMapCount = 0;

        for (int i = 0; i < _solution.Surfaces.Count; i++)
        {
            DecorSolvedSurface surf = _solution.Surfaces[i];
            if (surf.PreservedCustomTexture || string.IsNullOrWhiteSpace(surf.ResolvedMaterial.BaseTexture))
                continue;

            DecorRoleMaterialSpec mat = surf.ResolvedMaterial;
            float baseRepeats = 1f / (64f * MathF.Max(0.05f, mat.TexScale));

            foreach ((int brushId, int faceIdx) in EnumerateTargetFaces(surf))
            {
                VmapBrush? brush = doc.FindBrush(brushId);
                if (brush is null || faceIdx < 0 || faceIdx >= brush.Faces.Count)
                    continue;

                VmapFace face = brush.Faces[faceIdx];
                VmapTexProjection baseProj = VmapTexProjection.AxialFor(face.Plane.Normal, baseRepeats);

                // Rebuild stacked VmapFaceLayer list: layer 0 = base opaque, layers 1..N = weathering overlays.
                face.Layers.Clear();
                face.Layers.Add(new VmapFaceLayer
                {
                    Material = mat.BaseTexture,
                    Projection = baseProj,
                    Blend = VmapBlend.Opaque,
                    WeightChannel = 0,
                });

                for (int l = 0; l < mat.OverlayLayers.Count; l++)
                {
                    DecorMaterialLayerSpec ov = mat.OverlayLayers[l];
                    if (string.IsNullOrWhiteSpace(ov.Texture) || ov.Strength <= 1e-4f)
                        continue;
                    float layerRepeats = baseRepeats * MathF.Max(0.05f, ov.Scale);
                    face.Layers.Add(new VmapFaceLayer
                    {
                        Material = ov.Texture,
                        Projection = VmapTexProjection.AxialFor(face.Plane.Normal, layerRepeats),
                        Blend = ov.BlendMode,
                        WeightChannel = DecorFreezeOps.WeightChannelFor(ov.Channel),
                    });
                }

                // Bake RGBA blend mask onto the face when present.
                if (surf.BlendMaskRgba is { Length: > 0 } mask && surf.MaskRes >= 2
                    && mask.Length == surf.MaskRes * surf.MaskRes * 4)
                {
                    Vector3[] winding = VmapWinding.BuildFaceWinding(brush, faceIdx);
                    VmapTexProjection maskProj = surf.MaskProjection.IsValid ? surf.MaskProjection : winding.Length >= 3
                        ? VmapTexAlign.Fit(VmapTexProjection.AxialFor(face.Plane.Normal, 1f), winding, 1f, 1f)
                        : VmapTexProjection.AxialFor(face.Plane.Normal, 1f / 64f);

                    float spanU = maskProj.AxisU.Length() > 1e-9f ? 1f / maskProj.AxisU.Length() : 64f;
                    float spanV = maskProj.AxisV.Length() > 1e-9f ? 1f / maskProj.AxisV.Length() : 64f;
                    float upt = MathF.Max(1f, MathF.Max(spanU, spanV) / surf.MaskRes);

                    byte[] copy = new byte[mask.Length];
                    Buffer.BlockCopy(mask, 0, copy, 0, mask.Length);

                    VmapBlendMap? existingMap = face.BlendMapId > 0 ? doc.FindBlendMap(face.BlendMapId) : null;
                    if (existingMap is not null)
                    {
                        existingMap.Width = surf.MaskRes;
                        existingMap.Height = surf.MaskRes;
                        existingMap.UnitsPerTexel = upt;
                        existingMap.Projection = maskProj;
                        existingMap.Texels = copy;
                    }
                    else
                    {
                        int newId = doc.NextBlendMapId();
                        doc.BlendMaps.Add(new VmapBlendMap
                        {
                            Id = newId,
                            Width = surf.MaskRes,
                            Height = surf.MaskRes,
                            UnitsPerTexel = upt,
                            Projection = maskProj,
                            Texels = copy,
                        });
                        face.BlendMapId = newId;
                    }
                    BakedBlendMapCount++;
                }

                BakedFaceCount++;
            }
        }

        return BakedFaceCount > 0;
    }

    private static IEnumerable<(int BrushId, int FaceIndex)> EnumerateTargetFaces(DecorSolvedSurface s)
    {
        if (s.SourceFaces.Count > 0)
        {
            for (int i = 0; i < s.SourceFaces.Count; i++)
                yield return s.SourceFaces[i];
        }
        else if (s.BrushId > 0 && s.FaceIndex >= 0)
        {
            yield return (s.BrushId, s.FaceIndex);
        }
    }
}

using System.Globalization;
using System.Numerics;
using System.Text;

namespace VortexArena.Formats.Vmap;

/// <summary>One relative block cell inside a <see cref="VmapSavedBuild"/> stamp (backlog K5).</summary>
public readonly record struct SavedBuildCell(
    int Dx,
    int Dy,
    int Dz,
    string Material,
    BlockShape Shape = BlockShape.Block,
    byte Rotation = 0,
    byte Flags = 0) : IComparable<SavedBuildCell>
{
    public int CompareTo(SavedBuildCell other)
    {
        int c = Dz.CompareTo(other.Dz);
        if (c != 0) return c;
        c = Dy.CompareTo(other.Dy);
        if (c != 0) return c;
        return Dx.CompareTo(other.Dx);
    }
}

/// <summary>One relative point entity stored inside a <see cref="VmapSavedBuild"/> stamp (backlog K5).</summary>
public sealed record SavedBuildEntity(
    string ClassName,
    Vector3 RelativeOrigin,
    IReadOnlyDictionary<string, string> Fields);

/// <summary>
/// Saved reusable block stamp (<c>.vbuild</c>, backlog K5, overhaul plan §8 mockup 6).
///
/// Stores relative block coordinates <c>(dx, dy, dz)</c>, material palette, optional relative point entities,
/// tags, and authored block size in a compact, deterministic text format suitable for version control and
/// sharing across maps.
/// </summary>
public sealed class VmapSavedBuild
{
    public const int FormatVersion = 1;
    public const string Extension = ".vbuild";
    public const int MaxCells = 65_536;
    public const int MaxEntities = 512;

    public VmapSavedBuild(
        string id,
        string name,
        int blockSize,
        IReadOnlyList<SavedBuildCell> cells,
        IReadOnlyList<string>? tags = null,
        IReadOnlyList<SavedBuildEntity>? entities = null,
        bool isBuiltIn = false)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Saved build name must not be empty.", nameof(name));

        Name = name.Trim();
        Id = string.IsNullOrWhiteSpace(id) ? Slugify(Name) : id.Trim();
        BlockSize = VmapBlockLayer.IsValidBlockSize(blockSize) ? blockSize : VmapBlockLayer.DefaultBlockSize;
        IsBuiltIn = isBuiltIn;

        var sortedCells = cells is null ? new List<SavedBuildCell>() : new List<SavedBuildCell>(cells.Count);
        if (cells is not null)
        {
            for (int i = 0; i < cells.Count; i++)
            {
                SavedBuildCell c = cells[i];
                if (!string.IsNullOrWhiteSpace(c.Material))
                {
                    sortedCells.Add(new SavedBuildCell(
                        c.Dx, c.Dy, c.Dz,
                        c.Material.Trim(),
                        Enum.IsDefined(c.Shape) ? c.Shape : BlockShape.Block,
                        (byte)(c.Rotation & 3),
                        c.Flags));
                }
            }
        }
        sortedCells.Sort();
        Cells = sortedCells.AsReadOnly();

        var tagList = new List<string>();
        if (tags is not null)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < tags.Count; i++)
            {
                string t = tags[i]?.Trim() ?? string.Empty;
                if (t.Length > 0 && seen.Add(t))
                    tagList.Add(t);
            }
        }
        Tags = tagList.AsReadOnly();

        var entList = new List<SavedBuildEntity>();
        if (entities is not null)
        {
            for (int i = 0; i < entities.Count; i++)
            {
                SavedBuildEntity e = entities[i];
                if (!string.IsNullOrWhiteSpace(e.ClassName))
                {
                    var fieldsCopy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (e.Fields is not null)
                    {
                        foreach (KeyValuePair<string, string> kv in e.Fields)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key))
                                fieldsCopy[kv.Key.Trim()] = kv.Value ?? string.Empty;
                        }
                    }
                    entList.Add(new SavedBuildEntity(e.ClassName.Trim(), e.RelativeOrigin, fieldsCopy));
                }
            }
        }
        Entities = entList.AsReadOnly();

        // Compute normalized cell footprint.
        if (Cells.Count == 0)
        {
            Size = new BlockCoord(0, 0, 0);
            PreviewRgba = 0x92969CFFu;
        }
        else
        {
            int maxX = 0, maxY = 0, maxZ = 0;
            for (int i = 0; i < Cells.Count; i++)
            {
                SavedBuildCell c = Cells[i];
                if (c.Dx > maxX) maxX = c.Dx;
                if (c.Dy > maxY) maxY = c.Dy;
                if (c.Dz > maxZ) maxZ = c.Dz;
            }
            Size = new BlockCoord(maxX + 1, maxY + 1, maxZ + 1);
            PreviewRgba = BlockMaterialCatalog.Resolve(Cells[0].Material).PreviewRgba;
        }
    }

    public string Id { get; }
    public string Name { get; }
    public IReadOnlyList<string> Tags { get; }
    public int BlockSize { get; }
    public IReadOnlyList<SavedBuildCell> Cells { get; }
    public IReadOnlyList<SavedBuildEntity> Entities { get; }
    public bool IsBuiltIn { get; }

    /// <summary>Bounding dimensions in cells (<c>X = width, Y = depth, Z = height</c>).</summary>
    public BlockCoord Size { get; }

    /// <summary>Representative RGBA tint derived from the stamp's primary block material.</summary>
    public uint PreviewRgba { get; }

    /// <summary>Short human summary such as <c>3×1×3 · 9 blocks</c>.</summary>
    public string Summary => Entities.Count > 0
        ? $"{Size.X}×{Size.Y}×{Size.Z} · {Cells.Count} blocks · {Entities.Count} ent"
        : $"{Size.X}×{Size.Y}×{Size.Z} · {Cells.Count} blocks";

    /// <summary>Convert an arbitrary display name into a clean lowercase filename/id slug.</summary>
    public static string Slugify(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "saved_build";

        var sb = new StringBuilder(name.Length);
        bool prevUnderscore = false;
        foreach (char ch in name.Trim())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevUnderscore = false;
            }
            else if (!prevUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }
        while (sb.Length > 0 && sb[^1] == '_')
            sb.Length--;
        return sb.Length > 0 ? sb.ToString() : "saved_build";
    }

    // =========================================================================
    //  Capture from document
    // =========================================================================

    /// <summary>
    /// Capture all non-empty blocks inside inclusive box <paramref name="min"/>..<paramref name="max"/>
    /// (plus any point entities whose origin falls inside the box's world AABB) into a normalized
    /// <see cref="VmapSavedBuild"/> rooted at relative <c>(0, 0, 0)</c>.
    /// </summary>
    public static VmapSavedBuild CaptureRegion(
        VmapDocument doc,
        BlockCoord cornerA,
        BlockCoord cornerB,
        string name,
        IReadOnlyList<string>? tags = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        BlockCoord min = BlockCoord.Min(cornerA, cornerB);
        BlockCoord max = BlockCoord.Max(cornerA, cornerB);

        VmapBlockLayer blocks = doc.Blocks;
        int bs = blocks.BlockSize;
        var capturedCells = new List<SavedBuildCell>();

        for (int z = min.Z; z <= max.Z; z++)
        for (int y = min.Y; y <= max.Y; y++)
        for (int x = min.X; x <= max.X; x++)
        {
            BlockCell cell = blocks.GetCell(x, y, z);
            if (cell.IsEmpty)
                continue;

            string mat = blocks.GetMaterialName(cell.MaterialIndex);
            capturedCells.Add(new SavedBuildCell(
                x - min.X,
                y - min.Y,
                z - min.Z,
                mat,
                cell.Shape,
                cell.NormalizedRotation,
                cell.Flags));
        }

        // Normalize cells tightly to their actual minimum occupied corner if the box had leading empty space,
        // while keeping min as anchor when any cells were captured at min.
        Vector3 worldMin = blocks.CellToWorldMin(min);
        Vector3 worldMax = blocks.CellToWorldMax(max);

        var capturedEntities = new List<SavedBuildEntity>();
        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity ent = doc.Entities[i];
            if (ent.IsBrushEntity
                || string.Equals(ent.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Vector3 origin = ent.Origin();
            if (origin.X < worldMin.X || origin.X > worldMax.X
                || origin.Y < worldMin.Y || origin.Y > worldMax.Y
                || origin.Z < worldMin.Z || origin.Z > worldMax.Z)
            {
                continue;
            }

            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> kv in ent.Fields)
            {
                if (kv.Key.Equals("classname", StringComparison.OrdinalIgnoreCase)
                    || kv.Key.Equals("origin", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                fields[kv.Key] = kv.Value;
            }

            capturedEntities.Add(new SavedBuildEntity(
                ent.ClassName,
                origin - worldMin,
                fields));
        }

        string cleanName = string.IsNullOrWhiteSpace(name) ? "Custom Build" : name.Trim();
        return new VmapSavedBuild(
            id: Slugify(cleanName),
            name: cleanName,
            blockSize: bs,
            cells: capturedCells,
            tags: tags ?? new[] { "custom" },
            entities: capturedEntities,
            isBuiltIn: false);
    }

    // =========================================================================
    //  Rotation & atomic stamping
    // =========================================================================

    /// <summary>
    /// Rotate a relative block cell around <c>+Z</c> by <paramref name="rotation"/> quarter-turns CCW
    /// (<c>0..3</c>), keeping the rotated footprint normalized in <c>[0..rotSizeX-1] × [0..rotSizeY-1]</c>
    /// and rotating the cell's own directional <see cref="SavedBuildCell.Rotation"/>.
    /// </summary>
    public static SavedBuildCell RotateCell(SavedBuildCell cell, int widthX, int depthY, byte rotation)
    {
        int r = rotation & 3;
        int rx, ry;
        switch (r)
        {
            case 1: // 90 deg CCW: (x, y) -> (depthY - 1 - y, x)
                rx = Math.Max(0, depthY - 1) - cell.Dy;
                ry = cell.Dx;
                break;
            case 2: // 180 deg: (x, y) -> (widthX - 1 - x, depthY - 1 - y)
                rx = Math.Max(0, widthX - 1) - cell.Dx;
                ry = Math.Max(0, depthY - 1) - cell.Dy;
                break;
            case 3: // 270 deg CCW: (x, y) -> (y, widthX - 1 - x)
                rx = cell.Dy;
                ry = Math.Max(0, widthX - 1) - cell.Dx;
                break;
            default:
                rx = cell.Dx;
                ry = cell.Dy;
                break;
        }

        byte nextRot = (byte)((cell.Rotation + r) & 3);
        return new SavedBuildCell(rx, ry, cell.Dz, cell.Material, cell.Shape, nextRot, cell.Flags);
    }

    /// <summary>Compute the rotated cell footprint <c>(WidthX, DepthY, HeightZ)</c> for <paramref name="rotation"/>.</summary>
    public BlockCoord RotatedSize(byte rotation)
        => (rotation & 1) != 0
            ? new BlockCoord(Size.Y, Size.X, Size.Z)
            : Size;

    /// <summary>Rotate a relative entity origin around the stamp's XY footprint by <paramref name="rotation"/> quarter-turns CCW.</summary>
    public static Vector3 RotateRelativeOrigin(Vector3 relPos, float worldWidthX, float worldDepthY, byte rotation)
    {
        return (rotation & 3) switch
        {
            1 => new Vector3(worldDepthY - relPos.Y, relPos.X, relPos.Z),
            2 => new Vector3(worldWidthX - relPos.X, worldDepthY - relPos.Y, relPos.Z),
            3 => new Vector3(relPos.Y, worldWidthX - relPos.X, relPos.Z),
            _ => relPos,
        };
    }

    /// <summary>
    /// Build ONE atomic, undoable op that stamps <paramref name="build"/> at block grid <paramref name="origin"/>
    /// with quarter-turn Z rotation <paramref name="rotation"/> (<c>0..3</c>).
    /// Returns a <see cref="SetBlocksBatchOp"/> when the build contains only blocks, or a
    /// <see cref="CompositeVmapOp"/> (implementing <see cref="IVmapBlockOp"/>) when the build also stamps
    /// relative entities — so both blocks and entities undo/redo atomically in ONE step.
    /// </summary>
    public static IVmapBlockOp BuildStampOp(
        VmapDocument doc,
        VmapSavedBuild build,
        BlockCoord origin,
        byte rotation = 0)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(build);

        byte rot = (byte)(rotation & 3);
        var entries = new List<(BlockCoord Coord, BlockCellSnapshot Cell)>(build.Cells.Count);

        for (int i = 0; i < build.Cells.Count; i++)
        {
            SavedBuildCell rotated = RotateCell(build.Cells[i], build.Size.X, build.Size.Y, rot);
            var targetCoord = new BlockCoord(origin.X + rotated.Dx, origin.Y + rotated.Dy, origin.Z + rotated.Dz);
            var snap = new BlockCellSnapshot(rotated.Material, rotated.Shape, rotated.Rotation, rotated.Flags);
            entries.Add((targetCoord, snap));
        }

        var blockOp = new SetBlocksBatchOp(entries);
        if (build.Entities.Count == 0)
            return blockOp;

        float scale = doc.Blocks.BlockSize / (float)Math.Max(1, build.BlockSize);
        float worldW = build.Size.X * (float)doc.Blocks.BlockSize;
        float worldD = build.Size.Y * (float)doc.Blocks.BlockSize;
        Vector3 originWorld = doc.Blocks.CellToWorldMin(origin);

        var entities = new List<VmapEntity>(build.Entities.Count);
        for (int i = 0; i < build.Entities.Count; i++)
        {
            SavedBuildEntity src = build.Entities[i];
            Vector3 scaledRel = src.RelativeOrigin * scale;
            Vector3 rotatedRel = RotateRelativeOrigin(scaledRel, worldW, worldD, rot);
            Vector3 worldPos = originWorld + rotatedRel;

            var ent = new VmapEntity { ClassName = src.ClassName };
            ent.Fields["classname"] = src.ClassName;
            foreach (KeyValuePair<string, string> kv in src.Fields)
                ent.Fields[kv.Key] = kv.Value;

            if (rot != 0 && ent.Fields.TryGetValue("angle", out string? rawAngle)
                && float.TryParse(rawAngle, NumberStyles.Float, CultureInfo.InvariantCulture, out float deg))
            {
                float newDeg = (deg + rot * 90f) % 360f;
                if (newDeg < 0f) newDeg += 360f;
                ent.Fields["angle"] = newDeg.ToString("0.#", CultureInfo.InvariantCulture);
            }

            ent.SetOrigin(worldPos);
            entities.Add(ent);
        }

        var addEnts = new AddObjectsOp(Array.Empty<VmapBrush>(), Array.Empty<VmapPatch>(), entities);
        return new CompositeVmapOp($"Stamp build \"{build.Name}\"", new IVmapOp[] { blockOp, addEnts });
    }

    // =========================================================================
    //  Deterministic .vbuild text format Serialize / Parse
    // =========================================================================

    /// <summary>Serialize this saved build into deterministic canonical <c>.vbuild</c> text.</summary>
    public string Serialize()
    {
        var sb = new StringBuilder(Math.Max(256, Cells.Count * 24));
        sb.Append("vbuild ").Append(FormatVersion).Append('\n');
        sb.Append("id ").Append(Quote(Id)).Append('\n');
        sb.Append("name ").Append(Quote(Name)).Append('\n');
        sb.Append("tags ").Append(Quote(string.Join(",", Tags))).Append('\n');
        sb.Append("blocksize ").Append(BlockSize.ToString(CultureInfo.InvariantCulture)).Append('\n');

        // Build deterministic sorted palette (1-indexed).
        var palette = new List<string>();
        var paletteIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var uniqueMats = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Cells.Count; i++)
            uniqueMats.Add(Cells[i].Material);
        foreach (string mat in uniqueMats)
        {
            palette.Add(mat);
            paletteIndex[mat] = palette.Count;
        }

        sb.Append("palette ").Append(palette.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        for (int i = 0; i < palette.Count; i++)
        {
            sb.Append("  ").Append((i + 1).ToString(CultureInfo.InvariantCulture))
              .Append(' ').Append(Quote(palette[i])).Append('\n');
        }

        sb.Append("cells ").Append(Cells.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        for (int i = 0; i < Cells.Count; i++)
        {
            SavedBuildCell c = Cells[i];
            int pIdx = paletteIndex[c.Material];
            sb.Append("  ")
              .Append(c.Dx.ToString(CultureInfo.InvariantCulture)).Append(' ')
              .Append(c.Dy.ToString(CultureInfo.InvariantCulture)).Append(' ')
              .Append(c.Dz.ToString(CultureInfo.InvariantCulture)).Append(' ')
              .Append(pIdx.ToString(CultureInfo.InvariantCulture)).Append(' ')
              .Append(((int)c.Shape).ToString(CultureInfo.InvariantCulture)).Append(' ')
              .Append(c.Rotation.ToString(CultureInfo.InvariantCulture)).Append(' ')
              .Append(c.Flags.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        if (Entities.Count > 0)
        {
            sb.Append("entities ").Append(Entities.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            for (int i = 0; i < Entities.Count; i++)
            {
                SavedBuildEntity e = Entities[i];
                var sortedKeys = e.Fields.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).ToArray();
                sb.Append("  ")
                  .Append(Quote(e.ClassName)).Append(' ')
                  .Append(FmtFloat(e.RelativeOrigin.X)).Append(' ')
                  .Append(FmtFloat(e.RelativeOrigin.Y)).Append(' ')
                  .Append(FmtFloat(e.RelativeOrigin.Z)).Append(' ')
                  .Append(sortedKeys.Length.ToString(CultureInfo.InvariantCulture)).Append('\n');

                for (int k = 0; k < sortedKeys.Length; k++)
                {
                    string key = sortedKeys[k];
                    sb.Append("    ").Append(Quote(key)).Append(' ').Append(Quote(e.Fields[key])).Append('\n');
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>Parse a <c>.vbuild</c> text payload, throwing <see cref="FormatException"/> on invalid input.</summary>
    public static VmapSavedBuild Parse(string text)
    {
        if (!TryParse(text, out VmapSavedBuild? build, out string? error) || build is null)
            throw new FormatException(error ?? "Invalid .vbuild format.");
        return build;
    }

    /// <summary>Try to parse a <c>.vbuild</c> text payload cleanly without throwing.</summary>
    public static bool TryParse(string? text, out VmapSavedBuild? build, out string? error)
    {
        build = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Saved build text is empty.";
            return false;
        }

        string[] rawLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int lineIdx = 0;

        string? NextNonEmptyLine()
        {
            while (lineIdx < rawLines.Length)
            {
                string trimmed = rawLines[lineIdx++].Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith("//", StringComparison.Ordinal))
                    continue;
                return trimmed;
            }
            return null;
        }

        string? header = NextNonEmptyLine();
        if (header is null)
        {
            error = "Missing vbuild header.";
            return false;
        }

        List<string> headerToks = TokenizeLine(header);
        if (headerToks.Count < 2
            || !string.Equals(headerToks[0], "vbuild", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(headerToks[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ver)
            || ver != FormatVersion)
        {
            error = $"Unsupported or malformed vbuild header: '{header}'.";
            return false;
        }

        string id = string.Empty;
        string name = string.Empty;
        var tags = new List<string>();
        int blockSize = VmapBlockLayer.DefaultBlockSize;
        var palette = new Dictionary<int, string>();
        var cells = new List<SavedBuildCell>();
        var entities = new List<SavedBuildEntity>();

        while (NextNonEmptyLine() is { } line)
        {
            List<string> toks = TokenizeLine(line);
            if (toks.Count == 0)
                continue;

            string verb = toks[0].ToLowerInvariant();
            switch (verb)
            {
                case "id":
                    if (toks.Count >= 2) id = toks[1];
                    break;

                case "name":
                    if (toks.Count >= 2) name = toks[1];
                    break;

                case "tags":
                    if (toks.Count >= 2 && toks[1].Length > 0)
                    {
                        foreach (string t in toks[1].Split(',', StringSplitOptions.RemoveEmptyEntries))
                        {
                            string clean = t.Trim();
                            if (clean.Length > 0) tags.Add(clean);
                        }
                    }
                    break;

                case "blocksize":
                    if (toks.Count < 2
                        || !int.TryParse(toks[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bs)
                        || !VmapBlockLayer.IsValidBlockSize(bs))
                    {
                        error = $"Invalid blocksize line: '{line}'.";
                        return false;
                    }
                    blockSize = bs;
                    break;

                case "palette":
                    if (toks.Count < 2
                        || !int.TryParse(toks[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int palCount)
                        || palCount < 0 || palCount > 4096)
                    {
                        error = $"Invalid palette count: '{line}'.";
                        return false;
                    }
                    for (int i = 0; i < palCount; i++)
                    {
                        string? pLine = NextNonEmptyLine();
                        if (pLine is null)
                        {
                            error = "Unexpected end of vbuild inside palette.";
                            return false;
                        }
                        List<string> pToks = TokenizeLine(pLine);
                        if (pToks.Count < 2
                            || !int.TryParse(pToks[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pIdx)
                            || pIdx <= 0)
                        {
                            error = $"Malformed palette entry: '{pLine}'.";
                            return false;
                        }
                        palette[pIdx] = pToks[1];
                    }
                    break;

                case "cells":
                    if (toks.Count < 2
                        || !int.TryParse(toks[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cellCount)
                        || cellCount < 0 || cellCount > MaxCells)
                    {
                        error = $"Invalid cell count: '{line}'.";
                        return false;
                    }
                    for (int i = 0; i < cellCount; i++)
                    {
                        string? cLine = NextNonEmptyLine();
                        if (cLine is null)
                        {
                            error = "Unexpected end of vbuild inside cells.";
                            return false;
                        }
                        List<string> cToks = TokenizeLine(cLine);
                        if (cToks.Count < 7
                            || !TryInt(cToks[0], out int dx)
                            || !TryInt(cToks[1], out int dy)
                            || !TryInt(cToks[2], out int dz)
                            || !TryInt(cToks[3], out int matIdx)
                            || !TryInt(cToks[4], out int shapeInt)
                            || !TryInt(cToks[5], out int rotInt)
                            || !TryInt(cToks[6], out int flagsInt))
                        {
                            error = $"Malformed cell line: '{cLine}'.";
                            return false;
                        }
                        if (!palette.TryGetValue(matIdx, out string? matName))
                        {
                            error = $"Cell references unknown palette index {matIdx}.";
                            return false;
                        }
                        var shape = (BlockShape)shapeInt;
                        if (!Enum.IsDefined(shape))
                        {
                            error = $"Cell references unknown BlockShape {shapeInt}.";
                            return false;
                        }
                        cells.Add(new SavedBuildCell(dx, dy, dz, matName, shape, (byte)(rotInt & 3), (byte)(flagsInt & 0xFF)));
                    }
                    break;

                case "entities":
                    if (toks.Count < 2
                        || !int.TryParse(toks[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int entCount)
                        || entCount < 0 || entCount > MaxEntities)
                    {
                        error = $"Invalid entities count: '{line}'.";
                        return false;
                    }
                    for (int i = 0; i < entCount; i++)
                    {
                        string? eLine = NextNonEmptyLine();
                        if (eLine is null)
                        {
                            error = "Unexpected end of vbuild inside entities.";
                            return false;
                        }
                        List<string> eToks = TokenizeLine(eLine);
                        if (eToks.Count < 5
                            || !TryFloat(eToks[1], out float ox)
                            || !TryFloat(eToks[2], out float oy)
                            || !TryFloat(eToks[3], out float oz)
                            || !TryInt(eToks[4], out int kvCount)
                            || kvCount < 0 || kvCount > 128)
                        {
                            error = $"Malformed entity line: '{eLine}'.";
                            return false;
                        }

                        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (int k = 0; k < kvCount; k++)
                        {
                            string? kvLine = NextNonEmptyLine();
                            if (kvLine is null)
                            {
                                error = "Unexpected end of vbuild inside entity fields.";
                                return false;
                            }
                            List<string> kvToks = TokenizeLine(kvLine);
                            if (kvToks.Count < 2)
                            {
                                error = $"Malformed entity field line: '{kvLine}'.";
                                return false;
                            }
                            fields[kvToks[0]] = kvToks[1];
                        }

                        entities.Add(new SavedBuildEntity(eToks[0], new Vector3(ox, oy, oz), fields));
                    }
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Missing saved build name.";
            return false;
        }

        build = new VmapSavedBuild(id, name, blockSize, cells, tags, entities, isBuiltIn: false);
        return true;
    }

    private static bool TryInt(string s, out int v)
        => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);

    private static bool TryFloat(string s, out float v)
        => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && float.IsFinite(v);

    private static string FmtFloat(float v)
    {
        float clean = MathF.Abs(v) < 1e-5f ? 0f : v;
        return clean.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string Quote(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c is '"' or '\\')
                sb.Append('\\').Append(c);
            else if (c == '\n')
                sb.Append("\\n");
            else if (c == '\r')
                sb.Append("\\r");
            else
                sb.Append(c);
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static List<string> TokenizeLine(string line)
    {
        var tokens = new List<string>(8);
        int i = 0;
        int len = line.Length;
        while (i < len)
        {
            while (i < len && char.IsWhiteSpace(line[i]))
                i++;
            if (i >= len)
                break;

            if (line[i] == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < len && line[i] != '"')
                {
                    if (line[i] == '\\' && i + 1 < len)
                    {
                        i++;
                        sb.Append(line[i] switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            _ => line[i],
                        });
                    }
                    else
                    {
                        sb.Append(line[i]);
                    }
                    i++;
                }
                if (i < len && line[i] == '"')
                    i++;
                tokens.Add(sb.ToString());
            }
            else
            {
                int start = i;
                while (i < len && !char.IsWhiteSpace(line[i]))
                    i++;
                tokens.Add(line[start..i]);
            }
        }
        return tokens;
    }
}

/// <summary>
/// Built-in starter <see cref="VmapSavedBuild"/> stamps shipped with the Blocks workspace (backlog K5).
/// </summary>
public static class VmapSavedBuildCatalog
{
    private static readonly IReadOnlyList<VmapSavedBuild> BuiltInList = BuildStarters();

    /// <summary>Four starter stamps: Archway Gate, Stair Flight, Cover Bunker, and Jump Pad Alcove.</summary>
    public static IReadOnlyList<VmapSavedBuild> BuiltIns => BuiltInList;

    private static IReadOnlyList<VmapSavedBuild> BuildStarters()
    {
        return new[]
        {
            BuildArchwayGate(),
            BuildStairFlight(),
            BuildCoverBunker(),
            BuildJumpPadAlcove(),
        };
    }

    private static VmapSavedBuild BuildArchwayGate()
    {
        // 3 wide (X: 0..2), 1 deep (Y: 0), 3 tall (Z: 0..2)
        // Left & right stone pillars, central arch header, frame cap, and warm overhead lantern light.
        var cells = new List<SavedBuildCell>
        {
            new(0, 0, 0, "stone", BlockShape.Pillar),
            new(0, 0, 1, "stone", BlockShape.Pillar),
            new(0, 0, 2, "frame", BlockShape.Block),
            new(1, 0, 2, "stone", BlockShape.Arch, Rotation: 1),
            new(2, 0, 0, "stone", BlockShape.Pillar),
            new(2, 0, 1, "stone", BlockShape.Pillar),
            new(2, 0, 2, "frame", BlockShape.Block),
        };
        var entities = new List<SavedBuildEntity>
        {
            new("light", new Vector3(48f, 16f, 80f), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["light"] = "220",
                ["_color"] = "1 0.78 0.45",
            }),
        };
        return new VmapSavedBuild(
            id: "archway_gate",
            name: "Archway Gate",
            blockSize: 32,
            cells: cells,
            tags: new[] { "architecture", "doorway", "starter" },
            entities: entities,
            isBuiltIn: true);
    }

    private static VmapSavedBuild BuildStairFlight()
    {
        // 4 long (X: 0..3), 2 wide (Y: 0..1), 4 tall (Z: 0..3) walkable staircase rising along +X.
        var cells = new List<SavedBuildCell>();
        for (int step = 0; step < 4; step++)
        {
            for (int y = 0; y < 2; y++)
            {
                // Solid structural fill underneath each stair step
                for (int z = 0; z < step; z++)
                    cells.Add(new SavedBuildCell(step, y, z, "stone", BlockShape.Block));

                // Walkable stair piece on top
                cells.Add(new SavedBuildCell(step, y, step, "floor", BlockShape.Stairs, Rotation: 0));
            }
        }

        return new VmapSavedBuild(
            id: "stair_flight",
            name: "Stair Flight",
            blockSize: 32,
            cells: cells,
            tags: new[] { "traversal", "stairs", "starter" },
            entities: null,
            isBuiltIn: true);
    }

    private static VmapSavedBuild BuildCoverBunker()
    {
        // 4 wide (X: 0..3), 3 deep (Y: 0..2), 3 tall (Z: 0..2) tactical arena cover bunker with window slit & roof.
        var cells = new List<SavedBuildCell>();

        // Floor pad
        for (int x = 0; x < 4; x++)
        for (int y = 0; y < 3; y++)
            cells.Add(new SavedBuildCell(x, y, 0, "floor", BlockShape.Slab));

        // Front waist-high cover wall + corner pillars + side walls + window slit
        cells.Add(new SavedBuildCell(0, 0, 1, "brick", BlockShape.Block));
        cells.Add(new SavedBuildCell(1, 0, 1, "brick", BlockShape.Slab));
        cells.Add(new SavedBuildCell(2, 0, 1, "brick", BlockShape.Slab));
        cells.Add(new SavedBuildCell(3, 0, 1, "brick", BlockShape.Block));

        cells.Add(new SavedBuildCell(0, 1, 1, "brick", BlockShape.Block));
        cells.Add(new SavedBuildCell(3, 1, 1, "brick", BlockShape.Block));

        cells.Add(new SavedBuildCell(0, 0, 2, "frame", BlockShape.Pillar));
        cells.Add(new SavedBuildCell(1, 0, 2, "window", BlockShape.Block));
        cells.Add(new SavedBuildCell(2, 0, 2, "window", BlockShape.Block));
        cells.Add(new SavedBuildCell(3, 0, 2, "frame", BlockShape.Pillar));

        // Roof slab overhang
        for (int x = 0; x < 4; x++)
        for (int y = 0; y < 3; y++)
            cells.Add(new SavedBuildCell(x, y, 3, "roof", BlockShape.Slab));

        return new VmapSavedBuild(
            id: "cover_bunker",
            name: "Cover Bunker",
            blockSize: 32,
            cells: cells,
            tags: new[] { "combat", "cover", "starter" },
            entities: null,
            isBuiltIn: true);
    }

    private static VmapSavedBuild BuildJumpPadAlcove()
    {
        // 3×3×3 recessed metal-framed alcove with floor pad, back frame wall, corner lamps, and point light.
        var cells = new List<SavedBuildCell>();

        // Recessed floor
        for (int x = 0; x < 3; x++)
        for (int y = 0; y < 3; y++)
            cells.Add(new SavedBuildCell(x, y, 0, x == 1 && y == 1 ? "metal" : "floor", BlockShape.Block));

        // Back wall + side trims
        for (int z = 1; z <= 2; z++)
        {
            cells.Add(new SavedBuildCell(0, 2, z, "frame", BlockShape.Block));
            cells.Add(new SavedBuildCell(1, 2, z, "metal", BlockShape.Block));
            cells.Add(new SavedBuildCell(2, 2, z, "frame", BlockShape.Block));
        }
        cells.Add(new SavedBuildCell(0, 1, 1, "trim", BlockShape.Slab));
        cells.Add(new SavedBuildCell(2, 1, 1, "trim", BlockShape.Slab));

        // Accent lamps on upper corners
        cells.Add(new SavedBuildCell(0, 2, 3, "lamp", BlockShape.Block));
        cells.Add(new SavedBuildCell(2, 2, 3, "lamp", BlockShape.Block));
        cells.Add(new SavedBuildCell(1, 2, 3, "frame", BlockShape.Slab, Flags: BlockCell.FlagTopHalf));

        var entities = new List<SavedBuildEntity>
        {
            new("light", new Vector3(48f, 48f, 88f), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["light"] = "240",
                ["_color"] = "0.55 0.85 1",
            }),
        };

        return new VmapSavedBuild(
            id: "jumppad_alcove",
            name: "Jump Pad Alcove",
            blockSize: 32,
            cells: cells,
            tags: new[] { "gameplay", "vertical", "starter" },
            entities: entities,
            isBuiltIn: true);
    }
}

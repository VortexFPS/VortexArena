using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// The <c>.vmap</c> file: one UTF-8 text file per map, read and written here.
///
/// <para><b>Why one file.</b> A mapper's source is one <c>.map</c>; the compiled output is one <c>.bsp</c>.
/// This is both of those at once, so it is one <c>.vmap</c>. The earlier design was a container — a directory
/// while editing, a zip when shipping — which duplicated a job the game already does: a <c>.pk3dir</c> IS the
/// loose-files layout and a <c>.pk3</c> IS the zipped one, so a map ended up at
/// <c>stormkeep.pk3dir/maps/stormkeep.vmap/geometry.json</c>: two containers, one purpose. The pk3 is the
/// container now, and this is a file inside it, filling the slot the <c>.bsp</c> fills today.</para>
///
/// <para><b>Why text, and why not JSON.</b> Measured on the shipped maps, the JSON form was 9-10x larger than
/// the same data written compactly — 22 MB for stormkeep, 476 MB for catharsis — and the overhead was
/// SCAFFOLDING, not precision: every float sat on its own indented line, 454 bytes per face for about 70
/// bytes of digits. 476 MB is also past what GitHub will accept in a single file, so the format's own stated
/// goal (deterministic bytes "so .vmaps merge in git") was unreachable for the section that dominated it.
/// Compact text is 2.36 MB for stormkeep with the SAME round-trip floats, and it measured smaller than packed
/// binary — most values are short (<c>0</c>, <c>-1</c>, small ints) while binary spends four bytes on each
/// regardless. Binary would have cost readability and bought nothing.</para>
///
/// <para><b>The grammar.</b> Line-oriented and prefix-coded. Blank lines and <c>//</c> comments are ignored.
/// A record that carries sub-records is followed by them, exactly as a <c>.map</c> brush is followed by its
/// faces:</para>
/// <code>
///   // vmap 3                            magic and version; must be the first non-blank line (4 with meshes)
///   map "key" "value"                    manifest entry
///   mat &lt;index&gt; "material"               material table, referenced by index from faces and patches
///   grp &lt;id&gt; &lt;hidden&gt; "name"             group
///   b   &lt;id&gt; &lt;detail&gt; &lt;contents&gt; &lt;submodel&gt; &lt;tool&gt; &lt;group&gt;
///   f   &lt;nx ny nz d&gt; &lt;mat&gt; &lt;surf&gt; &lt;cont&gt; &lt;blend&gt; &lt;ux uy uz  vx vy vz  ou ov&gt;      face of the last b
///       optional suffix for compiler imports: classic|brushDef &lt;p0 p1 p2 row0 row1&gt; (five triples, optionally followed by image width and height)
///   l   &lt;mat&gt; &lt;mode&gt; &lt;chan&gt; &lt;ux uy uz  vx vy vz  ou ov&gt;                          layer above the last f
///   p   &lt;id&gt; &lt;mat&gt; &lt;w&gt; &lt;h&gt; &lt;surf&gt; &lt;cont&gt; &lt;group&gt;
///   c   &lt;x y z&gt; &lt;u v&gt;                    control point of the last p; w*h of them follow
///   m   &lt;id&gt; &lt;mat&gt; &lt;surf&gt; &lt;cont&gt; &lt;submodel&gt;                                  mesh compiled into the source map
///   v   &lt;x y z&gt; &lt;nx ny nz&gt; &lt;u v&gt;         vertex of the last m
///   t   &lt;a b c&gt;...                       triangles of the last m, up to sixteen on a line
///   e   &lt;id&gt; &lt;group&gt; "classname"
///   k   "key" "value"                    key of the last e
///   eb  &lt;id&gt;...                          brushes the last e owns
///   ep  &lt;id&gt;...                          patches the last e owns
///   x   &lt;id&gt; &lt;w&gt; &lt;h&gt; &lt;unitsPerTexel&gt; &lt;ux uy uz  vx vy vz  ou ov&gt;                  blend map
///   d   &lt;base64&gt;                         deflated texels of the last x, split across lines
/// </code>
///
/// <para><b>Determinism.</b> Invariant culture, round-trip floats, fixed field order, entity keys sorted
/// ordinal, and the material table in first-encounter order — appending rather than re-sorting, so adding a
/// material does not renumber every face that referenced the ones before it. Two saves of unchanged data are
/// byte-identical.</para>
/// </summary>
public static class VmapText
{
    /// <summary>The highest version this reader accepts, and what the writer emits for a document with meshes.</summary>
    public const int Version = 4;

    /// <summary>What the writer emits otherwise, so a map without meshes still opens in an older build.</summary>
    private const int MeshlessVersion = 3;

    // A map imported from a .bsp says 4 even without meshes: there, 3 means they were dropped and must be fetched.
    private static int WrittenVersion(VmapDocument doc) => doc.Meshes.Count > 0
        || doc.FormatVersion >= Version && doc.Manifest.SourceKind.Equals("bsp", StringComparison.OrdinalIgnoreCase)
            ? Version : MeshlessVersion;

    /// <summary>Triangles per <c>t</c> line.</summary>
    private const int TrianglesPerLine = 16;

    /// <summary>The first non-blank line of every <c>.vmap</c>, and how a file is recognised as one.</summary>
    public const string Magic = "// vmap";

    /// <summary>Base64 characters per <c>d</c> line, so a painted face diffs line-by-line rather than as one blob.</summary>
    private const int Base64LineLength = 120;

    /// <summary>Refuse a texel blob that claims more than this once inflated.</summary>
    private const int MaxBlendBytes = 64 * 1024 * 1024;

    /// <summary>True when these bytes look like a <c>.vmap</c> text file rather than a zip or a directory.</summary>
    public static bool LooksLikeVmapText(ReadOnlySpan<byte> bytes)
    {
        // Skip a UTF-8 BOM: not written here, but a mapper's editor may have added one.
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];
        if (bytes.Length < Magic.Length)
            return false;
        for (int i = 0; i < Magic.Length; i++)
            if (bytes[i] != (byte)Magic[i])
                return false;
        return true;
    }

    // =============================================================================================
    //  Writing
    // =============================================================================================

    /// <summary>Serialize a document to the text form.</summary>
    public static string Write(VmapDocument doc) => Write(doc, includeBlendMaps: true);

    /// <summary>
    /// Serialize a document to the text form, optionally omitting the deflated <c>x</c>/<c>d</c> blend-map
    /// blocks so <see cref="VmapBuildCache.ComputeDocumentHash"/> can hash canonical uncompressed blend payloads
    /// in sorted id order without depending on platform zlib output bytes.
    /// </summary>
    internal static string Write(VmapDocument doc, bool includeBlendMaps)
    {
        ArgumentNullException.ThrowIfNull(doc);

        var sb = new StringBuilder(1 << 20);
        sb.Append(Magic).Append(' ').Append(WrittenVersion(doc)).Append('\n');
        if (doc.Manifest.Name.Length > 0)
            sb.Append("// ").Append(doc.Manifest.Name).Append('\n');
        sb.Append('\n');

        WriteManifest(sb, doc);

        // The table is built before anything references it, in the order the document mentions each material.
        var materials = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (VmapBrush b in doc.Brushes)
            foreach (VmapFace f in b.Faces)
                foreach (VmapFaceLayer layer in f.Layers)
                    Intern(materials, layer.Material);
        foreach (VmapPatch p in doc.Patches)
            Intern(materials, p.Material);
        foreach (VmapMesh m in doc.Meshes)
            Intern(materials, m.Material);

        if (materials.Count > 0)
        {
            sb.Append('\n');
            foreach (KeyValuePair<string, int> kv in materials.OrderBy(kv => kv.Value))
                sb.Append("mat ").Append(kv.Value).Append(' ').Append(Quote(kv.Key)).Append('\n');
        }

        if (doc.Groups.Count > 0)
        {
            sb.Append('\n');
            foreach (VmapGroup g in doc.Groups)
                sb.Append("grp ").Append(g.Id).Append(' ').Append(g.Hidden ? 1 : 0)
                    .Append(' ').Append(Quote(g.Name)).Append('\n');
        }

        WriteBrushes(sb, doc, materials);
        WritePatches(sb, doc, materials);
        WriteMeshes(sb, doc, materials);
        WriteEntities(sb, doc);
        if (includeBlendMaps)
            WriteBlendMaps(sb, doc);
        WriteBlocks(sb, doc);
        WriteDecor(sb, doc);

        return sb.ToString();
    }

    private static void Intern(Dictionary<string, int> materials, string name)
    {
        if (!materials.ContainsKey(name))
            materials[name] = materials.Count;
    }

    private static void WriteManifest(StringBuilder sb, VmapDocument doc)
    {
        void Key(string key, string value)
        {
            if (value.Length > 0)
                sb.Append("map ").Append(Quote(key)).Append(' ').Append(Quote(value)).Append('\n');
        }

        Key("name", doc.Manifest.Name);
        Key("title", doc.Manifest.Title);
        Key("sourceKind", doc.Manifest.SourceKind);
        Key("sourcePath", doc.Manifest.SourcePath);
        Key("sourceHash", doc.Manifest.SourceHash);
    }

    private static void WriteBrushes(StringBuilder sb, VmapDocument doc, Dictionary<string, int> materials)
    {
        foreach (VmapBrush b in doc.Brushes)
        {
            sb.Append("\nb ").Append(b.Id).Append(' ').Append(b.IsDetail ? 1 : 0)
                .Append(' ').Append(b.ContentFlags).Append(' ').Append(b.SubmodelIndex)
                .Append(' ').Append(b.IsToolBrush ? 1 : 0).Append(' ').Append(b.GroupId).Append('\n');

            foreach (VmapFace f in b.Faces)
            {
                VmapFaceLayer baseLayer = f.Layers[0];
                sb.Append("f ");
                Vec3(sb, f.Plane.Normal);
                sb.Append(' ').Append(F(f.Plane.Dist))
                    .Append(' ').Append(materials[baseLayer.Material])
                    .Append(' ').Append(f.SurfaceFlags).Append(' ').Append(f.ContentFlags)
                    .Append(' ').Append(f.BlendMapId).Append(' ');
                Projection(sb, baseLayer.Projection);
                // Older readers already ignore trailing face fields. Retire
                // source values as soon as geometry or UV edits supersede them.
                if (f.CompilerSource?.ForFace(f) is { } src)
                {
                    sb.Append(src.Classic ? " classic " : " brushDef ");
                    Vec3(sb, src.A);
                    Vec3(sb.Append(' '), src.B);
                    Vec3(sb.Append(' '), src.C);
                    Vec3(sb.Append(' '), src.U);
                    Vec3(sb.Append(' '), src.V);
                    if (src.Classic && (src.Width != MapSourceReader.DefaultTextureSize ||
                                        src.Height != MapSourceReader.DefaultTextureSize))
                        sb.Append(' ').Append(src.Width).Append(' ').Append(src.Height);
                }
                sb.Append('\n');

                for (int i = 1; i < f.Layers.Count; i++)
                {
                    VmapFaceLayer l = f.Layers[i];
                    sb.Append("l ").Append(materials[l.Material]).Append(' ').Append((int)l.Blend)
                        .Append(' ').Append(l.WeightChannel).Append(' ');
                    Projection(sb, l.Projection);
                    sb.Append('\n');
                }
            }
        }
    }

    private static void WritePatches(StringBuilder sb, VmapDocument doc, Dictionary<string, int> materials)
    {
        foreach (VmapPatch p in doc.Patches)
        {
            sb.Append("\np ").Append(p.Id).Append(' ').Append(materials[p.Material])
                .Append(' ').Append(p.Width).Append(' ').Append(p.Height)
                .Append(' ').Append(p.SurfaceFlags).Append(' ').Append(p.ContentFlags)
                .Append(' ').Append(p.GroupId).Append('\n');

            for (int i = 0; i < p.Controls.Count; i++)
            {
                sb.Append("c ");
                Vec3(sb, p.Controls[i]);
                Vector2 uv = i < p.ControlUvs.Count ? p.ControlUvs[i] : Vector2.Zero;
                sb.Append(' ').Append(F(uv.X)).Append(' ').Append(F(uv.Y)).Append('\n');
            }
        }
    }

    private static void WriteMeshes(StringBuilder sb, VmapDocument doc, Dictionary<string, int> materials)
    {
        foreach (VmapMesh m in doc.Meshes)
        {
            if (!m.IsValid)
                continue;
            sb.Append("\nm ").Append(m.Id).Append(' ').Append(materials[m.Material])
                .Append(' ').Append(m.SurfaceFlags).Append(' ').Append(m.ContentFlags)
                .Append(' ').Append(m.SubmodelIndex).Append('\n');
            for (int i = 0; i < m.Positions.Count; i++)
            {
                sb.Append("v ");
                Vec3(sb, m.Positions[i]);
                Vec3(sb.Append(' '), m.Normals[i]);
                sb.Append(' ').Append(F(m.Uvs[i].X)).Append(' ').Append(F(m.Uvs[i].Y)).Append('\n');
            }
            for (int at = 0; at < m.Indices.Count; at += TrianglesPerLine * 3)
            {
                sb.Append('t');
                for (int i = at; i < Math.Min(at + TrianglesPerLine * 3, m.Indices.Count); i++)
                    sb.Append(' ').Append(m.Indices[i]);
                sb.Append('\n');
            }
        }
    }

    private static void WriteEntities(StringBuilder sb, VmapDocument doc)
    {
        foreach (VmapEntity e in doc.Entities)
        {
            sb.Append("\ne ").Append(e.Id).Append(' ').Append(e.GroupId)
                .Append(' ').Append(Quote(e.ClassName)).Append('\n');

            // Sorted, so unchanged data round-trips byte-identically whatever order the dictionary iterates.
            // classname is on the header and is not repeated here.
            foreach (string key in e.Fields.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (key.Equals("classname", StringComparison.OrdinalIgnoreCase))
                    continue;
                sb.Append("k ").Append(Quote(key)).Append(' ').Append(Quote(e.Fields[key])).Append('\n');
            }

            if (e.BrushIds.Count > 0)
                Ids(sb, "eb", e.BrushIds);
            if (e.PatchIds.Count > 0)
                Ids(sb, "ep", e.PatchIds);
        }
    }

    private static void WriteBlendMaps(StringBuilder sb, VmapDocument doc)
    {
        foreach (VmapBlendMap m in doc.BlendMaps)
        {
            if (!m.IsValid)
                continue;

            sb.Append("\nx ").Append(m.Id).Append(' ').Append(m.Width).Append(' ').Append(m.Height)
                .Append(' ').Append(F(m.UnitsPerTexel)).Append(' ');
            Projection(sb, m.Projection);
            sb.Append('\n');

            // Deflated first: a blend map is mostly zeroes until it is painted and mostly flat where it is, so
            // this runs 50-100x — which is what keeps a painted face around a kilobyte in the file rather than
            // the 85 KB raw base64 would cost.
            string encoded = Convert.ToBase64String(Deflate(m.Texels));
            for (int at = 0; at < encoded.Length; at += Base64LineLength)
                sb.Append("d ")
                    .Append(encoded, at, Math.Min(Base64LineLength, encoded.Length - at))
                    .Append('\n');
        }
    }

    private static void WriteBlocks(StringBuilder sb, VmapDocument doc)
    {
        VmapBlockLayer blocks = doc.Blocks;
        if (blocks.TotalBlockCount == 0 || blocks.Chunks.Count == 0)
            return;

        // Compact palette in deterministic first-encounter order across sorted chunks so writing, reading,
        // and writing again always produces byte-identical output and drops unused palette entries.
        var sortedChunks = new List<VmapBlockChunk>(blocks.Chunks.Values);
        sortedChunks.Sort(static (a, b) => a.Coord.CompareTo(b.Coord));

        var paletteRemap = new Dictionary<ushort, ushort>();
        var usedPalette = new List<string>();
        foreach (VmapBlockChunk chunk in sortedChunks)
        {
            if (chunk.IsEmpty)
                continue;
            ReadOnlySpan<BlockCell> cells = chunk.Cells;
            for (int i = 0; i < cells.Length; i++)
            {
                ushort oldIdx = cells[i].MaterialIndex;
                if (oldIdx == 0 || paletteRemap.ContainsKey(oldIdx))
                    continue;
                string name = blocks.GetMaterialName(oldIdx);
                if (name.Length == 0)
                    continue;
                usedPalette.Add(name);
                paletteRemap[oldIdx] = (ushort)usedPalette.Count;
            }
        }

        if (usedPalette.Count == 0)
            return;

        sb.Append("\nblocks {\n");
        sb.Append("  blocksize ").Append(blocks.BlockSize).Append('\n');
        sb.Append("  palette {\n");
        for (int i = 0; i < usedPalette.Count; i++)
            sb.Append("    ").Append(i + 1).Append(' ').Append(Quote(usedPalette[i])).Append('\n');
        sb.Append("  }\n");

        foreach (VmapBlockChunk chunk in sortedChunks)
        {
            if (chunk.IsEmpty)
                continue;

            ReadOnlySpan<BlockCell> cells = chunk.Cells;
            sb.Append("  chunk ")
                .Append(chunk.Coord.Cx).Append(' ')
                .Append(chunk.Coord.Cy).Append(' ')
                .Append(chunk.Coord.Cz).Append(" {\n");

            int i = 0;
            while (i < cells.Length)
            {
                BlockCell cell = cells[i];
                if (cell.IsEmpty || !paletteRemap.TryGetValue(cell.MaterialIndex, out ushort newMat))
                {
                    i++;
                    continue;
                }

                int start = i;
                i++;
                while (i < cells.Length && cells[i] == cell)
                    i++;

                int count = i - start;
                sb.Append("    r ").Append(start).Append(' ').Append(count).Append(' ').Append(newMat);
                if (cell.Shape != BlockShape.Block || cell.Rotation != 0 || cell.Flags != 0)
                    sb.Append(' ').Append((int)cell.Shape).Append(' ').Append(cell.Rotation).Append(' ').Append(cell.Flags);
                sb.Append('\n');
            }

            sb.Append("  }\n");
        }

        sb.Append("}\n");
    }

    private static void WriteDecor(StringBuilder sb, VmapDocument doc)
    {
        VmapDecorState decor = doc.Decor;
        if (decor.IsEmpty)
            return;

        DecorRecipeState r = decor.Recipe;
        bool hasRecipeFields =
            r.ThemeId.Length > 0
            || r.VariantId.Length > 0
            || r.Seed != DecorRecipeState.DefaultSeed
            || !DecorRoomOverride.FloatEquals(r.Detail, DecorRecipeState.DefaultDetail)
            || !DecorRoomOverride.FloatEquals(r.Wear, DecorRecipeState.DefaultWear)
            || !DecorRoomOverride.FloatEquals(r.Clutter, DecorRecipeState.DefaultClutter)
            || !DecorRoomOverride.FloatEquals(r.Greenery, DecorRecipeState.DefaultGreenery)
            || !DecorRoomOverride.FloatEquals(r.LightWarmth, DecorRecipeState.DefaultLightWarmth)
            || !DecorRoomOverride.FloatEquals(r.Brightness, DecorRecipeState.DefaultBrightness)
            || r.KeepItems != DecorRecipeState.DefaultKeepItems
            || r.KeepCustomTextures != DecorRecipeState.DefaultKeepCustomTextures
            || r.KeepCustomLights != DecorRecipeState.DefaultKeepCustomLights
            || r.Districts != DecorDistrictMode.Auto
            || !DecorRoomOverride.FloatEquals(r.TeamColours, DecorRecipeState.DefaultTeamColours);

        sb.Append("\ndecor {\n");

        if (hasRecipeFields)
        {
            sb.Append("  recipe {\n");
            if (r.ThemeId.Length > 0)
                sb.Append("    theme ").Append(Quote(r.ThemeId)).Append('\n');
            if (r.VariantId.Length > 0)
                sb.Append("    variant ").Append(Quote(r.VariantId)).Append('\n');
            if (r.Seed != DecorRecipeState.DefaultSeed)
                sb.Append("    seed ").Append(r.Seed).Append('\n');
            sb.Append("    dials ")
                .Append(F(r.Detail)).Append(' ')
                .Append(F(r.Wear)).Append(' ')
                .Append(F(r.Clutter)).Append(' ')
                .Append(F(r.Greenery)).Append(' ')
                .Append(F(r.LightWarmth)).Append(' ')
                .Append(F(r.Brightness)).Append('\n');
            sb.Append("    keep ")
                .Append(r.KeepItems ? 1 : 0).Append(' ')
                .Append(r.KeepCustomTextures ? 1 : 0).Append(' ')
                .Append(r.KeepCustomLights ? 1 : 0).Append('\n');
            if (r.Districts != DecorDistrictMode.Auto)
                sb.Append("    districts ").Append(r.Districts.ToString().ToLowerInvariant()).Append('\n');
            if (!DecorRoomOverride.FloatEquals(r.TeamColours, DecorRecipeState.DefaultTeamColours))
                sb.Append("    teamtint ").Append(F(r.TeamColours)).Append('\n');
            sb.Append("  }\n");
        }

        if (decor.Corrections.Count > 0)
        {
            var sortedCorr = new List<DecorCorrection>(decor.Corrections);
            sortedCorr.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.TargetKey, b.TargetKey));
            for (int i = 0; i < sortedCorr.Count; i++)
            {
                DecorCorrection c = sortedCorr[i];
                sb.Append("  correction ")
                    .Append(Quote(c.TargetKey)).Append(' ')
                    .Append(Quote(c.OverrideClass)).Append(' ')
                    .Append(Quote(c.RoomName)).Append(' ')
                    .Append(Quote(c.RoomRole)).Append(' ')
                    .Append(c.Ignore ? 1 : 0).Append('\n');
            }
        }

        if (r.RoomOverrides.Count > 0)
        {
            var sortedRooms = new List<DecorRoomOverride>(r.RoomOverrides);
            sortedRooms.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.RoomKey, b.RoomKey));
            for (int i = 0; i < sortedRooms.Count; i++)
            {
                DecorRoomOverride ro = sortedRooms[i];
                sb.Append("  room ").Append(Quote(ro.RoomKey)).Append(' ')
                    .Append(ro.ThemeId is null ? "-" : Quote(ro.ThemeId)).Append(' ')
                    .Append(ro.VariantId is null ? "-" : Quote(ro.VariantId)).Append(' ')
                    .Append(ro.Seed.HasValue ? ro.Seed.Value.ToString(CultureInfo.InvariantCulture) : "-").Append(' ')
                    .Append(ro.Detail.HasValue ? F(ro.Detail.Value) : "-").Append(' ')
                    .Append(ro.Wear.HasValue ? F(ro.Wear.Value) : "-").Append(' ')
                    .Append(ro.Clutter.HasValue ? F(ro.Clutter.Value) : "-").Append(' ')
                    .Append(ro.Greenery.HasValue ? F(ro.Greenery.Value) : "-").Append(' ')
                    .Append(ro.LightWarmth.HasValue ? F(ro.LightWarmth.Value) : "-").Append(' ')
                    .Append(ro.Brightness.HasValue ? F(ro.Brightness.Value) : "-").Append(' ');

                string hidden = ro.HiddenLayers.Count == 0
                    ? string.Empty
                    : string.Join(",", ro.HiddenLayers.OrderBy(static s => s, StringComparer.Ordinal));
                sb.Append(Quote(hidden)).Append('\n');
            }
        }

        if (r.PieceOverrides.Count > 0)
        {
            var sortedPieces = new List<DecorPieceOverride>(r.PieceOverrides);
            sortedPieces.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.PieceId, b.PieceId));
            for (int i = 0; i < sortedPieces.Count; i++)
            {
                DecorPieceOverride po = sortedPieces[i];
                sb.Append("  piece ")
                    .Append(Quote(po.PieceId)).Append(' ')
                    .Append(po.Pinned ? 1 : 0).Append(' ')
                    .Append(po.RemovedCode).Append(' ')
                    .Append(Quote(po.SwapModuleOrPropId)).Append(' ');
                Vec3(sb, po.NudgeOffset);
                sb.Append(' ').Append(F(po.YawOffsetDeg)).Append(' ')
                    .Append(po.LightIntensityOverride.HasValue ? F(po.LightIntensityOverride.Value) : "-")
                    .Append('\n');
                // Only moved or resized pieces have this line. It adds to the 'piece' line above it.
                if (po.MovedTo is null && po.Scale == 1f)
                    continue;
                sb.Append("  moved ").Append(Quote(po.PieceId)).Append(' ')
                    .Append(po.MovedTo.HasValue ? 1 : 0).Append(' ');
                Vec3(sb, po.MovedTo ?? Vector3.Zero);
                sb.Append(' ');
                Vec3(sb, po.MovedNormal);
                sb.Append(' ').Append(F(po.Scale)).Append('\n');
            }
        }

        for (int i = 0; i < r.PlacedPieces.Count; i++)
        {
            DecorPlacedPiece pp = r.PlacedPieces[i];
            sb.Append("  placed ").Append(Quote(pp.Id)).Append(' ').Append(Quote(pp.KitId)).Append(' ');
            Vec3(sb, pp.Position);
            sb.Append(' ');
            Vec3(sb, pp.Normal);
            sb.Append(' ').Append(F(pp.YawDeg)).Append(' ').Append(F(pp.Scale)).Append(' ')
                .Append(pp.Seed.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(pp.LightIntensity.HasValue ? F(pp.LightIntensity.Value) : "-").Append('\n');
        }

        for (int i = 0; i < r.PaintedMasks.Count; i++)
        {
            DecorPaintedMaskChannel m = r.PaintedMasks[i];
            sb.Append("  mask ")
                .Append(Quote(m.TargetKey)).Append(' ')
                .Append(Quote(m.Channel)).Append(' ');
            Vec3(sb, m.Center);
            sb.Append(' ').Append(F(m.Radius))
                .Append(' ').Append(F(m.Strength)).Append('\n');
        }

        sb.Append("}\n");
    }

    private static void Ids(StringBuilder sb, string code, List<int> ids)
    {
        sb.Append(code);
        foreach (int id in ids)
            sb.Append(' ').Append(id);
        sb.Append('\n');
    }

    private static void Vec3(StringBuilder sb, Vector3 v)
        => sb.Append(F(v.X)).Append(' ').Append(F(v.Y)).Append(' ').Append(F(v.Z));

    private static void Projection(StringBuilder sb, VmapTexProjection p)
    {
        Vec3(sb, p.AxisU);
        sb.Append(' ');
        Vec3(sb, p.AxisV);
        sb.Append(' ').Append(F(p.OffsetU)).Append(' ').Append(F(p.OffsetV));
    }

    /// <summary>Round-trip float formatting. Lossy would drift a plane every time a map was saved.</summary>
    private static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>
    /// Quote a string as one token. Materials and spawn values are user text and hold spaces; without this a
    /// space would split into two tokens and shift every field after it.
    /// </summary>
    private static string Quote(string? s)
    {
        s ??= string.Empty;
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                default: sb.Append(c); break;
            }
        sb.Append('"');
        return sb.ToString();
    }

    // =============================================================================================
    //  Reading
    // =============================================================================================

    /// <summary>Alias for <see cref="Read"/>.</summary>
    public static VmapDocument Parse(string text) => Read(text);

    /// <summary>
    /// Parse the text form. Throws <see cref="AssetParseException"/> with the LINE NUMBER on anything
    /// malformed — a map that will not load has to say where, or the mapper is diffing a two-megabyte file by
    /// eye.
    /// </summary>
    public static VmapDocument Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var doc = new VmapDocument();
        var materials = new List<string>();
        VmapBrush? brush = null;
        VmapFace? face = null;
        VmapPatch? patch = null;
        VmapMesh? mesh = null;
        VmapEntity? entity = null;
        VmapBlendMap? blend = null;
        StringBuilder? blendData = null;
        BlockParseState blockState = BlockParseState.None;
        var blockPalette = new Dictionary<int, ushort>();
        ChunkCoord activeChunk = default;
        bool loadedAnyBlocks = false;
        DecorParseState decorState = DecorParseState.None;
        bool loadedAnyDecor = false;
        bool sawHeader = false;
        int lineNumber = 0;

        void FlushBlend()
        {
            if (blend is null || blendData is null)
                return;
            byte[] texels = Inflate(Convert.FromBase64String(blendData.ToString()), blend.Width * blend.Height * 4);
            if (texels.Length != blend.Width * blend.Height * 4)
                throw Fail(lineNumber, $"blend map {blend.Id} texels do not match its {blend.Width}x{blend.Height}");
            blend.Texels = texels;
            doc.BlendMaps.Add(blend);
            blend = null;
            blendData = null;
        }

        foreach (string raw in text.Split('\n'))
        {
            lineNumber++;
            ReadOnlySpan<char> line = raw.AsSpan().Trim();
            if (line.Length > 0 && line[0] == '﻿')
                line = line[1..];

            if (line.Length == 0)
                continue;
            if (line.StartsWith("//"))
            {
                if (sawHeader)
                    continue;
                // The header comment IS the version gate, so it is read rather than skipped.
                string[] head = line.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (head.Length >= 3 && head[1] == "vmap")
                {
                    if (!int.TryParse(head[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                        throw Fail(lineNumber, $"unreadable format version '{head[2]}'");
                    if (v > Version)
                        throw Fail(lineNumber,
                            $"format version {v} is newer than this build supports ({Version})");
                    doc.FormatVersion = v;
                    sawHeader = true;
                }
                continue;
            }

            if (!sawHeader)
                throw Fail(lineNumber, $"not a .vmap: expected '{Magic} {Version}' first");

            if (blockState != BlockParseState.None || line.StartsWith("blocks"))
            {
                string[] peek = TokenizeBlocks(raw, lineNumber);
                if (blockState != BlockParseState.None || (peek.Length > 0 && peek[0] == "blocks"))
                {
                    FlushBlend();
                    brush = null;
                    face = null;
                    patch = null;
                    mesh = null;
                    entity = null;
                    ParseBlocksLine(doc, peek, lineNumber, ref blockState, blockPalette, ref activeChunk, ref loadedAnyBlocks);
                    continue;
                }
            }

            if (decorState != DecorParseState.None || line.StartsWith("decor"))
            {
                string[] peek = TokenizeBlocks(raw, lineNumber);
                if (decorState != DecorParseState.None || (peek.Length > 0 && peek[0] == "decor"))
                {
                    FlushBlend();
                    brush = null;
                    face = null;
                    patch = null;
                    mesh = null;
                    entity = null;
                    ParseDecorLine(doc, peek, lineNumber, ref decorState, ref loadedAnyDecor);
                    continue;
                }
            }

            string[] tok = Tokenize(raw, lineNumber);
            if (tok.Length == 0)
                continue;

            switch (tok[0])
            {
                case "map":
                    Need(tok, 3, lineNumber);
                    ApplyManifest(doc, tok[1], tok[2]);
                    break;

                case "mat":
                {
                    Need(tok, 3, lineNumber);
                    int index = Int(tok[1], lineNumber);
                    if (index != materials.Count)
                        throw Fail(lineNumber, $"material table is out of order: expected {materials.Count}, got {index}");
                    materials.Add(tok[2]);
                    break;
                }

                case "grp":
                    Need(tok, 4, lineNumber);
                    doc.Groups.Add(new VmapGroup
                    {
                        Id = Int(tok[1], lineNumber),
                        Hidden = Int(tok[2], lineNumber) != 0,
                        Name = tok[3],
                    });
                    break;

                case "b":
                    Need(tok, 7, lineNumber);
                    FlushBlend();
                    face = null;
                    patch = null;
                    mesh = null;
                    entity = null;
                    brush = new VmapBrush
                    {
                        Id = Int(tok[1], lineNumber),
                        IsDetail = Int(tok[2], lineNumber) != 0,
                        ContentFlags = Int(tok[3], lineNumber),
                        SubmodelIndex = Int(tok[4], lineNumber),
                        IsToolBrush = Int(tok[5], lineNumber) != 0,
                        GroupId = Int(tok[6], lineNumber),
                    };
                    doc.Brushes.Add(brush);
                    break;

                case "f":
                {
                    Need(tok, 17, lineNumber);
                    if (brush is null)
                        throw Fail(lineNumber, "a face outside a brush");
                    face = new VmapFace
                    {
                        Plane = new VmapPlane(ReadVec3(tok, 1, lineNumber), Float(tok[4], lineNumber)),
                        Material = Material(materials, tok[5], lineNumber),
                        SurfaceFlags = Int(tok[6], lineNumber),
                        ContentFlags = Int(tok[7], lineNumber),
                        BlendMapId = Int(tok[8], lineNumber),
                        Projection = ReadProjection(tok, 9, lineNumber),
                    };
                    // Files written before the plain warpzone opening counted as drawn call its brush a tool.
                    if (brush.IsToolBrush && VmapBrush.IsWarpzoneWindow(face.Material))
                        brush.IsToolBrush = false;
                    if (tok.Length > 17 && tok[17] is "classic" or "brushDef")
                    {
                        Need(tok, 33, lineNumber);
                        int width = MapSourceReader.DefaultTextureSize, height = width;
                        if (tok.Length > 33 && tok[17] == "classic")
                        {
                            Need(tok, 35, lineNumber);
                            width = Int(tok[33], lineNumber);
                            height = Int(tok[34], lineNumber);
                            if (width is < 1 or > 32768 || height is < 1 or > 32768)
                                throw Fail(lineNumber, "invalid classic texture dimensions");
                        }
                        face.CompilerSource = new(ReadVec3(tok, 18, lineNumber), ReadVec3(tok, 21, lineNumber),
                            ReadVec3(tok, 24, lineNumber), tok[17] == "classic",
                            ReadVec3(tok, 27, lineNumber), ReadVec3(tok, 30, lineNumber), width, height);
                    }
                    brush.Faces.Add(face);
                    break;
                }

                case "l":
                {
                    Need(tok, 12, lineNumber);
                    if (face is null)
                        throw Fail(lineNumber, "a layer outside a face");
                    face.Layers.Add(new VmapFaceLayer
                    {
                        Material = Material(materials, tok[1], lineNumber),
                        Blend = (VmapBlend)Int(tok[2], lineNumber),
                        WeightChannel = Int(tok[3], lineNumber),
                        Projection = ReadProjection(tok, 4, lineNumber),
                    });
                    break;
                }

                case "p":
                    Need(tok, 8, lineNumber);
                    FlushBlend();
                    brush = null;
                    face = null;
                    mesh = null;
                    entity = null;
                    patch = new VmapPatch
                    {
                        Id = Int(tok[1], lineNumber),
                        Material = Material(materials, tok[2], lineNumber),
                        Width = Int(tok[3], lineNumber),
                        Height = Int(tok[4], lineNumber),
                        SurfaceFlags = Int(tok[5], lineNumber),
                        ContentFlags = Int(tok[6], lineNumber),
                        GroupId = Int(tok[7], lineNumber),
                    };
                    doc.Patches.Add(patch);
                    break;

                case "c":
                    Need(tok, 6, lineNumber);
                    if (patch is null)
                        throw Fail(lineNumber, "a control point outside a patch");
                    patch.Controls.Add(ReadVec3(tok, 1, lineNumber));
                    patch.ControlUvs.Add(new Vector2(Float(tok[4], lineNumber), Float(tok[5], lineNumber)));
                    break;

                case "m":
                    Need(tok, 6, lineNumber);
                    FlushBlend();
                    brush = null;
                    face = null;
                    patch = null;
                    entity = null;
                    mesh = new VmapMesh
                    {
                        Id = Int(tok[1], lineNumber),
                        Material = Material(materials, tok[2], lineNumber),
                        SurfaceFlags = Int(tok[3], lineNumber),
                        ContentFlags = Int(tok[4], lineNumber),
                        SubmodelIndex = Int(tok[5], lineNumber),
                    };
                    doc.Meshes.Add(mesh);
                    break;

                case "v":
                    Need(tok, 9, lineNumber);
                    if (mesh is null)
                        throw Fail(lineNumber, "a vertex outside a mesh");
                    mesh.Positions.Add(ReadVec3(tok, 1, lineNumber));
                    mesh.Normals.Add(ReadVec3(tok, 4, lineNumber));
                    mesh.Uvs.Add(new Vector2(Float(tok[7], lineNumber), Float(tok[8], lineNumber)));
                    break;

                case "t":
                    if (mesh is null)
                        throw Fail(lineNumber, "triangles outside a mesh");
                    if (tok.Length < 4 || (tok.Length - 1) % 3 != 0)
                        throw Fail(lineNumber, "a triangle line needs three corners per triangle");
                    for (int i = 1; i < tok.Length; i++)
                    {
                        int corner = Int(tok[i], lineNumber);
                        if ((uint)corner >= (uint)mesh.Positions.Count)
                            throw Fail(lineNumber, $"triangle corner {corner} is not a vertex of mesh {mesh.Id}");
                        mesh.Indices.Add(corner);
                    }
                    break;

                case "e":
                    Need(tok, 4, lineNumber);
                    FlushBlend();
                    brush = null;
                    face = null;
                    patch = null;
                    mesh = null;
                    entity = new VmapEntity
                    {
                        Id = Int(tok[1], lineNumber),
                        GroupId = Int(tok[2], lineNumber),
                        ClassName = tok[3],
                    };
                    // The hoisted property and the key have to stay in step — that is VmapEntity's contract,
                    // and every writer downstream reads the key.
                    if (entity.ClassName.Length > 0)
                        entity.Fields["classname"] = entity.ClassName;
                    doc.Entities.Add(entity);
                    break;

                case "k":
                    Need(tok, 3, lineNumber);
                    if (entity is null)
                        throw Fail(lineNumber, "an entity key outside an entity");
                    entity.Fields[tok[1]] = tok[2];
                    break;

                case "eb":
                    if (entity is null)
                        throw Fail(lineNumber, "owned brushes outside an entity");
                    for (int i = 1; i < tok.Length; i++)
                        entity.BrushIds.Add(Int(tok[i], lineNumber));
                    break;

                case "ep":
                    if (entity is null)
                        throw Fail(lineNumber, "owned patches outside an entity");
                    for (int i = 1; i < tok.Length; i++)
                        entity.PatchIds.Add(Int(tok[i], lineNumber));
                    break;

                case "x":
                {
                    Need(tok, 13, lineNumber);
                    FlushBlend();
                    brush = null;
                    face = null;
                    patch = null;
                    mesh = null;
                    entity = null;

                    int w = Int(tok[2], lineNumber);
                    int h = Int(tok[3], lineNumber);
                    if (w <= 0 || h <= 0 || (long)w * h * 4 > MaxBlendBytes)
                        throw Fail(lineNumber, $"blend map size {w}x{h} is out of range");

                    blend = new VmapBlendMap
                    {
                        Id = Int(tok[1], lineNumber),
                        Width = w,
                        Height = h,
                        UnitsPerTexel = Float(tok[4], lineNumber),
                        Projection = ReadProjection(tok, 5, lineNumber),
                    };
                    blendData = new StringBuilder();
                    break;
                }

                case "d":
                    Need(tok, 2, lineNumber);
                    if (blendData is null)
                        throw Fail(lineNumber, "blend texels outside a blend map");
                    blendData.Append(tok[1]);
                    break;

                default:
                    throw Fail(lineNumber, $"unknown record '{tok[0]}'");
            }
        }

        FlushBlend();
        if (blockState != BlockParseState.None)
            throw Fail(lineNumber, "unterminated 'blocks' section (missing '}')");
        if (decorState != DecorParseState.None)
            throw Fail(lineNumber, "unterminated 'decor' section (missing '}')");
        if (loadedAnyBlocks)
            doc.Blocks.BumpBlockVersion();
        if (loadedAnyDecor)
            doc.Decor.BumpDecorVersion();
        foreach (VmapBrush b in doc.Brushes)
            b.MarkNoContents();
        return doc;
    }

    private enum BlockParseState
    {
        None,
        BlocksExpectOpen,
        Blocks,
        PaletteExpectOpen,
        Palette,
        ChunkExpectOpen,
        Chunk,
    }

    private static void ParseBlocksLine(
        VmapDocument doc,
        string[] tokens,
        int lineNumber,
        ref BlockParseState state,
        Dictionary<int, ushort> blockPalette,
        ref ChunkCoord activeChunk,
        ref bool loadedAnyBlocks)
    {
        int i = 0;
        while (i < tokens.Length)
        {
            string t = tokens[i];
            if (t == ";")
            {
                i++;
                continue;
            }

            switch (state)
            {
                case BlockParseState.None:
                    if (t != "blocks")
                        throw Fail(lineNumber, $"unexpected token '{t}' before 'blocks'");
                    i++;
                    state = BlockParseState.BlocksExpectOpen;
                    break;

                case BlockParseState.BlocksExpectOpen:
                    if (t != "{")
                        throw Fail(lineNumber, $"expected '{{' after 'blocks', got '{t}'");
                    i++;
                    blockPalette.Clear();
                    state = BlockParseState.Blocks;
                    break;

                case BlockParseState.Blocks:
                    if (t == "}")
                    {
                        i++;
                        state = BlockParseState.None;
                    }
                    else if (t == "blocksize")
                    {
                        if (i + 1 >= tokens.Length)
                            throw Fail(lineNumber, "'blocksize' needs a value (16, 32, or 64)");
                        int bs = Int(tokens[i + 1], lineNumber);
                        if (!VmapBlockLayer.IsValidBlockSize(bs))
                            throw Fail(lineNumber, $"invalid blocksize {bs} (expected 16, 32, or 64)");
                        doc.Blocks.LoadBlockSize(bs);
                        i += 2;
                    }
                    else if (t == "palette")
                    {
                        i++;
                        state = BlockParseState.PaletteExpectOpen;
                    }
                    else if (t == "chunk")
                    {
                        if (i + 3 >= tokens.Length)
                            throw Fail(lineNumber, "'chunk' needs Cx Cy Cz coordinates");
                        int cx = Int(tokens[i + 1], lineNumber);
                        int cy = Int(tokens[i + 2], lineNumber);
                        int cz = Int(tokens[i + 3], lineNumber);
                        activeChunk = new ChunkCoord(cx, cy, cz);
                        i += 4;
                        state = BlockParseState.ChunkExpectOpen;
                    }
                    else
                    {
                        throw Fail(lineNumber, $"unknown record '{t}' inside 'blocks'");
                    }
                    break;

                case BlockParseState.PaletteExpectOpen:
                    if (t != "{")
                        throw Fail(lineNumber, $"expected '{{' after 'palette', got '{t}'");
                    i++;
                    state = BlockParseState.Palette;
                    break;

                case BlockParseState.Palette:
                    if (t == "}")
                    {
                        i++;
                        state = BlockParseState.Blocks;
                    }
                    else
                    {
                        if (i + 1 >= tokens.Length)
                            throw Fail(lineNumber, "block palette entry needs '<index> \"<material>\"'");
                        int rawIdx = Int(t, lineNumber);
                        if (rawIdx <= 0 || rawIdx >= ushort.MaxValue)
                            throw Fail(lineNumber, $"block palette index {rawIdx} is out of range");
                        string matName = tokens[i + 1];
                        ushort interned = doc.Blocks.InternMaterial(matName);
                        if (interned == 0)
                            throw Fail(lineNumber, $"block palette entry {rawIdx} has an empty material name");
                        blockPalette[rawIdx] = interned;
                        i += 2;
                    }
                    break;

                case BlockParseState.ChunkExpectOpen:
                    if (t != "{")
                        throw Fail(lineNumber, $"expected '{{' after 'chunk', got '{t}'");
                    i++;
                    state = BlockParseState.Chunk;
                    break;

                case BlockParseState.Chunk:
                    if (t == "}")
                    {
                        i++;
                        state = BlockParseState.Blocks;
                    }
                    else if (t == "r")
                    {
                        // r <startIdx> <count> <matIdx> [<shape> <rot> <flags>]
                        if (i + 3 >= tokens.Length)
                            throw Fail(lineNumber, "'r' run record needs startIndex, count, and materialIndex");
                        int startIdx = Int(tokens[i + 1], lineNumber);
                        int count = Int(tokens[i + 2], lineNumber);
                        int rawMat = Int(tokens[i + 3], lineNumber);
                        if (startIdx < 0 || count <= 0 || startIdx + count > VmapBlockChunk.CellCount)
                            throw Fail(lineNumber, $"block run [{startIdx}..{startIdx + count}) exceeds chunk bounds (0..4096)");
                        if (!blockPalette.TryGetValue(rawMat, out ushort matIdx))
                            throw Fail(lineNumber, $"block material index {rawMat} is not in the block palette");

                        i += 4;
                        BlockShape shape = BlockShape.Block;
                        byte rot = 0, flags = 0;
                        if (i < tokens.Length && IsNumericToken(tokens[i]))
                        {
                            if (i + 2 >= tokens.Length)
                                throw Fail(lineNumber, "block run shape extension needs shape, rotation, and flags");
                            int rawShape = Int(tokens[i], lineNumber);
                            int rawRot = Int(tokens[i + 1], lineNumber);
                            int rawFlags = Int(tokens[i + 2], lineNumber);
                            if (rawShape < 0 || rawShape > (int)BlockShape.Arch)
                                throw Fail(lineNumber, $"invalid block shape {rawShape}");
                            if (rawRot < 0 || rawRot > 3)
                                throw Fail(lineNumber, $"invalid block rotation {rawRot}");
                            if (rawFlags < 0 || rawFlags > byte.MaxValue)
                                throw Fail(lineNumber, $"invalid block flags {rawFlags}");
                            shape = (BlockShape)rawShape;
                            rot = (byte)rawRot;
                            flags = (byte)rawFlags;
                            i += 3;
                        }

                        var cell = new BlockCell(matIdx, shape, rot, flags);
                        BlockCoord baseCoord = activeChunk.MinBlock;
                        for (int k = 0; k < count; k++)
                        {
                            VmapBlockChunk.FromLinearIndex(startIdx + k, out int lx, out int ly, out int lz);
                            doc.Blocks.SetCellInternal(baseCoord.X + lx, baseCoord.Y + ly, baseCoord.Z + lz, cell);
                        }
                        loadedAnyBlocks = true;
                    }
                    else if (t == "c")
                    {
                        // c <lx> <ly> <lz> <matIdx> [<shape> <rot> <flags>]
                        if (i + 4 >= tokens.Length)
                            throw Fail(lineNumber, "'c' cell record needs lx, ly, lz, and materialIndex");
                        int lx = Int(tokens[i + 1], lineNumber);
                        int ly = Int(tokens[i + 2], lineNumber);
                        int lz = Int(tokens[i + 3], lineNumber);
                        int rawMat = Int(tokens[i + 4], lineNumber);
                        if ((uint)lx >= VmapBlockLayer.ChunkSize || (uint)ly >= VmapBlockLayer.ChunkSize || (uint)lz >= VmapBlockLayer.ChunkSize)
                            throw Fail(lineNumber, $"block local coord ({lx},{ly},{lz}) is outside 0..15");
                        if (!blockPalette.TryGetValue(rawMat, out ushort matIdx))
                            throw Fail(lineNumber, $"block material index {rawMat} is not in the block palette");

                        i += 5;
                        BlockShape shape = BlockShape.Block;
                        byte rot = 0, flags = 0;
                        if (i < tokens.Length && IsNumericToken(tokens[i]))
                        {
                            if (i + 2 >= tokens.Length)
                                throw Fail(lineNumber, "block cell shape extension needs shape, rotation, and flags");
                            int rawShape = Int(tokens[i], lineNumber);
                            int rawRot = Int(tokens[i + 1], lineNumber);
                            int rawFlags = Int(tokens[i + 2], lineNumber);
                            if (rawShape < 0 || rawShape > (int)BlockShape.Arch)
                                throw Fail(lineNumber, $"invalid block shape {rawShape}");
                            if (rawRot < 0 || rawRot > 3)
                                throw Fail(lineNumber, $"invalid block rotation {rawRot}");
                            if (rawFlags < 0 || rawFlags > byte.MaxValue)
                                throw Fail(lineNumber, $"invalid block flags {rawFlags}");
                            shape = (BlockShape)rawShape;
                            rot = (byte)rawRot;
                            flags = (byte)rawFlags;
                            i += 3;
                        }

                        var cell = new BlockCell(matIdx, shape, rot, flags);
                        BlockCoord baseCoord = activeChunk.MinBlock;
                        doc.Blocks.SetCellInternal(baseCoord.X + lx, baseCoord.Y + ly, baseCoord.Z + lz, cell);
                        loadedAnyBlocks = true;
                    }
                    else
                    {
                        throw Fail(lineNumber, $"unknown record '{t}' inside block chunk");
                    }
                    break;
            }
        }
    }

    private enum DecorParseState
    {
        None,
        DecorExpectOpen,
        Decor,
        RecipeExpectOpen,
        Recipe,
    }

    private static void ParseDecorLine(
        VmapDocument doc,
        string[] tokens,
        int lineNumber,
        ref DecorParseState state,
        ref bool loadedAnyDecor)
    {
        int i = 0;
        while (i < tokens.Length)
        {
            string t = tokens[i];
            if (t == ";")
            {
                i++;
                continue;
            }

            switch (state)
            {
                case DecorParseState.None:
                    if (t != "decor")
                        throw Fail(lineNumber, $"unexpected token '{t}' before 'decor'");
                    i++;
                    state = DecorParseState.DecorExpectOpen;
                    break;

                case DecorParseState.DecorExpectOpen:
                    if (t != "{")
                        throw Fail(lineNumber, $"expected '{{' after 'decor', got '{t}'");
                    i++;
                    state = DecorParseState.Decor;
                    loadedAnyDecor = true;
                    break;

                case DecorParseState.Decor:
                    if (t == "}")
                    {
                        i++;
                        state = DecorParseState.None;
                    }
                    else if (t == "recipe")
                    {
                        i++;
                        state = DecorParseState.RecipeExpectOpen;
                    }
                    else if (t == "correction")
                    {
                        if (i + 5 >= tokens.Length)
                            throw Fail(lineNumber, "'correction' needs targetKey, overrideClass, roomName, roomRole, ignore");
                        doc.Decor.Corrections.Add(new DecorCorrection
                        {
                            TargetKey = tokens[i + 1],
                            OverrideClass = tokens[i + 2],
                            RoomName = tokens[i + 3],
                            RoomRole = tokens[i + 4],
                            Ignore = Int(tokens[i + 5], lineNumber) != 0,
                        });
                        i += 6;
                    }
                    else if (t == "room")
                    {
                        if (i + 11 >= tokens.Length)
                            throw Fail(lineNumber, "'room' override needs 11 fields");
                        var ro = new DecorRoomOverride
                        {
                            RoomKey = tokens[i + 1],
                            ThemeId = tokens[i + 2] == "-" ? null : tokens[i + 2],
                            VariantId = tokens[i + 3] == "-" ? null : tokens[i + 3],
                            Seed = tokens[i + 4] == "-" ? null : Int(tokens[i + 4], lineNumber),
                            Detail = tokens[i + 5] == "-" ? null : Float(tokens[i + 5], lineNumber),
                            Wear = tokens[i + 6] == "-" ? null : Float(tokens[i + 6], lineNumber),
                            Clutter = tokens[i + 7] == "-" ? null : Float(tokens[i + 7], lineNumber),
                            Greenery = tokens[i + 8] == "-" ? null : Float(tokens[i + 8], lineNumber),
                            LightWarmth = tokens[i + 9] == "-" ? null : Float(tokens[i + 9], lineNumber),
                            Brightness = tokens[i + 10] == "-" ? null : Float(tokens[i + 10], lineNumber),
                        };
                        string hiddenCsv = tokens[i + 11];
                        if (!string.IsNullOrEmpty(hiddenCsv))
                        {
                            foreach (string layer in hiddenCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                                ro.HiddenLayers.Add(layer);
                        }
                        doc.Decor.Recipe.RoomOverrides.Add(ro);
                        i += 12;
                    }
                    else if (t == "piece")
                    {
                        if (i + 9 >= tokens.Length)
                            throw Fail(lineNumber, "'piece' override needs 9 fields");
                        doc.Decor.Recipe.PieceOverrides.Add(new DecorPieceOverride
                        {
                            PieceId = tokens[i + 1],
                            Pinned = Int(tokens[i + 2], lineNumber) != 0,
                            RemovedCode = Int(tokens[i + 3], lineNumber),
                            SwapModuleOrPropId = tokens[i + 4],
                            NudgeOffset = new Vector3(
                                Float(tokens[i + 5], lineNumber),
                                Float(tokens[i + 6], lineNumber),
                                Float(tokens[i + 7], lineNumber)),
                            YawOffsetDeg = Float(tokens[i + 8], lineNumber),
                            LightIntensityOverride = tokens[i + 9] == "-" ? null : Float(tokens[i + 9], lineNumber),
                        });
                        i += 10;
                    }
                    else if (t == "moved")
                    {
                        if (i + 9 >= tokens.Length)
                            throw Fail(lineNumber, "'moved' needs pieceId, hasPosition, x, y, z, nx, ny, nz, scale");
                        DecorPieceOverride moved = doc.Decor.FindPieceOverride(tokens[i + 1])
                            ?? throw Fail(lineNumber, $"'moved' names '{tokens[i + 1]}', which has no 'piece' line");
                        if (Int(tokens[i + 2], lineNumber) != 0)
                            moved.MovedTo = new Vector3(
                                Float(tokens[i + 3], lineNumber),
                                Float(tokens[i + 4], lineNumber),
                                Float(tokens[i + 5], lineNumber));
                        moved.MovedNormal = new Vector3(
                            Float(tokens[i + 6], lineNumber),
                            Float(tokens[i + 7], lineNumber),
                            Float(tokens[i + 8], lineNumber));
                        moved.Scale = Float(tokens[i + 9], lineNumber);
                        i += 10;
                    }
                    else if (t == "placed")
                    {
                        if (i + 12 >= tokens.Length)
                            throw Fail(lineNumber, "'placed' needs id, kitId, x, y, z, nx, ny, nz, yaw, scale, seed, light");
                        doc.Decor.Recipe.PlacedPieces.Add(new DecorPlacedPiece
                        {
                            Id = tokens[i + 1],
                            KitId = tokens[i + 2],
                            Position = new Vector3(
                                Float(tokens[i + 3], lineNumber),
                                Float(tokens[i + 4], lineNumber),
                                Float(tokens[i + 5], lineNumber)),
                            Normal = new Vector3(
                                Float(tokens[i + 6], lineNumber),
                                Float(tokens[i + 7], lineNumber),
                                Float(tokens[i + 8], lineNumber)),
                            YawDeg = Float(tokens[i + 9], lineNumber),
                            Scale = Float(tokens[i + 10], lineNumber),
                            Seed = Int(tokens[i + 11], lineNumber),
                            LightIntensity = tokens[i + 12] == "-" ? null : Float(tokens[i + 12], lineNumber),
                        });
                        i += 13;
                    }
                    else if (t == "mask")
                    {
                        if (i + 7 >= tokens.Length)
                            throw Fail(lineNumber, "'mask' needs targetKey, channel, cx, cy, cz, radius, strength");
                        doc.Decor.Recipe.PaintedMasks.Add(new DecorPaintedMaskChannel
                        {
                            TargetKey = tokens[i + 1],
                            Channel = tokens[i + 2],
                            Center = new Vector3(
                                Float(tokens[i + 3], lineNumber),
                                Float(tokens[i + 4], lineNumber),
                                Float(tokens[i + 5], lineNumber)),
                            Radius = Float(tokens[i + 6], lineNumber),
                            Strength = Float(tokens[i + 7], lineNumber),
                        });
                        i += 8;
                    }
                    else
                    {
                        throw Fail(lineNumber, $"unknown record '{t}' inside 'decor'");
                    }
                    break;

                case DecorParseState.RecipeExpectOpen:
                    if (t != "{")
                        throw Fail(lineNumber, $"expected '{{' after 'recipe', got '{t}'");
                    i++;
                    state = DecorParseState.Recipe;
                    break;

                case DecorParseState.Recipe:
                    if (t == "}")
                    {
                        i++;
                        state = DecorParseState.Decor;
                    }
                    else if (t == "theme")
                    {
                        if (i + 1 >= tokens.Length)
                            throw Fail(lineNumber, "'theme' needs a theme id");
                        doc.Decor.Recipe.ThemeId = tokens[i + 1];
                        i += 2;
                    }
                    else if (t == "variant")
                    {
                        if (i + 1 >= tokens.Length)
                            throw Fail(lineNumber, "'variant' needs a variant id");
                        doc.Decor.Recipe.VariantId = tokens[i + 1];
                        i += 2;
                    }
                    else if (t == "seed")
                    {
                        if (i + 1 >= tokens.Length)
                            throw Fail(lineNumber, "'seed' needs an integer");
                        doc.Decor.Recipe.Seed = Int(tokens[i + 1], lineNumber);
                        i += 2;
                    }
                    else if (t == "dials")
                    {
                        if (i + 6 >= tokens.Length)
                            throw Fail(lineNumber, "'dials' needs 6 values (detail wear clutter greenery lightWarmth brightness)");
                        doc.Decor.Recipe.Detail = Float(tokens[i + 1], lineNumber);
                        doc.Decor.Recipe.Wear = Float(tokens[i + 2], lineNumber);
                        doc.Decor.Recipe.Clutter = Float(tokens[i + 3], lineNumber);
                        doc.Decor.Recipe.Greenery = Float(tokens[i + 4], lineNumber);
                        doc.Decor.Recipe.LightWarmth = Float(tokens[i + 5], lineNumber);
                        doc.Decor.Recipe.Brightness = Float(tokens[i + 6], lineNumber);
                        i += 7;
                    }
                    else if (t == "keep")
                    {
                        if (i + 3 >= tokens.Length)
                            throw Fail(lineNumber, "'keep' needs 3 flags (keepItems keepCustomTextures keepCustomLights)");
                        doc.Decor.Recipe.KeepItems = Int(tokens[i + 1], lineNumber) != 0;
                        doc.Decor.Recipe.KeepCustomTextures = Int(tokens[i + 2], lineNumber) != 0;
                        doc.Decor.Recipe.KeepCustomLights = Int(tokens[i + 3], lineNumber) != 0;
                        i += 4;
                    }
                    else if (t == "districts")
                    {
                        if (i + 1 >= tokens.Length || !Enum.TryParse(tokens[i + 1], ignoreCase: true, out DecorDistrictMode mode) || !Enum.IsDefined(mode))
                            throw Fail(lineNumber, $"'districts' needs one of {string.Join(", ", Enum.GetNames<DecorDistrictMode>()).ToLowerInvariant()}");
                        doc.Decor.Recipe.Districts = mode;
                        i += 2;
                    }
                    else if (t == "teamtint")
                    {
                        if (i + 1 >= tokens.Length)
                            throw Fail(lineNumber, "'teamtint' needs a strength from 0 to 1");
                        doc.Decor.Recipe.TeamColours = Math.Clamp(Float(tokens[i + 1], lineNumber), 0, 1);
                        i += 2;
                    }
                    else
                    {
                        throw Fail(lineNumber, $"unknown record '{t}' inside 'decor.recipe'");
                    }
                    break;
            }
        }
    }

    private static string[] TokenizeBlocks(string line, int lineNumber)
    {
        var tokens = new List<string>(16);
        var sb = new StringBuilder(32);
        int i = 0;

        while (i < line.Length)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i]))
                i++;
            if (i >= line.Length)
                break;

            if (line[i] == '/' && i + 1 < line.Length && line[i + 1] == '/')
                break;

            if (line[i] is '{' or '}' or ';')
            {
                tokens.Add(line[i].ToString());
                i++;
                continue;
            }

            if (line[i] == '"')
            {
                i++;
                sb.Clear();
                bool closed = false;
                while (i < line.Length)
                {
                    char c = line[i++];
                    if (c == '\\' && i < line.Length)
                    {
                        char esc = line[i++];
                        sb.Append(esc switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            '"' => '"',
                            '\\' => '\\',
                            _ => esc,
                        });
                        continue;
                    }
                    if (c == '"')
                    {
                        closed = true;
                        break;
                    }
                    sb.Append(c);
                }
                if (!closed)
                    throw Fail(lineNumber, "unterminated quoted string");
                tokens.Add(sb.ToString());
                continue;
            }

            int start = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] is not ('{' or '}' or ';'))
                i++;
            tokens.Add(line[start..i]);
        }

        return tokens.ToArray();
    }

    private static bool IsNumericToken(string s)
        => s.Length > 0 && (char.IsAsciiDigit(s[0]) || (s[0] == '-' && s.Length > 1 && char.IsAsciiDigit(s[1])));

    private static void ApplyManifest(VmapDocument doc, string key, string value)
    {
        switch (key)
        {
            case "name": doc.Manifest.Name = value; break;
            case "title": doc.Manifest.Title = value; break;
            case "sourceKind": doc.Manifest.SourceKind = value; break;
            case "sourcePath": doc.Manifest.SourcePath = value; break;
            case "sourceHash": doc.Manifest.SourceHash = value; break;
            // An unknown manifest key is ignored rather than fatal: a newer build may write one, and losing a
            // field it does not understand is a far better outcome than refusing to open the map.
        }
    }

    private static string Material(List<string> table, string token, int line)
    {
        int index = Int(token, line);
        if (index < 0 || index >= table.Count)
            throw Fail(line, $"material {index} is not in the table ({table.Count} entries)");
        return table[index];
    }

    private static Vector3 ReadVec3(string[] tok, int at, int line)
        => new(Float(tok[at], line), Float(tok[at + 1], line), Float(tok[at + 2], line));

    private static VmapTexProjection ReadProjection(string[] tok, int at, int line)
        => new(ReadVec3(tok, at, line), ReadVec3(tok, at + 3, line),
            Float(tok[at + 6], line), Float(tok[at + 7], line));

    private static void Need(string[] tok, int count, int line)
    {
        if (tok.Length < count)
            throw Fail(line, $"'{tok[0]}' needs {count - 1} fields, got {tok.Length - 1}");
    }

    private static int Int(string s, int line)
        => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
            ? v
            : throw Fail(line, $"'{s}' is not a whole number");

    private static float Float(string s, int line)
        => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
            ? v
            : throw Fail(line, $"'{s}' is not a number");

    private static AssetParseException Fail(int line, string what)
        => new($"vmap: line {line}: {what}");

    /// <summary>
    /// Split a line into tokens, honouring quoted strings. Whitespace-separated otherwise, so the numeric
    /// records — which are the overwhelming majority — cost nothing but a scan.
    /// </summary>
    private static string[] Tokenize(string line, int lineNumber)
    {
        var tokens = new List<string>(20);
        var sb = new StringBuilder(32);
        int i = 0;

        while (i < line.Length)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i]))
                i++;
            if (i >= line.Length)
                break;

            if (line[i] == '"')
            {
                i++;
                sb.Clear();
                bool closed = false;
                while (i < line.Length)
                {
                    char c = line[i++];
                    if (c == '\\' && i < line.Length)
                    {
                        char esc = line[i++];
                        sb.Append(esc switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            '"' => '"',
                            '\\' => '\\',
                            _ => esc,
                        });
                        continue;
                    }
                    if (c == '"')
                    {
                        closed = true;
                        break;
                    }
                    sb.Append(c);
                }
                if (!closed)
                    throw Fail(lineNumber, "unterminated quoted string");
                tokens.Add(sb.ToString());
                continue;
            }

            int start = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i]))
                i++;
            tokens.Add(line[start..i]);
        }

        return tokens.ToArray();
    }

    // =============================================================================================
    //  Texel compression
    // =============================================================================================

    private static byte[] Deflate(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    private static byte[] Inflate(byte[] packed, int expected)
    {
        if (expected <= 0 || expected > MaxBlendBytes)
            return Array.Empty<byte>();
        try
        {
            var result = new byte[expected];
            using var ms = new MemoryStream(packed, writable: false);
            using var gz = new DeflateStream(ms, CompressionMode.Decompress);
            int read = 0;
            while (read < expected)
            {
                int n = gz.Read(result, read, expected - read);
                if (n <= 0)
                    break;
                read += n;
            }
            return read == expected ? result : Array.Empty<byte>();
        }
        catch (InvalidDataException)
        {
            return Array.Empty<byte>();
        }
    }
}

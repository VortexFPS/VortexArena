using System.Buffers.Binary;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// One brush face's lightmap chart parameterization in Quake space (backlog P3, plan §13 Phase 0).
///
/// Each chart defines an orthonormal in-plane tangent basis over the face's surviving visible winding,
/// an integer luxel grid bounded to <c>[4..256]</c> per axis, and both:
/// <list type="bullet">
///   <item><b>Forward mapping</b> (<see cref="Origin"/>, <see cref="AxisU"/>, <see cref="AxisV"/>,
///     <see cref="Normal"/>): maps integer luxel indices <c>(lx, ly)</c> directly to their exact Quake-space
///     sample position via <see cref="LuxelWorldPosition"/>.</item>
///   <item><b>Inverse mapping</b> (<see cref="Projection"/>): maps any Quake-space point on the face to
///     normalized <c>[0, 1] x [0, 1]</c> face UV so <see cref="VmapLightmapAtlas.TryToAtlasUv"/> lands edge
///     vertices on exact texel centers with half-texel inset.</item>
/// </list>
/// </summary>
public sealed class VmapLightmapChart
{
    public VmapLightmapChart(
        int brushId,
        int faceIndex,
        int width,
        int height,
        Vector3 origin,
        Vector3 axisU,
        Vector3 axisV,
        Vector3 normal,
        VmapTexProjection projection)
    {
        BrushId = brushId;
        FaceIndex = faceIndex;
        Width = width;
        Height = height;
        Origin = origin;
        AxisU = axisU;
        AxisV = axisV;
        Normal = normal;
        Projection = projection;
    }

    /// <summary>Stable owning brush identifier (<see cref="VmapBrush.Id"/>).</summary>
    public int BrushId { get; }

    /// <summary>Index of the face within <see cref="VmapBrush.Faces"/>.</summary>
    public int FaceIndex { get; }

    /// <summary>Luxel count along the chart's U axis (<c>[4..256]</c>).</summary>
    public int Width { get; }

    /// <summary>Luxel count along the chart's V axis (<c>[4..256]</c>).</summary>
    public int Height { get; }

    /// <summary>Quake-space world position of luxel center <c>(0, 0)</c> on the face's plane.</summary>
    public Vector3 Origin { get; }

    /// <summary>Quake-space world displacement per luxel step along U.</summary>
    public Vector3 AxisU { get; }

    /// <summary>Quake-space world displacement per luxel step along V.</summary>
    public Vector3 AxisV { get; }

    /// <summary>Unit outward face normal in Quake space.</summary>
    public Vector3 Normal { get; }

    /// <summary>Planar world-to-<c>[0, 1]</c> face UV projection aligned with <see cref="Origin"/>/<see cref="AxisU"/>/<see cref="AxisV"/>.</summary>
    public VmapTexProjection Projection { get; }

    /// <summary>World-space Quake position of luxel center <c>(lx, ly)</c>.</summary>
    public Vector3 LuxelWorldPosition(int lx, int ly) => Origin + AxisU * lx + AxisV * ly;

    /// <summary>World-space area represented by a single luxel on this chart (Quake square units).</summary>
    public float LuxelArea => AxisU.Length() * AxisV.Length();
}

/// <summary>
/// Godot-free lightmap and deluxemap atlas packer, parallel luxel baker, and deterministic binary serializer
/// for editable <see cref="VmapDocument"/> brush faces (backlog P3, plan §13 Phase 0).
///
/// Packing mirrors <see cref="VmapBlendAtlas"/>: charts are shelf-packed tallest-first with ascending
/// <c>(BrushId, FaceIndex)</c> tie-breaking onto <see cref="PageSize"/>x<see cref="PageSize"/> RGBA8 pages,
/// surrounded by a <see cref="Gutter"/>-texel clamped border on all four sides and corners so GPU bilinear
/// filtering never bleeds across neighboring faces.
///
/// Lightmap pages store sqrt-HDR encoded RGB (<c>sqrt(clamp(value / EncodeRange, 0, 1))</c>, opaque alpha 255)
/// matching <c>EditorWorldShader</c>. Optional deluxemap pages store Quake-space unit dominant incoming light
/// directions encoded as <c>dir * 0.5 + 0.5</c> (opaque alpha 255).
/// </summary>
public sealed class VmapLightmapAtlas
{
    /// <summary>Where one brush face chart landed on its atlas page.</summary>
    public readonly record struct Slot(int Page, int X, int Y, int Width, int Height);

    /// <summary>Default atlas page edge in texels.</summary>
    public const int DefaultPageSize = 1024;

    /// <summary>Default luxel spacing in Quake units (matches q3map2's default <c>-samplesize 16</c>).</summary>
    public const float DefaultLuxelSize = 16f;

    /// <summary>Replicated-edge gutter in texels around every packed chart.</summary>
    public const int Gutter = 2;

    /// <summary>Minimum luxel dimension per chart axis.</summary>
    public const int MinChartSide = 4;

    /// <summary>Maximum luxel dimension per chart axis.</summary>
    public const int MaxChartSide = 256;

    /// <summary>Fallback HDR encode range when no non-zero luxels have been baked yet.</summary>
    public const float DefaultEncodeRange = 48f;

    /// <summary>Lower bound for auto-measured <see cref="EncodeRange"/>.</summary>
    public const float MinEncodeRange = 1f;

    /// <summary>Upper bound for auto-measured <see cref="EncodeRange"/>.</summary>
    public const float MaxEncodeRange = 100000f;

    private static ReadOnlySpan<byte> BinaryMagic => "VLM1"u8;
    private const int BinaryVersion = 1;
    private const uint FlagHasLightmapPages = 1u << 0;
    private const uint FlagHasDeluxemapPages = 1u << 1;
    private const int HeaderSizeBytes = 4 + 4 + 4 + 4 + 4 + 4 + 4 + 4; // magic + ver + pageSize + pageCount + luxelSize + encodeRange + flags + chartCount = 32
    private const int ChartRecordSizeBytes = 7 * 4 + 20 * 4; // 7 ints + 20 floats = 108

    private readonly Dictionary<(int BrushId, int FaceIndex), Slot> _slots = new();
    private readonly Dictionary<(int BrushId, int FaceIndex), VmapLightmapChart> _charts = new();
    private byte[][] _lightmapPages = Array.Empty<byte[]>();
    private byte[][] _deluxemapPages = Array.Empty<byte[]>();

    private VmapLightmapAtlas(int pageSize, float luxelSize)
    {
        PageSize = pageSize;
        LuxelSize = luxelSize;
    }

    /// <summary>Atlas page width and height in texels.</summary>
    public int PageSize { get; }

    /// <summary>Number of allocated atlas pages (0 when no drawable brush faces exist).</summary>
    public int PageCount { get; private set; }

    /// <summary>Requested world-space luxel size in Quake units.</summary>
    public float LuxelSize { get; }

    /// <summary>HDR decode ceiling (p99 luxel intensity, clamped to <c>[1..100000]</c>) for sqrt-HDR decoding.</summary>
    public float EncodeRange { get; private set; } = DefaultEncodeRange;

    /// <summary>Packed atlas slot per <c>(BrushId, FaceIndex)</c>.</summary>
    public IReadOnlyDictionary<(int BrushId, int FaceIndex), Slot> Slots => _slots;

    /// <summary>Chart projection and luxel geometry per <c>(BrushId, FaceIndex)</c>.</summary>
    public IReadOnlyDictionary<(int BrushId, int FaceIndex), VmapLightmapChart> Charts => _charts;

    /// <summary>Baked RGBA8 sqrt-HDR lightmap page buffers (<c>PageSize * PageSize * 4</c> bytes each).</summary>
    public IReadOnlyList<byte[]> LightmapPages => _lightmapPages;

    /// <summary>Optional baked RGBA8 deluxemap page buffers (<c>PageSize * PageSize * 4</c> bytes each).</summary>
    public IReadOnlyList<byte[]> DeluxemapPages => _deluxemapPages;

    /// <summary>True when no brush faces were packed into this atlas.</summary>
    public bool IsEmpty => _slots.Count == 0;

    /// <summary>True when baked lightmap page pixels are populated for every page.</summary>
    public bool HasLightmapPages => PageCount > 0 && _lightmapPages.Length == PageCount;

    /// <summary>True when baked deluxemap page pixels are populated for every page.</summary>
    public bool HasDeluxemapPages => PageCount > 0 && _deluxemapPages.Length == PageCount;

    /// <summary>
    /// Build charts for every drawable brush face in <paramref name="doc"/> and shelf-pack them deterministically
    /// (tallest first, ascending <c>(BrushId, FaceIndex)</c>) with a <see cref="Gutter"/>-texel border.
    /// </summary>
    public static VmapLightmapAtlas BuildCharts(
        VmapDocument doc,
        VmapSurfaceOptions? options = null,
        float luxelSize = DefaultLuxelSize,
        int pageSize = DefaultPageSize,
        bool includeEndSample = false)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (!float.IsFinite(luxelSize) || luxelSize <= 0f)
            throw new ArgumentOutOfRangeException(nameof(luxelSize), luxelSize, "Luxel size must be a positive finite number.");

        options ??= new VmapSurfaceOptions();
        pageSize = Math.Max(64, pageSize);

        var atlas = new VmapLightmapAtlas(pageSize, luxelSize);
        if (doc.Brushes.Count == 0)
            return atlas;

        bool Visible(VmapBrush b) => options.IsBrushVisible(b);
        VmapFaceCulling? culling = options.CullOccludedFaces ? new VmapFaceCulling(doc, Visible) : null;

        var charts = new List<VmapLightmapChart>();

        if (doc.Brushes.Count >= 64)
        {
            var opts = new System.Threading.Tasks.ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount, 8)),
            };
            object mergeLock = new();
            System.Threading.Tasks.Parallel.For(
                0,
                doc.Brushes.Count,
                opts,
                () => (Cull: culling?.Fork(), Scratch: new List<Vector3>(32), Local: new List<VmapLightmapChart>()),
                (bi, _, state) =>
                {
                    VmapBrush brush = doc.Brushes[bi];
                    if (!Visible(brush))
                        return state;

                    Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
                    for (int i = 0; i < windings.Length; i++)
                    {
                        Vector3[] w = windings[i];
                        if (w.Length < 3)
                            continue;

                        VmapFace face = brush.Faces[i];
                        if (!IsDrawableFace(face, options.IncludeSky))
                            continue;

                        IReadOnlyList<Vector3> pts;
                        if (state.Cull is null)
                        {
                            pts = w;
                        }
                        else
                        {
                            state.Scratch.Clear();
                            foreach (List<Vector3> fragment in state.Cull.Subtract(brush, face.Plane, w))
                            {
                                if (fragment.Count < 3)
                                    continue;
                                for (int v = 0; v < fragment.Count; v++)
                                    state.Scratch.Add(fragment[v]);
                            }
                            if (state.Scratch.Count < 3)
                                continue;
                            pts = state.Scratch;
                        }

                        if (TryCreateChart(brush.Id, i, face.Plane, pts, luxelSize, includeEndSample, out VmapLightmapChart? chart))
                            state.Local.Add(chart!);
                    }
                    return state;
                },
                state =>
                {
                    if (state.Local.Count > 0)
                        lock (mergeLock) charts.AddRange(state.Local);
                });
        }
        else
        {
            var scratchVerts = new List<Vector3>(32);
            foreach (VmapBrush brush in doc.Brushes)
            {
                if (!Visible(brush))
                    continue;

                Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
                for (int i = 0; i < windings.Length; i++)
                {
                    Vector3[] w = windings[i];
                    if (w.Length < 3)
                        continue;

                    VmapFace face = brush.Faces[i];
                    if (!IsDrawableFace(face, options.IncludeSky))
                        continue;

                    IReadOnlyList<Vector3> pts;
                    if (culling is null)
                    {
                        pts = w;
                    }
                    else
                    {
                        scratchVerts.Clear();
                        foreach (List<Vector3> fragment in culling.Subtract(brush, face.Plane, w))
                        {
                            if (fragment.Count < 3)
                                continue;
                            for (int v = 0; v < fragment.Count; v++)
                                scratchVerts.Add(fragment[v]);
                        }
                        if (scratchVerts.Count < 3)
                            continue;
                        pts = scratchVerts;
                    }

                    if (TryCreateChart(brush.Id, i, face.Plane, pts, luxelSize, includeEndSample, out VmapLightmapChart? chart))
                        charts.Add(chart!);
                }
            }
        }

        if (charts.Count == 0)
            return atlas;

        // Deterministic shelf order: tallest first, then ascending (BrushId, FaceIndex).
        charts.Sort(static (a, b) =>
        {
            int byHeight = b.Height.CompareTo(a.Height);
            if (byHeight != 0)
                return byHeight;
            int byBrush = a.BrushId.CompareTo(b.BrushId);
            return byBrush != 0 ? byBrush : a.FaceIndex.CompareTo(b.FaceIndex);
        });

        int page = 0, shelfY = 0, shelfH = 0, cursorX = 0, maxPage = -1;
        for (int i = 0; i < charts.Count; i++)
        {
            VmapLightmapChart chart = charts[i];
            (int BrushId, int FaceIndex) key = (chart.BrushId, chart.FaceIndex);
            if (atlas._charts.ContainsKey(key))
                continue;

            int w = chart.Width + Gutter * 2;
            int h = chart.Height + Gutter * 2;

            // Oversized chart (only possible when caller asks for a page smaller than the chart + gutter)
            // receives its own dedicated page rather than overflowing or failing silently.
            if (w > pageSize || h > pageSize)
            {
                if (cursorX > 0 || shelfY > 0 || shelfH > 0)
                    page++;
                atlas._charts[key] = chart;
                atlas._slots[key] = new Slot(page, Gutter, Gutter, chart.Width, chart.Height);
                maxPage = Math.Max(maxPage, page);
                page++;
                shelfY = 0;
                shelfH = 0;
                cursorX = 0;
                continue;
            }

            if (cursorX + w > pageSize)
            {
                cursorX = 0;
                shelfY += shelfH;
                shelfH = 0;
            }
            if (shelfY + h > pageSize)
            {
                page++;
                shelfY = 0;
                shelfH = 0;
                cursorX = 0;
            }

            atlas._charts[key] = chart;
            atlas._slots[key] = new Slot(page, cursorX + Gutter, shelfY + Gutter, chart.Width, chart.Height);
            maxPage = Math.Max(maxPage, page);
            cursorX += w;
            shelfH = Math.Max(shelfH, h);
        }

        atlas.PageCount = maxPage + 1;
        return atlas;
    }

    /// <summary>
    /// Map a Quake-space <paramref name="worldPos"/> on face <c>(brushId, faceIndex)</c> to its lightmap page
    /// index and half-texel-inset atlas UV so edge luxels land on exact texel centers.
    /// </summary>
    public bool TryToAtlasUv(int brushId, int faceIndex, Vector3 worldPos, out int page, out Vector2 lmUv)
    {
        page = 0;
        lmUv = Vector2.Zero;
        (int, int) key = (brushId, faceIndex);
        if (!_slots.TryGetValue(key, out Slot slot)
            || !_charts.TryGetValue(key, out VmapLightmapChart? chart)
            || slot.Width <= 0
            || slot.Height <= 0)
            return false;

        Vector2 faceUv = chart.Projection.Evaluate(worldPos);
        float u = Math.Clamp(faceUv.X, 0f, 1f);
        float v = Math.Clamp(faceUv.Y, 0f, 1f);

        float x = slot.X + 0.5f + u * (slot.Width - 1);
        float y = slot.Y + 0.5f + v * (slot.Height - 1);

        page = slot.Page;
        lmUv = new Vector2(x / PageSize, y / PageSize);
        return true;
    }

    /// <summary>
    /// Bake every packed chart in parallel using <paramref name="sampler"/>, auto-measure <see cref="EncodeRange"/>,
    /// sqrt-HDR encode RGBA8 <see cref="LightmapPages"/> and <see cref="DeluxemapPages"/>, and replicate the
    /// <see cref="Gutter"/>-texel clamped border on all four sides and corners.
    /// </summary>
    public void BakeCharts(Func<Vector3, Vector3, (Vector3 Light, Vector3 Deluxe)> sampler)
        => BakeCharts(sampler, includeDeluxemap: true, parallelFor: null);

    /// <summary>
    /// Bake every packed chart using <paramref name="sampler"/>, with optional deluxemap output and custom
    /// parallel work scheduler (for example <c>EditorLightBake.RunBudgeted</c>).
    /// </summary>
    public void BakeCharts(
        Func<Vector3, Vector3, (Vector3 Light, Vector3 Deluxe)> sampler,
        bool includeDeluxemap,
        Action<int, Action<int>>? parallelFor = null)
    {
        ArgumentNullException.ThrowIfNull(sampler);

        if (PageCount == 0 || _charts.Count == 0)
        {
            _lightmapPages = Array.Empty<byte[]>();
            _deluxemapPages = Array.Empty<byte[]>();
            EncodeRange = DefaultEncodeRange;
            return;
        }

        VmapLightmapChart[] ordered = GetOrderedCharts();
        var chartLights = new Vector3[ordered.Length][];
        Vector3[][]? chartDeluxes = includeDeluxemap ? new Vector3[ordered.Length][] : null;

        void SampleChart(int chartIndex)
        {
            VmapLightmapChart chart = ordered[chartIndex];
            int count = chart.Width * chart.Height;
            var lights = new Vector3[count];
            Vector3[]? deluxes = includeDeluxemap ? new Vector3[count] : null;

            for (int ly = 0; ly < chart.Height; ly++)
            {
                int row = ly * chart.Width;
                for (int lx = 0; lx < chart.Width; lx++)
                {
                    Vector3 worldPos = chart.LuxelWorldPosition(lx, ly);
                    (Vector3 light, Vector3 deluxe) = sampler(worldPos, chart.Normal);
                    lights[row + lx] = SanitizeLight(light);
                    if (deluxes is not null)
                        deluxes[row + lx] = NormalizeDeluxe(deluxe, chart.Normal);
                }
            }

            chartLights[chartIndex] = lights;
            if (chartDeluxes is not null)
                chartDeluxes[chartIndex] = deluxes!;
        }

        if (parallelFor is not null)
            parallelFor(ordered.Length, SampleChart);
        else
            Parallel.For(0, ordered.Length, SampleChart);

        EncodeChartBuffers(ordered, chartLights, chartDeluxes);
    }

    /// <summary>
    /// Encode pre-sampled HDR luxel buffers (keyed by <c>(BrushId, FaceIndex)</c>, row-major <c>Width * Height</c>)
    /// into sqrt-HDR <see cref="LightmapPages"/> and optional <see cref="DeluxemapPages"/>, computing
    /// <see cref="EncodeRange"/> and replicating the 2-texel clamped gutter on every slot.
    /// Used by multi-pass bakers (direct + bounce + buried-luxel fill) so encoding and gutter blitting share
    /// one single implementation.
    /// </summary>
    public void EncodeSamples(
        IReadOnlyDictionary<(int BrushId, int FaceIndex), Vector3[]> chartLights,
        IReadOnlyDictionary<(int BrushId, int FaceIndex), Vector3[]>? chartDeluxes = null)
    {
        ArgumentNullException.ThrowIfNull(chartLights);

        if (PageCount == 0 || _charts.Count == 0)
        {
            _lightmapPages = Array.Empty<byte[]>();
            _deluxemapPages = Array.Empty<byte[]>();
            EncodeRange = DefaultEncodeRange;
            return;
        }

        VmapLightmapChart[] ordered = GetOrderedCharts();
        var lights = new Vector3[ordered.Length][];
        Vector3[][]? deluxes = chartDeluxes is not null ? new Vector3[ordered.Length][] : null;

        for (int i = 0; i < ordered.Length; i++)
        {
            VmapLightmapChart chart = ordered[i];
            int count = chart.Width * chart.Height;
            (int, int) key = (chart.BrushId, chart.FaceIndex);

            if (chartLights.TryGetValue(key, out Vector3[]? srcLight) && srcLight.Length == count)
            {
                var clean = new Vector3[count];
                for (int k = 0; k < count; k++)
                    clean[k] = SanitizeLight(srcLight[k]);
                lights[i] = clean;
            }
            else
            {
                lights[i] = new Vector3[count];
            }

            if (deluxes is not null)
            {
                var cleanDir = new Vector3[count];
                if (chartDeluxes!.TryGetValue(key, out Vector3[]? srcDir) && srcDir.Length == count)
                {
                    for (int k = 0; k < count; k++)
                        cleanDir[k] = NormalizeDeluxe(srcDir[k], chart.Normal);
                }
                else
                {
                    Array.Fill(cleanDir, chart.Normal);
                }
                deluxes[i] = cleanDir;
            }
        }

        EncodeChartBuffers(ordered, lights, deluxes);
    }

    /// <summary>
    /// Return every packed chart in deterministic ascending <c>(BrushId, FaceIndex)</c> order.
    /// </summary>
    public VmapLightmapChart[] GetOrderedCharts()
    {
        var ordered = new VmapLightmapChart[_charts.Count];
        int idx = 0;
        foreach (VmapLightmapChart c in _charts.Values)
            ordered[idx++] = c;
        Array.Sort(ordered, static (a, b) =>
        {
            int byBrush = a.BrushId.CompareTo(b.BrushId);
            return byBrush != 0 ? byBrush : a.FaceIndex.CompareTo(b.FaceIndex);
        });
        return ordered;
    }

    /// <summary>
    /// Deterministically serialize this atlas (header, chart projections, slots, <see cref="EncodeRange"/>,
    /// lightmap pages, and optional deluxemap pages) into a compact little-endian binary blob for the P6 Baked
    /// cache tier (<c>"lightmaps"</c>).
    /// </summary>
    public byte[] Serialize()
    {
        VmapLightmapChart[] ordered = GetOrderedCharts();
        bool hasLm = HasLightmapPages;
        bool hasDm = HasDeluxemapPages;
        uint flags = (hasLm ? FlagHasLightmapPages : 0u) | (hasDm ? FlagHasDeluxemapPages : 0u);

        long pageBytes = (long)PageSize * PageSize * 4L;
        long totalBytes = HeaderSizeBytes
            + (long)ordered.Length * ChartRecordSizeBytes
            + (hasLm ? PageCount * pageBytes : 0L)
            + (hasDm ? PageCount * pageBytes : 0L);

        if (totalBytes > int.MaxValue)
            throw new InvalidOperationException($"Serialized lightmap atlas exceeds maximum array size ({totalBytes} bytes).");

        var data = new byte[(int)totalBytes];
        Span<byte> span = data;
        int offset = 0;

        BinaryMagic.CopyTo(span.Slice(offset, 4));
        offset += 4;
        WriteInt32(span, ref offset, BinaryVersion);
        WriteInt32(span, ref offset, PageSize);
        WriteInt32(span, ref offset, PageCount);
        WriteSingle(span, ref offset, LuxelSize);
        WriteSingle(span, ref offset, EncodeRange);
        WriteUInt32(span, ref offset, flags);
        WriteInt32(span, ref offset, ordered.Length);

        for (int i = 0; i < ordered.Length; i++)
        {
            VmapLightmapChart c = ordered[i];
            Slot slot = _slots[(c.BrushId, c.FaceIndex)];

            WriteInt32(span, ref offset, c.BrushId);
            WriteInt32(span, ref offset, c.FaceIndex);
            WriteInt32(span, ref offset, slot.Page);
            WriteInt32(span, ref offset, slot.X);
            WriteInt32(span, ref offset, slot.Y);
            WriteInt32(span, ref offset, slot.Width);
            WriteInt32(span, ref offset, slot.Height);

            WriteVec3(span, ref offset, c.Origin);
            WriteVec3(span, ref offset, c.AxisU);
            WriteVec3(span, ref offset, c.AxisV);
            WriteVec3(span, ref offset, c.Normal);
            WriteVec3(span, ref offset, c.Projection.AxisU);
            WriteVec3(span, ref offset, c.Projection.AxisV);
            WriteSingle(span, ref offset, NormalizeZero(c.Projection.OffsetU));
            WriteSingle(span, ref offset, NormalizeZero(c.Projection.OffsetV));
        }

        if (hasLm)
        {
            for (int p = 0; p < PageCount; p++)
            {
                Buffer.BlockCopy(_lightmapPages[p], 0, data, offset, (int)pageBytes);
                offset += (int)pageBytes;
            }
        }

        if (hasDm)
        {
            for (int p = 0; p < PageCount; p++)
            {
                Buffer.BlockCopy(_deluxemapPages[p], 0, data, offset, (int)pageBytes);
                offset += (int)pageBytes;
            }
        }

        return data;
    }

    /// <summary>True when this atlas has at least one chart AND baked lightmap pages ready for GPU upload.</summary>
    public bool IsUsable => !IsEmpty && HasLightmapPages && _charts.Count > 0;

    /// <summary>
    /// Safe wrapper around <see cref="Deserialize"/> that rejects null, empty, truncated, corrupt, or
    /// incompatible blobs without throwing.
    /// </summary>
    public static bool TryDeserialize(byte[]? data, out VmapLightmapAtlas? atlas)
    {
        atlas = null;
        if (data is null || data.Length < HeaderSizeBytes)
            return false;
        try
        {
            atlas = Deserialize(data);
            return true;
        }
        catch (InvalidDataException)
        {
            atlas = null;
            return false;
        }
    }

    /// <summary>
    /// Deserialize a binary blob written by <see cref="Serialize"/>, rejecting corrupt headers, unsupported
    /// versions, truncated payloads, trailing bytes, or invalid slot/projection metadata with
    /// <see cref="InvalidDataException"/>.
    /// </summary>
    public static VmapLightmapAtlas Deserialize(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < HeaderSizeBytes)
            throw new InvalidDataException($"Lightmap atlas payload too short ({data.Length} bytes).");

        ReadOnlySpan<byte> span = data;
        if (!span.Slice(0, 4).SequenceEqual(BinaryMagic))
            throw new InvalidDataException("Invalid lightmap atlas header magic (expected 'VLM1').");

        int offset = 4;
        int version = ReadInt32(span, ref offset);
        if (version != BinaryVersion)
            throw new InvalidDataException($"Unsupported lightmap atlas version {version} (expected {BinaryVersion}).");

        int pageSize = ReadInt32(span, ref offset);
        int pageCount = ReadInt32(span, ref offset);
        float luxelSize = ReadSingle(span, ref offset);
        float encodeRange = ReadSingle(span, ref offset);
        uint flags = ReadUInt32(span, ref offset);
        int chartCount = ReadInt32(span, ref offset);

        if (pageSize < 1 || pageSize > 16384)
            throw new InvalidDataException($"Invalid lightmap atlas page size {pageSize}.");
        if (pageCount < 0 || pageCount > 4096)
            throw new InvalidDataException($"Invalid lightmap atlas page count {pageCount}.");
        if (!float.IsFinite(luxelSize) || luxelSize <= 0f)
            throw new InvalidDataException($"Invalid lightmap atlas luxel size {luxelSize}.");
        if (!float.IsFinite(encodeRange) || encodeRange <= 0f)
            throw new InvalidDataException($"Invalid lightmap atlas encode range {encodeRange}.");
        if ((flags & ~(FlagHasLightmapPages | FlagHasDeluxemapPages)) != 0u)
            throw new InvalidDataException($"Unknown lightmap atlas flags 0x{flags:X8}.");
        if (chartCount < 0 || chartCount > 1_000_000)
            throw new InvalidDataException($"Invalid lightmap atlas chart count {chartCount}.");

        bool hasLm = (flags & FlagHasLightmapPages) != 0u;
        bool hasDm = (flags & FlagHasDeluxemapPages) != 0u;
        if (pageCount == 0 && (hasLm || hasDm || chartCount > 0))
            throw new InvalidDataException("Lightmap atlas declares charts or pages while PageCount is 0.");

        long pageBytesLong = (long)pageSize * pageSize * 4L;
        long expectedLength = HeaderSizeBytes
            + (long)chartCount * ChartRecordSizeBytes
            + (hasLm ? pageCount * pageBytesLong : 0L)
            + (hasDm ? pageCount * pageBytesLong : 0L);

        if (data.Length != expectedLength)
            throw new InvalidDataException(
                $"Lightmap atlas byte length mismatch: got {data.Length}, expected {expectedLength}.");

        var atlas = new VmapLightmapAtlas(pageSize, luxelSize)
        {
            PageCount = pageCount,
            EncodeRange = encodeRange,
        };

        for (int i = 0; i < chartCount; i++)
        {
            int brushId = ReadInt32(span, ref offset);
            int faceIndex = ReadInt32(span, ref offset);
            int page = ReadInt32(span, ref offset);
            int x = ReadInt32(span, ref offset);
            int y = ReadInt32(span, ref offset);
            int width = ReadInt32(span, ref offset);
            int height = ReadInt32(span, ref offset);

            Vector3 origin = ReadVec3(span, ref offset);
            Vector3 axisU = ReadVec3(span, ref offset);
            Vector3 axisV = ReadVec3(span, ref offset);
            Vector3 normal = ReadVec3(span, ref offset);
            Vector3 projU = ReadVec3(span, ref offset);
            Vector3 projV = ReadVec3(span, ref offset);
            float offsetU = ReadSingle(span, ref offset);
            float offsetV = ReadSingle(span, ref offset);

            if (faceIndex < 0 || page < 0 || page >= pageCount || x < 0 || y < 0 || width <= 0 || height <= 0
                || (long)x + width > pageSize || (long)y + height > pageSize)
                throw new InvalidDataException($"Invalid lightmap chart slot for brush {brushId} face {faceIndex}.");
            if (!IsFinite(origin) || !IsFinite(axisU) || !IsFinite(axisV) || !IsFinite(normal)
                || !IsFinite(projU) || !IsFinite(projV) || !float.IsFinite(offsetU) || !float.IsFinite(offsetV))
                throw new InvalidDataException($"Non-finite vector data in lightmap chart for brush {brushId} face {faceIndex}.");

            (int, int) key = (brushId, faceIndex);
            if (atlas._charts.ContainsKey(key))
                throw new InvalidDataException($"Duplicate lightmap chart key ({brushId}, {faceIndex}).");

            var proj = new VmapTexProjection(projU, projV, offsetU, offsetV);
            atlas._charts[key] = new VmapLightmapChart(
                brushId, faceIndex, width, height, origin, axisU, axisV, normal, proj);
            atlas._slots[key] = new Slot(page, x, y, width, height);
        }

        int pageBytes = (int)pageBytesLong;
        if (hasLm)
        {
            atlas._lightmapPages = new byte[pageCount][];
            for (int p = 0; p < pageCount; p++)
            {
                var buf = new byte[pageBytes];
                Buffer.BlockCopy(data, offset, buf, 0, pageBytes);
                atlas._lightmapPages[p] = buf;
                offset += pageBytes;
            }
        }

        if (hasDm)
        {
            atlas._deluxemapPages = new byte[pageCount][];
            for (int p = 0; p < pageCount; p++)
            {
                var buf = new byte[pageBytes];
                Buffer.BlockCopy(data, offset, buf, 0, pageBytes);
                atlas._deluxemapPages[p] = buf;
                offset += pageBytes;
            }
        }

        return atlas;
    }

    // ---- internals ---------------------------------------------------------------------------------

    private void EncodeChartBuffers(VmapLightmapChart[] ordered, Vector3[][] chartLights, Vector3[][]? chartDeluxes)
    {
        int totalLuxels = 0;
        for (int i = 0; i < ordered.Length; i++)
            totalLuxels += ordered[i].Width * ordered[i].Height;

        if (totalLuxels == 0)
        {
            EncodeRange = MinEncodeRange;
        }
        else
        {
            var mags = new float[totalLuxels];
            int cursor = 0;
            for (int i = 0; i < chartLights.Length; i++)
            {
                Vector3[] buf = chartLights[i];
                for (int k = 0; k < buf.Length; k++)
                {
                    Vector3 c = buf[k];
                    mags[cursor++] = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
                }
            }
            Array.Sort(mags);
            float p99 = mags[(int)(0.99f * (mags.Length - 1))];
            EncodeRange = Math.Clamp(p99, MinEncodeRange, MaxEncodeRange);
        }

        int pageBytes = PageSize * PageSize * 4;
        var lmPages = new byte[PageCount][];
        for (int p = 0; p < PageCount; p++)
            lmPages[p] = new byte[pageBytes];

        byte[][]? dmPages = chartDeluxes is not null ? new byte[PageCount][] : null;
        if (dmPages is not null)
        {
            for (int p = 0; p < PageCount; p++)
                dmPages[p] = new byte[pageBytes];
        }

        float invRange = 1f / EncodeRange;
        byte[]? scratchLm = null;
        byte[]? scratchDm = null;

        for (int i = 0; i < ordered.Length; i++)
        {
            VmapLightmapChart chart = ordered[i];
            if (!_slots.TryGetValue((chart.BrushId, chart.FaceIndex), out Slot slot)
                || slot.Page < 0
                || slot.Page >= PageCount)
                continue;

            int count = chart.Width * chart.Height;
            int requiredBytes = count * 4;
            if (scratchLm is null || scratchLm.Length < requiredBytes)
                scratchLm = new byte[requiredBytes];

            Vector3[] srcLight = chartLights[i];
            for (int k = 0; k < count; k++)
            {
                Vector3 c = srcLight[k];
                int o = k * 4;
                scratchLm[o + 0] = EncodeSqrtHdr(c.X, invRange);
                scratchLm[o + 1] = EncodeSqrtHdr(c.Y, invRange);
                scratchLm[o + 2] = EncodeSqrtHdr(c.Z, invRange);
                scratchLm[o + 3] = 255;
            }
            BlitWithGutter(scratchLm, slot, lmPages[slot.Page], PageSize);

            if (dmPages is not null && chartDeluxes is not null)
            {
                if (scratchDm is null || scratchDm.Length < requiredBytes)
                    scratchDm = new byte[requiredBytes];

                Vector3[] srcDir = chartDeluxes[i];
                for (int k = 0; k < count; k++)
                {
                    Vector3 d = srcDir[k];
                    int o = k * 4;
                    scratchDm[o + 0] = EncodeDeluxeComponent(d.X);
                    scratchDm[o + 1] = EncodeDeluxeComponent(d.Y);
                    scratchDm[o + 2] = EncodeDeluxeComponent(d.Z);
                    scratchDm[o + 3] = 255;
                }
                BlitWithGutter(scratchDm, slot, dmPages[slot.Page], PageSize);
            }
        }

        _lightmapPages = lmPages;
        _deluxemapPages = dmPages ?? Array.Empty<byte[]>();
    }

    /// <summary>
    /// Copy a chart's packed RGBA8 interior buffer into its <paramref name="slot"/> on <paramref name="dst"/>
    /// and clamp-replicate its border texels into the surrounding <see cref="Gutter"/> ring on all four edges
    /// and all four corners.
    /// </summary>
    private static void BlitWithGutter(byte[] src, Slot slot, byte[] dst, int pageSize)
    {
        int w = slot.Width;
        int h = slot.Height;

        int dyStart = Math.Max(0, slot.Y - Gutter);
        int dyEnd = Math.Min(pageSize, slot.Y + h + Gutter);
        int leftStart = Math.Max(0, slot.X - Gutter);
        int leftEnd = Math.Min(pageSize, slot.X);
        int copyStart = Math.Max(0, slot.X);
        int copyEnd = Math.Min(pageSize, slot.X + w);
        int rightStart = Math.Max(0, slot.X + w);
        int rightEnd = Math.Min(pageSize, slot.X + w + Gutter);

        for (int dy = dyStart; dy < dyEnd; dy++)
        {
            int sy = Math.Clamp(dy - slot.Y, 0, h - 1);
            int srcRowOffset = sy * w * 4;
            int dstRowOffset = dy * pageSize * 4;

            if (copyEnd > copyStart)
            {
                Buffer.BlockCopy(
                    src, srcRowOffset + (copyStart - slot.X) * 4,
                    dst, dstRowOffset + copyStart * 4,
                    (copyEnd - copyStart) * 4);
            }

            // Replicate left edge (and top-left / bottom-left corners when sy clamps to 0 or h - 1).
            for (int dx = leftStart; dx < leftEnd; dx++)
            {
                int d = dstRowOffset + dx * 4;
                dst[d + 0] = src[srcRowOffset + 0];
                dst[d + 1] = src[srcRowOffset + 1];
                dst[d + 2] = src[srcRowOffset + 2];
                dst[d + 3] = src[srcRowOffset + 3];
            }

            // Replicate right edge (and top-right / bottom-right corners when sy clamps to 0 or h - 1).
            int srcRightOffset = srcRowOffset + (w - 1) * 4;
            for (int dx = rightStart; dx < rightEnd; dx++)
            {
                int d = dstRowOffset + dx * 4;
                dst[d + 0] = src[srcRightOffset + 0];
                dst[d + 1] = src[srcRightOffset + 1];
                dst[d + 2] = src[srcRightOffset + 2];
                dst[d + 3] = src[srcRightOffset + 3];
            }
        }
    }

    private static bool IsDrawableFace(VmapFace face, bool includeSky)
    {
        if ((face.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) != 0)
            return false;
        if (!includeSky && (face.SurfaceFlags & VmapGeometryBuilder.SurfaceSky) != 0)
            return false;
        return !VmapBrush.IsToolMaterial(face.Material);
    }

    private static bool TryCreateChart(
        int brushId,
        int faceIndex,
        VmapPlane plane,
        IReadOnlyList<Vector3> pts,
        float luxelSize,
        bool includeEndSample,
        out VmapLightmapChart? chart)
    {
        chart = null;
        if (pts.Count < 3)
            return false;

        float nLen = plane.Normal.Length();
        if (nLen < 1e-6f)
            return false;
        Vector3 n = plane.Normal / nLen;

        // Orthonormal in-plane basis (unitU, unitV) perpendicular to n, aligned to world axes on axial faces.
        float ax = MathF.Abs(n.X), ay = MathF.Abs(n.Y), az = MathF.Abs(n.Z);
        Vector3 seedU = az >= ax && az >= ay
            ? new Vector3(1f, 0f, 0f)
            : ax >= ay
                ? new Vector3(0f, 1f, 0f)
                : new Vector3(1f, 0f, 0f);

        Vector3 unitU = seedU - n * Vector3.Dot(seedU, n);
        float uLen = unitU.Length();
        if (uLen < 1e-6f)
            return false;
        unitU /= uLen;

        Vector3 unitV = Vector3.Cross(n, unitU);
        float vLen = unitV.Length();
        if (vLen < 1e-6f)
            return false;
        unitV /= vLen;

        float minU = float.MaxValue, maxU = float.MinValue;
        float minV = float.MaxValue, maxV = float.MinValue;
        double planeDistSum = 0.0;

        for (int i = 0; i < pts.Count; i++)
        {
            Vector3 p = pts[i];
            float pu = Vector3.Dot(p, unitU);
            float pv = Vector3.Dot(p, unitV);
            if (pu < minU) minU = pu;
            if (pu > maxU) maxU = pu;
            if (pv < minV) minV = pv;
            if (pv > maxV) maxV = pv;
            planeDistSum += Vector3.Dot(p, n);
        }

        float spanU = maxU - minU;
        float spanV = maxV - minV;
        if (spanU < 1e-4f || spanV < 1e-4f)
            return false;

        int width = Math.Clamp((int)MathF.Ceiling(spanU / luxelSize - 1e-4f) + (includeEndSample ? 1 : 0), MinChartSide, MaxChartSide);
        int height = Math.Clamp((int)MathF.Ceiling(spanV / luxelSize - 1e-4f) + (includeEndSample ? 1 : 0), MinChartSide, MaxChartSide);

        float planeDist = (float)(planeDistSum / pts.Count);
        Vector3 origin = n * planeDist + unitU * minU + unitV * minV;
        Vector3 axisU = unitU * (spanU / (width - 1));
        Vector3 axisV = unitV * (spanV / (height - 1));
        var projection = new VmapTexProjection(unitU / spanU, unitV / spanV, -minU / spanU, -minV / spanV);

        chart = new VmapLightmapChart(brushId, faceIndex, width, height, origin, axisU, axisV, n, projection);
        return true;
    }

    private static Vector3 SanitizeLight(Vector3 c) => new(
        float.IsFinite(c.X) && c.X > 0f ? c.X : 0f,
        float.IsFinite(c.Y) && c.Y > 0f ? c.Y : 0f,
        float.IsFinite(c.Z) && c.Z > 0f ? c.Z : 0f);

    private static Vector3 NormalizeDeluxe(Vector3 d, Vector3 fallbackNormal)
    {
        if (!IsFinite(d))
            return fallbackNormal;
        float lenSq = d.LengthSquared();
        return lenSq > 1e-8f ? d / MathF.Sqrt(lenSq) : fallbackNormal;
    }

    private static byte EncodeSqrtHdr(float value, float invRange)
    {
        if (!float.IsFinite(value) || value <= 0f)
            return 0;
        float norm = MathF.Sqrt(Math.Clamp(value * invRange, 0f, 1f));
        return (byte)Math.Clamp((int)MathF.Round(norm * 255f), 0, 255);
    }

    private static byte EncodeDeluxeComponent(float component)
    {
        float norm = Math.Clamp(component * 0.5f + 0.5f, 0f, 1f);
        return (byte)Math.Clamp((int)MathF.Round(norm * 255f), 0, 255);
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static float NormalizeZero(float v) => v == 0f ? 0f : v;

    private static void WriteInt32(Span<byte> dst, ref int offset, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(offset, 4), value);
        offset += 4;
    }

    private static void WriteUInt32(Span<byte> dst, ref int offset, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(offset, 4), value);
        offset += 4;
    }

    private static void WriteSingle(Span<byte> dst, ref int offset, float value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(offset, 4), BitConverter.SingleToInt32Bits(NormalizeZero(value)));
        offset += 4;
    }

    private static void WriteVec3(Span<byte> dst, ref int offset, Vector3 v)
    {
        WriteSingle(dst, ref offset, v.X);
        WriteSingle(dst, ref offset, v.Y);
        WriteSingle(dst, ref offset, v.Z);
    }

    private static int ReadInt32(ReadOnlySpan<byte> src, ref int offset)
    {
        int v = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(offset, 4));
        offset += 4;
        return v;
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> src, ref int offset)
    {
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(offset, 4));
        offset += 4;
        return v;
    }

    private static float ReadSingle(ReadOnlySpan<byte> src, ref int offset)
    {
        float v = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(src.Slice(offset, 4)));
        offset += 4;
        return v;
    }

    private static Vector3 ReadVec3(ReadOnlySpan<byte> src, ref int offset) =>
        new(ReadSingle(src, ref offset), ReadSingle(src, ref offset), ReadSingle(src, ref offset));
}

using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Packs a document's blend maps onto shared pages (backlog F2) — the CPU half of the same trick the BSP
/// lightmap loader plays, with the image blitting left to the render side.
///
/// The alternative is one texture per painted face, and it is what makes the difference between a feature and
/// an unusable one: a per-face texture means a duplicated material AND its own mesh surface per face, so a
/// terrain wall of two hundred painted faces becomes two hundred draw calls. Sharing a page lets every face
/// with the same material stack batch into one surface, exactly as the lightmap path merges per-page buckets.
///
/// The layout is deterministic — tallest first, id ascending within a row — so two builds of one document
/// produce identical pages, which is the same guarantee the surface builder gives and for the same reason: a
/// rebuild must not shuffle what is already on screen.
/// </summary>
public sealed class VmapBlendAtlas
{
    /// <summary>Where one blend map landed.</summary>
    public readonly record struct Slot(int Page, int X, int Y, int Width, int Height);

    /// <summary>
    /// Page edge in texels. 1024 rather than 4096 because a live paint stroke re-uploads the page it touched,
    /// and a 1024² RGBA8 page is 4 MB per upload where a 4096² one is 64.
    /// </summary>
    public const int DefaultPageSize = 1024;

    /// <summary>
    /// Replicated-edge ring around each slot, so bilinear filtering at a slot's edge cannot pick up the
    /// neighbouring face's weights. The same value and the same hazard as the lightmap atlas.
    /// </summary>
    public const int Gutter = 2;

    private readonly Dictionary<int, Slot> _slots = new();

    private VmapBlendAtlas(int pageSize) => PageSize = pageSize;

    public int PageSize { get; }

    public int PageCount { get; private set; }

    /// <summary>Blend-map id to its slot.</summary>
    public IReadOnlyDictionary<int, Slot> Slots => _slots;

    /// <summary>True when no blend map packed — the common case, and the one that skips all of this.</summary>
    public bool IsEmpty => _slots.Count == 0;

    /// <summary>Shelf-pack every valid blend map in the document.</summary>
    public static VmapBlendAtlas Build(VmapDocument doc, int pageSize = DefaultPageSize)
    {
        ArgumentNullException.ThrowIfNull(doc);
        pageSize = Math.Max(64, pageSize);
        var atlas = new VmapBlendAtlas(pageSize);
        if (doc.BlendMaps.Count == 0)
            return atlas;

        // Tallest first, then by id: height-ordered shelves waste the least, and the id tiebreak is what makes
        // the layout reproducible rather than dependent on list order.
        var ordered = new List<VmapBlendMap>(doc.BlendMaps.Count);
        foreach (VmapBlendMap m in doc.BlendMaps)
            if (m.IsValid)
                ordered.Add(m);
        ordered.Sort((a, b) =>
        {
            int byHeight = b.Height.CompareTo(a.Height);
            return byHeight != 0 ? byHeight : a.Id.CompareTo(b.Id);
        });

        int page = 0, shelfY = 0, shelfH = 0, cursorX = 0, maxPage = -1;
        foreach (VmapBlendMap m in ordered)
        {
            int w = m.Width + Gutter * 2;
            int h = m.Height + Gutter * 2;

            // A map bigger than a page gets one to itself rather than being clipped. Clipping would look like
            // a painting bug with nothing anywhere to explain it.
            if (w > pageSize || h > pageSize)
            {
                if (cursorX > 0 || shelfY > 0 || shelfH > 0)
                    page++;
                atlas._slots[m.Id] = new Slot(page, Gutter, Gutter, m.Width, m.Height);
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

            atlas._slots[m.Id] = new Slot(page, cursorX + Gutter, shelfY + Gutter, m.Width, m.Height);
            maxPage = Math.Max(maxPage, page);
            cursorX += w;
            shelfH = Math.Max(shelfH, h);
        }

        atlas.PageCount = maxPage + 1;
        return atlas;
    }

    /// <summary>
    /// True when <paramref name="doc"/>'s valid blend maps have the exact same ids and dimensions this atlas
    /// was packed from — meaning a live paint stroke can re-rasterize and upload pages in place without
    /// rebuilding mesh UV2s or changing page bindings.
    /// </summary>
    public bool MatchesDocumentLayout(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int validCount = 0;
        for (int i = 0; i < doc.BlendMaps.Count; i++)
        {
            VmapBlendMap m = doc.BlendMaps[i];
            if (!m.IsValid)
                continue;
            validCount++;
            if (!_slots.TryGetValue(m.Id, out Slot slot) || slot.Width != m.Width || slot.Height != m.Height)
                return false;
        }
        return validCount == _slots.Count;
    }

    /// <summary>
    /// Allocate and rasterize every atlas page into <c>PageSize x PageSize x 4</c> RGBA8 buffers, blitting each
    /// slot's texels and replicating its <see cref="Gutter"/> border (clamping edge texels into the 2-texel
    /// gutter on all four sides and corners so bilinear filtering never bleeds from neighbouring faces).
    /// </summary>
    public byte[][] RasterizePages(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (PageCount == 0)
            return Array.Empty<byte[]>();

        int pageBytes = PageSize * PageSize * 4;
        var pages = new byte[PageCount][];
        for (int p = 0; p < PageCount; p++)
            pages[p] = new byte[pageBytes];

        for (int i = 0; i < doc.BlendMaps.Count; i++)
        {
            VmapBlendMap bm = doc.BlendMaps[i];
            if (!bm.IsValid)
                continue;
            if (!_slots.TryGetValue(bm.Id, out Slot slot) || slot.Page < 0 || slot.Page >= PageCount)
                continue;
            if (bm.Width != slot.Width || bm.Height != slot.Height)
                continue;
            BlitSlot(bm, slot, pages[slot.Page]);
        }

        return pages;
    }

    /// <summary>
    /// Rasterize a single atlas <paramref name="page"/> into a caller-supplied <c>PageSize x PageSize x 4</c>
    /// RGBA8 buffer, clearing unused areas to zero and replicating each slot's <see cref="Gutter"/> border.
    /// </summary>
    public void RasterizePage(VmapDocument doc, int page, byte[] dst)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(dst);
        if (page < 0 || page >= PageCount)
            throw new ArgumentOutOfRangeException(nameof(page));

        int required = PageSize * PageSize * 4;
        if (dst.Length < required)
            throw new ArgumentException($"Destination buffer must be at least {required} bytes.", nameof(dst));

        Array.Clear(dst, 0, required);

        for (int i = 0; i < doc.BlendMaps.Count; i++)
        {
            VmapBlendMap bm = doc.BlendMaps[i];
            if (!bm.IsValid)
                continue;
            if (!_slots.TryGetValue(bm.Id, out Slot slot) || slot.Page != page)
                continue;
            if (bm.Width != slot.Width || bm.Height != slot.Height)
                continue;
            BlitSlot(bm, slot, dst);
        }
    }

    private void BlitSlot(VmapBlendMap bm, Slot slot, byte[] dst)
    {
        byte[] src = bm.Texels;
        int w = slot.Width;
        int h = slot.Height;

        int dyStart = Math.Max(0, slot.Y - Gutter);
        int dyEnd = Math.Min(PageSize, slot.Y + h + Gutter);
        int leftStart = Math.Max(0, slot.X - Gutter);
        int leftEnd = Math.Min(PageSize, slot.X);
        int copyStart = Math.Max(0, slot.X);
        int copyEnd = Math.Min(PageSize, slot.X + w);
        int rightStart = Math.Max(0, slot.X + w);
        int rightEnd = Math.Min(PageSize, slot.X + w + Gutter);

        for (int dy = dyStart; dy < dyEnd; dy++)
        {
            int sy = Math.Clamp(dy - slot.Y, 0, h - 1);
            int srcRowOffset = sy * w * 4;
            int dstRowOffset = dy * PageSize * 4;

            if (copyEnd > copyStart)
            {
                Buffer.BlockCopy(
                    src, srcRowOffset + (copyStart - slot.X) * 4,
                    dst, dstRowOffset + copyStart * 4,
                    (copyEnd - copyStart) * 4);
            }

            // Replicate left edge (and top-left / bottom-left corners when sy is clamped to 0 or h - 1).
            for (int dx = leftStart; dx < leftEnd; dx++)
            {
                int d = dstRowOffset + dx * 4;
                dst[d] = src[srcRowOffset];
                dst[d + 1] = src[srcRowOffset + 1];
                dst[d + 2] = src[srcRowOffset + 2];
                dst[d + 3] = src[srcRowOffset + 3];
            }

            // Replicate right edge (and top-right / bottom-right corners when sy is clamped to 0 or h - 1).
            int srcRightOffset = srcRowOffset + (w - 1) * 4;
            for (int dx = rightStart; dx < rightEnd; dx++)
            {
                int d = dstRowOffset + dx * 4;
                dst[d] = src[srcRightOffset];
                dst[d + 1] = src[srcRightOffset + 1];
                dst[d + 2] = src[srcRightOffset + 2];
                dst[d + 3] = src[srcRightOffset + 3];
            }
        }
    }

    /// <summary>
    /// Blend-map UV (0-1 over the face) to atlas UV on that map's page.
    ///
    /// Inset by half a texel at each edge, so UV 0 and 1 land on texel CENTRES rather than on the boundary
    /// between a texel and its gutter — without it every painted face gets a half-strength rim.
    /// </summary>
    public bool TryToAtlasUv(int blendMapId, Vector2 faceUv, out int page, out Vector2 atlasUv)
    {
        page = 0;
        atlasUv = Vector2.Zero;
        if (!_slots.TryGetValue(blendMapId, out Slot slot) || slot.Width <= 0 || slot.Height <= 0)
            return false;

        float u = Math.Clamp(faceUv.X, 0f, 1f);
        float v = Math.Clamp(faceUv.Y, 0f, 1f);

        float x = slot.X + 0.5f + u * (slot.Width - 1);
        float y = slot.Y + 0.5f + v * (slot.Height - 1);

        page = slot.Page;
        atlasUv = new Vector2(x / PageSize, y / PageSize);
        return true;
    }
}

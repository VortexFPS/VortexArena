using System.Collections.Generic;
using Godot;

namespace VortexArena.Game.Hud;

/// <summary>
/// Runtime lossless 2D HUD icon atlas. Packs small HUD skin textures (9-slice borders, progress bars,
/// weapon icons, ammo/health/armor icons, killfeed icons, waypoint/radar markers) into a single shared
/// RGBA8 <see cref="ImageTexture"/> with 1-pixel edge-extruded border padding so bilinear filtering at
/// tile edges matches <c>CLAMP_TO_EDGE</c> pixel-for-pixel.
///
/// <para>Because every packed sprite shares one <see cref="Texture2D"/> and draws via
/// <see cref="CanvasItem.DrawTextureRectRegion"/> (<c>ITEM_COMMAND_TYPE_RECT</c>), Godot 4's Forward+
/// canvas batcher merges consecutive panel borders, bars, and icons across cells and panels into a single
/// instanced draw call instead of breaking batching on every icon file.</para>
/// </summary>
public static class HudIconAtlas
{
    private const int PageWidth = 1024;
    private const int PageHeight = 1024;
    private const int MaxPages = 4;
    private const int MaxSpriteExtent = 512;
    private static readonly Rect2 WhiteRect = new(2f, 2f, 2f, 2f);

    public readonly record struct Entry(Texture2D Texture, Rect2 SrcRect, Vector2 SourceSize);

    private sealed class Page
    {
        public readonly Image Image = Image.CreateEmpty(PageWidth, PageHeight, false, Image.Format.Rgba8);
        public ImageTexture? Texture;
        public bool Dirty;
        public int X = 1, Y = 1, RowHeight;

        public Page(bool reserveWhitePixel)
        {
            if (reserveWhitePixel)
            {
                // 4x4 pure-white block at (1..4, 1..4) so DrawSolidRect samples interior (2..4, 2..4)
                // with zero bilinear edge bleed and batches seamlessly with 9-slice borders & icons.
                Image.FillRect(new Rect2I(1, 1, 4, 4), Colors.White);
                X = 6;
                RowHeight = 4;
                Dirty = true;
            }
        }
    }

    private static readonly List<Page> s_pages = new(2);
    // Maps source Texture2D instance ID -> packed atlas Entry (or null if ineligible / too large).
    private static readonly Dictionary<ulong, Entry?> s_entries = new(128);
    // Keep a weak/reference map? TextureCache / HudSkin already retain the source Texture2Ds until Clear(),
    // so instance IDs remain unique while HudIconAtlas is populated; Clear() resets everything on skin switch.
    private static readonly bool s_disabled =
        System.Environment.GetEnvironmentVariable("VORTEX_NO_HUD_ATLAS") == "1";
    private static readonly bool s_isHeadless = DisplayServer.GetName() == "headless";
    private static bool s_preDrawHooked;
    private static bool s_anyDirty;
    private static bool s_packingPrewarm;
    private static bool s_prewarmedOnce;
    private static Callable s_preDrawCallable;

    public static void Clear()
    {
        s_entries.Clear();
        s_pages.Clear();
        s_anyDirty = false;
        s_prewarmedOnce = false;
    }

    /// <summary>Upload any dirty atlas pages to the GPU at most once per frame (called from
    /// <see cref="RenderingServer.FramePreDraw"/> and at the end of <see cref="PrewarmStockIcons"/>).
    /// Passes an immutable duplicate of each working <see cref="Image"/> so subsequent CPU blits never race
    /// Godot's separate render thread while an upload is queued.</summary>
    public static void Flush()
    {
        if (!s_anyDirty)
            return;
        s_anyDirty = false;
        for (int i = 0; i < s_pages.Count; i++)
        {
            Page page = s_pages[i];
            if (!page.Dirty)
                continue;
            page.Dirty = false;
            using var snap = page.Image.Duplicate() as Image;
            if (snap is null)
                continue;
            if (page.Texture is null || !GodotObject.IsInstanceValid(page.Texture))
                page.Texture = ImageTexture.CreateFromImage(snap);
            else
                page.Texture.Update(snap);
        }
    }

    private static void EnsurePreDrawHook()
    {
        if (s_preDrawHooked || s_isHeadless)
            return;
        s_preDrawCallable = Callable.From(Flush);
        RenderingServer.Singleton.Connect(RenderingServer.SignalName.FramePreDraw, s_preDrawCallable);
        s_preDrawHooked = true;
    }

    /// <summary>Pack stock HUD borders, progress bars, weapon icons, ammo/health/armor/CTF/waypoint icons
    /// into the atlas during map load and upload once, eliminating first-HUD-frame and mid-match upload stalls.</summary>
    public static void PrewarmStockIcons()
    {
        if (s_disabled || s_isHeadless)
            return;
        EnsurePreDrawHook();
        s_packingPrewarm = true;
        try
        {
            foreach (string bg in s_stockBorders)
            {
                if (HudSkin.ResolveBorderTex(bg) is { } bt)
                    TryResolve(bt, out _);
            }
            foreach (string bar in s_stockBars)
            {
                if (HudSkin.ResolveProgressBarTex(bar, false) is { } bh)
                    TryResolve(bh, out _);
                if (HudSkin.ResolveProgressBarTex(bar, true) is { } bv)
                    TryResolve(bv, out _);
            }
            foreach (string pic in s_stockSkinPics)
            {
                if (HudSkin.ResolveSkinPicTex(pic) is { } sp)
                    TryResolve(sp, out _);
            }
            foreach (var w in VortexArena.Common.Gameplay.Weapons.All)
            {
                if (WeaponHud.Icon(w) is { } wi)
                    TryResolve(wi, out _);
            }
            foreach (string path in s_stockDirectPics)
            {
                if (TextureCache.Get(path) is { } dt)
                    TryResolve(dt, out _);
            }
            EnsurePage0();
            Flush();
            s_prewarmedOnce = true;
        }
        finally
        {
            s_packingPrewarm = false;
        }
    }

    private static readonly string[] s_stockBorders =
    {
        "border_default", "border_default_south", "border_default_north",
        "border_default_east", "border_default_west",
        "border_tab_south", "border_tab_north",
        "border_corner_northwest", "border_corner_northeast",
        "border_corner_southwest", "border_corner_southeast",
        "border_weapons", "border_ammo", "border_healtharmor", "border_timer",
        "border_score", "border_radar", "border_modicons", "border_notify",
        "border_chat", "border_centerprint", "border_vote", "border_powerups",
    };

    private static readonly string[] s_stockBars =
    {
        "progressbar", "progressbar_health", "progressbar_armor",
        "progressbar_fuel", "progressbar_strength", "progressbar_shield",
    };

    private static readonly string[] s_stockSkinPics =
    {
        "health", "armor", "shells", "bullets", "rockets", "cells", "fuel", "plasma",
        "weapon_current_bg", "weapon_complainbubble", "weapon_accuracy",
        "flag_red_taken", "flag_red_lost", "flag_red_carrying", "flag_red_shielded",
        "flag_blue_taken", "flag_blue_lost", "flag_blue_carrying", "flag_blue_shielded",
        "flag_yellow_taken", "flag_yellow_lost", "flag_yellow_carrying", "flag_yellow_shielded",
        "flag_pink_taken", "flag_pink_lost", "flag_pink_carrying", "flag_pink_shielded",
        "flag_neutral_taken", "flag_neutral_lost", "flag_neutral_carrying", "flag_neutral_shielded",
        "notify_death", "notify_fall", "notify_lava", "notify_slime", "notify_drown",
        "notify_void", "notify_telefrag", "notify_teamkill_red", "notify_teamkill_blue",
        "notify_selfkill", "notify_camping", "notify_balldropped", "notify_ballcarried",
        "strength", "shield", "superweapons", "jetpack",
        "num_0", "num_1", "num_2", "num_3", "num_4", "num_5", "num_6", "num_7", "num_8", "num_9",
    };

    private static readonly string[] s_stockDirectPics =
    {
        "gfx/teamradar_ping", "gfx/teamradar_icon_1", "gfx/teamradar_icon_glow",
        "gfx/teamradar_icon_flag", "gfx/teamradar_icon_flagcarrier",
        "gfx/teamradar_icon_cp", "gfx/teamradar_icon_generator",
        "gfx/sb_player_ready", "gfx/sb_spectator",
    };

    /// <summary>Resolve (or pack during prewarm) <paramref name="source"/> into the shared HUD atlas.
    /// After load-time prewarming finishes, uncached icons draw directly without triggering a synchronous
    /// <c>Texture2D.GetImage()</c> GPU readback or a 4 MiB atlas upload mid-match.</summary>
    public static bool TryResolve(Texture2D? source, out Entry entry)
    {
        entry = default;
        if (s_disabled || s_isHeadless || source is null || !GodotObject.IsInstanceValid(source))
            return false;
        if (source is ViewportTexture)
            return false;

        ulong id = source.GetInstanceId();
        if (s_entries.TryGetValue(id, out Entry? cached))
        {
            if (cached is { } hit && GodotObject.IsInstanceValid(hit.Texture))
            {
                entry = hit;
                return true;
            }
            if (cached is null)
                return false;
            s_entries.Remove(id);
        }

        // Never invoke source.GetImage() (synchronous Vulkan readback) + 4 MiB atlas upload during live gameplay.
        if (s_prewarmedOnce && !s_packingPrewarm)
            return false;

        Entry? packed = TryPack(source);
        s_entries[id] = packed;
        if (packed is { } ok)
        {
            entry = ok;
            return true;
        }
        return false;
    }

    /// <summary>Draw a solid coloured rectangle through Page 0's reserved white block so solid fills,
    /// panel fallbacks, and bar highlights batch in the exact same draw call as 9-slice borders and icons.</summary>
    public static void DrawSolidRect(CanvasItem ci, Rect2 dst, Color color)
    {
        if (dst.Size.X <= 0f || dst.Size.Y <= 0f) return;
        if (!s_disabled && !s_isHeadless)
        {
            Page page0 = EnsurePage0();
            if (page0.Texture is { } tex && GodotObject.IsInstanceValid(tex))
            {
                ci.DrawTextureRectRegion(tex, dst, WhiteRect, color);
                return;
            }
        }
        ci.DrawRect(dst, color);
    }

    private static Page EnsurePage0()
    {
        if (s_pages.Count == 0)
        {
            var p = new Page(reserveWhitePixel: true);
            using var snap = p.Image.Duplicate() as Image;
            p.Texture = ImageTexture.CreateFromImage(snap ?? p.Image);
            p.Dirty = false;
            s_pages.Add(p);
            EnsurePreDrawHook();
        }
        else if (s_pages[0].Texture is null || !GodotObject.IsInstanceValid(s_pages[0].Texture))
        {
            using var snap = s_pages[0].Image.Duplicate() as Image;
            s_pages[0].Texture = ImageTexture.CreateFromImage(snap ?? s_pages[0].Image);
            s_pages[0].Dirty = false;
        }
        return s_pages[0];
    }

    /// <summary>Draw <paramref name="tex"/> into <paramref name="dst"/> through the shared atlas when eligible.</summary>
    public static void DrawPic(CanvasItem ci, Texture2D tex, Rect2 dst, Color modulate)
    {
        if (dst.Size.X <= 0f || dst.Size.Y <= 0f) return;
        if (TryResolve(tex, out Entry e))
            ci.DrawTextureRectRegion(e.Texture, dst, e.SrcRect, modulate);
        else
            ci.DrawTextureRect(tex, dst, false, modulate);
    }

    /// <summary>Draw normalized 0..1 UV sub-region <paramref name="srcUv"/> of <paramref name="tex"/> into
    /// <paramref name="dst"/> through the shared atlas when eligible.</summary>
    public static void DrawSubPic(CanvasItem ci, Texture2D tex, Rect2 dst, Rect2 srcUv, Color modulate)
    {
        if (dst.Size.X <= 0f || dst.Size.Y <= 0f) return;
        if (TryResolve(tex, out Entry e))
        {
            var srcPx = new Rect2(
                e.SrcRect.Position.X + srcUv.Position.X * e.SrcRect.Size.X,
                e.SrcRect.Position.Y + srcUv.Position.Y * e.SrcRect.Size.Y,
                srcUv.Size.X * e.SrcRect.Size.X,
                srcUv.Size.Y * e.SrcRect.Size.Y);
            ci.DrawTextureRectRegion(e.Texture, dst, srcPx, modulate);
        }
        else
        {
            Vector2 ts = tex.GetSize();
            var srcPx = new Rect2(
                srcUv.Position.X * ts.X, srcUv.Position.Y * ts.Y,
                srcUv.Size.X * ts.X, srcUv.Size.Y * ts.Y);
            ci.DrawTextureRectRegion(tex, dst, srcPx, modulate);
        }
    }

    /// <summary>Draw pixel sub-region <paramref name="srcPx"/> of <paramref name="tex"/> into <paramref name="dst"/>
    /// through the shared atlas when eligible.</summary>
    public static void DrawSubPicPx(CanvasItem ci, Texture2D tex, Rect2 dst, Rect2 srcPx, Color modulate)
    {
        if (dst.Size.X <= 0f || dst.Size.Y <= 0f) return;
        if (TryResolve(tex, out Entry e))
        {
            var mapped = new Rect2(
                e.SrcRect.Position.X + srcPx.Position.X,
                e.SrcRect.Position.Y + srcPx.Position.Y,
                srcPx.Size.X,
                srcPx.Size.Y);
            ci.DrawTextureRectRegion(e.Texture, dst, mapped, modulate);
        }
        else
        {
            ci.DrawTextureRectRegion(tex, dst, srcPx, modulate);
        }
    }

    private static Entry? TryPack(Texture2D source)
    {
        Vector2 sz = source.GetSize();
        int w = (int)sz.X;
        int h = (int)sz.Y;
        if (w <= 0 || h <= 0 || w > MaxSpriteExtent || h > MaxSpriteExtent)
            return null;

        Image? raw = source.GetImage();
        if (raw is null || raw.IsEmpty())
            return null;
        if (raw.GetWidth() != w || raw.GetHeight() != h)
            return null;

        Image src = raw;
        bool disposeSrc = false;
        if (src.IsCompressed() || src.HasMipmaps() || src.GetFormat() != Image.Format.Rgba8)
        {
            if (raw.Duplicate() is not Image copy)
                return null;
            src = copy;
            disposeSrc = true;
            if (src.IsCompressed() && src.Decompress() != Error.Ok)
            {
                src.Dispose();
                return null;
            }
            if (src.HasMipmaps())
                src.ClearMipmaps();
            if (src.GetFormat() != Image.Format.Rgba8)
                src.Convert(Image.Format.Rgba8);
        }

        try
        {
            int slotW = w + 2; // 1px extruded padding on both sides
            int slotH = h + 2;
            Page? page = AllocateSlot(slotW, slotH, out int sx, out int sy);
            if (page is null)
                return null;

            // Interior pixels live at (px, py); 1px border lives around [px-1..px+w, py-1..py+h].
            int px = sx + 1;
            int py = sy + 1;
            Image dst = page.Image;
            dst.BlitRect(src, new Rect2I(0, 0, w, h), new Vector2I(px, py));

            // Extrude 1px top/bottom/left/right edges + 4 corners so linear filtering matches CLAMP_TO_EDGE.
            dst.BlitRect(src, new Rect2I(0, 0, w, 1), new Vector2I(px, py - 1));
            dst.BlitRect(src, new Rect2I(0, h - 1, w, 1), new Vector2I(px, py + h));
            dst.BlitRect(src, new Rect2I(0, 0, 1, h), new Vector2I(px - 1, py));
            dst.BlitRect(src, new Rect2I(w - 1, 0, 1, h), new Vector2I(px + w, py));
            dst.SetPixel(px - 1, py - 1, src.GetPixel(0, 0));
            dst.SetPixel(px + w, py - 1, src.GetPixel(w - 1, 0));
            dst.SetPixel(px - 1, py + h, src.GetPixel(0, h - 1));
            dst.SetPixel(px + w, py + h, src.GetPixel(w - 1, h - 1));

            if (page.Texture is null || !GodotObject.IsInstanceValid(page.Texture))
            {
                using var initSnap = dst.Duplicate() as Image;
                page.Texture = ImageTexture.CreateFromImage(initSnap ?? dst);
            }
            page.Dirty = true;
            s_anyDirty = true;
            EnsurePreDrawHook();

            return new Entry(page.Texture, new Rect2(px, py, w, h), new Vector2(w, h));
        }
        finally
        {
            if (disposeSrc)
                src.Dispose();
        }
    }

    private static Page? AllocateSlot(int slotW, int slotH, out int outX, out int outY)
    {
        outX = 0;
        outY = 0;
        if (slotW + 2 > PageWidth || slotH + 2 > PageHeight)
            return null;

        Page? page = s_pages.Count > 0 ? s_pages[^1] : null;
        if (page is not null && page.X + slotW + 1 > PageWidth)
        {
            page.X = 1;
            page.Y += page.RowHeight + 1;
            page.RowHeight = 0;
        }
        if (page is null || page.Y + slotH + 1 > PageHeight)
        {
            if (s_pages.Count >= MaxPages)
                return null;
            page = new Page(reserveWhitePixel: s_pages.Count == 0);
            s_pages.Add(page);
        }

        outX = page.X;
        outY = page.Y;
        page.X += slotW + 1;
        if (slotH > page.RowHeight)
            page.RowHeight = slotH;
        return page;
    }
}

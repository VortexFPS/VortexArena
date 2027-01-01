using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Game.Text;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The look of the Vortex menu in one place: colours, fonts and the size everything is drawn at. Pages write
/// their measurements in the design's own units (planning/menu-hud-design, drawn on a 1080-high page) and
/// <see cref="F"/> turns them into whole window pixels, so text and edges stay sharp at every size. The player's
/// "Menu size" setting is a zoom on top of that: a smaller size shows more, it does not leave gaps.
/// </summary>
public static class Vx
{
    public const string StyleCvar = "menu_style";       // "vortex" or "classic"
    public const string SizeCvar = "menu_size";         // percent: 85, 75 or 65

    public const string FinishCvar = "menu_finish";
    // These values are saved in player profiles. Keep them stable when adding finishes.
    public enum Finish { Slipstream = 0, Afterburn = 1, Aurora = 2 }
    public static Finish Look { get; private set; }

    private sealed record Palette(Color Ink, Color Accent, Color Highlight, Color Pane, Color Solid, Color Side);
    private static readonly Palette[] Finishes =
    {
        new(new("071323"), new("39bcff"), new("6deaff"), new("081726e8"), new("091827f9"), new("0b1d30f5")),
        new(new("151210"), new("ff7942"), new("ffb867"), new("181514f5"), new("191716fd"), new("221f1cfb")),
        new(new("100e24"), new("b8a0ff"), new("75ffdf"), new("13132bd9"), new("191734eb"), new("181431ee")),
    };
    private static Palette ColorsForMenu => Finishes[(int)Look];
    public static Color Ink => ColorsForMenu.Ink;
    public static Color Blue => ColorsForMenu.Accent;
    public static Color Cyan => ColorsForMenu.Highlight;
    public static Color Pane => ColorsForMenu.Pane;
    public static Color Solid => ColorsForMenu.Solid;
    public static Color Side => ColorsForMenu.Side;

    public static readonly Color Frost = new("f1f5f9"), Orange = new("ff5a3c"), Amber = new("ffc046"), Green = new("38e08a"), Red = new("ff6a61"), BlueTeam = new("55adff"),
        Muted = new("a9b5c2"), OnBlue = new("04121f"), MutedInk = new("42505f"), ServerBlue = new("7fb4ff"),
        ChipText = new("dbe3eb"), White = Colors.White;

    public static readonly Color Line = Light(0.17f), Fill = Light(0.09f), Button = Light(0.15f);

    /// <summary>The design's light grey at a given strength, for fills and lines over a dark panel.</summary>
    public static Color Light(float a) => new(226 / 255f, 234 / 255f, 242 / 255f, a);

    public static Color A(Color c, float a) => new(c.R, c.G, c.B, c.A * a);

    public static Color SelectionText => Look == Finish.Aurora ? Cyan : Ink;

    /// <summary>One selection treatment for tabs, categories and mode tiles.</summary>
    public static void PaintSelection(Control on, Rect2 r)
    {
        switch (Look)
        {
            case Finish.Afterburn:
                on.DrawRect(r, Blue);
                for (int i = 0; i < 3; i++)
                {
                    Vector2 bottom = r.End - new Vector2(F(30 - 9 * i), F(4));
                    on.DrawLine(bottom, bottom + new Vector2(F(6), -F(11)), A(Ink, 0.42f), L(4), true);
                }
                break;
            case Finish.Aurora:
                GradientFill(on, r, A(Blue, 0.32f), A(Cyan, 0.08f));
                on.DrawRect(r.Grow(-0.5f), A(Cyan, 0.5f), false, 1f);
                on.DrawRect(new Rect2(r.Position.X, r.End.Y - L(3), r.Size.X, L(3)), Cyan);
                break;
            default:
                Cut(on.GetCanvasItem(), r, Frost, F(13));
                on.DrawRect(new Rect2(r.Position, new Vector2(L(5), r.Size.Y)), Blue);
                break;
        }
    }

    private static readonly Vector2[] s_gradPts = new Vector2[4];
    private static readonly Color[] s_gradCols = new Color[4];

    public static void GradientFill(CanvasItem on, Rect2 r, Color start, Color end, bool vertical = false)
    {
        s_gradPts[0] = r.Position;
        s_gradPts[1] = new Vector2(r.End.X, r.Position.Y);
        s_gradPts[2] = r.End;
        s_gradPts[3] = new Vector2(r.Position.X, r.End.Y);
        if (vertical)
        {
            s_gradCols[0] = start; s_gradCols[1] = start; s_gradCols[2] = end; s_gradCols[3] = end;
        }
        else
        {
            s_gradCols[0] = start; s_gradCols[1] = end; s_gradCols[2] = end; s_gradCols[3] = start;
        }
        on.DrawPolygon(s_gradPts, s_gradCols);
    }

    // ------------------------------------------------------------------------------------------------- size

    /// <summary>Window pixels per design unit.</summary>
    public static float S { get; private set; } = 0.75f;

    /// <summary>True once the keyboard or a gamepad is what moves around the menu; focus is only drawn then.</summary>
    public static bool KeyNav { get; set; }

    /// <summary>True while key hints name a gamepad's buttons: it was used last, or the player always wants them.</summary>
    public static bool OnPad => VortexArena.Engine.Console.BindHints.For == VortexArena.Common.Input.InputDevice.Gamepad;

    /// <summary>What an input says about <see cref="KeyNav"/>: true for keys and gamepad, false for the mouse, null for neither.</summary>
    public static bool? NavFrom(InputEvent e, Viewport view) => e switch
    {
        InputEventKey { Pressed: true } k => k.Keycode is Key.Up or Key.Down or Key.Left or Key.Right or Key.Tab || k.Keycode is Key.Enter or Key.KpEnter && view.GuiGetFocusOwner() is null ? true : null,
        InputEventJoypadButton { Pressed: true } => true,
        InputEventJoypadMotion m when Mathf.Abs(m.AxisValue) > 0.5f => true,
        InputEventMouseButton { Pressed: true } => false,
        InputEventMouseMotion m when m.Relative.LengthSquared() > 4f => false,
        _ => null,
    };

    public static bool Enabled => !string.Equals(MenuState.Cvars.GetString(StyleCvar), "classic", StringComparison.OrdinalIgnoreCase);

    public static void RegisterDefaults(CvarService c)
    {
        c.Register(StyleCvar, "vortex", CvarFlags.Save, "which menu to show: \"vortex\", or \"classic\" for Xonotic's fan of dialogs");
        c.Register(SizeCvar, "75", CvarFlags.Save, "how large the Vortex menu is drawn, in percent of full size: 85 large, 75 medium, 65 small");
        c.Register(FinishCvar, ((int)Finish.Slipstream).ToString(System.Globalization.CultureInfo.InvariantCulture),
            CvarFlags.Save, "menu and scoreboard finish: 0 Slipstream, 1 Afterburn, 2 Aurora");
        VortexArena.Common.Loading.LoadingStyles.Register(c);
        VxServers.RegisterDefaults(c);
        VxNews.RegisterDefaults(c);
        WelcomePage.RegisterDefaults(c);
    }

    /// <summary>Works out <see cref="S"/> for a window. Returns true when it changed and pages have to be rebuilt.</summary>
    public static bool Fit(Vector2 window)
    {
        float s = SizeFor(window, MenuState.Cvars.GetFloat(SizeCvar));
        var finish = (Finish)Mathf.Clamp((int)MenuState.Cvars.GetFloat(FinishCvar), 0, Finishes.Length - 1);
        if (Look == finish && Mathf.IsEqualApprox(s, S))
            return false;
        Look = finish;
        S = s;
        _theme = null;
        return true;
    }

    /// <summary>
    /// The scale for a window size and a "menu size" in percent. Small windows do not go below the point where the
    /// smallest text (17 units) falls under 10 pixels, unless the window is too narrow to hold a page at that size.
    /// </summary>
    public static float SizeFor(Vector2 window, float percent)
    {
        float k = Mathf.Clamp(percent <= 0f ? 75f : percent, 50f, 120f) / 100f;
        float s = Mathf.Max(k * window.Y / 1080f, 0.62f);
        return Mathf.Max(0.2f, Mathf.Min(s, window.X / 1900f));
    }

    /// <summary>Design units to whole pixels.</summary>
    public static float F(float units) => Mathf.Round(units * S);
    public static int P(float units) => Mathf.RoundToInt(units * S);
    /// <summary>A line's thickness: never thinner than a pixel.</summary>
    public static float L(float units) => Mathf.Max(1f, Mathf.Round(units * S));

    // ------------------------------------------------------------------------------------------------- fonts

    public enum Face { Display, Medium, Semi, Bold, Body, BodyBold }

    private static readonly Font?[] Fonts = new Font?[6];
    // Capital height as a share of the font size, for centring a line of text on its capitals.
    private static readonly float[] Cap = { 0.703f, 0.656f, 0.656f, 0.656f, 0.734f, 0.734f };

    public static Font Get(Face f)
    {
        if (Fonts[(int)f] is { } done)
            return done;
        Font font = f switch
        {
            Face.Display => Load("Vortexal.woff2", "Inter.ttf"),
            Face.Medium => Load("Rajdhani-Medium.ttf", "Inter.ttf"),
            Face.Semi => Load("Rajdhani-SemiBold.ttf", "Inter.ttf"),
            Face.Bold => Load("Rajdhani-Bold.ttf", "Inter.ttf"),
            _ => Weight(Load("Inter.ttf"), f == Face.Body ? 450 : 600),
        };
        return Fonts[(int)f] = font;
    }

    private static Font Load(params string[] files)
    {
        FontFile? first = null;
        var rest = new Godot.Collections.Array<Font>();
        // Whatever the menu's own faces lack (Chinese, Japanese, player names full of symbols) comes from
        // Unifont, and the symbols players put in their names (stars, faces) from Xolonium.
        foreach (string file in new List<string>(files) { "xolonium-regular.otf", "DejaVuSans-Bold.ttf", "unifont.ttf" })
        {
            string path = "fonts/" + file;
            if (MenuState.Vfs is not { } vfs || !vfs.Exists(path))
                continue;
            var f = new FontFile { Data = vfs.ReadBytes(path), Hinting = TextServer.Hinting.Light, SubpixelPositioning = TextServer.SubpixelPositioning.Auto };
            if (first is null) first = f; else rest.Add(f);
        }
        if (first is null)
            return ThemeDB.FallbackFont;
        first.Fallbacks = rest;
        return first;
    }

    private static Font Weight(Font font, int weight) => new FontVariation
    {
        BaseFont = font,
        VariationOpentype = new Godot.Collections.Dictionary { ["wght"] = weight },
    };

    public static int Fs(float units) => Math.Max(8, Mathf.RoundToInt(units * S));

    private static readonly HashSet<(Face, int)> Drawn = new();

    /// <summary>
    /// Draw a face's basic letters the first time a size of it is used. Letters added one by one go into a texture the
    /// render thread may be copying at that moment, which logs an error each time and can cost a frame.
    /// </summary>
    private static void Ready(Face face, int fs)
    {
        if (!Drawn.Add((face, fs))) return;
        if (Get(face).GetRids() is { Count: > 0 } rids)
            TextServerManager.GetPrimaryInterface().FontRenderRange(rids[0], new Vector2I(fs, 0), 32, 126);
    }

    /// <summary>
    /// The stars, faces and old Quake letters of player and server names. Only the game's own text drawing has their
    /// pictures: this menu's faces have other signs under the same numbers, or none.
    /// </summary>
    private static bool HasSymbols(string text)
    {
        foreach (char c in text)
            if (c is >= '\uE000' and <= '\uE0FF' or >= '\u2190' and <= '\u2BFF' or >= '\uD83C' and <= '\uD83E') return true;
        return false;
    }

    private static int GameSlot(Face face) => face is Face.Body or Face.BodyBold ? DpText.Menu : DpText.MenuBold;

    // The game measures text by its line height, this menu by the size of its letters.
    private static float GameSize(Face face, float size) => Mathf.Round(Fs(size) * (face is Face.Body or Face.BodyBold ? 1.15f : 1.2f));

    public static float Width(string text, Face face, float size) =>
        text.Length == 0 ? 0f
        : HasSymbols(text) ? DpText.Measure(GameSlot(face), text, GameSize(face, size))
        : Get(face).GetStringSize(text, HorizontalAlignment.Left, -1, Fs(size)).X;

    private static readonly Dictionary<(string, Face, int, int), string> Fitted = new();

    /// <summary>The text shortened with "…" until it fits <paramref name="width"/> pixels.</summary>
    public static string Shorten(string text, Face face, float size, float width)
    {
        if (text.Length == 0 || width <= 0f)
            return "";
        var key = (text, face, Fs(size), (int)width);
        if (Fitted.TryGetValue(key, out string? had))
            return had;
        string s = text;
        if (Width(s, face, size) > width)
        {
            int lo = 0, hi = text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (Width(text[..mid].TrimEnd() + "…", face, size) <= width) lo = mid; else hi = mid - 1;
            }
            if (lo > 0 && char.IsHighSurrogate(text[lo - 1])) lo--;
            s = lo == 0 ? "" : text[..lo].TrimEnd() + "…";
        }
        if (Fitted.Count > 4000) Fitted.Clear();
        return Fitted[key] = s;
    }

    /// <summary>
    /// Draws one line of text centred on <paramref name="cy"/> by its capitals. Returns its width in pixels.
    /// With a <paramref name="width"/>, longer text is shortened; <paramref name="align"/> is -1 left, 0 centre, 1 right
    /// inside that width.
    /// </summary>
    public static float Text(CanvasItem on, float x, float cy, string text, Face face, float size, Color color, float width = -1f, int align = -1)
    {
        if (string.IsNullOrEmpty(text))
            return 0f;
        if (width >= 0f)
            text = Shorten(text, face, size, width);
        float w = Width(text, face, size);
        if (width >= 0f && align >= 0)
            x += align == 0 ? (width - w) * 0.5f : width - w;
        int fs = Fs(size);
        if (HasSymbols(text))
        {
            float cell = GameSize(face, size);
            DpText.Draw(on, GameSlot(face), new Vector2(Mathf.Round(x), Mathf.Round(cy - DpText.CellHeight(GameSlot(face), cell) * 0.5f)), text, cell, color);
            return w;
        }
        Ready(face, fs);
        on.DrawString(Get(face), new Vector2(Mathf.Round(x), Mathf.Round(cy + fs * Cap[(int)face] * 0.5f)), text, HorizontalAlignment.Left, -1, fs, color);
        return w;
    }

    // ----------------------------------------------------------------------------------------------- pictures

    private static readonly Dictionary<string, Texture2D?> Masks = new();

    /// <summary>A skin picture turned into a white stencil, so it can be tinted for dark and light rows alike.</summary>
    public static Texture2D? Mask(string skinImage)
    {
        if (Masks.TryGetValue(skinImage, out Texture2D? had))
            return had;
        Texture2D? made = null;
        if (MenuSkin.SkinImage(skinImage)?.GetImage() is { } img && img.GetWidth() > 0)
        {
            img = (Image)img.Duplicate();
            if (img.IsCompressed()) img.Decompress();
            img.Convert(Image.Format.Rgba8);
            byte[] px = img.GetData();
            int stride = px.Length;
            for (int w = img.GetWidth(), h = img.GetHeight(), i = 0; i < Math.Min(stride, w * h * 4); i += 4)
                px[i] = px[i + 1] = px[i + 2] = 255;
            made = ImageTexture.CreateFromImage(WithMipmaps(Image.CreateFromData(img.GetWidth(), img.GetHeight(), img.HasMipmaps(), Image.Format.Rgba8, px)));
        }
        return Masks[skinImage] = made;
    }

    private static Image WithMipmaps(Image img)
    {
        if (!img.HasMipmaps()) img.GenerateMipmaps();
        return img;
    }

    public static Texture2D? ModeIcon(string gametype) => Mask("gametype_" + (gametype == "freezetag" ? "ft" : gametype));

    private static readonly Dictionary<string, Texture2D?> GameIcons = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Full-colour game icon (Vortex Arena, Xonotic, Rexuiz) for server browser rows, loaded via
    /// <see cref="MenuState.Vfs"/> from <c>gfx/menu/luma/icon_game_&lt;game&gt;</c> with mipmaps.</summary>
    public static Texture2D? GameIcon(string game)
    {
        string key = game.ToLowerInvariant() switch
        {
            "vortex" => "vortex",
            "rexuiz" => "rexuiz",
            "xonotic" or "nexuiz" => "xonotic",
            _ => "",
        };
        if (key.Length == 0)
            return null;
        if (GameIcons.TryGetValue(key, out Texture2D? had))
            return had;
        Texture2D? made = null;
        if (MenuSkin.SkinImage("icon_game_" + key)?.GetImage() is { } src && src.GetWidth() > 0)
        {
            var img = (Image)src.Duplicate();
            if (img.IsCompressed()) img.Decompress();
            made = ImageTexture.CreateFromImage(WithMipmaps(img));
        }
        return GameIcons[key] = made;
    }

    /// <summary>A map's screenshot, or null when the map is not installed here.</summary>
    public static Texture2D? MapPicture(string map) => map.Length > 0 && map != "?" ? MenuSkin.Image(PicturePath(map)) : null;

    private static readonly Dictionary<string, string> PicturePaths = new(StringComparer.OrdinalIgnoreCase);

    private static string PicturePath(string map)
    {
        SyncPictureGeneration();
        return PicturePaths.TryGetValue(map, out string? had) ? had
            : PicturePaths[map] = VortexArena.Common.Menu.MapPreviewPaths.Preview(map, MenuDataBridge.ImageExists);
    }

    // A 1080p preview kept at full size for every card of a page would take 11 MB of video memory each.
    private const string SmallPrefix = "small:";
    private const int SmallWidth = 640;

    /// <summary>The key <see cref="LoadNextPictureKey"/> reports when a map's card picture is ready.</summary>
    public static string ThumbKey(string map) => SmallKey(PicturePath(map));

    private static string SmallKey(string path) =>
        VortexArena.Common.Menu.MapPreviewPaths.IsWide(path) ? SmallPrefix + path : path;

    /// <summary>A picture for a small box, by its path, loaded like <see cref="Later"/>.</summary>
    public static Texture2D? LaterSmall(string path) => Later(SmallKey(path));

    private static Image? DecodePicture(string key)
    {
        if (!key.StartsWith(SmallPrefix, StringComparison.Ordinal)) return MenuSkin.DecodeImageOffThread(key);
        Image? img = MenuSkin.DecodeImageOffThread(key[SmallPrefix.Length..]);
        if (img is null || img.GetWidth() <= SmallWidth) return img;
        if (img.IsCompressed()) img.Decompress();
        img.Resize(SmallWidth, Math.Max(1, img.GetHeight() * SmallWidth / img.GetWidth()), Image.Interpolation.Lanczos);
        return img;
    }

    private static readonly Dictionary<string, Texture2D?> Loaded = new();
    private static readonly Queue<string> Wanted = new();
    private static readonly HashSet<string> WantedSet = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> ReadyKeys = new();
    private const int MaxPictureDecoders = 4;
    private static readonly List<(string Key, int Gen, System.Threading.Tasks.Task<Image?> Task)> s_decodeTasks = new(MaxPictureDecoders);
    private static readonly HashSet<string> s_decodingKeys = new(StringComparer.OrdinalIgnoreCase);
    private static int s_pictureGen = int.MinValue;

    private static void SyncPictureGeneration()
    {
        int gen = MenuSkin.ImageGeneration;
        if (s_pictureGen == gen) return;
        s_pictureGen = gen;
        Loaded.Clear();
        PicturePaths.Clear();
        Wanted.Clear();
        WantedSet.Clear();
        ReadyKeys.Clear();
        s_decodingKeys.Clear();
        DiscardPendingDecodeTasks();
    }

    private static void DiscardPendingDecodeTasks()
    {
        for (int i = 0; i < s_decodeTasks.Count; i++)
        {
            System.Threading.Tasks.Task<Image?> task = s_decodeTasks[i].Task;
            if (task.IsCompleted)
            {
                if (task.IsCompletedSuccessfully) task.Result?.Dispose();
            }
            else
            {
                _ = task.ContinueWith(static t =>
                {
                    if (t.IsCompletedSuccessfully) t.Result?.Dispose();
                }, System.Threading.Tasks.TaskScheduler.Default);
            }
        }
        s_decodeTasks.Clear();
    }

    /// <summary>
    /// A picture for a list: null at first, then decoded off-thread in FIFO order (top visible items first)
    /// across up to 4 parallel workers and uploaded lazily by <see cref="LoadNextPictureKey"/>.
    /// </summary>
    public static Texture2D? Later(string image)
    {
        SyncPictureGeneration();
        if (Loaded.TryGetValue(image, out Texture2D? had)) return had;
        if (MenuSkin.TryGetCachedImage(image, out Texture2D? skinCached))
            return Loaded[image] = skinCached;
        if (!s_decodingKeys.Contains(image) && WantedSet.Add(image))
            Wanted.Enqueue(image);
        return null;
    }

    public static Texture2D? MapThumb(string map) => map.Length > 0 && map != "?" ? Later(ThumbKey(map)) : null;

    /// <summary>Advance off-thread picture decoders (FIFO, up to 4 concurrent); returns one image key that
    /// just became ready on this call, or null if none completed yet.</summary>
    public static string? LoadNextPictureKey()
    {
        SyncPictureGeneration();
        int gen = s_pictureGen;
        string? finished = ReadyKeys.Count > 0 ? ReadyKeys.Dequeue() : null;
        if (finished is null)
        {
            for (int i = 0; i < s_decodeTasks.Count; i++)
            {
                var (imgKey, taskGen, task) = s_decodeTasks[i];
                if (!task.IsCompleted)
                    continue;
                s_decodeTasks.RemoveAt(i);
                s_decodingKeys.Remove(imgKey);
                Image? decoded = task.IsCompletedSuccessfully ? task.Result : null;
                if (taskGen != gen || gen != MenuSkin.ImageGeneration)
                {
                    decoded?.Dispose();
                    i--;
                    continue;
                }
                Loaded[imgKey] = MenuSkin.CacheDecodedImage(imgKey, decoded);
                finished = imgKey;
                break;
            }
        }
        while (s_decodeTasks.Count < MaxPictureDecoders && Wanted.Count > 0)
        {
            string next = Wanted.Dequeue();
            WantedSet.Remove(next);
            if (Loaded.ContainsKey(next) || s_decodingKeys.Contains(next)) continue;
            if (MenuSkin.TryGetCachedImage(next, out Texture2D? cached))
            {
                Loaded[next] = cached;
                if (finished is null) finished = next;
                else ReadyKeys.Enqueue(next);
                continue;
            }
            s_decodingKeys.Add(next);
            string capture = next;
            s_decodeTasks.Add((capture, gen, System.Threading.Tasks.Task.Run(() => DecodePicture(capture))));
        }
        return finished;
    }

    /// <summary>Reads one waiting picture. True when there was one, so the page can draw itself again.</summary>
    public static bool LoadNextPicture() => LoadNextPictureKey() is not null;

    private static readonly Dictionary<(string, int), Texture2D?> Svgs = new();

    /// <summary>A brand drawing from gfx/vortex, rasterised at exactly the height it is shown at.</summary>
    public static Texture2D? Svg(string name, float heightUnits)
    {
        int h = P(heightUnits);
        if (Svgs.TryGetValue((name, h), out Texture2D? had))
            return had;
        Texture2D? made = null;
        string path = $"gfx/vortex/{name}.svg";
        if (MenuState.Vfs is { } vfs && vfs.Exists(path))
        {
            string svg = System.Text.Encoding.UTF8.GetString(vfs.ReadBytes(path));
            var probe = new Image();
            if (probe.LoadSvgFromString(svg) == Error.Ok && probe.GetHeight() > 0)
            {
                var img = new Image();
                if (img.LoadSvgFromString(svg, (float)h / probe.GetHeight()) == Error.Ok)
                    made = ImageTexture.CreateFromImage(img);
            }
        }
        return Svgs[(name, h)] = made;
    }

    // ------------------------------------------------------------------------------------------------- shapes

    private static readonly Vector2[] s_cutPts = new Vector2[5];
    private static readonly Color[] s_oneCol = new Color[1];
    private static readonly Vector2[] s_chevPts = new Vector2[3];
    private static readonly Vector2[] s_starPts = new Vector2[11];
    private static readonly Vector2[] s_starFill = new Vector2[10];
    internal static readonly Vector2[] s_edgePts = new Vector2[6];
    internal static readonly Color[] s_edgeCol = new Color[1];

    /// <summary>A filled box with its bottom-right corner cut off, the shape of every panel and button here.</summary>
    public static void Cut(Rid ci, Rect2 r, Color fill, float cut, float insetLeft = 0f)
    {
        if (r.Size.X <= 0f || r.Size.Y <= 0f || fill.A <= 0f)
            return;
        float c = Mathf.Min(cut, Mathf.Min(r.Size.X, r.Size.Y));
        Vector2 a = r.Position, b = r.End;
        if (c <= 0.5f)
        {
            RenderingServer.CanvasItemAddRect(ci, r, fill);
            return;
        }
        s_cutPts[0] = a + new Vector2(insetLeft, 0f);
        s_cutPts[1] = new Vector2(b.X, a.Y);
        s_cutPts[2] = new Vector2(b.X, b.Y - c);
        s_cutPts[3] = new Vector2(b.X - c, b.Y);
        s_cutPts[4] = new Vector2(a.X, b.Y);
        s_oneCol[0] = fill;
        RenderingServer.CanvasItemAddPolygon(ci, s_cutPts, s_oneCol);
        // The one slanted edge: a hairline of the same colour hides its steps.
        RenderingServer.CanvasItemAddLine(ci, new Vector2(b.X, b.Y - c), new Vector2(b.X - c, b.Y), A(fill, 0.6f), 1f, true);
    }

    public static void Outline(CanvasItem on, Rect2 r, Color c, float w) => on.DrawRect(r.Grow(-w * 0.5f), c, false, w);

    /// <param name="dir">-1 left, 1 right, -2 up, 2 down.</param>
    public static void Chevron(CanvasItem on, Vector2 centre, float size, int dir, Color c)
    {
        float w = F(size) * 0.28f, h = F(size) * 0.5f;
        if (dir is 2 or -2)
        {
            w *= dir * 0.5f;
            s_chevPts[0] = centre + new Vector2(-h, -w);
            s_chevPts[1] = centre + new Vector2(0f, w);
            s_chevPts[2] = centre + new Vector2(h, -w);
            on.DrawPolyline(s_chevPts, c, L(2.4f), true);
            return;
        }
        s_chevPts[0] = centre + new Vector2(-w * dir, -h);
        s_chevPts[1] = centre + new Vector2(w * dir, 0f);
        s_chevPts[2] = centre + new Vector2(-w * dir, h);
        on.DrawPolyline(s_chevPts, c, L(2.4f), true);
    }

    public static void Star(CanvasItem on, Vector2 centre, float size, bool filled, Color c)
    {
        float r = F(size) * 0.5f;
        for (int i = 0; i <= 10; i++)
        {
            float a = -Mathf.Pi / 2f + i * Mathf.Pi / 5f;
            Vector2 pt = centre + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * (i % 2 == 0 ? r : r * 0.45f);
            s_starPts[i] = pt;
            if (i < 10) s_starFill[i] = pt;
        }
        if (filled) on.DrawColoredPolygon(s_starFill, c);
        on.DrawPolyline(s_starPts, c, 1.25f, true);
    }

    // ------------------------------------------------------------------------------------------------- theme

    private static Theme? _theme;

    /// <summary>Defaults for the stock Godot controls a page uses (labels, text boxes, scroll bars).</summary>
    public static Theme Theme => _theme ??= BuildTheme();

    private static Theme BuildTheme()
    {
        var t = new Theme { DefaultFont = Get(Face.Body), DefaultFontSize = Fs(18) };
        t.SetColor("font_color", "Label", Frost);
        t.SetConstant("line_spacing", "Label", P(4));

        StyleBox box = new CutBox { Fill = Fill, Under = Light(0.4f) }, boxOn = new CutBox { Fill = Light(0.13f), Under = Blue };
        foreach (StyleBox b in new[] { box, boxOn })
        {
            b.ContentMarginLeft = b.ContentMarginRight = F(14);
            b.ContentMarginTop = b.ContentMarginBottom = F(8);
        }
        t.SetStylebox("normal", "LineEdit", box);
        t.SetStylebox("focus", "LineEdit", boxOn);
        t.SetStylebox("read_only", "LineEdit", box);
        t.SetColor("font_color", "LineEdit", Frost);
        t.SetColor("font_placeholder_color", "LineEdit", Muted);
        t.SetColor("caret_color", "LineEdit", Frost);
        t.SetColor("selection_color", "LineEdit", A(Blue, 0.5f));
        t.SetFontSize("font_size", "LineEdit", Fs(19));

        t.SetStylebox("normal", "TextEdit", box);
        t.SetStylebox("focus", "TextEdit", boxOn);
        t.SetStylebox("read_only", "TextEdit", box);
        t.SetColor("font_color", "TextEdit", Frost);
        t.SetColor("font_readonly_color", "TextEdit", ChipText);
        t.SetColor("font_placeholder_color", "TextEdit", Muted);
        t.SetColor("caret_color", "TextEdit", Frost);
        t.SetColor("selection_color", "TextEdit", A(Blue, 0.5f));
        t.SetFontSize("font_size", "TextEdit", Fs(17));

        foreach (string type in new[] { "VScrollBar", "HScrollBar" })
        {
            var track = new StyleBoxFlat { BgColor = Light(0.06f) };
            track.ContentMarginLeft = track.ContentMarginRight = type == "VScrollBar" ? F(4) : 0f;
            track.ContentMarginTop = track.ContentMarginBottom = type == "VScrollBar" ? 0f : F(4);
            t.SetStylebox("scroll", type, track);
            t.SetStylebox("scroll_focus", type, track);
            t.SetStylebox("grabber", type, new StyleBoxFlat { BgColor = Light(0.32f) });
            t.SetStylebox("grabber_highlight", type, new StyleBoxFlat { BgColor = Light(0.55f) });
            t.SetStylebox("grabber_pressed", type, new StyleBoxFlat { BgColor = Blue });
            foreach (string icon in new[] { "increment", "increment_highlight", "increment_pressed", "decrement", "decrement_highlight", "decrement_pressed" })
                t.SetIcon(icon, type, new ImageTexture());
        }
        t.SetStylebox("panel", "ScrollContainer", new StyleBoxEmpty());
        t.SetStylebox("focus", "ScrollContainer", new StyleBoxEmpty());
        t.SetStylebox("panel", "TooltipPanel", new CutBox { Fill = new Color(Ink, 0.97f), Edge = Light(0.3f), Pad = new Vector2(F(12), F(8)) });
        t.SetColor("font_color", "TooltipLabel", Frost);
        t.SetFontSize("font_size", "TooltipLabel", Fs(17));
        return t;
    }

    /// <summary>Forget fonts and pictures (the skin or language was reloaded).</summary>
    public static void Reset()
    {
        _theme = null;
        Array.Clear(Fonts);
        Masks.Clear();
        GameIcons.Clear();
        Svgs.Clear();
        Loaded.Clear();
        Wanted.Clear();
        WantedSet.Clear();
        ReadyKeys.Clear();
        DiscardPendingDecodeTasks();
        s_decodingKeys.Clear();
        s_pictureGen = int.MinValue;
        Fitted.Clear();
        Drawn.Clear();
        VxPaint.ResetCaches();
    }

    // ---------------------------------------------------------------------------------------------- building

    /// <summary>A label with menu text, translated.</summary>
    public static Label T(string text, Face face, float size, Color? color = null, bool wrap = false) => Data(Localization.Tr(text), face, size, color, wrap);

    /// <summary>A label with text that is not ours to translate: names, numbers, news.</summary>
    public static Label Data(string text, Face face, float size, Color? color = null, bool wrap = false)
    {
        var l = new Label { Text = text, VerticalAlignment = VerticalAlignment.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
        l.AddThemeFontOverride("font", Get(face));
        l.AddThemeFontSizeOverride("font_size", Fs(size));
        Ready(face, Fs(size));
        l.AddThemeColorOverride("font_color", color ?? Frost);
        if (wrap)
        {
            l.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            l.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        }
        return l;
    }

    /// <summary>Lets a label give up width and end in "…" instead of pushing its neighbours.</summary>
    public static Label Clip(this Label l)
    {
        l.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        l.ClipText = true;
        l.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        return l;
    }

    public static HBoxContainer Row(float gap, params Control?[] items) => Fill_(new HBoxContainer(), gap, items);
    public static VBoxContainer Col(float gap, params Control?[] items) => Fill_(new VBoxContainer(), gap, items);

    private static TBox Fill_<TBox>(TBox box, float gap, Control?[] items) where TBox : BoxContainer
    {
        box.AddThemeConstantOverride("separation", P(gap));
        box.MouseFilter = Control.MouseFilterEnum.Ignore;
        foreach (Control? c in items)
            if (c is not null) box.AddChild(c);
        return box;
    }

    public static Control Gap(float w = 0f, float h = 0f) => new() { CustomMinimumSize = new Vector2(F(w), F(h)), MouseFilter = Control.MouseFilterEnum.Ignore };
    public static Control Spring() => new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore };

    public static MarginContainer Pad(Control inner, float l, float t, float r, float b)
    {
        var m = new MarginContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        m.AddThemeConstantOverride("margin_left", P(l));
        m.AddThemeConstantOverride("margin_top", P(t));
        m.AddThemeConstantOverride("margin_right", P(r));
        m.AddThemeConstantOverride("margin_bottom", P(b));
        m.AddChild(inner);
        return m;
    }

    public static ScrollContainer Scroll(Control inner)
    {
        var s = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FollowFocus = true,
        };
        inner.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        s.AddChild(inner);
        return s;
    }

    public static TextureRect Picture(Texture2D? tex, float w, float h, Color? tint = null, bool cover = false) => new()
    {
        Texture = tex,
        CustomMinimumSize = new Vector2(F(w), F(h)),
        ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
        StretchMode = cover ? TextureRect.StretchModeEnum.KeepAspectCovered : TextureRect.StretchModeEnum.KeepAspectCentered,
        TextureFilter = CanvasItem.TextureFilterEnum.LinearWithMipmaps,
        MouseFilter = Control.MouseFilterEnum.Ignore,
        SelfModulate = tint ?? Colors.White,
        SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        ClipContents = true,
    };

    public static ColorRect Rule() => new() { Color = Line, CustomMinimumSize = new Vector2(0f, 1f), MouseFilter = Control.MouseFilterEnum.Ignore };

    /// <summary>
    /// Places a control on a page by its distance (in design units) from the edges it is tied to. Give two opposite
    /// edges to stretch it, or one edge and a size.
    /// </summary>
    public static TControl At<TControl>(this TControl c, float? left = null, float? top = null, float? right = null, float? bottom = null, float w = 0f, float h = 0f)
        where TControl : Control
    {
        c.AnchorLeft = left is null ? 1f : 0f;
        c.AnchorRight = right is null ? 0f : 1f;
        c.AnchorTop = top is null ? 1f : 0f;
        c.AnchorBottom = bottom is null ? 0f : 1f;
        if (left is null) c.AnchorRight = 1f;
        if (right is null) c.AnchorLeft = 0f;
        if (top is null) c.AnchorBottom = 1f;
        if (bottom is null) c.AnchorTop = 0f;
        c.OffsetLeft = left is { } l ? F(l) : -F(right ?? 0f) - F(w);
        c.OffsetRight = right is { } r ? -F(r) : F(left ?? 0f) + F(w);
        c.OffsetTop = top is { } t ? F(t) : -F(bottom ?? 0f) - F(h);
        c.OffsetBottom = bottom is { } b ? -F(b) : F(top ?? 0f) + F(h);
        c.GrowHorizontal = left is null ? Control.GrowDirection.Begin : Control.GrowDirection.End;
        c.GrowVertical = top is null ? Control.GrowDirection.Begin : Control.GrowDirection.End;
        return c;
    }
}

/// <summary>A panel or button background: a fill with a cut corner, and optionally the blue-tipped line on top.</summary>
public partial class CutBox : StyleBox
{
    public Color Fill { get; set; } = Vx.Pane;
    public float Corner { get; set; }
    public bool Accent { get; set; }
    public Color Under { get; set; } = Colors.Transparent;   // line along the bottom edge
    public Color Edge { get; set; } = Colors.Transparent;
    public Color Bar { get; set; } = Colors.Transparent;     // stripe along the left edge
    public Vector2 Pad { set { ContentMarginLeft = ContentMarginRight = value.X; ContentMarginTop = ContentMarginBottom = value.Y; } }

    public override void _Draw(Rid ci, Rect2 r)
    {
        Vx.Cut(ci, r, Fill, Vx.F(Corner));
        if (Accent)
        {
            float w = Vx.F(44), h = Vx.L(3);
            RenderingServer.CanvasItemAddRect(ci, new Rect2(r.Position, new Vector2(w, h)), Vx.Blue);
            RenderingServer.CanvasItemAddRect(ci, new Rect2(r.Position + new Vector2(w, 0f), new Vector2(r.Size.X - w, h)), Vx.Light(0.16f));
        }
        if (Under.A > 0f)
            RenderingServer.CanvasItemAddRect(ci, new Rect2(r.Position.X, r.End.Y - Vx.L(2), r.Size.X, Vx.L(2)), Under);
        if (Bar.A > 0f)
            RenderingServer.CanvasItemAddRect(ci, new Rect2(r.Position, new Vector2(Vx.F(5), r.Size.Y)), Bar);
        if (Edge.A > 0f)
        {
            float c = Vx.F(Corner), o = 0.5f;
            Vector2 a = r.Position + new Vector2(o, o), b = r.End - new Vector2(o, o);
            Vx.s_edgePts[0] = a;
            Vx.s_edgePts[1] = new Vector2(b.X, a.Y);
            Vx.s_edgePts[2] = new Vector2(b.X, b.Y - c);
            Vx.s_edgePts[3] = new Vector2(b.X - c, b.Y);
            Vx.s_edgePts[4] = new Vector2(a.X, b.Y);
            Vx.s_edgePts[5] = a;
            Vx.s_edgeCol[0] = Edge;
            RenderingServer.CanvasItemAddPolyline(ci, Vx.s_edgePts, Vx.s_edgeCol, 1f);
        }
    }
}

using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Shared GPU straight-alpha white texture atlas for monochrome <see cref="EditorIconPainter"/> icons.
/// Renders every <see cref="EditorIconId"/> ONCE in white across exact integer stroke-calibrated sizes
/// (12, 13, 14, 15, 16 px nominal at 2× supersample with 4× MSAA) into an offscreen <see cref="SubViewport"/>
/// (<c>UpdateMode.Once</c>), bakes the resulting coverage alpha into a straight-alpha white
/// <see cref="ImageTexture"/> (<c>RGB=(255,255,255)</c>, <c>A=coverage</c>), and immediately frees the
/// <see cref="SubViewport"/>. Consumers then draw directly with Godot's default CanvasItem shader
/// (<c>Material = null</c>) — zero per-icon custom shader switches, zero alpha squaring, zero premultiplied
/// darkening, and any non-matching size falls back to exact vector <see cref="EditorIconPainter.Draw"/>.
/// </summary>
internal static partial class EditorIconAtlas
{
    private const int Columns = 8;
    private const int PadPx = 4;
    private const int Supersample = 2;

    // Exact integer nominal icon sizes used across the 1x editor HUD. Any other size (e.g. scaled HUD or
    // 20 px) falls back to exact vector drawing so 1.5 px strokes never distort.
    private static readonly int[] NominalSizes = [12, 13, 14, 15, 16];

    private sealed class SizeBand
    {
        public readonly int NominalPx;
        public readonly int DrawPx;
        public readonly int CellPx;
        public readonly Dictionary<EditorIconId, Rect2> Rects;

        public SizeBand(int nominalPx, int yOffset, EditorIconId[] allIcons)
        {
            NominalPx = nominalPx;
            DrawPx = nominalPx * Supersample;
            CellPx = DrawPx + PadPx * 2;
            Rects = new Dictionary<EditorIconId, Rect2>(allIcons.Length);
            for (int i = 0; i < allIcons.Length; i++)
            {
                int col = i % Columns;
                int row = i / Columns;
                Rects[allIcons[i]] = new Rect2(col * CellPx + PadPx, yOffset + row * CellPx + PadPx, DrawPx, DrawPx);
            }
        }
    }

    private static readonly EditorIconId[] AllIcons = Enum.GetValues<EditorIconId>();
    private static readonly int RowsPerBand = (AllIcons.Length + Columns - 1) / Columns;
    private static readonly SizeBand[] Bands;
    private static readonly int AtlasWidth;
    private static readonly int AtlasHeight;

    static EditorIconAtlas()
    {
        Bands = new SizeBand[NominalSizes.Length];
        int y = 0;
        int maxCell = 0;
        for (int i = 0; i < NominalSizes.Length; i++)
        {
            var band = new SizeBand(NominalSizes[i], y, AllIcons);
            Bands[i] = band;
            y += RowsPerBand * band.CellPx;
            if (band.CellPx > maxCell) maxCell = band.CellPx;
        }
        AtlasWidth = Columns * maxCell;
        AtlasHeight = y;
    }

    private static AtlasHost? s_host;
    private static OrthoLineWarmHost? s_orthoWarm;
    private static bool s_orthoWarmCompleted;
    private static ImageTexture? s_bakedTexture;

    /// <summary>Raised once when the straight-alpha <see cref="ImageTexture"/> finishes baking so early
    /// <see cref="EditorIconRect"/> controls switch from frame-0 vector fallback to batched atlas quads.</summary>
    public static event Action? AtlasReady;

    public static bool IsBakedReady => s_bakedTexture is not null && GodotObject.IsInstanceValid(s_bakedTexture);

    public static void EnsureAttached(Node parent)
    {
        if (DisplayServer.GetName() == "headless")
            return;
        if (!IsBakedReady && (s_host is null || !GodotObject.IsInstanceValid(s_host) || !s_host.IsInsideTree() || s_host.IsQueuedForDeletion()))
        {
            var host = new AtlasHost();
            parent.AddChild(host);
            s_host = host;
        }
        if (!s_orthoWarmCompleted && (s_orthoWarm is null || !GodotObject.IsInstanceValid(s_orthoWarm) || !s_orthoWarm.IsInsideTree() || s_orthoWarm.IsQueuedForDeletion()))
        {
            var warm = new OrthoLineWarmHost();
            parent.AddChild(warm);
            s_orthoWarm = warm;
        }
    }

    public static bool TryGetGlyph(EditorIconId iconId, float destSidePx, out Texture2D texture, out Rect2 srcRect)
    {
        SizeBand? matched = null;
        for (int i = 0; i < Bands.Length; i++)
        {
            // Strict integer-size match so stroke widths never scale relative to vector EditorIconPainter.
            if (MathF.Abs(destSidePx - Bands[i].NominalPx) <= 0.05f)
            {
                matched = Bands[i];
                break;
            }
        }

        if (matched is not null
            && s_bakedTexture is { } tex && GodotObject.IsInstanceValid(tex)
            && matched.Rects.TryGetValue(iconId, out srcRect))
        {
            texture = tex;
            return true;
        }
        texture = null!;
        srcRect = default;
        return false;
    }

    private static void PublishBaked(ImageTexture baked)
    {
        s_bakedTexture = baked;
        Action? listeners = AtlasReady;
        AtlasReady = null;
        listeners?.Invoke();
    }

    private sealed partial class AtlasHost : SubViewport
    {
        private readonly AtlasPainter _painter;
        private bool _baked;
        private bool _postDrawConnected;

        public AtlasHost()
        {
            Name = "EditorIconAtlasViewport";
            Size = new Vector2I(AtlasWidth, AtlasHeight);
            TransparentBg = true;
            Disable3D = true;
            Msaa2D = Msaa.Msaa4X;
            CanvasItemDefaultTextureFilter = DefaultCanvasItemTextureFilter.Linear;
            RenderTargetClearMode = ClearMode.Always;
            RenderTargetUpdateMode = UpdateMode.Once;
            SetProcess(false);
            _painter = new AtlasPainter();
            AddChild(_painter);
        }

        public override void _Ready()
        {
            base._Ready();
            // Fence readback on RenderingServer.FramePostDraw after AtlasPainter._Draw() has run so we never
            // read the SubViewport before GPU completion of the UpdateMode.Once draw pass.
            RenderingServer.Singleton.FramePostDraw += OnFramePostDraw;
            _postDrawConnected = true;
        }

        private void OnFramePostDraw()
        {
            if (_baked || !IsInsideTree())
                return;
            if (!_painter.Drawn)
                return;
            _baked = true;
            DisconnectPostDraw();
            try
            {
                using Image? raw = GetTexture()?.GetImage();
                if (raw is not null && !raw.IsEmpty())
                {
                    if (raw.GetFormat() != Image.Format.Rgba8)
                        raw.Convert(Image.Format.Rgba8);
                    byte[] pixels = raw.GetData();
                    // Fill ALL texels (including alpha==0 transparent neighbors) with pure white RGB=(255,255,255)
                    // so linear filtering across glyph edges interpolates pure white + coverage alpha with zero
                    // dark fringe and zero custom ShaderMaterial switches.
                    for (int i = 0; i + 3 < pixels.Length; i += 4)
                    {
                        pixels[i] = 255;
                        pixels[i + 1] = 255;
                        pixels[i + 2] = 255;
                    }
                    // Do not synchronously Dispose() straight after CreateFromImage under thread_model=2.
                    Image straight = Image.CreateFromData(raw.GetWidth(), raw.GetHeight(), false, Image.Format.Rgba8, pixels);
                    ImageTexture tex = ImageTexture.CreateFromImage(straight);
                    PublishBaked(tex);
                }
            }
            catch
            {
                // Keep exact vector fallback if image readback is unavailable on this backend.
            }
            QueueFree();
        }

        private void DisconnectPostDraw()
        {
            if (!_postDrawConnected)
                return;
            _postDrawConnected = false;
            RenderingServer.Singleton.FramePostDraw -= OnFramePostDraw;
        }

        public override void _ExitTree()
        {
            DisconnectPostDraw();
            if (ReferenceEquals(s_host, this))
                s_host = null;
        }
    }

    private sealed partial class AtlasPainter : Control
    {
        public bool Drawn { get; private set; }

        public AtlasPainter()
        {
            Name = "EditorIconAtlasPainter";
            Size = new Vector2(AtlasWidth, AtlasHeight);
            MouseFilter = MouseFilterEnum.Ignore;
        }

        public override void _Draw()
        {
            const float supersampledStroke = 1.5f * Supersample;
            for (int b = 0; b < Bands.Length; b++)
            {
                SizeBand band = Bands[b];
                for (int i = 0; i < AllIcons.Length; i++)
                {
                    EditorIconId id = AllIcons[i];
                    EditorIconPainter.Draw(this, id, band.Rects[id], Colors.White, supersampledStroke);
                }
            }
            Drawn = true;
        }
    }

    /// <summary>
    /// Tiny 4×4 1× MSAA opaque <see cref="SubViewport"/> (<c>UpdateMode.Once</c>) matching
    /// <see cref="Radiant.EditorOrthoCanvas"/>'s static-layer pipeline state so Godot compiles the 1× MSAA
    /// hardware <c>LINE_LIST</c> and antialiased-line CanvasItem pipelines at editor load time instead of
    /// stalling ~100–285 ms (<c>canvas+1</c>) the first time the user opens Radiant.
    /// </summary>
    private sealed partial class OrthoLineWarmHost : SubViewport
    {
        private readonly OrthoLineWarmPainter _painter;
        private bool _subscribed;

        public OrthoLineWarmHost()
        {
            Name = "EditorOrthoCanvasWarmViewport";
            Size = new Vector2I(4, 4);
            Disable3D = true;
            PositionalShadowAtlasSize = 0;
            TransparentBg = false;
            Msaa2D = Msaa.Disabled;
            Snap2DTransformsToPixel = true;
            RenderTargetClearMode = ClearMode.Always;
            RenderTargetUpdateMode = UpdateMode.Once;
            _painter = new OrthoLineWarmPainter();
            AddChild(_painter);
        }

        public override void _Ready()
        {
            RenderingServer.FramePostDraw += OnFramePostDraw;
            _subscribed = true;
        }

        private void OnFramePostDraw()
        {
            if (!GodotObject.IsInstanceValid(this) || !IsInsideTree())
            {
                DisconnectPostDraw();
                return;
            }
            if (!_painter.Drawn)
                return;
            DisconnectPostDraw();
            s_orthoWarmCompleted = true;
            CallDeferred(Node.MethodName.QueueFree);
        }

        private void DisconnectPostDraw()
        {
            if (!_subscribed)
                return;
            _subscribed = false;
            RenderingServer.FramePostDraw -= OnFramePostDraw;
        }

        public override void _ExitTree()
        {
            DisconnectPostDraw();
            if (ReferenceEquals(s_orthoWarm, this))
                s_orthoWarm = null;
        }
    }

    private sealed partial class OrthoLineWarmPainter : Control
    {
        public bool Drawn { get; private set; }

        public OrthoLineWarmPainter()
        {
            Name = "EditorOrthoCanvasWarmPainter";
            Size = new Vector2(4f, 4f);
            MouseFilter = MouseFilterEnum.Ignore;
        }

        public override void _Draw()
        {
            DrawRect(new Rect2(0f, 0f, 4f, 4f), Colors.Black);
            DrawMultiline(new[] { new Vector2(0f, 1f), new Vector2(3f, 1f) }, Colors.White, -1f);
            DrawMultiline(new[] { new Vector2(0f, 2f), new Vector2(3f, 2f) }, Colors.White, 1.5f);
            DrawLine(new Vector2(0f, 3f), new Vector2(3f, 3f), Colors.White, 1.5f, antialiased: true);
            DrawCircle(new Vector2(2f, 2f), 1f, Colors.White);
            Drawn = true;
        }
    }
}

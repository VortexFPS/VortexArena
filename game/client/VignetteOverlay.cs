using System;
using System.Globalization;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;

namespace VortexArena.Game.Client;

/// <summary>
/// A screen-space vignette — a soft darkened gradient framing the edges of the view. There is no QuakeC
/// ancestor (Darkplaces had no vignette); this is a new client-only cosmetic effect that composites a
/// full-screen <see cref="ColorRect"/> driven by a radial-gradient <see cref="ShaderMaterial"/> on its own
/// <see cref="CanvasLayer"/>, sitting above the 3D view (and the <see cref="ViewEffects"/> tint) but BELOW the
/// HUD so health/ammo/crosshair stay crisp. It mirrors the <see cref="ViewEffects"/> structure (full-rect quad,
/// live cvar reads) but self-drives in <see cref="_Process"/> instead of being fed by the host.
///
/// <para><b>The gradient model.</b> The shader computes a radial coordinate <c>t</c> that is 0 at the screen
/// centre and 1 at the screen edge (&gt;1 toward the corners). <c>cl_vignette_roundness</c> morphs the
/// iso-darkness contours from screen-hugging rectangles (0) to ellipses/circles (1). The colour is a
/// piecewise-linear ramp over a list of "bands": each band has a colour, an opacity, and a thickness (the
/// radial width over which it blends toward the next band inward). The innermost band always fades to fully
/// transparent at the centre, so the middle of the screen is never darkened.</para>
///
/// <para><b>Cvars</b> (all <c>cl_</c>, archived):
/// <list type="bullet">
///   <item><c>cl_vignette</c> — master on/off (1 = on).</item>
///   <item><c>cl_vignette_preset</c> — a number: <c>0</c> = off, <c>1</c> = subtle, <c>2</c> = medium (default),
///         <c>3</c> = heavy, <c>4</c> = cinematic, <c>5</c> = custom. The built-in presets are all-black with a
///         transparent centre; only <c>5</c> (custom) reads the per-band cvars below.</item>
///   <item><c>cl_vignette_roundness</c> — 0..1 shape (rectangular ↔ round). [custom]</item>
///   <item><c>cl_vignette_bands</c> — number of active colour bands, 1..4. [custom]</item>
///   <item><c>cl_vignette_band{N}_color</c> — "r g b" (0..1) of band N (N = 1 outermost … 4 innermost). [custom]</item>
///   <item><c>cl_vignette_band{N}_alpha</c> — band N opacity 0..1. [custom]</item>
///   <item><c>cl_vignette_band{N}_thickness</c> — band N radial thickness 0..1. [custom]</item>
/// </list>
/// Example: <c>set cl_vignette_preset 5; set cl_vignette_band1_color "0.1 0 0.2"; set cl_vignette_band1_alpha 0.6</c>.</para>
/// </summary>
public partial class VignetteOverlay : CanvasLayer
{
    /// <summary>Max colour bands (band 1 = outermost/edge … band 4 = innermost).</summary>
    private const int MaxBands = 4;

    private const int BakedSize = 128;

    private partial class RingCanvas : Control
    {
        public ImageTexture? Texture;
        public float InnerU0, InnerV0, InnerU1, InnerV1;
        public bool HasHole;

        public override void _Draw()
        {
            if (Texture is null) return;
            Vector2 sz = Size;
            if (sz.X <= 0f || sz.Y <= 0f) return;
            Rid rid = GetCanvasItem();
            Rid texRid = Texture.GetRid();
            if (!HasHole)
            {
                DrawTextureRect(Texture, new Rect2(Vector2.Zero, sz), false);
                return;
            }
            float x0 = InnerU0 * sz.X, x1 = InnerU1 * sz.X;
            float y0 = InnerV0 * sz.Y, y1 = InnerV1 * sz.Y;
            float w = sz.X, h = sz.Y;
            float u0 = InnerU0, u1 = InnerU1, v0 = InnerV0, v1 = InnerV1;
            // 4 border strips (top, bottom, left-mid, right-mid) covering 100% of non-zero vignette pixels
            // while skipping the fully transparent interior rectangle (~40-55% less 2D alpha-blend fillrate).
            Vector2[] pts =
            {
                // Top strip [0..w] x [0..y0]
                new(0, 0), new(w, 0), new(w, y0), new(0, y0),
                // Bottom strip [0..w] x [y1..h]
                new(0, y1), new(w, y1), new(w, h), new(0, h),
                // Left strip [0..x0] x [y0..y1]
                new(0, y0), new(x0, y0), new(x0, y1), new(0, y1),
                // Right strip [x1..w] x [y0..y1]
                new(x1, y0), new(w, y0), new(w, y1), new(x1, y1),
            };
            Vector2[] uvs =
            {
                new(0, 0), new(1, 0), new(1, v0), new(0, v0),
                new(0, v1), new(1, v1), new(1, 1), new(0, 1),
                new(0, v0), new(u0, v0), new(u0, v1), new(0, v1),
                new(u1, v0), new(1, v0), new(1, v1), new(u1, v1),
            };
            int[] idx =
            {
                0, 1, 2, 0, 2, 3,
                4, 5, 6, 4, 6, 7,
                8, 9, 10, 8, 10, 11,
                12, 13, 14, 12, 14, 15,
            };
            Color[] cols = new Color[16];
            Array.Fill(cols, Colors.White);
            RenderingServer.CanvasItemAddTriangleArray(rid, idx, pts, cols, uvs, null, null, texRid);
        }
    }

    private RingCanvas _rect = null!;
    private ImageTexture? _texture;
    private byte[]? _pixels;
    private Sig _last;     // last applied cvar snapshot — skip the re-upload while nothing changed
    private bool _hasLast;
    private volatile bool _dirty = true;
    private VortexArena.Engine.Simulation.CvarService? _apiStore;
    private bool _subscribedMenu;

    // One band of the gradient: an "r g b" colour, an opacity, and the radial thickness over which it blends
    // inward to the next band (the innermost band blends to a fully-transparent centre).
    private readonly record struct Band(Color Color, float Alpha, float Thickness);

    // A snapshot of every cvar that affects the result — compared frame-to-frame so we only rebuild + re-upload
    // the shader uniforms when something actually changed (no per-frame allocation in the steady state).
    private readonly record struct Sig(
        bool Enabled, int Preset, float Roundness, int Bands,
        Color C1, float A1, float T1,
        Color C2, float A2, float T2,
        Color C3, float A3, float T3,
        Color C4, float A4, float T4);

    // RingCanvas renders with a pre-baked 128x128 ImageTexture (no custom shader to compile).
    internal static void PrimeShader() { }

    public override void _Ready()
    {
        // Above the 3D view + the ViewEffects damage/liquid tint (layer -1), below the HUD (layers 4/5) so the
        // vignette frames the world without dimming health/ammo/crosshair.
        Layer = 1;

        // Idempotent — never clobbers a value the cfg/menu store already set (also registered at boot by
        // ClientSettings so the menu/console see them pre-match).
        RegisterDefaults(Api.Cvars);

        // Pre-baked 128x128 bilinear 4-strip hollow ring replaces a full-screen per-pixel loop shader with a
        // single CanvasItemAddTriangleArray covering only the non-transparent border rim (~40-55% less 2D fill).
        _rect = new RingCanvas
        {
            Name = "Vignette",
            AnchorRight = 1f,
            AnchorBottom = 1f,
            OffsetLeft = 0f,
            OffsetTop = 0f,
            OffsetRight = 0f,
            OffsetBottom = 0f,
            TextureFilter = CanvasItem.TextureFilterEnum.Linear,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        AddChild(_rect);

        if (Api.Services is not null && Api.Cvars is VortexArena.Engine.Simulation.CvarService apiStore)
        {
            _apiStore = apiStore;
            apiStore.Changed += OnCvarChanged;
        }
        VortexArena.Game.Menu.MenuState.Cvars.Changed += OnCvarChanged;
        _subscribedMenu = true;

        _dirty = false;
        Apply(ReadSig());
    }

    public override void _ExitTree()
    {
        if (_apiStore is not null)
        {
            _apiStore.Changed -= OnCvarChanged;
            _apiStore = null;
        }
        if (_subscribedMenu)
        {
            VortexArena.Game.Menu.MenuState.Cvars.Changed -= OnCvarChanged;
            _subscribedMenu = false;
        }
    }

    private void OnCvarChanged(string name)
    {
        if (name.StartsWith("cl_vignette", StringComparison.Ordinal))
            _dirty = true;
    }

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        if (!_dirty && _hasLast)
            return;
        using var _prof = FrameProfiler.Scope("clientmisc");
        _dirty = false;
        Sig s = ReadSig();
        if (!_hasLast || !s.Equals(_last))
            Apply(s);
    }

    // -------------------------------------------------------------------------------------------------
    //  Resolve the live cvars → gradient stops → shader uniforms.
    // -------------------------------------------------------------------------------------------------
    private void Apply(Sig s)
    {
        _last = s;
        _hasLast = true;

        ResolveBands(s, out float roundness, out Band[] bands);

        if (!s.Enabled || bands.Length == 0)
        {
            _rect.Visible = false;
            CanvasLayerDetach.SetActive(this, false);
            return;
        }

        // Build the stops from the edge inward, then reverse to ascending (centre → edge).
        int n = bands.Length;
        int stopCount = n + 1; // bands + transparent centre anchor
        var descPos = new float[stopCount];
        var descCol = new Vector4[stopCount];

        float p = 1f; // the outermost band sits at the screen edge (t = 1)
        float maxAlpha = 0f;
        for (int k = 0; k < n; k++)
        {
            descPos[k] = Mathf.Max(p, 0f);
            Color c = bands[k].Color;
            float a = Mathf.Clamp(bands[k].Alpha, 0f, 1f);
            descCol[k] = new Vector4(c.R, c.G, c.B, a);
            maxAlpha = Mathf.Max(maxAlpha, a);
            p -= Mathf.Max(bands[k].Thickness, 0f); // step inward by this band's thickness
        }
        // The transparent centre anchor: same hue as the innermost band, alpha 0, at the inner edge of band n.
        Color inner = bands[n - 1].Color;
        descPos[n] = Mathf.Max(p, 0f);
        descCol[n] = new Vector4(inner.R, inner.G, inner.B, 0f);

        // Nothing visible (all bands transparent) → don't draw a fully-transparent quad.
        if (maxAlpha <= 0.001f)
        {
            _rect.Visible = false;
            CanvasLayerDetach.SetActive(this, false);
            return;
        }

        var pos = new float[stopCount];
        var col = new Vector4[stopCount];
        for (int i = 0; i < stopCount; i++)
        {
            pos[i] = descPos[stopCount - 1 - i]; // reverse → ascending positions (centre → edge)
            col[i] = descCol[stopCount - 1 - i];
        }

        float r = Mathf.Clamp(roundness, 0f, 1f);
        byte[] data = _pixels ??= new byte[BakedSize * BakedSize * 4];
        const float invN = 1f / BakedSize;
        int lastStop = stopCount - 1;
        for (int y = 0; y < BakedSize; y++)
        {
            float py = ((y + 0.5f) * invN - 0.5f) * 2f;
            float apy = MathF.Abs(py);
            float py2 = py * py;
            int row = y * BakedSize * 4;
            for (int x = 0; x < BakedSize; x++)
            {
                float px = ((x + 0.5f) * invN - 0.5f) * 2f;
                float box = MathF.Max(MathF.Abs(px), apy);
                float circ = MathF.Sqrt(px * px + py2);
                float t = box + (circ - box) * r;

                Vector4 c = col[0];
                for (int i = 0; i < lastStop; i++)
                {
                    if (t >= pos[i])
                    {
                        float seg = MathF.Max(pos[i + 1] - pos[i], 1e-5f);
                        float f = Math.Clamp((t - pos[i]) / seg, 0f, 1f);
                        c = col[i] + (col[i + 1] - col[i]) * f;
                    }
                }
                if (t >= pos[lastStop])
                    c = col[lastStop];

                int o = row + x * 4;
                data[o + 0] = (byte)Math.Clamp((int)MathF.Round(c.X * 255f), 0, 255);
                data[o + 1] = (byte)Math.Clamp((int)MathF.Round(c.Y * 255f), 0, 255);
                data[o + 2] = (byte)Math.Clamp((int)MathF.Round(c.Z * 255f), 0, 255);
                data[o + 3] = (byte)Math.Clamp((int)MathF.Round(c.W * 255f), 0, 255);
            }
        }

        // Find the largest centered square/box strictly inside the transparent center (2-texel safety margin for
        // bilinear filtering so every boundary pixel stays bit-identical to a full-screen quad).
        int half = BakedSize / 2;
        int safeRadius = 0;
        for (int rad = 1; rad < half - 2; rad++)
        {
            bool clean = true;
            int lo = half - rad - 2, hi = half + rad + 1;
            for (int k = lo; k <= hi && clean; k++)
            {
                if (data[(lo * BakedSize + k) * 4 + 3] != 0
                    || data[(hi * BakedSize + k) * 4 + 3] != 0
                    || data[(k * BakedSize + lo) * 4 + 3] != 0
                    || data[(k * BakedSize + hi) * 4 + 3] != 0)
                    clean = false;
            }
            if (!clean) break;
            safeRadius = rad;
        }
        bool hasHole = safeRadius >= 8;
        _rect.HasHole = hasHole;
        if (hasHole)
        {
            _rect.InnerU0 = (half - safeRadius) * invN;
            _rect.InnerV0 = (half - safeRadius) * invN;
            _rect.InnerU1 = (half + safeRadius) * invN;
            _rect.InnerV1 = (half + safeRadius) * invN;
        }

        Image img = Image.CreateFromData(BakedSize, BakedSize, false, Image.Format.Rgba8, data);
        if (_texture is null)
        {
            _texture = ImageTexture.CreateFromImage(img);
            _rect.Texture = _texture;
        }
        else
        {
            _texture.Update(img);
        }
        img.Dispose();
        CanvasLayerDetach.SetActive(this, true);
        _rect.Visible = true;
        _rect.QueueRedraw();
    }

    /// <summary>
    /// Resolve the selected preset (or the custom cvars) into a roundness + an ordered band list (band 0 =
    /// outermost/edge). The built-in presets are all-black with a transparent centre — only <c>custom</c> honours
    /// the per-band colour/alpha/thickness cvars. An unknown preset name falls back to <c>subtle</c>.
    /// </summary>
    private static void ResolveBands(in Sig s, out float roundness, out Band[] bands)
    {
        switch (s.Preset)
        {
            case 0: // off
                roundness = 0.60f;
                bands = Array.Empty<Band>();
                return;

            case 2: // medium
                roundness = 0.60f;
                bands = new[]
                {
                    new Band(Colors.Black, 0.50f, 0.30f),
                    new Band(Colors.Black, 0.18f, 0.42f),
                };
                return;

            case 3: // heavy
                roundness = 0.55f;
                bands = new[]
                {
                    new Band(Colors.Black, 0.78f, 0.28f),
                    new Band(Colors.Black, 0.34f, 0.45f),
                };
                return;

            case 4: // cinematic
                roundness = 0.70f;
                bands = new[]
                {
                    new Band(Colors.Black, 0.70f, 0.45f),
                    new Band(Colors.Black, 0.22f, 0.40f),
                };
                return;

            case 5: // custom
                roundness = s.Roundness;
                int count = Mathf.Clamp(s.Bands, 1, MaxBands);
                Band[] all =
                {
                    new(s.C1, s.A1, s.T1),
                    new(s.C2, s.A2, s.T2),
                    new(s.C3, s.A3, s.T3),
                    new(s.C4, s.A4, s.T4),
                };
                bands = all[..count];
                return;

            case 1: // subtle (default)
            default:
                // The default "slight" vignette: a single soft black band that fades in over the outer ~45%.
                roundness = 0.60f;
                bands = new[] { new Band(Colors.Black, 0.30f, 0.45f) };
                return;
        }
    }

    private static Sig ReadSig()
    {
        bool enabled = CvarF("cl_vignette", 1f) != 0f;
        int preset = (int)CvarF("cl_vignette_preset", 2f);
        if (!enabled || preset != 5)
            return new Sig(enabled, preset, 0f, 0,
                Colors.Black, 0f, 0f, Colors.Black, 0f, 0f, Colors.Black, 0f, 0f, Colors.Black, 0f, 0f);
        return new Sig(
            enabled,
            preset,
            CvarF("cl_vignette_roundness", 0.60f),
            (int)CvarF("cl_vignette_bands", 2f),
            CvarC("cl_vignette_band1_color", Colors.Black), CvarF("cl_vignette_band1_alpha", 0.50f), CvarF("cl_vignette_band1_thickness", 0.30f),
            CvarC("cl_vignette_band2_color", Colors.Black), CvarF("cl_vignette_band2_alpha", 0.18f), CvarF("cl_vignette_band2_thickness", 0.42f),
            CvarC("cl_vignette_band3_color", Colors.Black), CvarF("cl_vignette_band3_alpha", 0.00f), CvarF("cl_vignette_band3_thickness", 0.20f),
            CvarC("cl_vignette_band4_color", Colors.Black), CvarF("cl_vignette_band4_alpha", 0.00f), CvarF("cl_vignette_band4_thickness", 0.20f));
    }

    /// <summary>
    /// Register the <c>cl_vignette_*</c> defaults (archived, like the DP <c>seta</c> audio cvars). Idempotent —
    /// keeps any value the user's config or the menu already set. Called both at boot (from
    /// <c>ClientSettings.ApplyAll</c>, into the shared menu/console store) and from <see cref="_Ready"/> (into the
    /// gameplay store) so the cvars exist everywhere they're read.
    /// </summary>
    public static void RegisterDefaults(ICvarService cvars)
    {
        if (cvars is null)
            return;

        const CvarFlags save = CvarFlags.Save;
        cvars.Register("cl_vignette", "1", save);
        cvars.Register("cl_vignette_preset", "2", save); // 0 off / 1 subtle / 2 medium / 3 heavy / 4 cinematic / 5 custom
        cvars.Register("cl_vignette_roundness", "0.6", save);
        cvars.Register("cl_vignette_bands", "2", save);
        // Custom-mode band defaults mirror the "medium" preset (a sane starting point on switching to custom).
        cvars.Register("cl_vignette_band1_color", "0 0 0", save);
        cvars.Register("cl_vignette_band1_alpha", "0.5", save);
        cvars.Register("cl_vignette_band1_thickness", "0.3", save);
        cvars.Register("cl_vignette_band2_color", "0 0 0", save);
        cvars.Register("cl_vignette_band2_alpha", "0.18", save);
        cvars.Register("cl_vignette_band2_thickness", "0.42", save);
        cvars.Register("cl_vignette_band3_color", "0 0 0", save);
        cvars.Register("cl_vignette_band3_alpha", "0", save);
        cvars.Register("cl_vignette_band3_thickness", "0.2", save);
        cvars.Register("cl_vignette_band4_color", "0 0 0", save);
        cvars.Register("cl_vignette_band4_alpha", "0", save);
        cvars.Register("cl_vignette_band4_thickness", "0.2", save);
    }

    // ---- live cvar reads (fall back only when genuinely unset; an explicit 0 is honoured) -------------------

    private static float CvarF(string name, float fallback)
    {
        if (Api.Services is null)
            return fallback;
        string s = Api.Cvars.GetString(name);
        return string.IsNullOrWhiteSpace(s) ? fallback : Api.Cvars.GetFloat(name);
    }

    private static Color CvarC(string name, Color fallback)
    {
        if (Api.Services is null)
            return fallback;
        string s = Api.Cvars.GetString(name);
        if (string.IsNullOrWhiteSpace(s))
            return fallback;
        string[] parts = s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3
            || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b))
            return fallback;
        return new Color(r, g, b);
    }
}

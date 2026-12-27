using System;
using System.Threading;
using Godot;

namespace VortexArena.Game.Client;

/// <summary>
/// The frame buffer of a legacy session holds DISPLAY values, as DarkPlaces' does.
///
/// <para>DarkPlaces with Xonotic's default <c>vid_sRGB 0</c> never converts a colour: texels are multiplied as
/// stored, and every blend - an additive water surface, a smoke particle, a decal, fog, a dynamic light - is
/// computed on the values the screen will show. This engine draws 3D in linear light and encodes at the end,
/// so the same blend on the same data gives another picture: adding in linear light is weaker than adding
/// display values wherever the background is not black (a pool of additive water over pale sand all but
/// vanished), and mixing is stronger.</para>
///
/// <para>The remedy does not touch the engine: while a legacy session runs, its shaders write display values
/// into the 3D buffer unconverted (the global shader parameter <see cref="Uniform"/> tells the shared ones),
/// so the buffer's blending IS DarkPlaces' blending, and the environment's colour-correction table
/// (<see cref="InverseOutputTable"/>) undoes the output transform's encoding once, at the end:
/// tonemap.glsl applies linear_to_srgb, then the table, and the table is srgb_to_linear. The native game
/// never sets any of this and is drawn as before.</para>
/// </summary>
public static class DisplayFramebuffer
{
    /// <summary>Global shader parameter: 1 while the 3D buffer holds display values, 0 for linear light.</summary>
    public static readonly StringName Uniform = "dp_framebuffer";

    // Atomic state bitmask published via Volatile.Write/Read so off-thread PreEncode readers never observe
    // Active=true before the rendering-method flag has been resolved on the main thread.
    // Bits: bit 0 = Active, bit 1 = NeedsInverseKnown, bit 2 = NeedsInverse.
    private const int FlagActive = 1;
    private const int FlagNeedsKnown = 2;
    private const int FlagNeedsInverse = 4;
    private static int s_state;

    /// <summary>True while a legacy session has the 3D buffer on display values. Read where a shader is
    /// generated or a colour is handed to the engine; never true in the native game.</summary>
    public static bool Active => (Volatile.Read(ref s_state) & FlagActive) != 0;

    /// <summary>True when the active rendering backend renders 3D in linear space and applies a linear→sRGB
    /// output encode (Vulkan Forward+ / Mobile), requiring <see cref="InverseOutputTable"/> to cancel it.
    /// OpenGL Compatibility renders directly in sRGB display space, so applying the inverse table there would
    /// double-darken the image. Uses <see cref="RenderingServer.GetCurrentRenderingMethod"/> instead of
    /// <see cref="RenderingServer.GetRenderingDevice"/> so no transient C# RenderingDevice wrapper is created.</summary>
    public static bool NeedsInverseOutputTable
    {
        get
        {
            int state = Volatile.Read(ref s_state);
            if ((state & FlagNeedsKnown) == 0)
            {
                bool needs = ComputeNeedsInverseOnMainThread();
                int bits = FlagNeedsKnown | (needs ? FlagNeedsInverse : 0);
                // Publish NeedsKnown + NeedsInverse atomically while preserving current Active bit.
                int prev, next;
                do
                {
                    prev = Volatile.Read(ref s_state);
                    next = (prev & FlagActive) | bits;
                }
                while (Interlocked.CompareExchange(ref s_state, next, prev) != prev);
                return needs;
            }
            return (state & FlagNeedsInverse) != 0;
        }
    }

    private static bool ComputeNeedsInverseOnMainThread()
    {
        string method = RenderingServer.GetCurrentRenderingMethod() ?? "";
        return method.Equals("forward_plus", StringComparison.OrdinalIgnoreCase)
            || method.Equals("mobile", StringComparison.OrdinalIgnoreCase);
    }

    public static void ReleaseStaticResources()
    {
        s_table = null;
    }

    public static void Set(bool on)
    {
        // Resolve NeedsInverse BEFORE publishing Active = true so off-thread PreEncode never calls
        // RenderingServer.GetCurrentRenderingMethod() off the main thread.
        int state = Volatile.Read(ref s_state);
        bool needs = (state & FlagNeedsKnown) != 0
            ? (state & FlagNeedsInverse) != 0
            : ComputeNeedsInverseOnMainThread();
        int next = FlagNeedsKnown | (needs ? FlagNeedsInverse : 0) | (on ? FlagActive : 0);
        Volatile.Write(ref s_state, next);
        WorldTint.EnsureRegistered();
        RenderingServer.GlobalShaderParameterSet(Uniform, on ? 1f : 0f);
    }

    private static ImageTexture? s_table;
    private static readonly object s_tableGate = new();

    /// <summary>
    /// The colour-correction table that cancels the output transform's sRGB encoding: sampled at an encoded
    /// value it returns the decoded one. One row of floats; entry i holds the curve at the centre of its
    /// texel, which is where a linearly filtered lookup reads it.
    /// </summary>
    public static ImageTexture InverseOutputTable()
    {
        ImageTexture? existing = s_table;
        if (existing is not null && GodotObject.IsInstanceValid(existing)) return existing;
        lock (s_tableGate)
        {
            if (s_table is not null && GodotObject.IsInstanceValid(s_table)) return s_table;
            const int Width = 4096;
            float[] row = new float[Width * 3];
            for (int i = 0; i < Width; i++)
            {
                float value = VortexArena.Formats.Materials.DpColour.ToLinear((i + 0.5f) / Width);
                row[i * 3] = row[i * 3 + 1] = row[i * 3 + 2] = value;
            }
            byte[] bytes = new byte[row.Length * sizeof(float)];
            Buffer.BlockCopy(row, 0, bytes, 0, bytes.Length);
            using Image img = Image.CreateFromData(Width, 1, false, Image.Format.Rgbf, bytes);
            return s_table = ImageTexture.CreateFromImage(img);
        }
    }

    /// <summary>
    /// A colour for an engine property the engine decodes before use (a light's colour, the fog colour):
    /// while the buffer holds display values the colour is encoded first, so that what the engine arrives at
    /// is the display value itself. Unchanged otherwise.
    /// </summary>
    public static Color ForEngine(Color display)
    {
        if (!Active || !NeedsInverseOutputTable) return display;
        return new Color(Encode(display.R), Encode(display.G), Encode(display.B), display.A);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Texture2D, ImageTexture> s_encoded = new();
    private static readonly byte[] s_encodeLut = BuildEncodeLut();

    /// <summary>
    /// OFF-THREAD-SAFE: precompute the display-encoded copy of <paramref name="texture"/> directly from its
    /// CPU <paramref name="sourceImage"/> so later main-thread <see cref="ForEngine(Texture2D?)"/> calls hit
    /// <see cref="s_encoded"/> instead of stalling on a synchronous <c>Texture2D.GetImage()</c> GPU readback.
    /// Does not mutate <paramref name="sourceImage"/>.
    /// </summary>
    internal static void PreEncode(Texture2D? texture, Image? sourceImage)
    {
        // Read the atomic state snapshot directly: never enter the lazy RenderingServer getter off-thread.
        int state = Volatile.Read(ref s_state);
        if ((state & (FlagActive | FlagNeedsKnown | FlagNeedsInverse)) != (FlagActive | FlagNeedsKnown | FlagNeedsInverse)
            || texture is null || sourceImage is null || sourceImage.IsEmpty())
            return;
        if (s_encoded.TryGetValue(texture, out _)) return;
        Image work = sourceImage;
        bool cloned = false;
        if (work.IsCompressed() || work.HasMipmaps() || work.GetFormat() != Image.Format.Rgba8)
        {
            work = (Image)sourceImage.Duplicate();
            cloned = true;
            if (work.IsCompressed() && work.Decompress() != Error.Ok) { work.Dispose(); return; }
            if (work.HasMipmaps()) work.ClearMipmaps();
            if (work.GetFormat() != Image.Format.Rgba8) work.Convert(Image.Format.Rgba8);
        }
        try
        {
            ImageTexture result = EncodeRgba8Image(work);
            s_encoded.AddOrUpdate(texture, result);
        }
        finally
        {
            if (cloned) work.Dispose();
        }
    }

    /// <summary>
    /// A texture for an engine material that decodes its albedo (a StandardMaterial3D: beams, sprites, effect
    /// meshes): while the buffer holds display values, a copy whose texels are encoded once more, so that what
    /// the engine's decode arrives at is the stored value - DarkPlaces draws the stored value. The copy is made
    /// once per texture and kept with it. Unchanged otherwise.
    /// </summary>
    public static Texture2D? ForEngine(Texture2D? texture)
    {
        if (!Active || !NeedsInverseOutputTable || texture is null) return texture;
        if (s_encoded.TryGetValue(texture, out ImageTexture? done)) return done;
        Image? image = texture.GetImage();
        if (image is null || image.IsEmpty()) return texture;
        if (image.IsCompressed() && image.Decompress() != Error.Ok) return texture;
        image.ClearMipmaps();
        if (image.GetFormat() != Image.Format.Rgba8) image.Convert(Image.Format.Rgba8);
        ImageTexture result = EncodeRgba8Image(image);
        s_encoded.AddOrUpdate(texture, result);
        return result;
    }

    private static ImageTexture EncodeRgba8Image(Image image)
    {
        byte[] lut = s_encodeLut;
        byte[] data = image.GetData();
        for (int i = 0; i + 3 < data.Length; i += 4)
        {
            data[i] = lut[data[i]];
            data[i + 1] = lut[data[i + 1]];
            data[i + 2] = lut[data[i + 2]];
        }
        using Image encoded = Image.CreateFromData(image.GetWidth(), image.GetHeight(), false, Image.Format.Rgba8, data);
        encoded.GenerateMipmaps();
        return ImageTexture.CreateFromImage(encoded);
    }

    private static byte[] BuildEncodeLut()
    {
        byte[] lut = new byte[256];
        for (int i = 0; i < 256; i++) lut[i] = (byte)Math.Clamp((int)MathF.Round(Encode(i / 255f) * 255f), 0, 255);
        return lut;
    }

    private static float Encode(float c) => VortexArena.Formats.Materials.DpColour.ToDisplay(MathF.Max(c, 0f));

    /// <summary>The GDShader helpers a shader of a legacy session ends with (dp_fb): DpColour.ShaderFunctions.</summary>
    public const string ShaderFunctions = VortexArena.Formats.Materials.DpColour.ShaderFunctions;
}

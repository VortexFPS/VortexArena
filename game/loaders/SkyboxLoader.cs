using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Godot;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Loaders;

/// <summary>
/// Builds a Godot <see cref="Sky"/> from a Quake/Xonotic 6-face skybox, faithfully reproducing how the
/// reference DarkPlaces engine resolves and orients sky textures (<c>darkplaces/r_sky.c</c>).
///
/// <para><b>Name resolution.</b> DP picks the skybox from two sources (<c>darkplaces/cl_parse.c</c>
/// <c>CL_ParseEntityLump</c>): a Q3 sky shader's <c>skyParms &lt;farbox&gt;</c> is the per-map default
/// (<c>model_shared.c</c> sets <c>brush.skybox</c>), and a worldspawn <c>sky</c>/<c>skyname</c> key
/// overrides it. <see cref="ResolveSkyName"/> mirrors that precedence.</para>
///
/// <para><b>Face files.</b> For a base name DP probes three suffix conventions — <c>px/nx/py/ny/pz/nz</c>,
/// <c>posx/.../negz</c>, and <c>rt/lf/bk/ft/up/dn</c> — each under the path forms <c>NAME_suf</c>,
/// <c>NAMEsuf</c>, <c>env/NAMEsuf</c>, <c>gfx/env/NAMEsuf</c> (<c>r_sky.c</c> <c>R_LoadSkyBox</c>). The
/// <c>rt/lf/...</c> convention also carries per-face flips (transpose / mirror) that DP bakes into the
/// pixels at load via <c>Image_CopyMux</c>; <see cref="ApplyMux"/> applies the identical flips so every
/// convention lands in one canonical box orientation.</para>
///
/// <para><b>Rendering.</b> DP draws a cube at the view origin (<c>R_SkyBox</c>); we instead drive a Godot
/// sky shader that, for each view ray, selects the box face and samples that face's canonical-oriented
/// texture with the same per-vertex texcoords DP's box uses — so the on-screen result matches the
/// reference. The view ray is converted Godot(Y-up) → Quake(Z-up) exactly as <see cref="Coords"/> does.</para>
/// </summary>
public static class SkyboxLoader
{
    // The DP suffix/flip tables and the per-face path forms now live in VortexArena.Formats
    // (SkyboxPaths) so this loader and MapTextureAudit's skybox check probe the same files — see that
    // class for why they cannot be allowed to diverge.
    private static readonly string[] Uniforms = { "face_px", "face_nx", "face_py", "face_ny", "face_pz", "face_nz" };
    private static readonly object s_shaderGate = new();
    private static Shader? s_shaderSrgb;
    private static Shader? s_shaderRaw;

    /// <summary>Pre-decoded, oriented, GPU-uploaded skybox face textures, safe to build off-thread.</summary>
    public sealed class PreparedFaces
    {
        internal readonly string Name;
        internal readonly ImageTexture[] Textures;
        internal PreparedFaces(string name, ImageTexture[] textures)
        {
            Name = name;
            Textures = textures;
        }
    }

    /// <summary>
    /// Pre-decode, reorient, and GPU-upload all 6 skybox faces off-thread. Godot <see cref="ShaderMaterial"/> and
    /// <see cref="Sky"/> construction stays on the main thread in <see cref="BuildFromPrepared"/>.
    /// Returns null when the map has no skybox or faces are missing.
    /// </summary>
    public static PreparedFaces? PreloadFaces(BspData? bsp, AssetSystem? assets, int maxDop = 2)
    {
        if (bsp is null || assets is null)
            return null;
        string name = ResolveSkyName(bsp, assets);
        return string.IsNullOrWhiteSpace(name) ? null : PreloadFacesFromBoxName(name, assets, maxDop);
    }

    /// <summary>
    /// Off-thread counterpart of <see cref="TryBuildByName"/>: resolves the skybox name and uploads the 6 face
    /// textures off-thread without constructing a <see cref="ShaderMaterial"/> or <see cref="Sky"/>.
    /// </summary>
    public static PreparedFaces? PreloadFacesByName(string? skyIdOrShader, AssetSystem? assets, int maxDop = -1)
    {
        if (string.IsNullOrWhiteSpace(skyIdOrShader) || assets is null)
            return null;
        string normalized = skyIdOrShader.Trim().Replace('\\', '/');
        string boxName = normalized;
        if (assets.GetShader(normalized) is { IsSky: true, SkyParms.FarBox: { Length: > 0 } farBox }
            && farBox != "-")
        {
            boxName = farBox.Trim();
        }
        return PreloadFacesFromBoxName(boxName, assets, maxDop);
    }

    private static PreparedFaces? PreloadFacesFromBoxName(string name, AssetSystem assets, int maxDop)
    {
        Image[]? faces = LoadFaces(name, assets, maxDop);
        if (faces is null)
            return null;
        var textures = new ImageTexture[SkyboxPaths.Sides];
        for (int i = 0; i < SkyboxPaths.Sides; i++)
            textures[i] = ImageTexture.CreateFromImage(faces[i]);
        return new PreparedFaces(name, textures);
    }

    /// <summary>Bind pre-uploaded skybox face textures into a Godot <see cref="Sky"/> (main thread).</summary>
    public static Sky BuildFromPrepared(PreparedFaces prepared)
        => BuildFromTextures(prepared.Name, prepared.Textures);

    /// <summary>
    /// Deterministically unbind and dispose a <see cref="Sky"/> built by <see cref="SkyboxLoader"/>, along with its
    /// <see cref="ShaderMaterial"/> and six standalone face <see cref="ImageTexture"/>s. Safe to call on any
    /// <see cref="Sky"/> (non-SkyboxLoader skies, e.g. procedural or <c>SkyLook</c>, leave their material/textures
    /// untouched when not owned by this loader).
    /// </summary>
    public static void DisposeSky(Sky? sky)
    {
        if (sky is null || !GodotObject.IsInstanceValid(sky))
            return;
        Material? skyMat = sky.SkyMaterial;
        bool ours = skyMat is ShaderMaterial sm && IsSkyboxShader(sm.Shader);
        if (!ours)
            return;

        var shaderMat = (ShaderMaterial)skyMat!;
        var faces = new Texture2D?[Uniforms.Length];
        for (int i = 0; i < Uniforms.Length; i++)
        {
            faces[i] = shaderMat.GetShaderParameter(Uniforms[i]).AsGodotObject() as Texture2D;
            shaderMat.SetShaderParameter(Uniforms[i], default);
        }
        sky.SkyMaterial = null;
        sky.Dispose();
        shaderMat.Dispose();
        for (int i = 0; i < faces.Length; i++)
            if (faces[i] is { } tex && GodotObject.IsInstanceValid(tex))
                tex.Dispose();
    }

    /// <summary>Collect a <see cref="SkyboxLoader"/>-built sky's owned resources (sky, material, 6 face textures)
    /// into <paramref name="into"/> for deferred owner-first disposal, unbinding face uniforms only at dispose time.</summary>
    internal static void CollectSkyResources(Sky? sky, ICollection<Resource> into)
    {
        if (sky is null || !GodotObject.IsInstanceValid(sky))
            return;
        if (sky.SkyMaterial is not ShaderMaterial sm || !GodotObject.IsInstanceValid(sm) || !IsSkyboxShader(sm.Shader))
            return;
        into.Add(sky);
        into.Add(sm);
        for (int i = 0; i < Uniforms.Length; i++)
            if (sm.GetShaderParameter(Uniforms[i]).AsGodotObject() is Texture2D tex && GodotObject.IsInstanceValid(tex))
                into.Add(tex);
    }

    private static bool IsSkyboxShader(Shader? shader)
    {
        if (shader is null)
            return false;
        lock (s_shaderGate)
            return ReferenceEquals(shader, s_shaderSrgb) || ReferenceEquals(shader, s_shaderRaw);
    }

    /// <summary>
    /// Resolve the map's skybox and build a ready-to-use <see cref="Sky"/>, or null when the map declares no
    /// skybox or its faces cannot be loaded (callers then keep their fallback sky).
    /// </summary>
    public static Sky? TryBuild(BspData? bsp, AssetSystem? assets)
    {
        if (bsp is null || assets is null)
            return null;
        string name = ResolveSkyName(bsp, assets);
        if (string.IsNullOrWhiteSpace(name))
            return null;
        return Build(name, assets);
    }

    /// <summary>
    /// <see cref="VmapDocument"/> counterpart of <see cref="TryBuild(BspData?, AssetSystem?)"/>: resolves the
    /// skybox from worldspawn keys or sky-flagged faces/patches and builds a Godot <see cref="Sky"/>.
    /// </summary>
    public static Sky? TryBuild(VmapDocument? doc, AssetSystem? assets)
    {
        if (doc is null || assets is null)
            return null;
        string name = SkyboxPaths.ResolveName(doc, assets.GetShader);
        if (string.IsNullOrWhiteSpace(name))
            return null;
        return Build(name, assets);
    }

    /// <summary>
    /// Build a Godot <see cref="Sky"/> directly from a theme variant's <c>SkyId</c> (backlog D17) — either a
    /// Q3 sky shader name (e.g. <c>textures/skies/calm_sea</c>, resolved through its <c>skyParms</c> far box)
    /// or a direct skybox base path (e.g. <c>env/calm_sea/calm_sea</c>). Returns null if empty or not found.
    /// </summary>
    public static Sky? TryBuildByName(string? skyIdOrShader, AssetSystem? assets, int maxDop = -1)
    {
        if (string.IsNullOrWhiteSpace(skyIdOrShader) || assets is null)
            return null;

        string normalized = skyIdOrShader.Trim().Replace('\\', '/');
        string boxName = normalized;
        if (assets.GetShader(normalized) is { IsSky: true, SkyParms.FarBox: { Length: > 0 } farBox }
            && farBox != "-")
        {
            boxName = farBox.Trim();
        }

        return Build(boxName, assets, maxDop);
    }

    /// <summary>
    /// The skybox base name for this map: a worldspawn <c>sky</c>/<c>skyname</c> key if present (DP override),
    /// otherwise the first sky shader's <c>skyParms</c> far box (DP default). Empty when neither exists.
    /// </summary>
    public static string ResolveSkyName(BspData bsp, AssetSystem assets)
        => SkyboxPaths.ResolveName(bsp, assets.GetShader);

    private static Sky? Build(string name, AssetSystem assets, int maxDop = -1)
    {
        Image[]? faces = LoadFaces(name, assets, maxDop);
        if (faces is null)
        {
            GD.PrintErr($"[Skybox] '{name}': could not load all 6 faces; using fallback sky.");
            return null;
        }
        return BuildFromFaces(name, faces);
    }

    private static Sky BuildFromFaces(string name, Image[] faces)
    {
        var textures = new ImageTexture[SkyboxPaths.Sides];
        for (int i = 0; i < SkyboxPaths.Sides; i++)
            textures[i] = ImageTexture.CreateFromImage(faces[i]);
        return BuildFromTextures(name, textures);
    }

    private static ShaderMaterial BuildMaterial(ImageTexture[] textures, bool rawMode)
    {
        // A legacy session on display values (DisplayFramebuffer) writes the faces' stored texels, as
        // DarkPlaces' R_SkyBox does; otherwise they are decoded to linear light. Cache the compiled Shader
        // across maps instead of recompiling identical sky GLSL every load.
        Shader shader;
        lock (s_shaderGate)
        {
            if (rawMode)
                shader = s_shaderRaw ??= new Shader { Code = ShaderCode.Replace(" : source_color, filter_linear,", " : filter_linear,") };
            else
                shader = s_shaderSrgb ??= new Shader { Code = ShaderCode };
        }
        var mat = new ShaderMaterial { Shader = shader };
        // No mipmaps, as in DP: r_sky.c loads the six sides TEXF_CLAMP only (no TEXF_MIPMAP). See the shader note.
        for (int i = 0; i < 6; i++)
            mat.SetShaderParameter(Uniforms[i], textures[i]);
        return mat;
    }

    private static Sky BuildFromTextures(string name, ImageTexture[] textures)
    {
        ShaderMaterial mat = BuildMaterial(textures, VortexArena.Game.Client.DisplayFramebuffer.Active);
        GD.Print($"[Skybox] loaded '{name}'.");
        // ProcessMode.Quality bakes the radiance cubemap once at load instead of re-baking a 256x256x6
        // cubemap every frame (Automatic treats custom ShaderMaterial skies as real-time). When
        // DisplayFramebuffer is active, AmbientLightSource is Disabled so nothing samples sky radiance;
        // Size32 makes the one-time load bake instant with zero visual change.
        return new Sky
        {
            SkyMaterial = mat,
            ProcessMode = Sky.ProcessModeEnum.Quality,
            RadianceSize = VortexArena.Game.Client.DisplayFramebuffer.Active
                ? Sky.RadianceSizeEnum.Size32
                : Sky.RadianceSizeEnum.Size256,
        };
    }

    // Try each suffix convention in DP's order; use the first whose six faces all load. Probe side 0 first
    // (cheap existence check via VFS) so non-matching conventions fail fast, then decode+mux all 6 faces in
    // parallel across CPU cores.
    private static Image[]? LoadFaces(string name, AssetSystem assets, int maxDop = -1)
    {
        for (int conv = 0; conv < SkyboxPaths.Suffixes.Count; conv++)
        {
            // Fast probe: find all 6 resolved paths before decoding any pixels.
            var resolved = new string?[SkyboxPaths.Sides];
            bool allFound = true;
            for (int side = 0; side < SkyboxPaths.Sides; side++)
            {
                string? found = FindFacePath(name, SkyboxPaths.Suffixes[conv][side], assets);
                if (found is null) { allFound = false; break; }
                resolved[side] = found;
            }
            if (!allFound)
                continue;

            var faces = new Image?[SkyboxPaths.Sides];
            int c = conv;
            if (assets.LoadImageCache is null && maxDop != 1)
            {
                var opts = maxDop > 0 ? new ParallelOptions { MaxDegreeOfParallelism = maxDop } : new ParallelOptions();
                Parallel.For(0, SkyboxPaths.Sides, opts, side =>
                {
                    Image? img = assets.LoadImage(resolved[side]!);
                    if (img is null) return;
                    var (fx, fy, diag) = SkyboxPaths.Flips[c][side];
                    faces[side] = ApplyMux(img, fx, fy, diag);
                });
            }
            else
            {
                for (int side = 0; side < SkyboxPaths.Sides; side++)
                {
                    Image? img = assets.LoadImage(resolved[side]!);
                    if (img is null) break;
                    var (fx, fy, diag) = SkyboxPaths.Flips[c][side];
                    faces[side] = ApplyMux(img, fx, fy, diag);
                }
            }

            bool allOk = true;
            for (int side = 0; side < SkyboxPaths.Sides; side++)
                if (faces[side] is null) { allOk = false; break; }
            if (allOk)
                return faces!;
        }
        return null;
    }

    private static string? FindFacePath(string name, string suffix, AssetSystem assets)
    {
        foreach (string candidate in SkyboxPaths.FaceCandidates(name, suffix))
            if (assets.Vfs.ResolveImage(candidate) is not null)
                return candidate;
        return null;
    }

    /// <summary>
    /// Reorient a face exactly as DP's <c>Image_CopyMux</c> does (image.c): <paramref name="diag"/> transposes
    /// (swapping width/height), then <paramref name="fx"/>/<paramref name="fy"/> mirror. Operates on raw RGBA8.
    /// </summary>
    private static Image? ApplyMux(Image src, bool fx, bool fy, bool diag)
    {
        // The image loader can preserve DDS blocks or return a runtime-compressed image. Convert
        // only operates on decoded pixels, and the mux needs four bytes per pixel for every face.
        if (src.IsEmpty() || (src.IsCompressed() && src.Decompress() != Error.Ok))
            return null;
        if (src.HasMipmaps())
            src.ClearMipmaps();
        if (src.GetFormat() != Image.Format.Rgba8)
            src.Convert(Image.Format.Rgba8);

        if (!fx && !fy && !diag)
            return src; // identity (px/nx and posx/negx conventions)

        int w = src.GetWidth(), h = src.GetHeight();
        byte[] inb = src.GetData();
        if (inb.LongLength != (long)w * h * 4)
            return null;

        int ow = diag ? h : w;
        int oh = diag ? w : h;
        var outb = new byte[ow * oh * 4];
        ReadOnlySpan<uint> srcPx = MemoryMarshal.Cast<byte, uint>(inb);
        Span<uint> dstPx = MemoryMarshal.Cast<byte, uint>(outb);

        if (!diag)
        {
            for (int oy = 0; oy < oh; oy++)
            {
                int iy = fy ? h - 1 - oy : oy;
                int sRow = iy * w;
                int dRow = oy * ow;
                if (!fx)
                {
                    srcPx.Slice(sRow, w).CopyTo(dstPx.Slice(dRow, w));
                }
                else
                {
                    for (int ox = 0; ox < ow; ox++)
                        dstPx[dRow + ox] = srcPx[sRow + (w - 1 - ox)];
                }
            }
        }
        else
        {
            for (int oy = 0; oy < oh; oy++)
            {
                int ix = fx ? w - 1 - oy : oy;
                int dRow = oy * ow;
                for (int ox = 0; ox < ow; ox++)
                {
                    int iy = fy ? h - 1 - ox : ox;
                    dstPx[dRow + ox] = srcPx[iy * w + ix];
                }
            }
        }

        return Image.CreateFromData(ow, oh, false, Image.Format.Rgba8, outb);
    }

    // A Godot sky shader that reproduces DP's R_SkyBox: for each view ray it selects the cube face and
    // samples the (canonical-oriented) face texture with the same per-vertex texcoords DP's box uses.
    // EYEDIR is Godot world space (Y-up); q is the Quake-space ray (see game/Coords.cs ToQuake). The faces
    // are loaded sRGB (source_color) so they tonemap with the rest of the linear-space frame.
    //
    // Sampling is filter_linear + repeat_disable with NO mipmaps — DP's exact sampler state (r_sky.c loads the
    // sides TEXF_CLAMP, without TEXF_MIPMAP). playtest-bugs #78 (lines along the box's edges and corners): the
    // faces used to be mipmapped and sampled with an implicit-LOD texture(). Along a cube edge a 2x2 pixel quad
    // straddles two faces, so the UV jumps from ~1 to ~0 (or onto another axis) between neighbouring pixels;
    // that derivative picks the smallest mip, the face's average colour, and drew a thin line down every edge.
    // DP draws real box geometry with continuous UVs per face, and no mips to pick from either way.
    private static readonly StringName SkyCubeUniform = "sky_cube";
    private static Shader? s_cubeSrgb, s_cubeRaw, s_sixSrgb, s_sixRaw;

    private static Shader GetCubeShader(bool displayFb) => displayFb
        ? (s_cubeRaw ??= new Shader { Code = CubeShaderCode.Replace(" : source_color, filter_linear;", " : filter_linear;") })
        : (s_cubeSrgb ??= new Shader { Code = CubeShaderCode });

    private static Shader GetSixFaceShader(bool displayFb) => displayFb
        ? (s_sixRaw ??= new Shader { Code = ShaderCode.Replace(" : source_color, filter_linear,", " : filter_linear,") })
        : (s_sixSrgb ??= new Shader { Code = ShaderCode });

    private const string CubeShaderCode = @"
shader_type sky;

uniform samplerCube sky_cube : source_color, filter_linear;

void sky() {
    COLOR = texture(sky_cube, vec3(EYEDIR.x, -EYEDIR.z, EYEDIR.y)).rgb;
}
";

    private const string ShaderCode = @"
shader_type sky;

uniform sampler2D face_px : source_color, filter_linear, repeat_disable;
uniform sampler2D face_nx : source_color, filter_linear, repeat_disable;
uniform sampler2D face_py : source_color, filter_linear, repeat_disable;
uniform sampler2D face_ny : source_color, filter_linear, repeat_disable;
uniform sampler2D face_pz : source_color, filter_linear, repeat_disable;
uniform sampler2D face_nz : source_color, filter_linear, repeat_disable;

void sky() {
    // Godot (Y-up) view direction -> Quake (Z-up) direction.
    vec3 q = vec3(EYEDIR.x, -EYEDIR.z, EYEDIR.y);
    vec3 a = abs(q);
    float m = max(a.x, max(a.y, a.z));
    vec3 n = q / m;            // the dominant axis component is +-1
    vec3 c;
    if (a.x >= a.y && a.x >= a.z) {
        if (n.x > 0.0) c = texture(face_px, vec2((1.0 - n.z) * 0.5, (1.0 - n.y) * 0.5)).rgb; // +X (rt)
        else           c = texture(face_nx, vec2((1.0 + n.z) * 0.5, (1.0 - n.y) * 0.5)).rgb; // -X (lf)
    } else if (a.y >= a.z) {
        if (n.y > 0.0) c = texture(face_py, vec2((1.0 + n.x) * 0.5, (1.0 + n.z) * 0.5)).rgb; // +Y (bk)
        else           c = texture(face_ny, vec2((1.0 + n.x) * 0.5, (1.0 - n.z) * 0.5)).rgb; // -Y (ft)
    } else {
        if (n.z > 0.0) c = texture(face_pz, vec2((1.0 + n.x) * 0.5, (1.0 - n.y) * 0.5)).rgb; // +Z (up)
        else           c = texture(face_nz, vec2((1.0 - n.x) * 0.5, (1.0 - n.y) * 0.5)).rgb; // -Z (dn)
    }
    COLOR = c;
}
";
}

using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Loaders;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Vmap;

/// <summary>How a theme colours its water. Slime and lava keep the map's own colours.</summary>
/// <param name="Body">Linear colour of light scattered by deep water; zero keeps the map's own hue.</param>
/// <param name="Clarity">1 is a clear pool, below 1 is murkier, above 1 clearer.</param>
public readonly record struct LiquidStyle(NVec3 Body, float Clarity)
{
    public static NVec3 Teal => new(.018f, .115f, .135f);
}

/// <summary>
/// Liquids of a world drawn from a <see cref="VmapDocument"/>. The compiled map draws its water with DarkPlaces'
/// water shader; an edited or decorated map has no such path, and its water became a still, opaque picture.
/// Here one shader per liquid bends and tints what lies behind it, focuses light into caustics on the floor,
/// reflects the screen and foams at the shore; two passes light the rooms around a pool and the view under water.
/// </summary>
/// <remarks>No second render of the world. Everything animates from the shader's TIME; the only script that runs in
/// each frame switches the underwater view on and off (<see cref="LiquidRoot"/>).</remarks>
public static partial class VmapLiquids
{
    private static readonly List<ShaderMaterial> Live = new();
    private static readonly Dictionary<string, Shader> Shaders = new(StringComparer.Ordinal);
    private static LiquidStyle _style = new(default, 1f);
    private static Vector3 _sunWay = new(.32f, 0, .21f);
    private static Vector3 _sunColour;
    private static ImageTexture? _ripples, _caustics;

    /// <summary>True while a world with its own underwater passes is on screen, so a flat tint would double it.</summary>
    public static bool DrawsDepth => GodotObject.IsInstanceValid(_volumes) && _volumes!.IsInsideTree();
    private static Node3D? _volumes;

    public static LiquidKind KindOf(AssetSystem assets, string material)
    {
        string name = (material ?? string.Empty).Replace('\\', '/');
        if (assets.GetShader(name) is not { } def) return LiquidKind.None;
        if (def.SurfaceParms.Contains("lava")) return LiquidKind.Lava;
        if (def.SurfaceParms.Contains("slime")) return LiquidKind.Slime;
        if (def.SurfaceParms.Contains("water")) return LiquidKind.Water;
        // A waterfall is a drawn sheet, not a volume, so its shader names no liquid.
        if (!def.SurfaceParms.Contains("trans")) return LiquidKind.None;
        foreach (ShaderStage stage in def.Stages)
        {
            string map = stage.MapTexture ?? string.Empty;
            if (map.Contains("liquids_lava/", StringComparison.OrdinalIgnoreCase)) return LiquidKind.Lava;
            if (map.Contains("liquids_slime/", StringComparison.OrdinalIgnoreCase)) return LiquidKind.Slime;
            if (map.Contains("liquids_water/", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("waterfall", StringComparison.OrdinalIgnoreCase)) return LiquidKind.Water;
        }
        return LiquidKind.None;
    }

    /// <summary>The material of a liquid face, or null when the shader is no liquid.</summary>
    public static ShaderMaterial? Material(AssetSystem assets, string name)
    {
        LiquidKind kind = KindOf(assets, name);
        if (kind == LiquidKind.None || assets.GetShader(name) is not { } def) return null;

        AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(name);
        Texture2D? picture = diffuse.Texture;
        Vector2 flow = Scroll(def);
        bool falls = flow.Length() > .2f;
        Color mean = picture is null ? new Color(.2f, .4f, .42f) : VmapMapBuilder.AverageAlbedo(assets, name);

        ShaderMaterial material;
        if (kind == LiquidKind.Lava)
        {
            material = Create("lava", LavaCode);
            if (picture is not null) material.SetShaderParameter("film", picture);
            material.SetShaderParameter("flow", flow);
        }
        else
        {
            // A sheet drawn from one side in the map stays so: Erbium keeps an item inside its waterfall.
            bool open = falls && def.Cull != CullMode.None;
            material = open ? Create("fall-front", FallCode.Replace("cull_disabled", "cull_back"))
                : Create(falls ? "fall" : "surface", falls ? FallCode : SurfaceCode);
            material.SetMeta(MeanMeta, mean);
            if (falls)
            {
                material.SetShaderParameter("flow", flow);
                material.SetMeta(FallMeta, name);
            }
            else if (kind == LiquidKind.Slime)
            {
                if (picture is not null) material.SetShaderParameter("film", picture);
                material.SetShaderParameter("film_strength", .5f);
                material.SetShaderParameter("chop", .55f);
                material.SetShaderParameter("foam", .45f);
            }
            if (kind == LiquidKind.Slime) material.SetShaderParameter("glow", .34f);
            material.SetMeta(SlimeMeta, kind == LiquidKind.Slime);
            Paint(material);
        }
        Live.RemoveAll(m => !GodotObject.IsInstanceValid(m));
        Live.Add(material);
        return material;
    }

    /// <summary>Give every pool the colour of a theme and the direction and colour of its sun.</summary>
    public static void Style(LiquidStyle? style, Vector3 sunTravel, Vector3 sunColour)
    {
        _style = style ?? new LiquidStyle(default, 1f);
        float down = Math.Max(.35f, -sunTravel.Y);
        _sunWay = sunTravel.LengthSquared() < .01f ? new Vector3(.32f, 0, .21f)
            : new Vector3(Math.Clamp(sunTravel.X / down, -.9f, .9f), 0, Math.Clamp(sunTravel.Z / down, -.9f, .9f));
        _sunColour = sunColour;
        Live.RemoveAll(m => !GodotObject.IsInstanceValid(m));
        foreach (ShaderMaterial material in Live) Paint(material);
    }

    /// <summary>
    /// Passes that need the liquid's volume: light thrown on the walls around a pool, and the view from inside it.
    /// </summary>
    public static Node3D? Volumes(VmapDocument doc, AssetSystem assets, IReadOnlyList<VmapSurface> surfaces)
        => Volumes(doc, assets, surfaces, out _);

    public static Node3D? Volumes(
        VmapDocument doc,
        AssetSystem assets,
        IReadOnlyList<VmapSurface> surfaces,
        out List<LiquidPool> pools)
    {
        pools = LiquidPool.Find(doc);
        SetFalls(assets, surfaces);
        if (pools.Count == 0) return null;
        var root = new LiquidRoot { Name = "Liquids" };

        foreach (LiquidPool pool in pools)
        {
            if (pool.Kind == LiquidKind.Lava || pool.Area < 96 * 96) continue;
            const float Reach = 120, Height = 190;
            var min = Coords.ToGodot(pool.Min);
            var max = Coords.ToGodot(pool.Max);
            Vector3 low = min.Min(max) - new Vector3(Reach, 0, Reach);
            Vector3 high = min.Max(max) + new Vector3(Reach, Height, Reach);
            low.Y = high.Y - Height - 2;
            var rects = new Vector4[8];
            int count = Math.Min(pool.Rects.Count, rects.Length);
            for (int i = 0; i < count; i++)
            {
                (NVec3 a, NVec3 b) = pool.Rects[i];
                rects[i] = new Vector4(a.X, -b.Y, b.X, -a.Y);
            }
            ShaderMaterial material = Create("dapple", DappleCode);
            material.RenderPriority = -120;
            material.SetShaderParameter("rects", rects);
            material.SetShaderParameter("rect_count", count);
            material.SetShaderParameter("surface_y", pool.Top);
            material.SetShaderParameter("height", Height);
            material.SetShaderParameter("strength", pool.Kind == LiquidKind.Slime ? .3f : 1f);
            Live.Add(material);
            root.TrackMaterial(material);
            Paint(material);
            root.AddChild(new MeshInstance3D
            {
                Name = $"PoolLight_{root.GetChildCount()}",
                Position = (low + high) * .5f,
                Mesh = new BoxMesh { Size = high - low },
                MaterialOverride = material,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                Layers = EditorLighting.WorldLayerMask,
            });
        }

        foreach (LiquidKind kind in new[] { LiquidKind.Water, LiquidKind.Slime })
        {
            var boxes = pools.Where(p => p.Kind == kind).SelectMany(p => p.Rects)
                .OrderByDescending(r => (r.Max.X - r.Min.X) * (r.Max.Y - r.Min.Y)).Take(24).ToList();
            if (boxes.Count == 0) continue;
            var low = new Vector4[24];
            var high = new Vector4[24];
            for (int i = 0; i < boxes.Count; i++)
            {
                Vector3 a = Coords.ToGodot(boxes[i].Min), b = Coords.ToGodot(boxes[i].Max);
                Vector3 lo = a.Min(b), hi = a.Max(b);
                low[i] = new Vector4(lo.X, lo.Y, lo.Z, 0);
                high[i] = new Vector4(hi.X, hi.Y, hi.Z, 0);
            }
            string mean = surfaces.Select(s => s.Material).FirstOrDefault(m => KindOf(assets, m) == kind) ?? string.Empty;
            for (int pass = 0; pass < 2; pass++)
            {
                string code = DiveCode
                    .Replace("#blend", pass == 0 ? "blend_mul" : "blend_add")
                    .Replace("#scene", pass == 0 ? string.Empty
                        : "uniform sampler2D scene : hint_screen_texture, filter_linear_mipmap, repeat_disable;")
                    .Replace("#body", pass == 0 ? DiveAbsorb : DiveScatter);
                ShaderMaterial material = Create("dive" + pass, code);
                material.RenderPriority = -110 + pass;
                material.SetShaderParameter("box_min", low);
                material.SetShaderParameter("box_max", high);
                material.SetShaderParameter("box_count", boxes.Count);
                if (mean.Length > 0) material.SetMeta(MeanMeta, VmapMapBuilder.AverageAlbedo(assets, mean));
                material.SetMeta(SlimeMeta, kind == LiquidKind.Slime);
                Live.Add(material);
                root.TrackMaterial(material);
                Paint(material);
                root.AddDive(boxes, new MeshInstance3D
                {
                    Name = $"Dive{kind}{pass}",
                    Mesh = new QuadMesh { Size = new Vector2(2, 2) },
                    MaterialOverride = material,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                    Layers = EditorLighting.WorldLayerMask,
                    IgnoreOcclusionCulling = true,
                    ExtraCullMargin = 16384,
                    Visible = false,
                });
            }
        }
        _volumes = root;
        return root;
    }

    internal static void UntrackVolumeMaterials(LiquidRoot root, IReadOnlyList<ShaderMaterial> materials)
    {
        if (ReferenceEquals(_volumes, root))
            _volumes = null;
        for (int i = 0; i < materials.Count; i++)
            Live.Remove(materials[i]);
    }

    /// <summary>Drop all tracked surface/lava/slime/fall liquid materials when a vmap session closes so
    /// <see cref="Live"/> never pins world liquid materials and textures across sessions.</summary>
    internal static void ClearSurfaceMaterials()
    {
        Live.Clear();
        if (_volumes is not null && (!GodotObject.IsInstanceValid(_volumes) || _volumes.IsQueuedForDeletion()))
            _volumes = null;
    }

    public static void ReleaseStaticResources()
    {
        Live.Clear();
        Shaders.Clear();
        _ripples = _caustics = null;
        _volumes = null;
    }

    private static readonly StringName MeanMeta = "liquid_mean", SlimeMeta = "liquid_slime",
        FallMeta = "liquid_fall";

    // Where falling sheets meet a level surface the pool boils. Each pool gets
    // the falls that end in or near it.
    private static void SetFalls(AssetSystem assets, IReadOnlyList<VmapSurface> surfaces)
    {
        var ends = new List<Vector4>();
        foreach (ShaderMaterial material in Live)
        {
            if (!GodotObject.IsInstanceValid(material) || !material.HasMeta(FallMeta)) continue;
            string name = (string)material.GetMeta(FallMeta);
            Vector2 size = TextureSize(surfaces.Where(s => s.Material == name));
            material.SetShaderParameter("weave", size);
        }
        foreach (VmapSurface surface in surfaces)
        {
            if (KindOf(assets, surface.Material) != LiquidKind.Water || assets.GetShader(surface.Material) is not { } def ||
                Scroll(def).Length() <= .2f || surface.Positions.Count == 0) continue;
            foreach (List<NVec3> sheet in Sheets(surface))
            {
                float low = sheet.Min(v => v.Z), high = sheet.Max(v => v.Z);
                if (high - low < 48) continue;
                var foot = sheet.Where(v => v.Z < low + 12).ToList();
                NVec3 a = foot[0], b = foot[0];
                foreach (NVec3 v in foot)
                foreach (NVec3 w in foot)
                    if (NVec3.DistanceSquared(v, w) > NVec3.DistanceSquared(a, b)) (a, b) = (v, w);
                ends.Add(new Vector4(a.X, -a.Y, b.X, -b.Y));
            }
        }
        var falls = new Vector4[4];
        int count = Math.Min(ends.Count, falls.Length);
        for (int i = 0; i < count; i++) falls[i] = ends[i];
        foreach (ShaderMaterial material in Live)
        {
            if (!GodotObject.IsInstanceValid(material)) continue;
            material.SetShaderParameter("falls", falls);
            material.SetShaderParameter("fall_count", count);
        }
    }

    // Map units covered by one turn of the texture, along and across it. A sheet's streaks keep
    // their size however the mapper stretched the picture.
    private static Vector2 TextureSize(IEnumerable<VmapSurface> surfaces)
    {
        double u = 0, v = 0, area = 0;
        foreach (VmapSurface s in surfaces)
        for (int i = 0; i + 2 < s.Indices.Count; i += 3)
        {
            var (a, b, c) = (s.Indices[i], s.Indices[i + 1], s.Indices[i + 2]);
            NVec3 e = s.Positions[b] - s.Positions[a], f = s.Positions[c] - s.Positions[a];
            var p = s.Uvs[b] - s.Uvs[a];
            var q = s.Uvs[c] - s.Uvs[a];
            float det = p.X * q.Y - p.Y * q.X, weight = NVec3.Cross(e, f).Length();
            if (Math.Abs(det) < 1e-9f) continue;
            u += ((e * q.Y - f * p.Y) / det).Length() * weight;
            v += ((f * p.X - e * q.X) / det).Length() * weight;
            area += weight;
        }
        return area < 1 ? new Vector2(256, 256) : new Vector2((float)(u / area), (float)(v / area));
    }

    // Split a merged surface back into connected sheets.
    private static IEnumerable<List<NVec3>> Sheets(VmapSurface surface)
    {
        var parent = Enumerable.Range(0, surface.Positions.Count).ToArray();
        int Root(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        var at = new Dictionary<(int, int, int), int>();
        for (int i = 0; i < parent.Length; i++)
        {
            NVec3 p = surface.Positions[i];
            var key = ((int)MathF.Round(p.X), (int)MathF.Round(p.Y), (int)MathF.Round(p.Z));
            if (at.TryGetValue(key, out int first)) parent[Root(i)] = Root(first);
            else at[key] = i;
        }
        for (int i = 0; i + 2 < surface.Indices.Count; i += 3)
        {
            parent[Root(surface.Indices[i + 1])] = Root(surface.Indices[i]);
            parent[Root(surface.Indices[i + 2])] = Root(surface.Indices[i]);
        }
        return Enumerable.Range(0, parent.Length).GroupBy(Root)
            .Select(g => g.Select(i => surface.Positions[i]).ToList());
    }

    private static Vector2 Scroll(ShaderDef def)
    {
        foreach (ShaderStage stage in def.Stages)
        {
            if (stage.IsLightmap) continue;
            foreach (TcMod mod in stage.TcMods)
                if (mod.Type == TcModType.Scroll) return new Vector2(mod.P(0), mod.P(1));
        }
        return Vector2.Zero;
    }

    private static ShaderMaterial Create(string key, string code)
    {
        WorldTint.EnsureRegistered();
        if (!Shaders.TryGetValue(key, out Shader? shader) || !GodotObject.IsInstanceValid(shader))
        {
            shader = new Shader
            {
                Code = code.Replace("#include_common", Client.DisplayFramebuffer.ShaderFunctions + "\n" + Common)
                    .Replace("STEPS", "12"),
            };
            Shaders[key] = shader;
        }
        EnsureTextures();
        var material = new ShaderMaterial { Shader = shader, ResourceName = "liquid:" + key };
        material.SetShaderParameter("ripples", _ripples!);
        material.SetShaderParameter("caustics", _caustics!);
        return material;
    }

    private static void Paint(ShaderMaterial material)
    {
        bool slime = material.HasMeta(SlimeMeta) && (bool)material.GetMeta(SlimeMeta);
        NVec3 own = material.HasMeta(MeanMeta) ? Vivid((Color)material.GetMeta(MeanMeta)) : LiquidStyle.Teal;
        // Maps choose their water with care: a theme shifts its hue, it does not replace it.
        NVec3 body = slime || _style.Body == default ? own : NVec3.Lerp(_style.Body, own, .2f);
        material.SetShaderParameter("body", new Vector3(body.X, body.Y, body.Z));
        // Absorb what the body does not scatter: a blue pool eats red first.
        float peak = Math.Max(.01f, Math.Max(body.X, Math.Max(body.Y, body.Z)));
        var hue = new NVec3(MathF.Sqrt(body.X / peak), MathF.Sqrt(body.Y / peak), MathF.Sqrt(body.Z / peak));
        NVec3 missing = NVec3.One - hue * .9f;
        NVec3 absorb = NVec3.One * .0007f + missing * missing * .0105f;
        material.SetShaderParameter("absorb", new Vector3(absorb.X, absorb.Y, absorb.Z) * (slime ? 5.5f : 1f));
        material.SetShaderParameter("murk", slime ? 1f : 1f / Math.Clamp(_style.Clarity, .15f, 4f));
        material.SetShaderParameter("sun_way", _sunWay);
        material.SetShaderParameter("sun_colour", _sunColour);
    }

    // Water textures are pale or grey on average. Keep the hue, set the value.
    private static NVec3 Vivid(Color display)
    {
        Color c = display.SrgbToLinear();
        var v = new NVec3(c.R, c.G, c.B);
        float hi = Math.Max(v.X, Math.Max(v.Y, v.Z)), lo = Math.Min(v.X, Math.Min(v.Y, v.Z));
        if (hi < .002f || (hi - lo) / hi < .12f) return LiquidStyle.Teal;
        return (v - new NVec3(lo * .8f)) / (hi - lo * .8f) * .16f;
    }

    private static void EnsureTextures()
    {
        if (GodotObject.IsInstanceValid(_ripples) && GodotObject.IsInstanceValid(_caustics)) return;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        LiquidField field = LiquidField.Shared;
        using Image a = Image.CreateFromData(LiquidField.Size, LiquidField.Size, false, Image.Format.Rgbah, field.Ripples);
        a.GenerateMipmaps();
        using Image b = Image.CreateFromData(LiquidField.Size, LiquidField.Size, false, Image.Format.Rgba8, field.Caustics);
        b.GenerateMipmaps();
        _ripples = ImageTexture.CreateFromImage(a);
        _caustics = ImageTexture.CreateFromImage(b);
        GD.Print($"[Liquids] ripple and caustic textures in {watch.ElapsedMilliseconds} ms");
    }
}

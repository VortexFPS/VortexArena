using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// See-through map surfaces as DarkPlaces draws them: which blend a Quake 3 blendfunc is, the "screen" blend of
/// lens flares, cull none, and which surfaces may hide what is behind them.
/// </summary>
public class TransparentMaterialTests
{
    private static ShaderDef Stage(string stage, string head = "") =>
        Q3ShaderParser.Parse("textures/test/surface\n{\n" + head + "\n{\nmap textures/test/surface.tga\n" + stage + "\n}\n}").Values.Single();

    private static string Gen(ShaderDef def)
    {
        DpMaterialPlan plan = DpMaterialRules.Plan(def);
        return DpSurfaceShaderGen.Generate(def, plan, def.Stages[plan.MaterialStage], null, forModel: false, glow: false, frames: 1);
    }

    [Theory]
    [InlineData("", BlendMode.Opaque)]
    [InlineData("blendfunc GL_ONE GL_ZERO", BlendMode.Opaque)]
    [InlineData("blendfunc add", BlendMode.Add)]
    [InlineData("blendfunc GL_ONE GL_ONE", BlendMode.Add)]
    [InlineData("blendfunc GL_SRC_ALPHA GL_ONE", BlendMode.Add)]
    [InlineData("blendfunc blend", BlendMode.Blend)]
    [InlineData("blendfunc GL_SRC_ALPHA GL_ONE_MINUS_SRC_ALPHA", BlendMode.Blend)]
    [InlineData("blendfunc filter", BlendMode.Filter)]
    public void Blendfunc_is_classified_as_darkplaces_does(string stage, BlendMode expected)
        => Assert.Equal(expected, Stage(stage).Stages[0].BlendMode);

    [Fact]
    public void Screen_blend_leaves_the_scene_alone_where_the_picture_is_black()
    {
        string code = Gen(Stage("blendFunc GL_ONE GL_ONE_MINUS_SRC_COLOR", "surfaceparm trans\nsurfaceparm nolightmap"));
        // premultiplied: result = ALBEDO + scene * (1 - ALPHA); blend_mix would paint the flare's black square
        Assert.Contains("blend_premul_alpha", code);
        Assert.Contains("ALPHA = min(rgb.r, min(rgb.g, rgb.b));", code);
        Assert.DoesNotContain("blend_mix", code);
    }

    [Fact]
    public void Add_and_alpha_blends_keep_their_render_modes()
    {
        Assert.Contains("blend_add", Gen(Stage("blendfunc GL_SRC_ALPHA GL_ONE")));
        Assert.Contains("blend_mix", Gen(Stage("blendfunc blend")));
        Assert.DoesNotContain("ALPHA =", Gen(Stage("")));
    }

    private const string OneSided =
        "shader_type spatial;\nrender_mode unshaded, cull_back, depth_draw_opaque;\n\nvoid fragment() {\n    ALBEDO = vec3(1.0);\n}\n";

    [Fact]
    public void Cull_none_draws_both_sides_and_touches_nothing_else()
    {
        string code = TwoSidedShaderSource.Convert(OneSided);
        Assert.Equal(OneSided.Replace("cull_back", "cull_disabled"), code);
        Assert.Equal(code, TwoSidedShaderSource.Convert(code));
    }

    [Fact]
    public void Cull_none_lights_the_back_like_the_front()
    {
        string code = TwoSidedShaderSource.Convert(OneSided.Replace("vec3(1.0)", "NORMAL"));
        int turn = code.IndexOf("if (!FRONT_FACING) { NORMAL = -NORMAL; }", StringComparison.Ordinal);
        Assert.True(turn > code.IndexOf("void fragment() {", StringComparison.Ordinal));
        Assert.True(turn < code.IndexOf("ALBEDO", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_the_render_mode_line_is_converted()
    {
        const string code = "shader_type spatial;\nrender_mode unshaded;\n// cull_back is mentioned here\nvoid fragment() {\n}\n";
        Assert.Equal(code, TwoSidedShaderSource.Convert(code));
    }

    [Theory]
    [InlineData("", "", true)]
    [InlineData("blendfunc add", "", false)]           // effects_beam/beam-*: no surfaceparm trans
    [InlineData("blendfunc blend", "", false)]
    [InlineData("alphaFunc GE128", "", false)]         // a grate
    [InlineData("", "surfaceparm trans", false)]
    public void A_surface_you_can_see_through_hides_nothing(string stage, string head, bool occludes)
        => Assert.Equal(occludes, VmapOccluderBaker.IsShaderOpaqueOccluder(Stage(stage, head)));

    [Fact]
    public void Shipped_map_shaders_are_classified()
    {
        string pack = Path.Combine(TestPaths.Data, "maps", "shared.pk3");
        if (!File.Exists(pack)) return; // map packs not fetched
        using ZipArchive zip = ZipFile.OpenRead(pack);
        ShaderDef[] Load(string name)
        {
            if (zip.GetEntry(name) is not { } entry) return [];
            using var reader = new StreamReader(entry.Open());
            return [.. Q3ShaderParser.Parse(reader.ReadToEnd()).Values];
        }

        ShaderDef[] beams = Load("scripts/effects_beam.shader").Where(d => d.Name.Contains("beam-")).ToArray();
        ShaderDef[] grates = Load("scripts/exx.shader").Where(d => d.Name.Contains("floor-grate")).ToArray();
        ShaderDef[] flares = Load("scripts/map_implosion.shader").Where(d => d.Name.EndsWith("flare_blue")).ToArray();
        Assert.All(beams, d => Assert.False(VmapOccluderBaker.IsShaderOpaqueOccluder(d), d.Name));
        Assert.All(grates, d => Assert.False(VmapOccluderBaker.IsShaderOpaqueOccluder(d), d.Name));
        Assert.All(grates.Where(d => d.Name.EndsWith("floor-grate01")), d => Assert.Equal(CullMode.None, d.Cull));
        Assert.All(flares, d => Assert.Contains("blend_premul_alpha", Gen(d)));
    }
}

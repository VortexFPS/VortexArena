using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Formats.Materials;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The 25-health item, whole and taken. Its body is a lit, reflecting shader and its red glass is "blendfunc
/// filter" (scripts/items.shader); a taken item is drawn with a black colormod, which DarkPlaces applies to the
/// body and not to the glass (gl_rmain.c R_BlendFuncFlags).
/// </summary>
public class ItemTintTests
{
    private const string Red = "models/items/red\n{\n dpreflectcube cubemaps/default/sky\n {\n  map models/items/red.tga\n  blendfunc filter\n  rgbgen lightingDiffuse\n }\n}\n";
    private const string Body = "models/items/h25\n{\n dpreflectcube cubemaps/default/sky\n {\n  map models/items/h25.tga\n  rgbgen lightingDiffuse\n }\n}\n";

    private static IReadOnlyDictionary<string, ShaderDef> Items()
    {
        string shipped = Path.Combine(TestPaths.CorePk3Dir, "scripts", "items.shader");
        return Q3ShaderParser.Parse(File.Exists(shipped) ? File.ReadAllText(shipped) : Red + Body);
    }

    private static string GenModel(string name)
    {
        ShaderDef def = Items()[name];
        DpMaterialPlan plan = DpMaterialRules.Plan(def);
        return DpSurfaceShaderGen.Generate(def, plan, def.Stages[plan.MaterialStage], null, forModel: true, glow: false, frames: 1, reflect: true);
    }

    [Fact]
    public void Red_glass_multiplies_the_scene_and_ignores_the_items_colormod()
    {
        string code = GenModel("models/items/red");
        Assert.Contains("blend_mul", code);
        Assert.DoesNotContain("d_mod", code);
        Assert.Contains("instance uniform vec3 colormod", code); // still settable: the whole mesh is given one
    }

    [Fact]
    public void Body_takes_the_colormod()
    {
        string code = GenModel("models/items/h25");
        Assert.DoesNotContain("blend_mul", code);
        Assert.Contains("vec3 d_mod = dp_display(colormod);", code);
    }

    [Theory]
    [InlineData("models/items/h25")]
    [InlineData("models/items/red")]
    public void Model_surfaces_reflect_their_cubemap(string name)
    {
        Assert.Equal("cubemaps/default/sky", Items()[name].ReflectCubeName());
        Assert.Contains("texture(reflect_cube", GenModel(name));
    }

    [Theory]
    [InlineData(BlendFactor.DstColor, BlendFactor.Zero, false)]
    [InlineData(BlendFactor.Zero, BlendFactor.SrcColor, false)]
    [InlineData(BlendFactor.DstColor, BlendFactor.SrcColor, false)]
    [InlineData(BlendFactor.DstColor, BlendFactor.SrcAlpha, false)]
    [InlineData(BlendFactor.DstColor, BlendFactor.OneMinusSrcAlpha, false)]
    [InlineData(BlendFactor.OneMinusSrcAlpha, BlendFactor.SrcColor, false)]
    [InlineData(BlendFactor.OneMinusSrcColor, BlendFactor.SrcColor, false)]
    [InlineData(BlendFactor.DstColor, BlendFactor.One, true)]
    [InlineData(BlendFactor.One, BlendFactor.One, true)]
    [InlineData(BlendFactor.SrcAlpha, BlendFactor.One, true)]
    [InlineData(BlendFactor.SrcAlpha, BlendFactor.OneMinusSrcAlpha, true)]
    [InlineData(BlendFactor.One, BlendFactor.Zero, true)]
    public void Colormod_follows_darkplaces_blendfunc_table(BlendFactor src, BlendFactor dst, bool allowed)
        => Assert.Equal(allowed, DpMaterialRules.AllowsColormod(src, dst));

    [Fact]
    public void A_black_ghost_is_filled_only_when_a_surface_cannot_be_told_the_colour()
    {
        Vector3 taken = new(-1f); // cl_ghost_items_color "-1 -1 -1"
        Assert.Equal(Vector3.Zero, ItemTintRules.Factor(taken));
        Assert.Equal(ItemTintChannel.PerSurface, ItemTintRules.ChannelFor(taken, everySurfaceTakesColormod: true));
        Assert.Equal(ItemTintChannel.Fill, ItemTintRules.ChannelFor(taken, everySurfaceTakesColormod: false));
    }

    [Theory]
    [InlineData(0.6f, 0.6f, 0.6f, false)]
    [InlineData(-1f, -1f, 3f, false)]     // the menu's blue ghost
    [InlineData(2f, 0.5f, 0.5f, false)]   // cl_weapon_stay_color
    [InlineData(0.5f, 0.2f, -1f, true)]
    public void A_colour_is_never_flattened(float r, float g, float b, bool silhouette)
    {
        Vector3 c = new(r, g, b);
        Assert.Equal(silhouette, ItemTintRules.IsSilhouette(c));
        if (!silhouette)
            Assert.Equal(ItemTintChannel.PerSurface, ItemTintRules.ChannelFor(c, everySurfaceTakesColormod: false));
    }
}

file static class ShaderDefExtensions
{
    public static string? ReflectCubeName(this ShaderDef def) => def.Dp.ReflectCube;
}

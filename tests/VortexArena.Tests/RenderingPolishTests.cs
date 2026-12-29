using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.RegularExpressions;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Sprites;
using VortexArena.Game.Menu.Stage;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Relic glow, entity sprites, the menu backdrop's cutouts, the stand-in glow sprites and the gore checkbox. The
/// rules are tested as they run; what only Godot can run is checked in its source text.
/// </summary>
public class RenderingPolishTests
{
    private static string Game(params string[] path)
        => File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", Path.Combine(path)));

    // ---- relic ----

    [Fact]
    public void Relic_colour_is_its_glow_and_not_its_picture()
    {
        var red = new Vector3(1f, 0.2f, 0.1f);
        (Vector3 colormod, Vector3 glowmod) = ItemTintRules.Uniforms(red, glowOnly: true);
        Assert.Equal(Vector3.One, colormod);
        Assert.Equal(ItemTintRules.Factor(red), glowmod);
        Assert.NotEqual(Vector3.One, glowmod);

        (colormod, glowmod) = ItemTintRules.Uniforms(red, glowOnly: false);
        Assert.Equal(colormod, glowmod);
        Assert.Equal(ItemTintRules.Factor(red), colormod);
    }

    [Fact]
    public void Relics_on_the_map_and_on_a_carrier_push_the_glow()
    {
        Assert.Contains("ItemTintRules.Uniforms(tint, spec.GlowOnly)", Game("client", "ClientWorld.cs"));
        // Two or more relics of a kind are drawn as one batch, which has uniforms of its own.
        Assert.Matches(new Regex(@"ItemTintRules\.Uniforms\([^;]*tint\.GlowOnly\)"), Game("client", "ClientWorld.Batch.cs"));
        Assert.Contains("glowOnly: true", Game("client", "CosmeticModelLayer.cs"));
        Assert.Contains("ModelTint.SetGlowmod(", Game("client", "AttachedCosmeticModel.cs"));
    }

    // ---- sprites ----

    /// <summary>Slot 0 is one picture, slot 1 a run of three at 10 a second, slot 2 one more.</summary>
    private static readonly SpriteData Sprite = new()
    {
        Scenes = new SpriteScene[] { new("frame 0", 0, 1, 10f), new("frame 1", 1, 3, 10f), new("frame 2", 4, 1, 10f) },
    };

    [Theory]
    [InlineData(0f, 5.0, 0)]
    [InlineData(2f, 5.0, 4)]     // the third slot, which is the fifth picture
    [InlineData(1f, 0.05, 1)]
    [InlineData(1f, 0.15, 2)]
    [InlineData(1f, 0.25, 3)]
    [InlineData(1f, 0.35, 1)]    // round again
    [InlineData(1f, -0.05, 3)]
    [InlineData(3f, 5.0, 0)]     // no such slot
    [InlineData(-1f, 5.0, 0)]
    [InlineData(float.NaN, 5.0, 0)]
    [InlineData(1f, double.NaN, 1)]
    public void Entity_frame_picks_the_sprites_slot(float frame, double time, int picture)
        => Assert.Equal(picture, Sprite.PoseFor(frame, time));

    [Fact]
    public void Entity_colour_and_alpha_tint_the_sprite()
    {
        Assert.Equal(new Vector4(1, 1, 1, 1), SpriteBlendRules.EntityTint(Vector3.One, 1f));
        Assert.Equal(new Vector4(1, 1, 1, 0.5f), SpriteBlendRules.EntityTint(Vector3.Zero, 0.5f)); // no colour given
        Assert.Equal(new Vector4(2, 0.5f, 0.5f, 1), SpriteBlendRules.EntityTint(new Vector3(2, 0.5f, 0.5f), 7f));
        Assert.Equal(new Vector4(0, 0, 0, 0), SpriteBlendRules.EntityTint(-Vector3.One, -1f));     // taken, hidden
    }

    [Fact]
    public void Client_drives_entity_sprites()
    {
        string source = Game("client", "ClientWorld.cs");
        Assert.Matches(new Regex(@"ShowFrame\(sprite\.Data\.PoseFor\(e\.Frame, Now\(\)\), \(e\.Effects & CsqcModelEffectFlags\.EF_ADDITIVE\) != 0"), source);
        Assert.Contains("DriveSprite(e, st);", source);
    }

    // ---- menu backdrop ----

    public static IEnumerable<object[]> Cutouts() => new[]
    {
        new object[] { StageShaders.SurfaceCutout(false), "uniform float alpha_cutoff" },
        new object[] { StageShaders.SurfaceCutout(true), "uniform float alpha_cutoff" },
        new object[] { StageShaders.WorldMegaCutout(), "varying flat float alpha_cutoff;" },
    };

    [Theory]
    [MemberData(nameof(Cutouts))]
    public void Cutout_shader_drops_texels_below_the_cutoff(string code, string declaration)
    {
        Assert.Contains(declaration, code);
        Assert.DoesNotContain("//@cutout", code);
        int test = code.IndexOf("if (a.a < alpha_cutoff) discard;");
        Assert.True(test > code.IndexOf("void fragment()"));
        Assert.True(code.IndexOf("vec4 a = texture(") is > 0 and var read && read < test);
    }

    [Fact]
    public void Only_the_two_sided_cutout_shows_back_faces()
    {
        Assert.Contains("cull_disabled", StageShaders.SurfaceCutout(true));
        Assert.DoesNotContain("cull_disabled", StageShaders.SurfaceCutout(false));
        Assert.Contains("alpha_cutoff = CUSTOM1.z;", StageShaders.WorldMegaCutout());
    }

    [Fact]
    public void Solid_surfaces_keep_a_shader_without_discard()
    {
        Assert.DoesNotContain("discard", StageShaders.Surface);
        Assert.DoesNotContain("discard", StageShaders.WorldMegaSurface);
    }

    [Fact]
    public void Backdrop_batches_keep_the_mask()
    {
        string batch = Game("loaders", "WorldMegaBatch.cs");
        Assert.DoesNotContain("Masked = false", batch);
        Assert.Contains("bk.Masked != cand.Masked", batch);
        Assert.Contains("slot.AlphaCutoff", Game("menu", "stage", "MenuStage.cs"));
    }

    [Fact]
    public void Menu_backdrop_skips_relighting_translucent_glass_and_blended_shaders()
    {
        Assert.True(StageShaders.IsTranslucentShaderCode("shader_type spatial;\nrender_mode cull_disabled, blend_mix, depth_draw_never;"));
        Assert.True(StageShaders.IsTranslucentShaderCode("shader_type spatial;\nrender_mode blend_add, unshaded;"));
        Assert.True(StageShaders.IsTranslucentShaderCode("shader_type spatial;\nrender_mode blend_mul;"));
        Assert.True(StageShaders.IsTranslucentShaderCode("shader_type spatial;\nrender_mode blend_mix;"));
        Assert.False(StageShaders.IsTranslucentShaderCode(StageShaders.Surface));
        Assert.False(StageShaders.IsTranslucentShaderCode(StageShaders.SurfaceCutout(true)));
        Assert.False(StageShaders.IsTranslucentShaderCode("shader_type spatial;\nrender_mode cull_disabled, blend_mix, depth_draw_opaque;"));
        Assert.False(StageShaders.IsTranslucentShaderCode("shader_type spatial;\nrender_mode blend_mix, depth_draw_always;"));
        Assert.Contains("StageShaders.IsTranslucentShaderCode(sm.Shader.Code)", Game("menu", "stage", "MenuStage.cs"));
    }

    // ---- glow sprites ----

    [Fact]
    public void Stand_in_glow_is_added_to_the_scene()
    {
        string glow = Game("client", "GlowSprite.cs");
        Assert.Contains("BlendMode = BaseMaterial3D.BlendModeEnum.Add", glow);
        Assert.Contains("VertexColorUseAsAlbedo = true", glow); // or the sprite's colour and fade are lost
        foreach (string user in new[] { "ProjectileRenderer.cs", "NadeOrbRenderer.cs" })
        {
            string source = Game("client", user);
            Assert.Contains("GlowSprite.Create(", source);
            Assert.DoesNotContain("new Sprite3D", source);
        }
    }

    // ---- gore ----

    [Fact]
    public void Gore_is_on_by_default_and_saved()
        => Assert.Matches(new Regex(@"Register\(""cl_gore"", ""1"", CvarFlags\.Save"), Game("menu", "framework", "ClientSettings.cs"));

    /// <summary>In both menus, after the body parts setting and hidden or greyed out with it.</summary>
    [Fact]
    public void Gore_has_a_checkbox_beside_the_body_parts_setting()
    {
        Assert.Matches(new Regex(@"""cl_nogibs""[^\n]*\n\s*S\.Toggle\(""Enhanced gore & body-part gibs"", ""cl_gore"", ""[^""]{20,}""\)\.If\(\(\) => S\.Num\(""cl_gentle""\) == 0f\)"),
            Game("menu", "vortex", "SettingsData.cs"));
        Assert.Matches(new Regex(@"Qc\.Check\(0, ""cl_gore"", ""Enhanced gore & body-part gibs"",\s*""[^""]{20,}""\)\)\s*\.Dep\(""cl_gentle"", 0, 0\)"),
            Game("menu", "dialogs", "DialogSettingsGame.cs"));
    }
}

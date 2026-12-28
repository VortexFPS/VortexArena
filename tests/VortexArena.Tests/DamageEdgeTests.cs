using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using VortexArena.Common.Services;
using VortexArena.Engine.Rendering;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The damage edge effect (<c>hud_damage_edge_*</c>): its arithmetic, its shaders and where it is plugged in.</summary>
public class DamageEdgeTests
{
    private static readonly DamageEdgeSettings Pulse = DamageEdgeSettings.Default;
    private static readonly DamageEdgeSettings Radial = Pulse with { Style = DamageEdgeStyle.RadialBlur };

    private static CvarService Cvars()
    {
        var c = new CvarService();
        DamageEdgeSettings.RegisterDefaults(c);
        return c;
    }

    // ---- settings ----

    [Fact]
    public void DefaultsAreTheSubtlePulse_AndAreSaved()
    {
        CvarService c = Cvars();
        Assert.Equal(new DamageEdgeSettings(DamageEdgeStyle.ChromaticPulse, 0.45f, 0.35f, 0.62f, true), DamageEdgeSettings.Read(c));
        foreach (string name in new[] { "hud_damage_edge_style", "hud_damage_edge_strength", "hud_damage_edge_chromatic", "hud_damage_edge_radius", "hud_damage_edge_crescent" })
            Assert.True((c.GetFlags(name) & CvarFlags.Save) != 0, name + " is not saved");
    }

    [Fact]
    public void ReadWithoutRegistration_GivesTheDefaults()
        => Assert.Equal(DamageEdgeSettings.Default, DamageEdgeSettings.Read(new CvarService()));

    [Theory]
    [InlineData("0", DamageEdgeStyle.Off)]
    [InlineData("1", DamageEdgeStyle.ChromaticPulse)]
    [InlineData("2", DamageEdgeStyle.RadialBlur)]
    [InlineData("3", DamageEdgeStyle.Off)]
    [InlineData("-1", DamageEdgeStyle.Off)]
    public void StyleIsRead(string value, DamageEdgeStyle expected)
    {
        CvarService c = Cvars();
        c.Set("hud_damage_edge_style", value);
        Assert.Equal(expected, DamageEdgeSettings.Read(c).Style);
        Assert.Equal(expected != DamageEdgeStyle.Off, DamageEdgeSettings.Read(c).Enabled);
    }

    [Theory]
    [InlineData("-5", 0f, 0f, 0.45f)]
    [InlineData("9", 1f, 1f, 0.85f)]
    public void NumbersAreBounded(string value, float strength, float chromatic, float radius)
    {
        CvarService c = Cvars();
        foreach (string n in new[] { "strength", "chromatic", "radius" }) c.Set("hud_damage_edge_" + n, value);
        DamageEdgeSettings s = DamageEdgeSettings.Read(c);
        Assert.Equal((strength, chromatic, radius), (s.Strength, s.Chromatic, s.ClearRadius));
    }

    // ---- the middle stays sharp ----

    [Theory]
    [InlineData(0.45f)]
    [InlineData(0.62f)]
    [InlineData(0.85f)]
    public void ClearMiddleIsExactlyUntouched(float clear)
    {
        int inside = 0;
        for (int y = 0; y <= 100; y++)
            for (int x = 0; x <= 100; x++)
            {
                float u = x / 100f, v = y / 100f;
                float mask = DamageEdgeMath.EdgeMask(u, v, clear);
                if (DamageEdgeMath.Radius(u, v) > clear) { Assert.InRange(mask, 0f, 1f); continue; }
                inside++;
                Assert.Equal(0f, mask);
                foreach (DamageEdgeStyle style in new[] { DamageEdgeStyle.ChromaticPulse, DamageEdgeStyle.RadialBlur })
                    Assert.Equal(0f, DamageEdgeMath.Arc(style, u, v, 16f / 9f, clear, new Vector4(0f, -1f, 1f, 0.8f)));
            }
        Assert.True(inside > 1000);
        Assert.Equal(0f, DamageEdgeMath.EdgeMask(0.5f, 0.5f, clear));
    }

    [Fact]
    public void EffectGrowsFromNothingToFullInTheCorners()
    {
        Assert.InRange(DamageEdgeMath.EdgeMask(0.5f + 0.5f * 0.63f, 0.5f, 0.62f), 0f, 0.001f);
        Assert.Equal(1f, DamageEdgeMath.EdgeMask(0f, 0f, 0.62f));
        float last = 0f;
        for (float u = 0.5f; u <= 1f; u += 0.01f)
        {
            float m = DamageEdgeMath.EdgeMask(u, u, 0.62f);
            Assert.True(m >= last);
            last = m;
        }
    }

    // ---- pulse ----

    [Fact]
    public void DamageAddsUpAndNeverPassesOne()
    {
        float small = DamageEdgeMath.AddDamage(0f, 10f), big = DamageEdgeMath.AddDamage(0f, 80f);
        Assert.InRange(small, 0.01f, big);
        Assert.Equal(DamageEdgeMath.AddDamage(0f, 30f), DamageEdgeMath.AddDamage(DamageEdgeMath.AddDamage(0f, 10f), 20f), 5);
        Assert.InRange(DamageEdgeMath.AddDamage(big, 10000f), big, 1f);
        Assert.Equal(0.3f, DamageEdgeMath.AddDamage(0.3f, 0f));
        Assert.Equal(0.3f, DamageEdgeMath.AddDamage(0.3f, -5f));
    }

    [Fact]
    public void DecayIsExponential_IndependentOfFrameRate_AndEnds()
    {
        Assert.Equal(MathF.Exp(-1f), DamageEdgeMath.Decay(1f, DamageEdgeMath.DecaySeconds), 5);
        float fine = 1f;
        for (int i = 0; i < 24; i++) fine = DamageEdgeMath.Decay(fine, 0.01f);
        Assert.Equal(DamageEdgeMath.Decay(1f, 0.24f), fine, 4);
        Assert.Equal(0f, DamageEdgeMath.Decay(1f, 1.2f));
        Assert.Equal(0.5f, DamageEdgeMath.Decay(0.5f, 0f));
    }

    [Fact]
    public void SlowMotionSlowsTheDecay()
    {
        float LevelAfter(float real, float scale)
        {
            var s = new DamageEdgeState();
            s.AddHealthLoss(50f, 50f);
            s.Advance(real, scale);
            return s.Level;
        }
        Assert.Equal(LevelAfter(0.1f, 1f), LevelAfter(0.4f, 0.25f), 5);
        Assert.True(LevelAfter(0.2f, 0.5f) > LevelAfter(0.2f, 1f));
        Assert.True(LevelAfter(0.2f, 2f) < LevelAfter(0.2f, 1f));
        Assert.Equal(LevelAfter(0f, 1f), LevelAfter(5f, 0f));
    }

    [Fact]
    public void SlowMotionKeepsTheArcLonger()
    {
        bool ShowsAfter(float scale)
        {
            var s = new DamageEdgeState();
            s.AddHit(Vector3.Zero, new Vector3(500, 0, 0), 20f);
            for (int i = 0; i < 12; i++) s.Advance(0.1f, scale);
            return s.Shows(Pulse);
        }
        Assert.False(ShowsAfter(1f));
        Assert.True(ShowsAfter(0.5f));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OneHitReportedTwiceCountsOnce(bool messageFirst)
    {
        // 40 damage: 25 to health, 15 to armor.
        var s = new DamageEdgeState();
        if (messageFirst) s.AddHit(Vector3.Zero, new Vector3(500, 0, 0), 40f);
        else s.AddHealthLoss(25f, 75f);
        s.Advance(0.05f, 1f);
        if (messageFirst) s.AddHealthLoss(25f, 75f);
        else s.AddHit(Vector3.Zero, new Vector3(500, 0, 0), 40f);
        Assert.InRange(s.Level, 0.3f, DamageEdgeMath.AddDamage(0f, 40f));
    }

    [Fact]
    public void ALaterWoundIsNotTakenForTheSameHit()
    {
        var s = new DamageEdgeState();
        s.AddHit(Vector3.Zero, new Vector3(500, 0, 0), 40f);
        s.Advance(1.5f, 1f);
        Assert.Equal(0f, s.Level);
        s.AddHealthLoss(40f, 60f);
        Assert.Equal(DamageEdgeMath.AddDamage(0f, 40f), s.Level, 5);
    }

    [Fact]
    public void HealthRottingAboveOneHundredIsNoWound()
    {
        var s = new DamageEdgeState();
        s.AddHealthLoss(1f, 149f);
        Assert.False(s.Shows(Pulse));
        s.AddHealthLoss(1f, 60f);
        Assert.True(s.Shows(Pulse));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-3f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void NonsenseDamageIsIgnored(float damage)
    {
        var s = new DamageEdgeState();
        s.AddHit(Vector3.Zero, new Vector3(500, 0, 0), damage);
        s.AddHealthLoss(damage, 50f);
        Assert.False(s.Shows(Pulse));
    }

    [Fact]
    public void ResetForgetsEverything()
    {
        var s = new DamageEdgeState();
        s.AddHit(Vector3.Zero, new Vector3(500, 0, 0), 60f);
        s.Reset();
        Assert.False(s.Shows(Pulse));
        Assert.Equal(new DamageEdgeFrame(0.62f, 0f, 0f, 0f, default, default, default), s.Sample(Pulse, Vector3.Zero, 0f));
        // And the hit before a respawn is no credit for the first one after it.
        s.AddHealthLoss(60f, 40f);
        Assert.Equal(DamageEdgeMath.AddDamage(0f, 60f), s.Level, 5);
    }

    // ---- direction ----

    [Theory]
    [InlineData(500, 0, 0f, 0f, -1f)]      // ahead: top
    [InlineData(-500, 0, 0f, 0f, 1f)]      // behind: bottom
    [InlineData(0, 500, 0f, -1f, 0f)]      // Quake's +Y is left of +X
    [InlineData(0, -500, 0f, 1f, 0f)]
    [InlineData(0, 500, 90f, 0f, -1f)]     // turned to face it
    public void ArcPointsAtTheAttacker(float x, float y, float yaw, float screenX, float screenY)
    {
        var s = new DamageEdgeState();
        s.AddHit(Vector3.Zero, new Vector3(x, y, 0), 40f);
        Vector4 hit = s.Sample(Pulse, Vector3.Zero, yaw).Hit0;
        Assert.Equal(screenX, hit.X, 4);
        Assert.Equal(screenY, hit.Y, 4);
        Assert.InRange(hit.Z, 0.05f, 1f);
        Assert.InRange(hit.W, 0.8f, 0.95f);
    }

    [Fact]
    public void ArcIsDrawnOnItsSideOnly()
    {
        var right = new Vector4(1f, 0f, 1f, 0.87f);
        foreach (DamageEdgeStyle style in new[] { DamageEdgeStyle.ChromaticPulse, DamageEdgeStyle.RadialBlur })
        {
            float outer = 0.62f + 0.38f * DamageEdgeMath.ArcOuter - 0.005f;
            Assert.True(DamageEdgeMath.Arc(style, 0.5f + outer / 2f, 0.5f, 16f / 9f, 0.62f, right) > 0.9f);
            Assert.Equal(0f, DamageEdgeMath.Arc(style, 0.5f - outer / 2f, 0.5f, 16f / 9f, 0.62f, right));
            Assert.Equal(0f, DamageEdgeMath.Arc(style, 0.5f, 0.5f - outer / 2f, 16f / 9f, 0.62f, right));
        }
    }

    [Fact]
    public void DamageWithoutADirectionPulsesEvenly()
    {
        var s = new DamageEdgeState();
        s.AddHit(new Vector3(100, 100, 0), new Vector3(104, 98, -20), 30f);   // lava reports the player's own feet
        s.AddHealthLoss(10f, 60f);                                            // falling and drowning report nothing
        DamageEdgeFrame f = s.Sample(Pulse, new Vector3(100, 100, 0), 0f);
        Assert.True(f.BlurPx > 0f && f.Tint > 0f);
        Assert.Equal((default, default, default), (f.Hit0, f.Hit1, f.Hit2));
    }

    [Fact]
    public void ManyAttackers_TheStrongestArcsAreKept()
    {
        var s = new DamageEdgeState();
        for (int i = 0; i < 4; i++)
        {
            float turn = i * MathF.PI / 2f;
            s.AddHit(Vector3.Zero, new Vector3(MathF.Cos(turn), MathF.Sin(turn), 0) * 600f, i == 0 ? 1f : 60f);
        }
        DamageEdgeFrame f = s.Sample(Pulse, Vector3.Zero, 0f);
        Vector4[] hits = { f.Hit0, f.Hit1, f.Hit2 };
        Assert.All(hits, h => Assert.True(h.Z > 0f));
        Assert.DoesNotContain(hits, h => h.Y < -0.9f);   // the weak one, straight ahead
    }

    [Fact]
    public void WithoutArcsNothingIsDrawnOnceThePulseIsOver()
    {
        var s = new DamageEdgeState();
        s.AddHit(Vector3.Zero, new Vector3(500, 0, 0), 5f);
        while (s.Level > 0f) s.Advance(0.02f, 1f);
        Assert.True(s.Shows(Pulse));
        Assert.False(s.Shows(Pulse with { Crescent = false }));
        Assert.Equal(default, s.Sample(Pulse with { Crescent = false }, Vector3.Zero, 0f).Hit0);
    }

    // ---- how strong it looks ----

    [Fact]
    public void DefaultSplitIsTwoToThreePixelsAtMost()
    {
        var s = new DamageEdgeState();
        for (int i = 0; i < 20; i++) s.AddHealthLoss(100f, 1f);
        DamageEdgeFrame f = s.Sample(Pulse, Vector3.Zero, 0f);
        Assert.InRange(f.ChromaPx, 2f, 3f);
        Assert.InRange(f.BlurPx, 3f, 8f);
        Assert.InRange(f.Tint, 0.05f, 0.2f);
    }

    [Fact]
    public void RadialBlurSplitsNoColors_AndTintsMore()
    {
        var s = new DamageEdgeState();
        s.AddHealthLoss(80f, 20f);
        DamageEdgeFrame pulse = s.Sample(Pulse, Vector3.Zero, 0f), radial = s.Sample(Radial, Vector3.Zero, 0f);
        Assert.Equal(0f, radial.ChromaPx);
        Assert.True(radial.Tint > pulse.Tint && radial.BlurPx > pulse.BlurPx);
    }

    [Fact]
    public void SlidersAtZeroTakeTheirPartAway()
    {
        var s = new DamageEdgeState();
        s.AddHealthLoss(80f, 20f);
        Assert.Equal(0f, s.Sample(Pulse with { Chromatic = 0f }, Vector3.Zero, 0f).ChromaPx);
        Assert.False(s.Shows(Pulse with { Strength = 0f }));
        Assert.False(s.Shows(Pulse with { Style = DamageEdgeStyle.Off }));
    }

    // ---- shaders ----

    [Fact]
    public void OffHasNoShader() => Assert.Equal("", DamageEdgeShader.Code(DamageEdgeStyle.Off));

    [Theory]
    [InlineData(DamageEdgeStyle.ChromaticPulse)]
    [InlineData(DamageEdgeStyle.RadialBlur)]
    public void ShaderIsWellFormed(DamageEdgeStyle style)
    {
        string code = DamageEdgeShader.Code(style);
        Assert.Contains("shader_type canvas_item;", code);
        Assert.Contains("hint_screen_texture", code);
        Assert.Equal(code.Count(c => c == '{'), code.Count(c => c == '}'));
        Assert.Equal(code.Count(c => c == '('), code.Count(c => c == ')'));

        string[] uniforms = Regex.Matches(code, @"uniform \w+ (\w+)").Select(m => m.Groups[1].Value).ToArray();
        string[] expected = { "screen", "clear_radius", "blur_px", "chroma_px", "tint", "hit0", "hit1", "hit2" };
        if (style == DamageEdgeStyle.RadialBlur) expected = expected.Where(u => u != "chroma_px").ToArray();
        Assert.Equal(expected, uniforms);
        Assert.All(uniforms, u => Assert.True(Regex.Matches(code, $@"\b{u}\b").Count > 1, u + " is never used"));

        // The clear middle leaves before the first sample, with nothing to blend in.
        int leave = code.IndexOf("if (r <= clear_radius) {\n        COLOR = vec4(0.0);\n    } else {", StringComparison.Ordinal);
        Assert.True(leave > 0 && leave < code.IndexOf("textureLod(", StringComparison.Ordinal));
        // texture() and fwidth() need derivatives, which do not exist inside that branch.
        Assert.DoesNotMatch(@"\btexture\(", code);
        Assert.True(code.LastIndexOf("fwidth(", StringComparison.Ordinal) < leave);
    }

    [Fact]
    public void GaussianWeightsSumToOne()
    {
        var weights = Regex.Matches(DamageEdgeShader.Code(DamageEdgeStyle.RadialBlur), @"\.rgb \* ([\d.]+);")
            .Select(m => float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(DamageEdgeShader.RadialSamples, weights.Length);
        Assert.Equal(1f, weights.Sum(), 4);
    }

    [Fact]
    public void ShaderNumbersIgnoreTheSystemLanguage()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        string expected = DamageEdgeShader.Code(DamageEdgeStyle.ChromaticPulse);
        try
        {
            // Made by hand: some test machines have only the invariant culture.
            var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            comma.NumberFormat.NumberDecimalSeparator = ",";
            CultureInfo.CurrentCulture = comma;
            Assert.Equal(expected, DamageEdgeShader.Code(DamageEdgeStyle.ChromaticPulse));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    // ---- plugged in (game/ needs Godot, so these read its source) ----

    private static string Source(params string[] path)
    {
        Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
        return File.ReadAllText(Path.Combine(path.Prepend(TestPaths.RepoRoot).ToArray()));
    }

    [Fact]
    public void EveryCvarIsRegistered_InTheHudSettings_AndDocumented()
    {
        Assert.Contains("DamageEdgeSettings.RegisterDefaults(MenuState.Cvars)", Source("game", "menu", "framework", "ClientSettings.cs"));
        string settings = Source("game", "menu", "vortex", "SettingsData.cs");
        string docs = Source("docs", "reference", "CVARS.md");
        foreach ((string field, string cvar) in new[]
        {
            ("StyleCvar", DamageEdgeSettings.StyleCvar), ("StrengthCvar", DamageEdgeSettings.StrengthCvar),
            ("ChromaticCvar", DamageEdgeSettings.ChromaticCvar), ("RadiusCvar", DamageEdgeSettings.RadiusCvar),
            ("CrescentCvar", DamageEdgeSettings.CrescentCvar),
        })
        {
            string row = Assert.Single(settings.Split('\n'), l => l.Contains("            S.") && l.Contains("\", DamageEdgeSettings." + field));
            Assert.Contains("`" + cvar + "`", docs);
            if (field == "StyleCvar") continue;
            Assert.Contains(field == "ChromaticCvar" ? ".OnlyIf(() => S.Num(DamageEdgeSettings.StyleCvar) == 1f)" : ".OnlyIf(Edges)", row);
        }
        Assert.Contains("Visible = !It.Hides || It.Enabled;", Source("game", "menu", "vortex", "VxSettings.cs"));
    }

    [Fact]
    public void OverlayIsProfiled_Warmed_AndFed()
    {
        string overlay = Source("game", "client", "DamageEdgeOverlay.cs");
        Assert.Contains("FrameProfiler.Scope(\"damageedge\")", overlay);
        Assert.Contains("ClientRenderTime.Scale", overlay);
        Assert.Contains("\"damageedge\"", Source("game", "client", "FrameProfiler.cs"));
        Assert.Contains("DamageEdgeOverlay.WarmupMaterial()", Source("game", "client", "GpuWarmPass.cs"));
        Assert.Contains("AddChild(DamageEdge)", Source("game", "hud", "HudManager.cs"));
        string net = Source("game", "net", "NetGame.cs");
        Assert.Contains("DamageEdge?.AddHit(sourceOrigin, damage)", net);
        Assert.Contains("DamageEdge?.AddHealthLoss(", net);
        Assert.Contains("edge.Suppressed = deadOrObs", net);
        Assert.Contains("DamageEdge?.Reset()", net);
    }
}

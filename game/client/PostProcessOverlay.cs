using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Rendering;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Menu;

namespace VortexArena.Game.Client;

/// <summary>
/// Fullscreen damage/underwater blur (<c>hud_postprocessing_maxbluralpha</c>, <c>hud_postprocessing_maxblurradius</c>,
/// <c>r_damageblur</c>) and powerup screen-edge vignette (<c>hud_powerup</c>) overlay.
///
/// <para><b>Zero idle cost.</b> Both <see cref="ColorRect"/>s are created LAZILY on first active frame, and
/// the blur rect (which samples <c>hint_screen_texture</c>) is never even instantiated while blur is off — so
/// enabling only <c>hud_powerup</c> pays no viewport back-buffer copy, and leaving all cvars at 0 pays only a
/// cached integer version check per frame.</para>
/// </summary>
public sealed partial class PostProcessOverlay : CanvasLayer
{
    private static readonly StringName BlurAlphaUniform = "blur_alpha";
    private static readonly StringName BlurRadiusUniform = "blur_radius";
    private static readonly StringName VignetteColorUniform = "vignette_color";
    private static readonly StringName VignetteAlphaUniform = "vignette_alpha";

    private ColorRect? _blurRect;
    private ShaderMaterial? _blurMat;
    private ColorRect? _vignetteRect;
    private ShaderMaterial? _vignetteMat;

    private int _cvarVer = int.MinValue;
    private bool _cvPostProcessing = true;
    private float _cvMaxBlurAlpha;
    private float _cvMaxBlurRadius = 8f;
    private float _cvDamageBlur;
    private float _cvPowerup;
    private float _clock;

    /// <summary>Supplies the viewed/local player whose active powerups drive the edge vignette.</summary>
    public Func<Player?>? PlayerProvider { get; set; }

    /// <summary>Supplies the current sim/HUD clock (seconds) used against status-effect expiry times.</summary>
    public Func<float>? TimeProvider { get; set; }

    /// <summary>True when observing or at intermission (suppresses powerup vignette and blur).</summary>
    public Func<bool>? SuppressProvider { get; set; }

    public static void RegisterDefaults(CvarService c)
    {
        const CvarFlags save = CvarFlags.Save;
        c.Register("hud_postprocessing", "1", save, "enable extra screen post-processing (damage/underwater blur)");
        c.Register("hud_postprocessing_maxbluralpha", "0", save, "maximum alpha for damage and underwater blur post-processing");
        c.Register("hud_postprocessing_maxblurradius", "8", save, "maximum blur radius in pixels for post-processing");
        c.Register("hud_powerup", "0", save, "screen-edge tint strength while holding Strength, Shield, Speed, or Invisibility");
        c.Register("r_damageblur", "0", save, "extra blur intensity when taking damage (0 = off)");
        c.Register("r_drawviewmodel", "1", save, "draw first-person weapon model (0 = hide, 1 = first-person, 2 = also in chase)");
        c.Register("cl_viewmodel_scale", "1", save, "uniform scale multiplier for the first-person weapon model (0.25..2.0)");
    }

    public override void _Ready()
    {
        // Layer 1: above the 3D scene and ViewEffects (-1), below HUD panels (Layer 4/5).
        Layer = 1;
        CanvasLayerDetach.SetActive(this, false);
    }

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        using var _prof = FrameProfiler.Scope("postprocessfx");

        RefreshCvars();

        bool blurEnabled = (_cvPostProcessing && _cvMaxBlurAlpha > 0f) || _cvDamageBlur > 0f;
        bool powerupEnabled = _cvPowerup > 0f;
        if ((!blurEnabled && !powerupEnabled) || (SuppressProvider?.Invoke() ?? false))
        {
            HideAll();
            return;
        }

        _clock += ClientRenderTime.ScaleDelta((float)delta);

        ViewEffects? ve = ViewEffects.ActiveInstance;
        float damageFlash = ve?.DamageFlash ?? 0f;
        float underwater = ve?.UnderwaterFraction ?? 0f;

        float strLeft = 0f, shdLeft = 0f, spdLeft = 0f, invLeft = 0f;
        if (powerupEnabled && PlayerProvider?.Invoke() is { } player)
            SamplePowerups(player, TimeProvider?.Invoke() ?? _clock, out strLeft, out shdLeft, out spdLeft, out invLeft);

        PostProcessFxMath.FrameParams fx = PostProcessFxMath.Compute(
            _cvPostProcessing,
            _cvMaxBlurAlpha,
            _cvMaxBlurRadius,
            _cvDamageBlur,
            _cvPowerup,
            damageFlash,
            underwater,
            strLeft,
            shdLeft,
            spdLeft,
            invLeft,
            _clock);

        if (!fx.AnyActive)
        {
            HideAll();
            return;
        }

        if (fx.BlurActive)
        {
            EnsureBlurRect();
            _blurMat!.SetShaderParameter(BlurAlphaUniform, fx.BlurAlpha);
            _blurMat.SetShaderParameter(BlurRadiusUniform, fx.BlurRadiusPx);
            if (!_blurRect!.Visible)
                _blurRect.Visible = true;
        }
        else if (_blurRect is { Visible: true })
        {
            _blurRect.Visible = false;
        }

        if (fx.VignetteActive)
        {
            EnsureVignetteRect();
            _vignetteMat!.SetShaderParameter(VignetteColorUniform, new Color(fx.VignetteColor.X, fx.VignetteColor.Y, fx.VignetteColor.Z, 1f));
            _vignetteMat.SetShaderParameter(VignetteAlphaUniform, fx.VignetteAlpha);
            if (!_vignetteRect!.Visible)
                _vignetteRect.Visible = true;
        }
        else if (_vignetteRect is { Visible: true })
        {
            _vignetteRect.Visible = false;
        }

        CanvasLayerDetach.SetActive(this, true);
    }

    private void HideAll()
    {
        if (_blurRect is { Visible: true })
            _blurRect.Visible = false;
        if (_vignetteRect is { Visible: true })
            _vignetteRect.Visible = false;
        CanvasLayerDetach.SetActive(this, false);
    }

    private void RefreshCvars()
    {
        ICvarService cv = MenuState.Cvars;
        int ver = cv.ChangeVersion;
        if (ver != 0 && ver == _cvarVer)
            return;
        _cvarVer = ver;

        _cvPostProcessing = Cvar(cv, "hud_postprocessing", 1f) != 0f;
        _cvMaxBlurAlpha = Cvar(cv, "hud_postprocessing_maxbluralpha", 0f);
        _cvMaxBlurRadius = Cvar(cv, "hud_postprocessing_maxblurradius", 8f);
        _cvDamageBlur = Cvar(cv, "r_damageblur", 0f);
        _cvPowerup = Cvar(cv, "hud_powerup", 0f);
    }

    private static float Cvar(ICvarService cv, string name, float fallback)
    {
        string s = cv.GetString(name);
        return string.IsNullOrWhiteSpace(s) ? fallback : cv.GetFloat(name);
    }

    private static void SamplePowerups(
        Player player, float now,
        out float strengthLeft, out float shieldLeft, out float speedLeft, out float invisLeft)
    {
        strengthLeft = shieldLeft = speedLeft = invisLeft = 0f;
        List<ActiveStatusEffect>? effects = player.StatusEffects;
        if (effects is null || effects.Count == 0)
            return;

        IReadOnlyList<StatusEffectDef> catalog = StatusEffectsCatalog.All;
        int catalogCount = catalog.Count;
        for (int i = 0; i < effects.Count; i++)
        {
            ActiveStatusEffect s = effects[i];
            if (s.DefId < 0 || s.DefId >= catalogCount)
                continue;
            StatusEffectDef? def = catalog[s.DefId];
            if (def is null)
                continue;

            bool persistent = (s.Flags & StatusEffectFlags.Persistent) != 0;
            float left = persistent ? 30f : MathF.Max(0f, s.ExpireTime - now);
            if (left <= 0f)
                continue;

            switch (def.Name)
            {
                case "strength": strengthLeft = MathF.Max(strengthLeft, left); break;
                case "shield": shieldLeft = MathF.Max(shieldLeft, left); break;
                case "speed": speedLeft = MathF.Max(speedLeft, left); break;
                case "invisibility": invisLeft = MathF.Max(invisLeft, left); break;
            }
        }
    }

    private void EnsureBlurRect()
    {
        if (_blurRect is not null)
            return;
        _blurMat = new ShaderMaterial { Shader = new Shader { Code = BlurShaderCode } };
        _blurRect = new ColorRect
        {
            Name = "PostProcessBlur",
            Material = _blurMat,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false,
        };
        _blurRect.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_blurRect);
    }

    private void EnsureVignetteRect()
    {
        if (_vignetteRect is not null)
            return;
        _vignetteMat = new ShaderMaterial { Shader = new Shader { Code = VignetteShaderCode } };
        _vignetteRect = new ColorRect
        {
            Name = "PowerupVignette",
            Material = _vignetteMat,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false,
        };
        _vignetteRect.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_vignetteRect);
    }

    private const string BlurShaderCode = @"// VortexArena damage/underwater blur (hud_postprocessing_maxbluralpha / r_damageblur).
shader_type canvas_item;
uniform sampler2D screen : hint_screen_texture, filter_linear;
uniform float blur_alpha = 0.0;
uniform float blur_radius = 8.0;

void fragment() {
    vec2 px = SCREEN_PIXEL_SIZE * blur_radius;
    vec3 center = texture(screen, SCREEN_UV).rgb;
    vec3 sum = center * 0.20;
    sum += texture(screen, SCREEN_UV + vec2( px.x,  0.0)).rgb * 0.12;
    sum += texture(screen, SCREEN_UV + vec2(-px.x,  0.0)).rgb * 0.12;
    sum += texture(screen, SCREEN_UV + vec2( 0.0,  px.y)).rgb * 0.12;
    sum += texture(screen, SCREEN_UV + vec2( 0.0, -px.y)).rgb * 0.12;
    sum += texture(screen, SCREEN_UV + vec2( px.x,  px.y) * 0.7071).rgb * 0.08;
    sum += texture(screen, SCREEN_UV + vec2(-px.x,  px.y) * 0.7071).rgb * 0.08;
    sum += texture(screen, SCREEN_UV + vec2( px.x, -px.y) * 0.7071).rgb * 0.08;
    sum += texture(screen, SCREEN_UV + vec2(-px.x, -px.y) * 0.7071).rgb * 0.08;
    COLOR = vec4(mix(center, sum, clamp(blur_alpha, 0.0, 1.0)), 1.0);
}
";

    private const string VignetteShaderCode = @"// VortexArena powerup screen-edge vignette (hud_powerup). No screen-texture copy.
shader_type canvas_item;
uniform vec4 vignette_color : source_color = vec4(0.25, 0.45, 1.0, 1.0);
uniform float vignette_alpha = 0.0;

void fragment() {
    vec2 p = UV * 2.0 - vec2(1.0);
    float dist = length(p);
    float edge = smoothstep(0.58, 1.25, dist);
    COLOR = vec4(vignette_color.rgb, edge * vignette_alpha);
}
";
}

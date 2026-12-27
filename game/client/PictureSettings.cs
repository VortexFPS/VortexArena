using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Engine.Simulation;

namespace VortexArena.Game.Client;

/// <summary>
/// The picture settings DarkPlaces applies to the finished frame, and the two that decide how sharply the world is
/// drawn. Everything here applies at once, in a running match too.
///
/// <para><b>On the finished frame</b> (DarkPlaces' gamma table plus its saturation step, the menu and HUD included):
/// <c>v_brightness</c>, <c>v_contrast</c>, <c>v_gamma</c>, <c>v_contrastboost</c>, <c>r_glsl_saturation</c>. One
/// full-window pass that exists only while one of them is away from its default, so a player who leaves them alone
/// pays nothing. <b>On the world:</b> <c>r_viewscale</c> (render resolution), <c>vid_samples</c> (anti-aliasing)
/// and <c>gl_texture_anisotropy</c>. The menu scene keeps its own render size but follows the anti-aliasing.</para>
///
/// <para>Driven by the variables changing, not by a frame callback.</para>
/// </summary>
public static class PictureSettings
{
    private const string Code = """
        shader_type canvas_item;
        render_mode unshaded, blend_disabled;
        uniform sampler2D screen : hint_screen_texture, filter_nearest;
        uniform float brightness; uniform float contrast; uniform float inv_gamma; uniform float boost; uniform float saturation;
        void fragment() {
            vec3 c = texture(screen, SCREEN_UV).rgb;
            c = mix(vec3(dot(c, vec3(0.299, 0.587, 0.114))), c, saturation);
            c = clamp(c, vec3(0.0), vec3(1.0));
            c = boost * c / ((boost - 1.0) * c + 1.0);
            c = pow(c, vec3(inv_gamma)) * contrast + brightness;
            COLOR = vec4(clamp(c, vec3(0.0), vec3(1.0)), 1.0);
        }
        """;

    private static readonly (string Name, float Default)[] Frame =
        { ("v_brightness", 0f), ("v_contrast", 1f), ("v_gamma", 1f), ("v_contrastboost", 1f), ("r_glsl_saturation", 1f) };

    private static Window? _root;
    private static CvarService _cvars = null!;
    private static CanvasLayer? _layer;
    private static ShaderMaterial? _look;
    private static bool _queued;

    /// <summary>Apply the settings and keep them applied. Once, after the configuration is loaded.</summary>
    public static void Install(Window root, CvarService cvars)
    {
        if (_root is not null) return;
        (_root, _cvars) = (root, cvars);
        cvars.Changed += name =>
        {
            if (_queued || !Mine(name)) return;
            _queued = true;
            Callable.From(Apply).CallDeferred();
        };
        Callable.From(Apply).CallDeferred();
    }

    // r_viewscale and r_upscaler are owned exclusively by GameRenderScale during playable 3D matches
    // (never scaling menus, editor, or Legacy sessions).
    private static bool Mine(string name) => name is "vid_samples" or "gl_texture_anisotropy" || Array.Exists(Frame, f => f.Name == name);

    private static readonly List<(Viewport View, bool Samples)> Views = new();

    /// <summary>Keep a further view of the world (a portal, a reflection) at the player's settings while it lives.</summary>
    public static void Follow(Viewport view, bool samples)
    {
        Views.RemoveAll(v => !GodotObject.IsInstanceValid(v.View) || v.View.IsQueuedForDeletion());
        Views.Add((view, samples));
    }

    /// <summary>Stop tracking a secondary viewport (called on teardown before freeing its <c>SubViewport</c>).</summary>
    public static void Unfollow(Viewport? view)
    {
        Views.RemoveAll(v => ReferenceEquals(v.View, view) || !GodotObject.IsInstanceValid(v.View) || v.View.IsQueuedForDeletion());
    }

    /// <summary>The multisampling level for a <c>vid_samples</c> value: the highest one that does not exceed it.</summary>
    public static Viewport.Msaa Samples(float samples) => samples switch
    {
        >= 8f => Viewport.Msaa.Msaa8X,
        >= 4f => Viewport.Msaa.Msaa4X,
        >= 2f => Viewport.Msaa.Msaa2X,
        _ => Viewport.Msaa.Disabled,
    };

    /// <summary>Resolve the live <c>vid_samples</c> cvar (default 4x when unset) to a Godot MSAA level.</summary>
    internal static Viewport.Msaa CurrentMsaa(CvarService cvars) =>
        Samples(string.IsNullOrWhiteSpace(cvars.GetString("vid_samples")) ? 4f : cvars.GetFloat("vid_samples"));

    private static float Value(string name, float fallback) => string.IsNullOrWhiteSpace(_cvars.GetString(name)) ? fallback : _cvars.GetFloat(name);

    private static void Apply()
    {
        _queued = false;
        if (_root is null || !GodotObject.IsInstanceValid(_root)) return;

        Viewport.Msaa samples = Samples(Value("vid_samples", 4f));
        // While a playable match is active, GameRenderScale owns root Msaa3D so FSR 2.2 keeps MSAA off.
        if (!GameRenderScale.IsActive)
            Menu.Stage.MenuStage.WorldSamples(_root, samples);
        _root.AnisotropicFilteringLevel = Value("gl_texture_anisotropy", 8f) switch
        {
            < 2f => Viewport.AnisotropicFiltering.Disabled,
            < 4f => Viewport.AnisotropicFiltering.Anisotropy2X,
            < 8f => Viewport.AnisotropicFiltering.Anisotropy4X,
            < 16f => Viewport.AnisotropicFiltering.Anisotropy8X,
            _ => Viewport.AnisotropicFiltering.Anisotropy16X,
        };
        foreach ((Viewport view, bool follows) in Views)
        {
            if (!GodotObject.IsInstanceValid(view)) continue;
            if (follows) view.Msaa3D = samples;
            view.AnisotropicFilteringLevel = _root.AnisotropicFilteringLevel;
        }

        bool wanted = false;
        foreach ((string name, float normal) in Frame) wanted |= Mathf.Abs(Value(name, normal) - normal) > 0.001f;
        if (!wanted)
        {
            _layer?.QueueFree();
            (_layer, _look) = (null, null);
            return;
        }
        if (_layer is null)
        {
            _look = new ShaderMaterial { Shader = new Shader { Code = Code } };
            var sheet = new ColorRect { Material = _look, MouseFilter = Control.MouseFilterEnum.Ignore };
            sheet.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _layer = new CanvasLayer { Name = "PictureSettings", Layer = 1000 };
            _layer.AddChild(sheet);
            _root.AddChild(_layer);
        }
        _look!.SetShaderParameter("brightness", Value("v_brightness", 0f));
        _look.SetShaderParameter("contrast", Value("v_contrast", 1f));
        _look.SetShaderParameter("inv_gamma", 1f / Mathf.Max(0.1f, Value("v_gamma", 1f)));
        _look.SetShaderParameter("boost", Mathf.Max(1f, Value("v_contrastboost", 1f)));
        _look.SetShaderParameter("saturation", Value("r_glsl_saturation", 1f));
    }
}

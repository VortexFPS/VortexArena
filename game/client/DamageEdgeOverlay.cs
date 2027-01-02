using Godot;
using VortexArena.Engine.Rendering;
using VortexArena.Game.Menu;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// Blurs and tints the edges of the screen when the player is hurt, and marks the side the hit came from
/// (<c>hud_damage_edge_*</c>). The middle is never touched. What it shows is decided in <see cref="DamageEdgeState"/>
/// and drawn by <see cref="DamageEdgeShader"/>; matches on stock Xonotic servers have their own blur instead
/// (<see cref="Legacy.LegacyPostProcessOverlay"/>).
///
/// <para>The rectangle samples the screen, which costs a copy of the picture on every frame that shows it. So it is made
/// for the first hit, hidden as soon as the pulse is over, and freed when the style is set to Off.</para>
/// </summary>
public sealed partial class DamageEdgeOverlay : CanvasLayer
{
    private static readonly StringName ClearRadius = DamageEdgeShader.ClearRadius, BlurPx = DamageEdgeShader.BlurPx,
        ChromaPx = DamageEdgeShader.ChromaPx, Tint = DamageEdgeShader.Tint,
        Hit0 = DamageEdgeShader.Hit0, Hit1 = DamageEdgeShader.Hit1, Hit2 = DamageEdgeShader.Hit2;

    private static readonly Shader?[] s_shaders = new Shader?[3];

    private readonly DamageEdgeState _state = new();
    private DamageEdgeSettings _settings;
    private int _cvarVer = int.MinValue;
    private bool _settingsRead;
    private ColorRect? _rect;
    private ShaderMaterial? _material;
    private int _warmFrames;
    private bool _suppressed;

    /// <summary>Where the player on screen is and looks (Quake space), so the arcs stay on their attackers.</summary>
    public NVec3 ViewerOrigin { get; set; }
    public float ViewerYawDeg { get; set; }

    /// <summary>Dead, observing, frozen or between matches: nothing is shown, and nothing is left for afterwards.</summary>
    public bool Suppressed
    {
        get => _suppressed;
        set { _suppressed = value; if (value) _state.Reset(); }
    }

    public DamageEdgeOverlay()
    {
        Layer = 2;          // over the blur under water (1), under the waypoints (3) and the HUD (4)
        Visible = false;
    }

    public void AddHit(NVec3 source, float damage)
    {
        if (Listening()) _state.AddHit(ViewerOrigin, source, damage);
    }

    public void AddHealthLoss(float lost, float healthNow)
    {
        if (Listening()) _state.AddHealthLoss(lost, healthNow);
    }

    /// <summary>Forget every hit: another player is on screen now.</summary>
    public void Reset() => _state.Reset();

    public override void _Process(double delta)
    {
        using var _scope = FrameProfiler.Scope("damageedge");
        ReadSettings();
        _state.Advance((float)delta, ClientRenderTime.Scale);
        bool warming = _warmFrames > 0;
        if (warming) _warmFrames--;
        bool draw = _state.Shows(_settings) || (warming && _settings.Enabled);
        if (draw)
        {
            ShaderMaterial m = _material ??= Build();
            DamageEdgeFrame f = _state.Sample(_settings, ViewerOrigin, ViewerYawDeg);
            m.SetShaderParameter(ClearRadius, f.ClearRadius);
            m.SetShaderParameter(BlurPx, f.BlurPx);
            if (_settings.Style == DamageEdgeStyle.ChromaticPulse) m.SetShaderParameter(ChromaPx, f.ChromaPx);
            m.SetShaderParameter(Tint, f.Tint);
            m.SetShaderParameter(Hit0, V(f.Hit0));
            m.SetShaderParameter(Hit1, V(f.Hit1));
            m.SetShaderParameter(Hit2, V(f.Hit2));
        }
        CanvasLayerDetach.SetActive(this, draw);
    }

    /// <summary>A material as the chosen style draws with, for <see cref="GpuWarmPass"/>. It changes no pixel. Null when off.</summary>
    internal static ShaderMaterial? WarmupMaterial()
        => DamageEdgeSettings.Read(MenuState.Cvars) is { Enabled: true } s ? new ShaderMaterial { Shader = ShaderFor(s.Style) } : null;

    private bool Listening()
    {
        ReadSettings();
        return _settings.Enabled && !_suppressed;
    }

    private void ReadSettings()
    {
        int ver = MenuState.Cvars.ChangeVersion;
        if (ver != 0 && ver == _cvarVer) return;
        _cvarVer = ver;
        DamageEdgeSettings now = DamageEdgeSettings.Read(MenuState.Cvars), before = _settings;
        _settings = now;
        if (now.Style != before.Style || !now.Enabled)
        {
            _rect?.QueueFree();
            _rect = null;
            _material = null;
        }
        if (!now.Enabled) _state.Reset();
        // Chosen during a match, the shader was not in the loading screen's warm pass: draw it once now, showing
        // nothing, so that the menu takes the compile and not the next hit.
        else if (_settingsRead && (now.Style != before.Style || !before.Enabled)) _warmFrames = 2;
        _settingsRead = true;
    }

    private ShaderMaterial Build()
    {
        var material = new ShaderMaterial { Shader = ShaderFor(_settings.Style) };
        _rect = new ColorRect { Name = "Edges", Material = material, MouseFilter = Control.MouseFilterEnum.Ignore };
        _rect.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_rect);
        return material;
    }

    private static Shader ShaderFor(DamageEdgeStyle style)
        => s_shaders[(int)style] ??= new Shader { Code = DamageEdgeShader.Code(style) };

    private static Vector4 V(System.Numerics.Vector4 v) => new(v.X * ViewMirror.Sign, v.Y, v.Z, v.W);
}

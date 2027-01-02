using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Services;
using VortexArena.Engine.Hud;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Menu;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Hud;

/// <summary>
/// Full-viewport 2D directional damage indicator overlay around the crosshair (UW-0056 / UW-0063).
/// Draws crisp screen-space curved arcs and outward-pointing chevrons pointing toward each attacker's
/// world direction, fading smoothly over ~0.6–0.9s with thickness and opacity scaled by damage amount.
/// Guarded by saved cvars <c>hud_damage_indicator</c> (default 1) and <c>hud_damage_indicator_alpha</c>
/// (default 0.85). Zero redraw cost when no hits are active.
/// </summary>
public partial class DamageIndicatorPanel : HudPanel
{
    public const string CvarEnable = "hud_damage_indicator";
    public const string CvarAlpha = "hud_damage_indicator_alpha";

    /// <summary>Register saved cvar defaults idempotently (called at boot by <c>ClientSettings.ApplyAll</c>).</summary>
    public static void RegisterDefaults(CvarService cvars)
    {
        cvars.Register(CvarEnable, "1", CvarFlags.Save, "enable 2D directional damage arcs around the crosshair (0/1)");
        cvars.Register(CvarAlpha, "0.85", CvarFlags.Save, "opacity of the 2D directional damage indicator (0..1)");
    }

    /// <summary>Draws with its own alpha (<c>hud_damage_indicator_alpha</c>), unaffected by scoreboard fade.</summary>
    public override bool DrawsWithOwnAlpha => true;

    /// <summary>Animates smoothly every frame while active hits fade out.</summary>
    public override bool RedrawEveryFrame => true;

    /// <summary>Live viewer world origin (Quake coordinates), fed each frame by <c>NetGame</c>.</summary>
    public NVec3 ViewerOrigin { get; set; }

    /// <summary>Live viewer yaw in Quake degrees, fed each frame by <c>NetGame</c>.</summary>
    public float ViewerYawDeg { get; set; }

    /// <summary>Suppress drawing (observing, dead, intermission).</summary>
    public bool Suppressed { get; set; }

    private readonly DamageIndicatorState _state = new();
    private readonly List<DamageIndicatorArc> _arcs = new(DamageIndicatorState.MaxEntries);
    private float _clock;
    private bool _hadActiveLastDraw;
    private bool _forceRedraw;

    private int _cvarVer = int.MinValue;
    private bool _enabled = true;
    private float _alpha = 0.85f;

    /// <summary>Register an incoming directional damage hit in Quake world space.</summary>
    public void AddHit(NVec3 sourceOrigin, float damage)
    {
        RefreshCvars();
        if (!_enabled || _alpha <= 0.001f || Suppressed)
            return;
        _state.AddHit(sourceOrigin, damage, _clock);
        _forceRedraw = true;
    }

    /// <summary>Clear all active directional indicators (respawn, death, spectator switch).</summary>
    public void Clear()
    {
        if (_state.Count == 0 && !_hadActiveLastDraw)
            return;
        _state.Clear();
        _forceRedraw = true;
    }

    public override void DriveFrame(double delta)
    {
        _clock += (float)Math.Clamp(delta, 0.0, 0.1);
        RefreshCvars();
        if (Suppressed && _state.Count > 0)
        {
            _state.Clear();
            _forceRedraw = true;
            return;
        }
        _state.Prune(_clock);
    }

    public override bool NeedsRedraw()
    {
        bool active = _enabled && _alpha > 0.001f && !Suppressed && _state.Count > 0;
        if (active || _hadActiveLastDraw || _forceRedraw)
        {
            _forceRedraw = false;
            return true;
        }
        return false;
    }

    private void RefreshCvars()
    {
        var cvars = MenuState.Cvars;
        int ver = cvars.ChangeVersion;
        if (ver != 0 && ver == _cvarVer)
            return;
        _cvarVer = ver;
        _enabled = !cvars.Has(CvarEnable) || cvars.GetFloat(CvarEnable) != 0f;
        _alpha = cvars.Has(CvarAlpha) ? Math.Clamp(cvars.GetFloat(CvarAlpha), 0f, 1f) : 0.85f;
    }

    protected override void DrawPanel()
    {
        RefreshCvars();
        if (!_enabled || _alpha <= 0.001f || Suppressed || _state.Count == 0)
        {
            _hadActiveLastDraw = false;
            return;
        }

        _state.SampleArcs(ViewerOrigin, ViewerYawDeg, _clock, _arcs);
        if (_arcs.Count == 0)
        {
            _hadActiveLastDraw = false;
            return;
        }

        _hadActiveLastDraw = true;
        Vector2 size = Size;
        if (size.X <= 1f || size.Y <= 1f)
            return;

        Vector2 center = size * 0.5f;
        float minDim = MathF.Min(size.X, size.Y);
        float baseRadius = Math.Clamp(minDim * 0.115f, 44f, 130f);
        float hudAlpha = Math.Clamp(LiveFgAlpha, 0f, 1f);

        for (int i = 0; i < _arcs.Count; i++)
        {
            DamageIndicatorArc arc = _arcs[i] with { AngleRad = _arcs[i].AngleRad * Client.ViewMirror.Sign };
            float finalAlpha = Math.Clamp(arc.Alpha * _alpha * hudAlpha, 0f, 1f);
            if (finalAlpha <= 0.01f)
                continue;

            DrawDirectionalArc(center, baseRadius, arc, finalAlpha);
        }
    }

    private void DrawDirectionalArc(Vector2 center, float radius, in DamageIndicatorArc arc, float alpha)
    {
        // Arc angular half-span widens subtly with heavy damage (18°..29°).
        float halfSpan = (18f + 11f * arc.Intensity) * (MathF.PI / 180f);
        float thickness = 3.5f + 4.0f * arc.Intensity;
        float outerRadius = radius + thickness * 0.5f;
        float innerRadius = radius - thickness * 0.5f;

        // Godot DrawArc uses standard trig angles (0 = +X right, +π/2 = +Y down).
        // Our AngleRad has 0 = -Y top, +π/2 = +X right → godotAngle = AngleRad - π/2.
        float godotCenterAngle = arc.AngleRad - MathF.PI * 0.5f;

        // Soft outer glow arc
        Color glowColor = new(0.95f, 0.08f, 0.06f, alpha * 0.38f);
        DrawArc(center, radius, godotCenterAngle - halfSpan * 1.12f, godotCenterAngle + halfSpan * 1.12f,
            18, glowColor, thickness * 1.85f, antialiased: true);

        // Crisp crimson body arc
        Color mainColor = new(1.0f, 0.14f, 0.10f, alpha * 0.92f);
        DrawArc(center, radius, godotCenterAngle - halfSpan, godotCenterAngle + halfSpan,
            16, mainColor, thickness, antialiased: true);

        // Hot core accent in the center third of the arc
        Color coreColor = new(1.0f, 0.55f, 0.35f, alpha * 0.85f);
        DrawArc(center, radius, godotCenterAngle - halfSpan * 0.42f, godotCenterAngle + halfSpan * 0.42f,
            10, coreColor, MathF.Max(1.6f, thickness * 0.42f), antialiased: true);

        // Outward-pointing directional arrow/chevron at the midpoint of the arc
        float sinA = MathF.Sin(arc.AngleRad);
        float cosA = MathF.Cos(arc.AngleRad);
        Vector2 dir = new(sinA, -cosA);          // outward toward attacker
        Vector2 tangent = new(cosA, sinA);       // perpendicular along arc

        float arrowLength = 8f + 7f * arc.Intensity;
        float arrowHalfWidth = 5.5f + 4.0f * arc.Intensity;

        Vector2 tip = center + dir * (outerRadius + arrowLength);
        Vector2 baseCenter = center + dir * (innerRadius + thickness * 0.35f);
        Vector2 left = baseCenter - tangent * arrowHalfWidth;
        Vector2 right = baseCenter + tangent * arrowHalfWidth;

        DrawColoredPolygon(new[] { tip, right, left }, mainColor);
        DrawPolyline(new[] { left, tip, right }, new Color(1.0f, 0.72f, 0.55f, alpha * 0.85f), 1.4f, antialiased: true);
    }
}

using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Services;
using VortexArena.Engine.Hud;
using VortexArena.Engine.Simulation;

namespace VortexArena.Engine.Rendering;

/// <summary>What the edges of the screen do when you are hurt (<c>hud_damage_edge_style</c>).</summary>
public enum DamageEdgeStyle
{
    /// <summary>Nothing is drawn, and no material exists.</summary>
    Off = 0,
    /// <summary>A light blur towards the middle with the colors drawn slightly apart.</summary>
    ChromaticPulse = 1,
    /// <summary>A soft Gaussian blur under a crimson edge, colors left together.</summary>
    RadialBlur = 2,
}

/// <summary>The player's choices for the damage edge effect, read from its cvars and bounded.</summary>
public readonly record struct DamageEdgeSettings(
    DamageEdgeStyle Style, float Strength, float Chromatic, float ClearRadius, bool Crescent)
{
    public const string StyleCvar = "hud_damage_edge_style";
    public const string StrengthCvar = "hud_damage_edge_strength";
    public const string ChromaticCvar = "hud_damage_edge_chromatic";
    public const string RadiusCvar = "hud_damage_edge_radius";
    public const string CrescentCvar = "hud_damage_edge_crescent";

    public const float DefaultStrength = 0.45f;
    public const float DefaultChromatic = 0.35f;
    public const float DefaultRadius = 0.62f;
    public const float MinRadius = 0.45f;
    public const float MaxRadius = 0.85f;

    public static readonly DamageEdgeSettings Default =
        new(DamageEdgeStyle.ChromaticPulse, DefaultStrength, DefaultChromatic, DefaultRadius, true);

    public bool Enabled => Style != DamageEdgeStyle.Off && Strength > 0f;

    public static void RegisterDefaults(CvarService c)
    {
        const CvarFlags save = CvarFlags.Save;
        c.Register(StyleCvar, "1", save, "what the screen edges do when you are hurt: 0 = nothing, 1 = chromatic edge pulse, 2 = radial peripheral blur. The middle always stays sharp. Not used on stock Xonotic servers (see hud_damage_blur)");
        c.Register(StrengthCvar, "0.45", save, "how strong the damage edge effect is: blur, tint and hit arc together (0..1)");
        c.Register(ChromaticCvar, "0.35", save, "how far the chromatic edge pulse draws the colors apart, 1 = 7 pixels in the corners at 1080p (0..1; only hud_damage_edge_style 1)");
        c.Register(RadiusCvar, "0.62", save, "how much of the screen the damage edge effect never touches, as a share of the way from the middle to the edge (0.45..0.85)");
        c.Register(CrescentCvar, "1", save, "the damage edge effect also draws an arc on the side the hit came from (0/1)");
    }

    public static DamageEdgeSettings Read(ICvarService c)
    {
        int style = (int)Number(c, StyleCvar, (int)Default.Style);
        return new DamageEdgeSettings(
            style is 1 or 2 ? (DamageEdgeStyle)style : DamageEdgeStyle.Off,
            Math.Clamp(Number(c, StrengthCvar, DefaultStrength), 0f, 1f),
            Math.Clamp(Number(c, ChromaticCvar, DefaultChromatic), 0f, 1f),
            Math.Clamp(Number(c, RadiusCvar, DefaultRadius), MinRadius, MaxRadius),
            Number(c, CrescentCvar, 1f) != 0f);
    }

    private static float Number(ICvarService c, string name, float fallback)
    {
        if (string.IsNullOrWhiteSpace(c.GetString(name))) return fallback;
        float v = c.GetFloat(name);
        return float.IsFinite(v) ? v : fallback;
    }
}

/// <summary>
/// One frame of the effect, as the shader takes it. A hit is (direction x, direction y, opacity, cosine of half its
/// width), with the direction in screen space, y down. Lengths are pixels at 1080p, reached in the corners.
/// </summary>
public readonly record struct DamageEdgeFrame(
    float ClearRadius, float BlurPx, float ChromaPx, float Tint, Vector4 Hit0, Vector4 Hit1, Vector4 Hit2);

/// <summary>
/// The arithmetic of the damage edge effect. <see cref="DamageEdgeShader"/> takes its constants from here, and the
/// functions of a screen position do what the shader does, so tests can ask about single pixels.
/// </summary>
public static class DamageEdgeMath
{
    /// <summary>Distance at which the effect is full. 1 is the middle of each edge, the corners are at 1.41.</summary>
    public const float OuterRadius = 1.2f;

    // At full strength and a full pulse, in pixels at 1080p.
    public const float ChromaticBlurPx = 14f, RadialBlurPx = 18f, MaxChromaPx = 7f;
    public const float ChromaticTint = 0.28f, RadialTint = 0.60f;

    // The arc, as shares of the way from the clear middle to the edge.
    public const float ArcOuter = 0.66f, CrescentThickness = 0.34f, ThinArcThickness = 0.05f;

    /// <summary>Damage for a pulse of 63%. More damage and further hits only approach 1.</summary>
    public const float ReferenceDamage = 45f;
    public const float DecaySeconds = 0.24f;
    public const float SilentLevel = 0.01f;

    public static float AddDamage(float level, float damage)
        => damage > 0f ? 1f - (1f - level) * MathF.Exp(-damage / ReferenceDamage) : level;

    public static float Decay(float level, float seconds)
    {
        if (seconds <= 0f) return level;
        level *= MathF.Exp(-seconds / DecaySeconds);
        return level < SilentLevel ? 0f : level;
    }

    /// <summary>0 in the middle of the screen, 1 in the middle of an edge. An ellipse as wide as the screen.</summary>
    public static float Radius(float u, float v) => new Vector2(u * 2f - 1f, v * 2f - 1f).Length();

    /// <summary>How much of the blur, color split and tint a pixel gets: exactly 0 in the clear middle.</summary>
    public static float EdgeMask(float u, float v, float clearRadius)
    {
        float r = Radius(u, v);
        return r <= clearRadius ? 0f : SmoothStep(clearRadius, OuterRadius, r);
    }

    /// <summary>The opacity of one hit's arc at a pixel, without the shader's anti-aliasing.</summary>
    public static float Arc(DamageEdgeStyle style, float u, float v, float aspect, float clearRadius, Vector4 hit)
    {
        float r = Radius(u, v);
        if (r <= clearRadius) return 0f;
        Vector2 dir = Vector2.Normalize(new Vector2((u * 2f - 1f) * aspect, v * 2f - 1f));
        float along = SmoothStep(hit.W, 1f, Vector2.Dot(dir, new Vector2(hit.X, hit.Y)));
        bool crescent = style == DamageEdgeStyle.ChromaticPulse;
        float outer = clearRadius + (1f - clearRadius) * ArcOuter;
        float inner = outer - (1f - clearRadius) * (crescent ? CrescentThickness * along : ThinArcThickness);
        if (r < inner || r > outer) return 0f;
        return hit.Z * (crescent ? SmoothStep(0f, 0.25f, along) : along);
    }

    public static float SmoothStep(float from, float to, float x)
    {
        float t = Math.Clamp((x - from) / (to - from), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}

/// <summary>
/// What the damage edge effect remembers between frames: one pulse that hits raise and time lowers, and where the
/// recent hits came from.
///
/// <para>The same hit reaches a client twice, in either order: as a message with the attacker's place and the damage
/// (health and armor), and as less health in a snapshot. Only the second comes for lava, drowning, falling and your
/// own rockets. So whichever comes first starts the pulse, and the other adds only what is still missing.</para>
/// </summary>
public sealed class DamageEdgeState
{
    /// <summary>As many arcs as the shader draws; the strongest are kept.</summary>
    public const int MaxArcs = 3;

    /// <summary>Two players' boxes cannot be closer than this, so anything nearer is the ground, lava or yourself.</summary>
    public const float NoDirectionDistance = 32f;

    /// <summary>How long the two reports of one hit may lie apart, in real time.</summary>
    public const float PairSeconds = 0.35f;

    private readonly DamageIndicatorState _hits = new();
    private readonly List<DamageIndicatorArc> _arcs = new(DamageIndicatorState.MaxEntries);
    private float _clock;
    private float _messageShown, _messageAge, _healthShown, _healthAge;

    /// <summary>The pulse, 0..1.</summary>
    public float Level { get; private set; }

    /// <summary>Whether there is anything to draw. Arcs outlast the pulse, but only for a player who sees them.</summary>
    public bool Shows(in DamageEdgeSettings s) => s.Enabled && (Level > 0f || (s.Crescent && _hits.Count > 0));

    public void Reset()
    {
        Level = 0f;
        _hits.Clear();
        _messageShown = _healthShown = 0f;
    }

    /// <summary>The server says someone did <paramref name="damage"/> from <paramref name="source"/>.</summary>
    public void AddHit(Vector3 viewer, Vector3 source, float damage)
    {
        if (!float.IsFinite(damage) || damage <= 0f) return;
        float missing = damage - Take(ref _healthShown, damage);
        Level = DamageEdgeMath.AddDamage(Level, missing);
        _messageShown = MathF.Min(_messageShown + missing, 200f);
        _messageAge = 0f;
        float dx = source.X - viewer.X, dy = source.Y - viewer.Y;
        if (dx * dx + dy * dy >= NoDirectionDistance * NoDirectionDistance)
            _hits.AddHit(source, damage, _clock);
    }

    /// <summary>Health went down to <paramref name="healthNow"/>. The slow loss of health above 100 is no wound.</summary>
    public void AddHealthLoss(float lost, float healthNow)
    {
        if (!float.IsFinite(lost) || lost <= 0f || (lost <= 3f && healthNow >= 100f)) return;
        float missing = lost - Take(ref _messageShown, lost);
        Level = DamageEdgeMath.AddDamage(Level, missing);
        _healthShown = MathF.Min(_healthShown + missing, 200f);
        _healthAge = 0f;
    }

    /// <summary>Lets time pass. The pulse follows the game's speed; pairing reports follows the network's.</summary>
    public void Advance(float realSeconds, float timeScale)
    {
        if (!(realSeconds > 0f)) return;
        if ((_messageAge += realSeconds) > PairSeconds) _messageShown = 0f;
        if ((_healthAge += realSeconds) > PairSeconds) _healthShown = 0f;
        float seconds = realSeconds * MathF.Max(0f, timeScale);
        _clock += seconds;
        Level = DamageEdgeMath.Decay(Level, seconds);
        _hits.Prune(_clock);
    }

    /// <summary>The frame to draw, with every arc turned to where its attacker is from the present view.</summary>
    public DamageEdgeFrame Sample(in DamageEdgeSettings s, Vector3 viewer, float viewerYawDeg)
    {
        bool chromatic = s.Style == DamageEdgeStyle.ChromaticPulse;
        float push = Level * s.Strength;
        Vector4 a = default, b = default, c = default;
        if (s.Crescent && _hits.Count > 0)
        {
            _hits.SampleArcs(viewer, viewerYawDeg, _clock, _arcs);
            if (_arcs.Count > MaxArcs) _arcs.Sort(static (x, y) => y.Alpha.CompareTo(x.Alpha));
            float opacity = MathF.Min(1f, s.Strength * 1.4f);
            if (_arcs.Count > 0) a = Hit(_arcs[0], opacity);
            if (_arcs.Count > 1) b = Hit(_arcs[1], opacity);
            if (_arcs.Count > 2) c = Hit(_arcs[2], opacity);
        }
        return new DamageEdgeFrame(
            s.ClearRadius,
            push * (chromatic ? DamageEdgeMath.ChromaticBlurPx : DamageEdgeMath.RadialBlurPx),
            // The split has a setting of its own, so strength only takes it away below the default.
            chromatic ? Level * s.Chromatic * DamageEdgeMath.MaxChromaPx * MathF.Min(1f, s.Strength / DamageEdgeSettings.DefaultStrength) : 0f,
            push * (chromatic ? DamageEdgeMath.ChromaticTint : DamageEdgeMath.RadialTint),
            a, b, c);
    }

    private static Vector4 Hit(in DamageIndicatorArc arc, float opacity)
    {
        float half = (20f + 10f * arc.Intensity) * (MathF.PI / 180f);
        return new Vector4(MathF.Sin(arc.AngleRad), -MathF.Cos(arc.AngleRad), arc.Alpha * opacity, MathF.Cos(half));
    }

    private static float Take(ref float pool, float wanted)
    {
        float taken = MathF.Min(pool, wanted);
        pool -= taken;
        return taken;
    }
}

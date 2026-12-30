using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Particles;
using NVec3 = System.Numerics.Vector3;
using PType = VortexArena.Game.Client.ProjectileCatalog.ProjectileType;

namespace VortexArena.Game.Client;

/// <summary>Installed by the native ClientWorld only. A single batch holds the glows, filaments,
/// pressure ridges and sparks. The projectile renderer supplies interpolated positions each frame.</summary>
public sealed partial class NativeWeaponFx : Node3D
{
    private enum Kind { Arc, Burst, Vortex, VortexHit, Crylink, Join, Link, Electro, Orb, Combo, Muzzle, Compression }
    private readonly record struct Shot(Kind Kind, Vector3 Start, Vector3 End, Color Tint,
        float Born, float Duration, ArcPath? Path, MuzzleHandle Muzzle);
    private readonly record struct Flight(PType Type, Vector3 Center, Vector3 Velocity, float Alpha);
    private readonly List<Shot> _shots = new(64);
    private readonly List<Flight> _flight = new(64);
    private static readonly Color Ice = new(.105f, .59f, 1);
    private static readonly Color Violet = new(.71f, .12f, 1);
    private static readonly Color Plasma = new(.018f, .56f, 1);
    private static readonly Color Rail = new(.035f, .88f, 1);
    private static readonly Color Red = new(1, .035f, .092f);
    private float _clock;
    private int _particlesCvarVer = int.MinValue;
    private bool _particlesDetails = true;

    /// <summary>The guns that flashes and Arc beams stay on.</summary>
    internal MuzzleAnchors? Muzzles { get; set; }

    // Consume the matching native events here so the stock flash does not obscure the new impact.
    internal bool Receive(string name, NVec3 from, NVec3 to, Color? tint, ArcPath? path, MuzzleHandle muzzle = default)
    {
        Kind kind;
        Color color;
        float duration;
        switch (name)
        {
            case "ARC_BEAM_LINE": case "arc_beam_line":
            case "ARC_BEAM_LINE_HEAL": case "arc_beam_line_heal":
            case "ARC_BEAM_LINE_BURST": case "arc_beam_line_burst":
                kind = name.EndsWith("burst", StringComparison.OrdinalIgnoreCase) ? Kind.Burst : Kind.Arc;
                color = name.EndsWith("heal", StringComparison.OrdinalIgnoreCase) ? new Color(.06f, 1, .16f) : Ice;
                duration = .095f;
                break;
            case "VORTEX_MUZZLEFLASH": case "nex_muzzleflash":
                kind = Kind.Muzzle; color = Rail; duration = .14f;
                break;
            case "ELECTRO_MUZZLEFLASH": case "electro_muzzleflash":
                kind = Kind.Muzzle; color = Plasma; duration = .13f;
                break;
            case "CRYLINK_MUZZLEFLASH": case "crylink_muzzleflash":
                kind = Kind.Muzzle; color = Violet; duration = .12f;
                break;
            case "VORTEX_BEAM": case "nex_beam":
                kind = Kind.Vortex; color = tint ?? Rail; duration = .32f;
                break;
            case "SHOCKWAVE_ATTACK": case "shockwave_attack":
                kind = Kind.Compression; color = Red; duration = .36f;
                break;
            case "VORTEX_IMPACT": case "nex_impact":
                kind = Kind.VortexHit; color = tint ?? Rail; duration = .24f;
                break;
            case "CRYLINK_IMPACT": case "CRYLINK_IMPACT2": case "crylink_impactbig": case "crylink_impact":
                kind = Kind.Crylink; color = Violet; duration = .21f;
                break;
            case "CRYLINK_JOINEXPLODE": case "crylink_joinexplode":
                kind = Kind.Join; color = new Color(.92f, .28f, 1); duration = .42f;
                break;
            case "crylink_linkexplode":
                kind = Kind.Link; color = new Color(1, .12f, .65f); duration = .22f;
                break;
            case "ELECTRO_IMPACT": case "electro_impact":
                kind = Kind.Electro; color = Plasma; duration = .23f;
                break;
            case "ELECTRO_BALLEXPLODE": case "electro_ballexplode":
                kind = Kind.Orb; color = Plasma; duration = .29f;
                break;
            case "ELECTRO_COMBO": case "electro_combo":
                kind = Kind.Combo; color = Plasma; duration = .43f;
                break;
            default: return false;
        }
        if (!float.IsFinite(from.LengthSquared() + to.LengthSquared())) return true;
        if (from == to && kind is Kind.Arc or Kind.Burst or Kind.Vortex or Kind.Compression) return true;
        var shot = new Shot(kind, Coords.ToGodot(from), Coords.ToGodot(to), color, _clock, duration, path, muzzle);
        if (path is not null)
        {
            // Refresh the existing channel even when several simulation ticks arrive together.
            // The server sends sections in order. A new first section retires all the
            // old ones immediately, even when this tick no longer crosses a portal.
            for (int i = _shots.Count - 1; i >= 0; i--)
                if (_shots[i].Path is { } old && old.Shooter == path.Shooter &&
                    old.Slot == path.Slot && old.Section >= path.Section)
                    _shots.RemoveAt(i);
        }
        if (_shots.Count == 96) _shots.RemoveAt(0);
        _shots.Add(shot);
        return true;
    }

    internal void Projectile(PType type, Vector3 center, NVec3 velocity, float alpha)
    {
        if (type is not (PType.Crylink or PType.CrylinkBouncing or PType.Electro or PType.ElectroBeam)
            || _flight.Count >= 96 || alpha <= 0) return;
        _flight.Add(new Flight(type, center, Coords.ToGodot(velocity), alpha));
    }

    // ClientWorld ticks this immediately after it interpolates the visible projectiles.
    internal void TickFrame(double delta)
    {
        if (_shots.Count == 0 && _flight.Count == 0 && _used == 0 && _caps == 0 && _lit == 0) return;
        using var scope = Prof.Sample("weapon.fx");
        _used = _caps = 0;
        var cvars = Menu.MenuState.Cvars;
        int ver = cvars.ChangeVersion;
        if (ver == 0 || ver != _particlesCvarVer)
        {
            _particlesCvarVer = ver;
            _particlesDetails = !cvars.Has(ParticleCvars.Particles) || cvars.GetFloat(ParticleCvars.Particles) != 0;
        }
        bool details = _particlesDetails;
        for (int i = _shots.Count - 1; i >= 0; i--)
        {
            Shot s = _shots[i];
            float age = _clock - s.Born;
            if (age >= s.Duration) { _shots.RemoveAt(i); continue; }
            if (!s.Muzzle.IsNone && Follow(ref s)) _shots[i] = s;
            float fade = 1 - age / s.Duration;
            switch (s.Kind)
            {
                case Kind.Arc: case Kind.Burst: Lightning(s, MathF.Min(1, fade * 2), details); break;
                case Kind.Vortex: Vortex(s, fade, details); break;
                case Kind.Compression: Compression(s, age); break;
                case Kind.Muzzle: Muzzle(s, fade, details); break;
                case Kind.Link: if (details) Link(s, fade); break;
                case Kind.Join: Join(s, fade, details); break;
                default: if (details) Impact(s, fade); break;
            }
        }
        if (details)
            foreach (Flight flight in _flight) DrawFlight(flight);
        _flight.Clear();
        Flush();
        UpdateLights();
        _clock += ClientRenderTime.ScaleDelta((float)delta);
    }

    // A flash and the near end of an Arc beam stay on the drawn muzzle. Everything else keeps its place, as do these
    // two once the gun is gone.
    private bool Follow(ref Shot s)
    {
        if (s.Kind is not (Kind.Muzzle or Kind.Arc or Kind.Burst) || s.Path is { Section: > 0 }
            || Muzzles is null || !Muzzles.TryGet(s.Muzzle, out MuzzlePose pose))
            return false;
        s = s with { Start = Coords.ToGodot(pose.Origin) };
        if (s.Kind == Kind.Muzzle) s = s with { End = Coords.ToGodot(pose.Forward) * s.End.Length() };
        return true;
    }

    private static Vector3 Side(Vector3 n) =>
        n.Cross(MathF.Abs(n.Y) < .94f ? Vector3.Up : Vector3.Right).Normalized();

    // Anchored, continuous noise. Short-lived side branches never enter the hit test.
    private void Lightning(in Shot s, float fade, bool details)
    {
        var points = s.Path?.Points;
        int segments = points?.Length - 1 ?? 1;
        float width = s.Kind == Kind.Burst ? 1.65f : 1;
        float phase = _clock * 28 + (s.Path?.Shooter ?? 0);
        Vector3 start = s.Start;
        // The path bends from the drawn muzzle onto the server's, over its own length.
        Vector3 shift = points is null ? default : start - Coords.ToGodot(points[0]);
        float distance = 0, nextLight = 108;
        Illuminate(s.Start, s.Tint, 192, 1.55f * fade);
        Illuminate(s.End.MoveToward(s.Start, 22), s.Tint, 250, 2.1f * fade);
        for (int i = 1; i <= segments; i++)
        {
            Vector3 end = points is null ? s.End : Coords.ToGodot(points[i]) + shift * (1 - (float)i / segments);
            Vector3 d = end - start;
            float length = d.Length();
            if (length < .01f) continue;
            Vector3 n = d / length, u = Side(n), v = n.Cross(u);
            if (distance + length >= nextLight)
            {
                Illuminate(start + n * (nextLight - distance), s.Tint, 242, 1.12f * fade);
                nextLight += 204;
            }
            Haze(start, end, 49 * width, s.Tint, .29f * fade);
            Line(start, end, 13 * width, s.Tint, 1.8f * fade);
            if (details)
            {
                int steps = Math.Clamp((int)(length / 4.8f), 2, 112);
                Vector3 prev = start, other = start, fine = start;
                for (int j = 1; j <= steps; j++)
                {
                    float t = (float)j / steps;
                    float x = distance + length * t;
                    float wave = x * .052f - phase;
                    float envelope = j == steps ? 0 : MathF.Sin(t * Mathf.Pi);
                    float curl = MathF.Sin(wave + MathF.Sin(x * .117f - phase * .5f));
                    float drift = MathF.Cos(.79f * wave + MathF.Cos(x * .14f + phase));
                    Vector3 wobble = u * curl + v * drift;
                    Vector3 noise = u * MathF.Sin(phase * .72f + x * .56f + 3 * drift)
                        + v * MathF.Cos(phase * .51f - x * .79f - 2 * curl);
                    Vector3 p = start + d * t;
                    Vector3 inner = p + (wobble * 2.4f + noise * 1.6f) * envelope;
                    Vector3 outer = p - (wobble * 10 + noise * 3.2f) * envelope;
                    Vector3 filament = p + (u * drift - v * curl - noise * .39f) * (16 * envelope);
                    Line(prev, inner, 7 * width, s.Tint, 1.38f * fade);
                    Line(other, outer, 4 * width, s.Tint, .98f * fade);
                    Haze(other, outer, 15 * width, s.Tint, .21f * fade);
                    Line(fine, filament, 3 * width, s.Tint, .64f * fade);
                    prev = inner;
                    other = outer;
                    fine = filament;
                }
                if (length > 18)
                {
                    Fork(start, d, u, v, i, phase, fade, s.Tint);
                    Fork(start, d, u, v, i + 53, phase, fade * .71f, s.Tint);
                }
            }
            start = end;
            distance += length;
        }
        Glow(s.Start, 85 * width, s.Tint, 1.3f * fade);
        Glow(s.Start, 26 * width, s.Tint, 1.7f * fade);
        Glow(s.End, 38 * width, s.Tint, 1.3f * fade);
        if (details)
        {
            Glow(s.End, 143 * width, s.Tint, 1.28f * fade);
            for (int i = 0; i < 12; i++)
            {
                float t = (_clock * 9 + i * .618f) % 1;
                Vector3 axis = new Vector3(MathF.Sin(i * 13), MathF.Cos(i * 2), MathF.Sin(i * 7)).Normalized();
                Line(s.End + axis * (t * 36), s.End + axis * (t * 47), 3, s.Tint, (1 - t) * fade);
            }
        }
    }

    // A fork holds its shape during one short flash. Independent birth times prevent
    // the entire beam popping at once. A seeded random walk gives each fork a different silhouette.
    private static float RandomSigned(ref uint state)
    {
        state = unchecked(state * 1664525u + 1013904223u);
        return (state >> 8) * (2f / 16777216f) - 1;
    }

    private void Fork(Vector3 start, Vector3 d, Vector3 u, Vector3 v, int index, float phase, float fade, Color tint)
    {
        float life = phase * .278f + index * .379f;
        uint seed = unchecked((uint)(int)life * 39271u + (uint)index * 503143u);
        float t = life - MathF.Floor(life);
        float intensity = fade * MathF.Min(1, t * 8) * (1 - t) * (1 - t);
        if (intensity < .04f) return;
        Vector3 prev = start + d * (.44f + .34f * RandomSigned(ref seed));
        float angle = RandomSigned(ref seed) * Mathf.Pi;
        Vector3 step = d.Normalized() * (3.7f + 2 * RandomSigned(ref seed))
            + (u * MathF.Cos(angle) + v * MathF.Sin(angle)) * (2.5f + RandomSigned(ref seed));
        for (int j = 0; j < 19; j++)
        {
            float taper = 1 - j / 19f;
            float x = RandomSigned(ref seed), y = RandomSigned(ref seed);
            Vector3 p = prev + step + (u * x + v * y) * 5.4f;
            Line(prev, p, 1.8f + 3.8f * taper, tint, 3 * intensity * taper);
            Haze(prev, p, 15, tint, .46f * intensity * taper);
            prev = p;
        }
    }

    private void Zigzag(Vector3 a, Vector3 b, Color color, float power, int steps, float phase)
    {
        if (power < .02f) return;
        Vector3 n = (b - a).Normalized(), u = Side(n), v = n.Cross(u), prev = a;
        for (int j = 1; j <= steps; j++)
        {
            float t = (float)j / steps;
            Vector3 p = a.Lerp(b, t) + (u * MathF.Sin(phase + 7.9f * j) + v * MathF.Cos(phase - 9.1f * j))
                * (MathF.Sin(t * Mathf.Pi) * 6);
            Line(prev, p, 6 - 4 * t, color, power * (1 - .76f * t));
            Haze(prev, p, 14 - 7 * t, color, power * .18f * (1 - t));
            prev = p;
        }
    }

    // Vortex: a white-hot instantaneous rail; two counterphase windings peel away and fade.
    private void Vortex(in Shot s, float fade, bool details)
    {
        Vector3 delta = s.End - s.Start;
        float length = delta.Length();
        if (length < .1f) return;
        Vector3 n = delta / length, u = Side(n), v = n.Cross(u);
        float charge = Math.Clamp(MathF.Max(s.Tint.R, MathF.Max(s.Tint.G, s.Tint.B)), .25f, 1);
        Line(s.Start, s.End, 12 + 8 * charge, s.Tint, 2.7f * fade * fade * charge);
        Haze(s.Start, s.End, 75, s.Tint, .43f * fade * fade);
        Glow(s.Start, 96, s.Tint, fade);
        Glow(s.End, 120, s.Tint, 1.4f * fade);
        Illuminate(s.End - n * 28, s.Tint, 264, 1.45f * fade * fade);
        for (int j = 0; j < 6 && 90 + j * 230 < length; j++)
            Illuminate(s.Start + n * (90 + j * 230), s.Tint, 210, 1.02f * fade * fade * charge);
        if (!details) return;
        int count = Math.Clamp((int)(length / 14), 6, 256);
        Vector3 last = s.Start, opposite = s.Start;
        for (int i = 1; i <= count; i++)
        {
            float t = (float)i / count;
            float angle = t * MathF.Min(length * .036f, 126) + fade * 5;
            Vector3 center = s.Start.Lerp(s.End, t);
            Vector3 offset = (u * MathF.Cos(angle) + v * MathF.Sin(angle))
                * ((6 + 23 * (1 - fade)) * MathF.Min(1, MathF.Min(t, 1 - t) * 16));
            Line(last, center + offset, 5, s.Tint, 1.24f * fade);
            Line(opposite, center - offset, 4, s.Tint, .93f * fade);
            if (i % 4 == 0)
            {
                Vector3 spark = center + offset * (1.4f + (1 - fade));
                Line(spark, spark + n * 10, 3, s.Tint, fade);
            }
            last = center + offset;
            opposite = center - offset;
        }
    }

    private void Muzzle(in Shot s, float fade, bool details)
    {
        // Muzzle events carry a velocity in End, unlike trails which carry a world point.
        Illuminate(s.Start, s.Tint, 172, 1.52f * fade);
        Glow(s.Start, 52, s.Tint, .86f * fade);
        if (!details || s.End.LengthSquared() < .01f) return;
        Vector3 n = s.End.Normalized(), u = Side(n), v = n.Cross(u);
        for (int i = 0; i < 12; i++)
        {
            float a = i * 2.4f;
            Vector3 dir = n + (u * MathF.Cos(a) + v * MathF.Sin(a)) * (.23f + .17f * MathF.Cos(i * 4));
            Vector3 tip = s.Start + dir * ((1 - fade * fade) * (40 + i * 3));
            Line(tip - dir * (12 * fade), tip, 3, s.Tint, .9f * fade);
        }
    }

    private void DrawFlight(in Flight f)
    {
        Vector3 n = f.Velocity.LengthSquared() > .01f ? f.Velocity.Normalized() : Vector3.Up;
        Vector3 u = Side(n), v = n.Cross(u), c = f.Center;
        float a = f.Alpha;
        if (f.Type is PType.Crylink or PType.CrylinkBouncing)
        {
            // Six spinning crystal facets around each pellet, closing to a needle at the tail.
            Illuminate(c, Violet, 151, .97f * a);
            Glow(c, 52, Violet, .68f * a);
            Glow(c, 20, Violet, 1.4f * a);
            Haze(c, c - n * 61, 22, Violet, .4f * a);
            Line(c, c - n * 46, 7, Violet, .85f * a);
            for (int j = 0; j < 6; j++)
            {
                float theta = j * Mathf.Tau / 6 + _clock * 11;
                Vector3 ridge = c + (u * MathF.Sin(theta) + v * MathF.Cos(theta)) * 6;
                Line(c + n * 10, ridge, 4, Violet, 1.4f * a);
                Line(ridge, c - n * 28, 3, Violet, .91f * a);
                if ((j & 1) == 0)
                {
                    Vector3 wake = c - n * 34 + (ridge - c) * 1.7f;
                    Line(ridge, wake, 3, Violet, .55f * a);
                    Line(wake, c - n * 64, 2, Violet, .42f * a);
                }
            }
            return;
        }
        bool orb = f.Type == PType.Electro;
        Illuminate(c, Plasma, orb ? 214 : 188, (orb ? 1.65f : 1.24f) * a);
        Glow(c, orb ? 102 : 72, Plasma, .95f * a);
        Glow(c, orb ? 45 : 30, Plasma, 1.35f * a);
        if (!orb) Line(c, c - n * 60, 10, Plasma, a);
        for (int j = 0; j < 3; j++)
        {
            float theta = j * Mathf.Tau / 3 + _clock * 9;
            Vector3 radial = u * MathF.Sin(theta) + v * MathF.Cos(theta);
            if (orb)
            {
                Ring(c, (n + radial).Normalized(), 14 + j, 4, Plasma, 1.1f * a, 24);
                Zigzag(c, c + radial * 17, Plasma, .85f * a, 5, theta);
            }
            else
                Zigzag(c + radial * 4, c - n * 41, Plasma, a, 8, theta);
        }
    }

    // The server confirms each participating pair before removing a chain. A short
    // fuchsia discharge connects those endpoints, with a flash at the detonating member.
    private void Link(in Shot s, float fade)
    {
        Glow(s.End, 43, s.Tint, .62f * fade);
        Illuminate(s.End, s.Tint, 180, 1.8f * fade * fade);
        float length = s.Start.DistanceTo(s.End);
        if (length < .01f || length > 320) return; // never draw a bridge across a map
        Zigzag(s.Start, s.End, s.Tint, 2 * fade, 9, _clock * 47 + length);
        Haze(s.Start, s.End, 26, s.Tint, .42f * fade);
        Vector3 n = (s.End - s.Start).Normalized();
        float r = 93 * (1 - fade * fade);
        Vector3 tip = s.End + n * r;
        Zigzag(s.End, tip, s.Tint, 1.6f * fade, 13, length - _clock * 17);
        Glow(tip, 24, s.Tint, fade);
        Ring(s.End, n, .69f * r, 4, s.Tint, fade);
    }

    // One central flash at the confirmed meeting point. Two opposed hexagonal
    // crowns fold out from the spikes, then break apart into crystal splinters.
    private void Join(in Shot s, float fade, bool details)
    {
        float t = 1 - fade, flash = fade * fade;
        Vector3 c = s.Start;
        Illuminate(c, s.Tint, 294, 1.81f * flash);
        Glow(c, 161, s.Tint, .74f * flash);
        Glow(c, 56, Colors.White, flash);
        if (!details) return;
        float r = 99 * (1 - flash);
        for (int j = 0; j < 6; j++)
        {
            float theta = j * Mathf.Tau / 6 + t * 2;
            Vector3 d = new(MathF.Cos(theta), 0, MathF.Sin(theta));
            Vector3 tip = c + d * r;
            Vector3 cross = Vector3.Up.Cross(d) * (r * .28f * fade);
            for (int k = -1; k <= 1; k += 2)
            {
                Vector3 point = c + Vector3.Up * (k * 1.08f * r);
                Vector3 elbow = tip + cross * k + Vector3.Up * (k * r * .26f);
                Line(point, elbow, 6, s.Tint, flash);
                Line(elbow, tip, 4, s.Tint, fade);
                Haze(point, elbow, 23, s.Tint, .3f * flash);
            }
        }
        Ring(c, Vector3.Up, r * 1.37f, 8, s.Tint, 1.6f * fade);
        Impact(s, fade);
    }

    private void Impact(in Shot s, float fade)
    {
        float power = fade * fade;
        float size = s.Kind switch { Kind.Combo => 157, Kind.Join => 106, Kind.Orb => 78, Kind.Crylink => 36, _ => 57 };
        Vector3 c = s.Start;
        Illuminate(c, s.Tint, size * 1.9f + 84, (s.Kind == Kind.Combo ? 1.94f : 1.06f) * power);
        if (s.Kind != Kind.Join)
        {
            Glow(c, size * 1.43f, s.Tint, .89f * power);
            Glow(c, size * .44f, s.Tint, 1.27f * fade);
        }
        if (s.Kind == Kind.VortexHit)
        {
            for (int i = 0; i < 3; i++)
                Ring(c, new Vector3(MathF.Cos(i * 2), .5f, MathF.Sin(i * 2)).Normalized(),
                    size * (1 - power), 4, s.Tint, power);
            return;
        }
        bool crystal = s.Kind is Kind.Crylink or Kind.Join;
        int rays = s.Kind is Kind.Combo or Kind.Join ? 22 : 10;
        for (int i = 0; i < rays; i++)
        {
            float y = (i + .5f) * 2 / rays - 1, radius = MathF.Sqrt(1 - y * y);
            Vector3 n = new(MathF.Cos(i * 2.4f) * radius, y, MathF.Sin(i * 2.4f) * radius);
            Vector3 p = c + n * (size * (1 - power));
            if (crystal)
            {
                Vector3 ridge = p - n * (size * .19f) + Side(n) * (4 * fade);
                Vector3 tail = p - n * (size * .36f);
                Line(p, ridge, 5, s.Tint, 1.6f * fade);
                Line(ridge, tail, 4, s.Tint, fade);
                Line(tail, p, 2, s.Tint, power);
            }
            else
            {
                Zigzag(c, p, s.Tint, 1.6f * fade, 9, _clock * 34 + i);
                if (s.Kind == Kind.Combo)
                    Zigzag(c.Lerp(p, .6f), p + Side(n) * 24, s.Tint, fade, 5, _clock * 27 - i);
            }
        }
        if (!crystal)
        {
            Ring(c, Vector3.Up, size * (1 - power), 6, s.Tint, power);
            if (s.Kind == Kind.Combo)
            {
                Vector3 apex = c + Vector3.Up * size * (1 - power);
                Glow(apex, 54, Plasma, .73f * fade);
                for (int j = 0; j < 5; j++)
                {
                    float angle = j * Mathf.Tau / 5 + _clock * 5;
                    Vector3 radial = new(MathF.Cos(angle), .4f, MathF.Sin(angle));
                    Vector3 p = c + radial * (size * .79f * (1 - power));
                    Zigzag(apex, p, new Color(.31f, .37f, 1), fade, 16, j * 2 - _clock * 28);
                }
                Ring(c, Vector3.Up, size * (1 - power) * .94f, 17, s.Tint, power);
                Ring(c, new Vector3(1, .32f, 0).Normalized(), size * (1 - power), 6, s.Tint, fade);
            }
        }
    }

    private void Ring(Vector3 center, Vector3 n, float radius, float width, Color tint, float intensity, int steps = 48)
    {
        Vector3 u = Side(n) * radius, v = n.Cross(u), prev = center + u;
        for (int j = 1; j <= steps; j++)
        {
            float angle = j * Mathf.Tau / steps;
            Vector3 next = center + u * MathF.Cos(angle) + v * MathF.Sin(angle);
            Line(prev, next, width, tint, intensity);
            prev = next;
        }
    }
}

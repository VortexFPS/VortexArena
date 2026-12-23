using System;
using Godot;

namespace VortexArena.Game.Client;

public sealed partial class NativeWeaponFx
{
    // Physical light on the map and models. Share nearby contributions from a spread or a
    // chain, then let the global dynamic-light settings arbitrate visibility and shadows.
    private readonly record struct Spill(Vector3 Center, Color Tint, float Radius, float Energy);
    private readonly Spill[] _spills = new Spill[16];
    private readonly OmniLight3D?[] _lights = new OmniLight3D?[16];
    private int _lit, _requested;

    private void Illuminate(Vector3 center, Color tint, float radius, float energy)
    {
        if (energy < .03f) return;
        int weakest = 0;
        for (int i = 0; i < _requested; i++)
        {
            Spill other = _spills[i];
            float mergeDistance = MathF.Min(radius, other.Radius) * .35f;
            if (other.Center.DistanceSquaredTo(center) < mergeDistance * mergeDistance)
            {
                if (other.Energy < energy) _spills[i] = new(center, tint, radius, energy);
                return;
            }
            if (other.Energy < _spills[weakest].Energy) weakest = i;
        }
        if (_requested < _spills.Length) _spills[_requested++] = new(center, tint, radius, energy);
        else if (energy > _spills[weakest].Energy) _spills[weakest] = new(center, tint, radius, energy);
    }

    private void UpdateLights()
    {
        for (int i = 0; i < _requested; i++)
        {
            if (_lights[i] is not { } light)
            {
                _lights[i] = light = new OmniLight3D { Visible = false, OmniAttenuation = 0f };
                AddChild(light);
                LightBudget.Register(light, LightBudget.Role.Dynamic);
            }
            Spill s = _spills[i];
            light.Position = s.Center;
            light.OmniRange = s.Radius;
            light.LightColor = DisplayFramebuffer.ForEngine(s.Tint);
            light.LightEnergy = s.Energy;
            LightBudget.SetOwnerVisible(light, true);
        }
        for (int i = _requested; i < _lit; i++) LightBudget.SetOwnerVisible(_lights[i], false);
        _lit = _requested;
        _requested = 0;
    }

    public override void _ExitTree()
    {
        foreach (var light in _lights) LightBudget.Unregister(light);
    }
}

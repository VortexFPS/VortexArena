using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;

namespace VortexArena.Net;

/// <summary>Mirror only solid server brushes into a remote client’s prediction and visibility trace world.</summary>
public sealed class RemoteBrushCollision(IEntityService entities,
    IReadOnlyDictionary<string, (Vector3 Mins, Vector3 Maxs)> models)
{
    private readonly Dictionary<int, Entity> _brushes = new();
    private readonly HashSet<int> _seen = new();
    private readonly List<int> _removed = new();

    public void Sync(IReadOnlyDictionary<int, NetEntityState> colliders)
    {
        _seen.Clear();
        if (colliders is Dictionary<int, NetEntityState> concrete)
        {
            foreach (var (id, state) in concrete)
                SyncOne(id, in state);
        }
        else
        {
            foreach (var (id, state) in colliders)
                SyncOne(id, in state);
        }

        _removed.Clear();
        foreach (var (id, brush) in _brushes)
        {
            if (_seen.Contains(id))
                continue;
            entities.Remove(brush);
            _removed.Add(id);
        }
        foreach (int id in _removed)
            _brushes.Remove(id);
    }

    private void SyncOne(int id, in NetEntityState state)
    {
        if (state.Kind != NetEntityKind.BrushCollider || (state.Flags & NetEntityFlags.NonSolidBrush) != 0
            || string.IsNullOrEmpty(state.Model) || state.Model[0] != '*'
            || !models.TryGetValue(state.Model, out var model))
            return;
        if (!float.IsFinite(state.Origin.LengthSquared()) || !float.IsFinite(state.Angles.LengthSquared()))
            return;

        _seen.Add(id);
        if (!_brushes.TryGetValue(id, out Entity? brush))
        {
            brush = entities.Spawn();
            brush.Solid = Solid.Bsp;
            _brushes.Add(id, brush);
        }

        if (brush.Model == state.Model && brush.Origin == state.Origin && brush.Angles == state.Angles)
            return;
        if (brush.Model != state.Model)
            entities.SetModel(brush, state.Model);

        brush.Angles = state.Angles;
        (brush.Mins, brush.Maxs) = MapMover.RotationBounds(model.Mins, model.Maxs, state.Angles, default);
        brush.Size = brush.Maxs - brush.Mins;
        entities.SetOrigin(brush, state.Origin);
    }
}

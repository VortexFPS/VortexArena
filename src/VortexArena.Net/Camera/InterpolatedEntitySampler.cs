// Camera core (T77) — IEntitySampler over the client's decoded, interpolated entity stream.
//
// Design note. The client's entity table (game/net/ClientNet) is a Godot-side class, so this adapter is split in
// two: the Godot-free mapping (NetEntityState → CameraEntity, interpolated sample → EntityPose, the raw-state
// fallback, the kind filter) lives here and is tested; the game implements the three-method
// IInterpolatedEntitySource over ClientNet (game/net/ClientNetEntitySource.cs). A replay host and a live
// connection feed the SAME ClientNet — a replay is a listen server whose entities come from the demo (spec §2) —
// so one adapter serves both, and a relay viewer (T80) is just another live connection.
//
// Sampling time. The sampler interpolates at the time it is ASKED for (the render clock the host passes in),
// not at the newest snapshot time. The old spectator follow sampled at LatestServerTime, a snapshot ahead of the
// models the renderer draws at _renderClock, so the camera visibly led its own subject.
using System.Collections.Generic;
using System.Numerics;

namespace VortexArena.Net.Camera;

/// <summary>[T77] The three reads the sampler needs from a client entity table.</summary>
public interface IInterpolatedEntitySource
{
    /// <summary>Clear and fill <paramref name="into"/> with every known entity id, ascending.</summary>
    void CopyIds(List<int> into);

    /// <summary>The newest decoded state of <paramref name="id"/>.</summary>
    bool TryGetState(int id, out NetEntityState state);

    /// <summary>The interpolated origin/angles of <paramref name="id"/> at <paramref name="time"/>; false when
    /// interpolation is off (cl_nolerp) or there is no sample — the sampler then falls back to the raw state.</summary>
    bool TrySampleInterpolated(int id, float time, out Vector3 origin, out Vector3 angles);

    /// <summary>The entity's true VIEW angles at <paramref name="time"/>, when the source has them (see
    /// <see cref="EntityPose.ViewAngles"/>). Most sources do not: return false.</summary>
    bool TryGetViewAngles(int id, float time, out Vector3 viewAngles);
}

/// <summary>[T77] <see cref="IEntitySampler"/> over an <see cref="IInterpolatedEntitySource"/>.</summary>
public sealed class InterpolatedEntitySampler : IEntitySampler
{
    private readonly IInterpolatedEntitySource _source;
    private readonly List<int> _ids = new();

    public InterpolatedEntitySampler(IInterpolatedEntitySource source) => _source = source;

    /// <summary>Map the wire's entity kind onto the camera's coarse kinds. Corpse copies (Body) and
    /// nameplate-only entries are not subjects — a camera that follows a nameplate follows nothing visible.</summary>
    public static CameraEntityKind MapKind(NetEntityKind kind) => kind switch
    {
        NetEntityKind.Player => CameraEntityKind.Player,
        NetEntityKind.Projectile => CameraEntityKind.Projectile,
        NetEntityKind.Item => CameraEntityKind.Item,
        _ => CameraEntityKind.Other,
    };

    public void GetEntities(List<CameraEntity> into)
    {
        into.Clear();
        _source.CopyIds(_ids);
        for (int i = 0; i < _ids.Count; i++)
        {
            int id = _ids[i];
            if (!_source.TryGetState(id, out NetEntityState s) || s.Kind == NetEntityKind.None)
                continue;
            into.Add(new CameraEntity(id, MapKind(s.Kind), s.Colormap,
                (s.Flags & NetEntityFlags.Dead) != 0));
        }
    }

    public bool TrySample(int id, double time, out EntityPose pose)
    {
        if (!_source.TryGetState(id, out NetEntityState s))
        {
            pose = default;
            return false;
        }
        float t = (float)time;
        Vector3 origin, angles;
        if (!_source.TrySampleInterpolated(id, t, out origin, out angles))
        {
            origin = s.Origin;
            angles = s.Angles;
        }
        Vector3? view = _source.TryGetViewAngles(id, t, out Vector3 va) ? va : null;
        pose = new EntityPose(origin, angles, view);
        return true;
    }

    /// <summary>The ids of every listed entity of <paramref name="kind"/>, ascending (the follow-cycle list).</summary>
    public static void CollectIds(IEntitySampler sampler, CameraEntityKind kind, List<CameraEntity> scratch,
        List<int> into)
    {
        into.Clear();
        sampler.GetEntities(scratch);
        for (int i = 0; i < scratch.Count; i++)
            if (scratch[i].Kind == kind)
                into.Add(scratch[i].Id);
    }
}

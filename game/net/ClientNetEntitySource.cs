using System.Collections.Generic;
using VortexArena.Net;
using VortexArena.Net.Camera;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Net;

/// <summary>
/// [T77] The camera core's view of the client entity table: <see cref="IInterpolatedEntitySource"/> over a
/// <see cref="ClientNet"/>, wrapped by <see cref="InterpolatedEntitySampler"/> into the
/// <see cref="IEntitySampler"/> every camera director reads. The client is resolved through a provider on every
/// call because NetGame replaces its ClientNet on reconnect.
///
/// <para>A replay host and a live connection both land here unchanged: a replay is a listen server whose entities
/// come from the demo (demo-replay spec §2), so its recorded players arrive through the same snapshots, the same
/// interpolation and the same <see cref="ClientNet.SampleRemote"/> the renderer draws with.</para>
///
/// <para>View angles: only the server's current spectatee is reported as having true view angles. That is the
/// entity the live first-person follow already treats that way (NetGame.UpdateCamera slaves the view to its
/// sampled angles, QC SpectateCopy); for everyone else the networked angles are the body's. Demo format v3's
/// per-player view angles (spec §15) will widen this.</para>
/// </summary>
public sealed class ClientNetEntitySource : IInterpolatedEntitySource
{
    private readonly System.Func<ClientNet?> _client;

    public ClientNetEntitySource(System.Func<ClientNet?> client) => _client = client;

    /// <summary>The time <see cref="ClientEntityView"/> draws remote models at — the one property both read.</summary>
    public float RenderTime => _client()?.RemoteRenderTime ?? 0f;

    public void CopyIds(List<int> into)
    {
        if (_client() is { } c)
            c.CopyRemoteIds(into);
        else
            into.Clear();
    }

    public bool TryGetState(int id, out NetEntityState state)
    {
        if (_client() is { } c)
            return c.TryGetRemoteState(id, out state);
        state = default;
        return false;
    }

    public bool TrySampleInterpolated(int id, float time, out NVec3 origin, out NVec3 angles)
    {
        if (_client() is { } c)
            return c.SampleRemote(id, time, out origin, out angles);
        origin = angles = default;
        return false;
    }

    public bool TryGetViewAngles(int id, float time, out NVec3 viewAngles)
    {
        viewAngles = default;
        if (_client() is not { } c || id == 0 || id != c.SpectatingNetId)
            return false;
        if (c.SampleRemote(id, time, out _, out viewAngles))
            return true;
        if (c.TryGetRemoteState(id, out NetEntityState s))
        {
            viewAngles = s.Angles;
            return true;
        }
        return false;
    }
}

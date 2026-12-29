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
/// <para>View angles: a replay of a format-v3 demo knows every recorded player's true view angles (spec §15 v3 item
/// 2), and <see cref="RecordedViewAngles"/> answers first. Otherwise only the server's current spectatee is reported
/// as having them: the entity the live first-person follow already treats that way (NetGame.UpdateCamera slaves the
/// view to its sampled angles, QC SpectateCopy); for everyone else the networked angles are the body's.</para>
/// </summary>
public sealed class ClientNetEntitySource : IInterpolatedEntitySource
{
    private readonly System.Func<ClientNet?> _client;

    public ClientNetEntitySource(System.Func<ClientNet?> client) => _client = client;

    /// <summary>[T78] The demo's recorded view angles of an entity at a time on the render clock (the replay world's
    /// snapshot clock, the one <see cref="TrySampleInterpolated"/> reads), when this client watches a replay its own
    /// process hosts (NetGame.TryGetReplayViewAngles); null for a live connection. Taking the time keeps the aim on
    /// the same instant as the drawn body instead of the playhead, which runs a snapshot ahead of it.</summary>
    public TryViewAngles? RecordedViewAngles { get; init; }

    public delegate bool TryViewAngles(int id, float time, out NVec3 viewAngles);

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
        if (id != 0 && RecordedViewAngles is { } recorded && recorded(id, time, out viewAngles))
            return true;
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

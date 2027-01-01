using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Gameplay.Waypoints;

namespace VortexArena.Net;

/// <summary>
/// Places waypoint markers at the same moment as the players and flags they mark. Those are drawn between the
/// last snapshots, a little behind the newest one. A marker drawn at its newest position runs ahead of its
/// carrier and moves in server ticks. Everything but the position comes from the newest list.
/// </summary>
public sealed class WaypointInterpolator
{
    /// <summary>The fastest a marker without an id may move and still be taken for the same one, in units per second.</summary>
    private const float MatchSpeed = 4000f;

    /// <summary>Distance a marker without an id may always move between two lists.</summary>
    private const float MatchSlack = 64f;

    private sealed class Track
    {
        public WaypointNet Newest;
        public readonly InterpolationBuffer Path = new();
        public bool Claimed;
    }

    private List<Track> _tracks = new();
    private List<Track> _previous = new();
    private readonly List<WaypointNet> _sampled = new();
    private float _time;
    private float _sampledAt;
    private bool _sampledValid;

    /// <summary>Forget every marker, for a new session.</summary>
    public void Clear()
    {
        _tracks.Clear();
        _time = 0f;
        _sampledValid = false;
    }

    /// <summary>
    /// Take the newest full list. A marker missing from it is gone at once.
    /// </summary>
    /// <param name="list">Every marker this client may see.</param>
    /// <param name="sentTime">The server time the list carries. A recorded list carries none that is of use
    /// (<see cref="Demo.DemoLiveState.WaypointsRecordTime"/>), which shows in how far it is from the snapshots.</param>
    /// <param name="snapshotTime">The server time of the newest snapshot.</param>
    public void Note(IReadOnlyList<WaypointNet> list, float sentTime, float snapshotTime)
    {
        float time = Math.Abs(sentTime - snapshotTime) < InterpolationBuffer.MaxInterval ? sentTime : snapshotTime;
        if (time < _time - InterpolationBuffer.MaxInterval)
            Clear(); // another match
        time = Math.Max(time, _time);
        (_tracks, _previous) = (_previous, _tracks);
        _tracks.Clear();
        foreach (Track track in _previous)
            track.Claimed = false;

        // The clock stands still in a pause while lists keep coming. Noting the same place again would cut the
        // marker's path short there.
        bool advanced = time > _time;
        float reach = MatchSlack + MatchSpeed * Math.Min(time - _time, InterpolationBuffer.MaxInterval);
        for (int i = 0; i < list.Count; i++)
        {
            WaypointNet marker = list[i];
            Track? track = Find(marker, reach);
            bool moved = track is null || track.Newest.Origin != marker.Origin;
            track ??= new Track();
            track.Claimed = true;
            track.Newest = marker;
            if (advanced || moved)
                track.Path.Note(new Snapshot { Time = time, Origin = marker.Origin }, teleported: false, _time);
            _tracks.Add(track);
        }
        _previous.Clear();
        _time = time;
        _sampledValid = false;
    }

    /// <summary>The markers as they stood at <paramref name="renderTime"/>, in the order the server sent them. The
    /// list is reused by the next call.</summary>
    public IReadOnlyList<WaypointNet> Sample(float renderTime)
    {
        if (_sampledValid && _sampledAt == renderTime)
            return _sampled;
        _sampled.Clear();
        foreach (Track track in _tracks)
            _sampled.Add(track.Newest with { Origin = track.Path.Sample(renderTime).Origin });
        _sampledAt = renderTime;
        _sampledValid = true;
        return _sampled;
    }

    // Player pings and carried flags have an id. The markers a game type lists anew each tick have none, so the
    // nearest one of the same kind is the same marker.
    private Track? Find(in WaypointNet marker, float reach)
    {
        Track? best = null;
        float bestDistance = reach * reach;
        foreach (Track track in _previous)
        {
            if (track.Claimed || track.Newest.Id != marker.Id)
                continue;
            if (marker.Id != 0)
                return track;
            if (track.Newest.Team != marker.Team || track.Newest.SpriteName != marker.SpriteName)
                continue;
            float distance = Vector3.DistanceSquared(track.Newest.Origin, marker.Origin);
            if (distance <= bestDistance)
            {
                best = track;
                bestDistance = distance;
            }
        }
        return best;
    }
}

using System;
using System.Collections.Generic;

namespace VortexArena.Net.Demo;

/// <summary>
/// [T78] The loop-sound index (spec §5 trailer, §7): which looping sounds are active at any recorded instant, so a
/// seek can rebuild them instead of leaving the viewer silent until the next recorded keepalive.
///
/// The model is the viewer's own (ClientWorld's looping sources): a loop is keyed by (emitter net id, channel), a
/// loop record on a key starts it or refreshes it (same sample), a different sample replaces it, a stop record ends
/// it, and a loop not refreshed for <see cref="KeepaliveLapseSeconds"/> ends by itself. A live server re-emits an
/// active loop every tick, which is also why a crash-truncated or v2 demo (no index) can still answer: everything
/// active at T was re-emitted in <c>(T − lapse, T]</c>, so <see cref="Fold"/> over that window gives the same set.
///
/// Building (<see cref="Observe"/> / <see cref="Close"/>) runs on the recorder; queries run on playback. Godot-free.
/// </summary>
public sealed class DemoLoopIndex
{
    /// <summary>Mirror of <c>ClientWorld.LoopKeepaliveTimeout</c>: a loop the server stops re-emitting is silent on
    /// the viewer after this long, so the index ends its interval there too.</summary>
    public const float KeepaliveLapseSeconds = 0.5f;

    private readonly List<DemoLoopInterval> _intervals = new();
    private readonly Dictionary<(int, int), Open> _open = new();
    private readonly List<(int, int)> _keyScratch = new();
    private bool _sorted = true;

    private struct Open
    {
        public string Sample;
        public float Volume, Attenuation, Start, LastSeen;
        public System.Numerics.Vector3 Origin;
    }

    public DemoLoopIndex() { }

    /// <summary>An index over finished intervals (the reader's trailer section).</summary>
    public DemoLoopIndex(IEnumerable<DemoLoopInterval> intervals)
    {
        _intervals.AddRange(intervals);
        _sorted = false;
    }

    /// <summary>Finished intervals, ascending by start (open ones are added at <see cref="Close"/>).</summary>
    public IReadOnlyList<DemoLoopInterval> Intervals
    {
        get
        {
            EnsureSorted();
            return _intervals;
        }
    }

    /// <summary>Feed one decoded sound record stamped at <paramref name="time"/>. One-shots are ignored.</summary>
    public void Observe(float time, in SoundWire s)
    {
        var key = (s.SourceNetId, s.Channel);
        if (s.Stop)
        {
            if (_open.Remove(key, out Open o))
                Finish(key, o, time);
            return;
        }
        if (!s.Loop || string.IsNullOrEmpty(s.Sample))
            return;
        if (_open.TryGetValue(key, out Open cur))
        {
            if (cur.Sample == s.Sample && time - cur.LastSeen <= KeepaliveLapseSeconds)
            {
                cur.LastSeen = time;
                cur.Volume = s.Volume;
                cur.Attenuation = s.Attenuation;
                _open[key] = cur;
                return;
            }
            // Replaced by a different sample, or it lapsed before this re-start: close the old one.
            Finish(key, cur, cur.Sample == s.Sample ? cur.LastSeen + KeepaliveLapseSeconds : time);
        }
        _open[key] = new Open
        {
            Sample = s.Sample, Volume = s.Volume, Attenuation = s.Attenuation, Start = time, LastSeen = time,
            Origin = s.Origin,
        };
    }

    /// <summary>End every open loop whose keepalive lapsed before <paramref name="now"/> (the recorder calls this
    /// once per tick so the open set stays small).</summary>
    public void Expire(float now)
    {
        if (_open.Count == 0)
            return;
        _keyScratch.Clear();
        foreach (KeyValuePair<(int, int), Open> kv in _open)
            if (now - kv.Value.LastSeen > KeepaliveLapseSeconds)
                _keyScratch.Add(kv.Key);
        foreach ((int, int) key in _keyScratch)
        {
            Open o = _open[key];
            _open.Remove(key);
            Finish(key, o, o.LastSeen + KeepaliveLapseSeconds);
        }
    }

    /// <summary>End the recording: every loop still open ends at its last keepalive plus the lapse (what a viewer
    /// would hear if the stream stopped there).</summary>
    public void Close()
    {
        foreach (KeyValuePair<(int, int), Open> kv in _open)
            Finish(kv.Key, kv.Value, kv.Value.LastSeen + KeepaliveLapseSeconds);
        _open.Clear();
    }

    private void Finish((int, int) key, in Open o, float end)
    {
        if (end <= o.Start)
            end = o.Start + 1e-4f;
        _intervals.Add(new DemoLoopInterval(key.Item1, key.Item2, o.Sample, o.Volume, o.Attenuation, o.Origin,
            o.Start, end));
        _sorted = false;
    }

    private void EnsureSorted()
    {
        if (_sorted)
            return;
        _intervals.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        _sorted = true;
    }

    /// <summary>
    /// The loops active at recorded time <paramref name="time"/> into <paramref name="into"/> (cleared first), one
    /// per (source, channel) key — the latest-started if intervals overlap on a key. Intervals are few (one per Arc
    /// burst or vehicle ride), so this is a linear pass over the starts ≤ T.
    /// </summary>
    public void ActiveAt(double time, List<DemoLoopInterval> into)
    {
        into.Clear();
        EnsureSorted();
        for (int i = 0; i < _intervals.Count; i++)
        {
            DemoLoopInterval iv = _intervals[i];
            if (iv.Start > time + 1e-4)
                break;
            if (time >= iv.End)
                continue;
            int at = into.FindIndex(x => x.SourceNetId == iv.SourceNetId && x.Channel == iv.Channel);
            if (at >= 0)
                into[at] = iv;
            else
                into.Add(iv);
        }
    }

    /// <summary>
    /// The fallback for a demo with no index (v2, or a crash-truncated v3): fold the sound records of the window
    /// <c>(T − lapse, T]</c>, oldest first, into the active set at T. Exact under the keepalive contract (a live
    /// server re-emits an active loop every tick); a loop whose only record is older than the lapse had already
    /// auto-stopped on the viewer.
    /// </summary>
    public static void Fold(IEnumerable<(float Time, SoundWire Record)> window, double time, List<DemoLoopInterval> into)
    {
        into.Clear();
        var index = new DemoLoopIndex();
        foreach ((float t, SoundWire rec) in window)
            index.Observe(t, rec);
        index.Close();
        index.ActiveAt(time, into);
    }
}

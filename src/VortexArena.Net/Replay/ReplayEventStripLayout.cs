using System;
using System.Collections.Generic;

namespace VortexArena.Net.Replay;

/// <summary>One icon of the event strip: where it sits, and which events it stands for (one, or a merged run).</summary>
public struct ReplayEventIcon
{
    /// <summary>Centre of the icon, in strip pixels: exactly its first event's x, so its line drops straight down (owner,
    /// 2026-12-21: no slanted lines). Near an end it may overhang the strip by half an icon.</summary>
    public float X;
    /// <summary>0 = the lane nearest the slider.</summary>
    public int Lane;
    /// <summary>Index (into the laid-out list) of the first event this icon stands for.</summary>
    public int First;
    /// <summary>Events this icon stands for; more than one when the lanes were full and neighbours merged. They need
    /// not be consecutive in the list: <see cref="ReplayEventStripLayout.IconOf"/> says which icon each event went to.</summary>
    public int Count;
    /// <summary>Exact x of the first and last event it stands for (a merged icon brackets this span on the bar).</summary>
    public float MinX, MaxX;
}

/// <summary>
/// Places the replay bar's event icons above the slider (owner decision 2026-12-21: icons above the seek bar with a line
/// down to their moment, to keep the bar uncluttered). Icons sit on up to <see cref="Lanes"/> rows; an icon that would
/// overlap goes up a lane, and when every lane is taken at that spot it merges into the nearest icon, which then shows
/// a count. Each icon keeps the exact x of its events so its leader line points at the instant, wherever the icon sits.
///
/// <para>Pure and allocation-free once warmed (the lists are reused), so the strip can lay out again on every
/// perspective change and a resize without garbage: the perf test lays out 10 000 events.</para>
/// </summary>
public sealed class ReplayEventStripLayout
{
    private readonly List<ReplayEventIcon> _icons = new();
    private float[] _laneEnd = new float[4];
    private int[] _laneLast = new int[4];
    private int[] _owner = new int[64];

    /// <summary>Rows of icons (2 or 3 reads well; clamped to [1, 4]).</summary>
    public int Lanes { get; set; } = 3;

    /// <summary>Icon size in pixels (square), and the gap kept between two icons on a lane.</summary>
    public float IconSize { get; set; } = 16f;
    public float Gap { get; set; } = 2f;

    public IReadOnlyList<ReplayEventIcon> Icons => _icons;

    /// <summary>The icon event <paramref name="index"/> (of the last <see cref="Layout"/>) is drawn as.</summary>
    public int IconOf(int index) => _owner[index];

    /// <summary>
    /// Lay out events at pixel positions <paramref name="xs"/> (ascending; one per visible event, in the order the
    /// caller will look them up by <see cref="ReplayEventIcon.First"/>) on a strip <paramref name="width"/> wide.
    /// </summary>
    public void Layout(IReadOnlyList<float> xs, float width)
    {
        ArgumentNullException.ThrowIfNull(xs);
        _icons.Clear();
        int lanes = Math.Clamp(Lanes, 1, 4);
        float size = Math.Max(1f, IconSize), step = size + Math.Max(0f, Gap);
        for (int l = 0; l < lanes; l++)
        {
            _laneEnd[l] = float.NegativeInfinity;
            _laneLast[l] = -1;
        }
        if (_owner.Length < xs.Count)
            Array.Resize(ref _owner, Math.Max(xs.Count, _owner.Length * 2));
        for (int i = 0; i < xs.Count; i++)
        {
            float x = xs[i];
            float centre = x; // never moved off its instant: a moved icon needs a slanted line
            int lane = -1;
            for (int l = 0; l < lanes; l++)
            {
                if (centre - _laneEnd[l] >= step)
                {
                    lane = l;
                    break;
                }
            }
            if (lane < 0)
            {
                // Every lane is taken here: join the lane whose last icon is nearest (it is the one this event
                // overlaps least), and grow that icon's run.
                int best = 0;
                for (int l = 1; l < lanes; l++)
                    if (_laneEnd[l] < _laneEnd[best])
                        best = l;
                int at = _laneLast[best];
                ReplayEventIcon icon = _icons[at];
                icon.Count++;
                icon.MaxX = Math.Max(icon.MaxX, x);
                icon.MinX = Math.Min(icon.MinX, x);
                _icons[at] = icon;
                _owner[i] = at;
                continue;
            }
            _icons.Add(new ReplayEventIcon { X = centre, Lane = lane, First = i, Count = 1, MinX = x, MaxX = x });
            _laneEnd[lane] = centre;
            _laneLast[lane] = _icons.Count - 1;
            _owner[i] = _icons.Count - 1;
        }
    }

    /// <summary>The icon on <paramref name="lane"/> (0 = nearest the slider) under strip x <paramref name="x"/>, or -1.</summary>
    public int HitTest(float x, int lane)
    {
        float half = Math.Max(1f, IconSize) * 0.5f;
        for (int i = 0; i < _icons.Count; i++)
            if (_icons[i].Lane == lane && Math.Abs(_icons[i].X - x) <= half)
                return i;
        return -1;
    }
}

namespace VortexArena.Legacy.Replay;

/// <summary>[T65 x T81] What a presentation does with one level a restarted recording begins (<see cref="LegacyRestartWorldKeeper"/>).</summary>
public enum LegacyRestartLevel
{
    /// <summary>Load the level as usual (tear down what is shown, build this map).</summary>
    Load,
    /// <summary>The restart reached the level being shown: keep the map and what was built for it.</summary>
    Keep,
    /// <summary>A level the restart only reads through on its way to the shown one: touch nothing that is shown.</summary>
    PassThrough,
}

/// <summary>
/// [T65 x T81] Which levels a restarted <c>.dem</c> playback (a backward seek, a video capture's seek) loads, Godot-free.
/// <para>
/// A restart reads the recording from its first message, so a recording that changes level begins every earlier
/// level again on its way to the target. Loading each of them tore down the map being shown and built maps that the
/// next serverinfo threw away; worse for a capture, the level the clip is in then loaded AFTER the seek, on frames
/// that depend on the disk and the driver, so the clip began on unsettled models (video-capture.md §15). Armed with
/// the level the seek lands in (<see cref="Arm"/>), the keeper lets the levels before it pass through without
/// touching the shown world, keeps the world when the target level names the shown map, and loads otherwise.
/// </para>
/// <para>
/// What a passed-through level gives up: its program runs (to the next serverinfo, which replaces it) with the shown
/// map's collision for its traces and bounds. Nothing of that program survives the next level's program start except
/// what it wrote to cvars, and the per-frame random numbers are seeded from the recording's position, so two restarts
/// to one target still land on one state.
/// </para>
/// </summary>
public sealed class LegacyRestartWorldKeeper
{
    private string? _shown;
    private int _target;
    private int _level;

    /// <summary>True while a restart is under way and a level may still be kept or passed through.</summary>
    public bool Armed { get; private set; }

    /// <summary>True when a level was passed through since <see cref="Arm"/>: if the restart ends without keeping,
    /// the level it stopped in was never loaded (<see cref="Disarm"/>).</summary>
    public bool PassedThrough { get; private set; }

    /// <summary>A restart begins while <paramref name="shownMap"/> is shown; the seek lands in level
    /// <paramref name="targetLevel"/> (0 = the recording's first). Null or empty map: nothing to keep.</summary>
    public void Arm(string? shownMap, int targetLevel)
    {
        Armed = !string.IsNullOrEmpty(shownMap);
        _shown = shownMap;
        _target = Math.Max(0, targetLevel);
        _level = 0;
        PassedThrough = false;
    }

    /// <summary>
    /// The restart begins a level naming <paramref name="map"/>. <paramref name="worldUsable"/>: the shown world is
    /// there and fit to keep (built, no load error, not waiting for downloads); otherwise every level loads.
    /// </summary>
    public LegacyRestartLevel OnLevel(string map, bool worldUsable)
    {
        if (!Armed)
            return LegacyRestartLevel.Load;
        int level = _level++;
        if (!worldUsable)
        {
            Armed = false;
            return LegacyRestartLevel.Load;
        }
        if (level < _target)
        {
            PassedThrough = true;
            return LegacyRestartLevel.PassThrough;
        }
        Armed = false;
        return string.Equals(map, _shown, StringComparison.Ordinal) ? LegacyRestartLevel.Keep : LegacyRestartLevel.Load;
    }

    /// <summary>The restart's seek is over. True when the level it stopped in was passed through and never loaded
    /// (the recording ended or was indexed with fewer levels than it holds): the caller loads it now.</summary>
    public bool Disarm()
    {
        bool load = Armed && PassedThrough;
        Armed = false;
        PassedThrough = false;
        return load;
    }
}

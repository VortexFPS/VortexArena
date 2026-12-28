using System;
using System.Collections.Generic;

namespace VortexArena.Common.Menu;

public enum StagePhase { Absent, Live, Paused, Released }

/// <summary>Who wants what of the menu's scene.</summary>
public enum StageEvent
{
    /// <summary>A menu page with the scene behind it is on screen.</summary>
    Shown,
    /// <summary>The menu covers it with something of its own: the Player Forge, or another menu look.</summary>
    Covered,
    /// <summary>A match, a recording or the map editor has the screen.</summary>
    Away,
    /// <summary>The game quits.</summary>
    Shutdown,
}

public enum StageAction { None, Create, Resume, Pause, Release }

/// <summary>
/// Whether the menu's 3D scene is kept, paused or given up. It is one scene for the whole session: built once at startup,
/// paused while something else has the screen, and only freed when the player wants the memory back in matches
/// (<c>menu_stage_keep_warm 0</c>) or the game quits.
/// </summary>
public sealed class StageCachePolicy
{
    public const string KeepWarmCvar = "menu_stage_keep_warm";

    public StagePhase Phase { get; private set; } = StagePhase.Absent;

    /// <summary>What to do now. The answer is taken as done.</summary>
    public StageAction On(StageEvent e, bool keepWarm)
    {
        StageAction action = Decide(Phase, e, keepWarm);
        Phase = action switch
        {
            StageAction.Create or StageAction.Resume => StagePhase.Live,
            StageAction.Pause => StagePhase.Paused,
            StageAction.Release => StagePhase.Released,
            _ => Phase,
        };
        return action;
    }

    /// <summary>The scene went away by itself, for example with the window it was in.</summary>
    public void Lost() => Phase = StagePhase.Absent;

    public static StageAction Decide(StagePhase phase, StageEvent e, bool keepWarm)
    {
        bool exists = phase is StagePhase.Live or StagePhase.Paused;
        return e switch
        {
            StageEvent.Shown => phase switch
            {
                StagePhase.Live => StageAction.None,
                StagePhase.Paused => StageAction.Resume,
                _ => StageAction.Create,
            },
            StageEvent.Covered => phase == StagePhase.Live ? StageAction.Pause : StageAction.None,
            StageEvent.Away when keepWarm => phase == StagePhase.Live ? StageAction.Pause : StageAction.None,
            _ => exists ? StageAction.Release : StageAction.None,
        };
    }

    /// <summary>Maximum number of emptied private hero <see cref="AssetLoader"/> instances kept warm for reuse.
    /// At most one hero loads at a time, so keeping a small pool avoids re-parsing shader scripts on rapid Profile
    /// clicks without hoarding unbounded loaders across bursts.</summary>
    public const int MaxPooledHeroLoaders = 2;

    /// <summary>Whether an emptied hero loader should be kept in the reuse pool rather than discarded.</summary>
    public static bool ShouldKeepPooledLoader(int currentPooledCount) => currentPooledCount < MaxPooledHeroLoaders;

    /// <summary>Whether the scene opens on a saved picture. Only when pictures are what the player asked for: a live scene
    /// is not hidden behind one while it is made.</summary>
    public static bool StartsWithPicture(int quality) => quality <= 0;

    /// <summary>Whether to begin loading the scene while the game is still starting.</summary>
    public static bool PreparesAtBoot(int quality, bool menuIsFirst, bool canDraw) => quality > 0 && menuIsFirst && canDraw;
}

/// <summary>Keeps the last few things used. What falls out is handed to <paramref name="onEvict"/>. Not for several threads.</summary>
public sealed class LruCache<TKey, TValue>(int capacity, Action<TKey, TValue>? onEvict = null) where TKey : notnull
{
    private readonly int _capacity = System.Math.Max(1, capacity);
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _nodes = new();
    private readonly LinkedList<(TKey Key, TValue Value)> _order = new();   // the last used first

    public int Count => _nodes.Count;

    public IEnumerable<TValue> Values { get { foreach (var (_, value) in _order) yield return value; } }

    /// <summary>Find something without counting it as used.</summary>
    public bool Contains(TKey key) => _nodes.ContainsKey(key);

    public bool TryGet(TKey key, out TValue value)
    {
        if (!_nodes.TryGetValue(key, out var node)) { value = default!; return false; }
        _order.Remove(node);
        _order.AddFirst(node);
        value = node.Value.Value;
        return true;
    }

    public void Put(TKey key, TValue value)
    {
        if (_nodes.Remove(key, out var old))
        {
            _order.Remove(old);
            if (!EqualityComparer<TValue>.Default.Equals(old.Value.Value, value)) onEvict?.Invoke(key, old.Value.Value);
        }
        _nodes[key] = _order.AddFirst((key, value));
        while (_nodes.Count > _capacity)
        {
            var last = _order.Last!.Value;
            _order.RemoveLast();
            _nodes.Remove(last.Key);
            onEvict?.Invoke(last.Key, last.Value);
        }
    }

    /// <summary>Evicts least-recently-used entries until at most <paramref name="maxCount"/> remain.</summary>
    public int TrimTo(int maxCount)
    {
        int target = System.Math.Max(0, maxCount);
        int evicted = 0;
        while (_nodes.Count > target)
        {
            var last = _order.Last!.Value;
            _order.RemoveLast();
            _nodes.Remove(last.Key);
            onEvict?.Invoke(last.Key, last.Value);
            evicted++;
        }
        return evicted;
    }

    /// <summary>Evicts every cached entry except <paramref name="keepKey"/> (if present), in LRU-first order.</summary>
    public int TrimKeeping(TKey keepKey)
    {
        if (_nodes.Count == 0)
            return 0;
        if (!_nodes.TryGetValue(keepKey, out var kept))
        {
            int count = _nodes.Count;
            Clear();
            return count;
        }
        var evicted = new List<(TKey Key, TValue Value)>(_nodes.Count - 1);
        for (var node = _order.Last; node is not null;)
        {
            var prev = node.Previous;
            if (!ReferenceEquals(node, kept))
            {
                _order.Remove(node);
                _nodes.Remove(node.Value.Key);
                evicted.Add(node.Value);
            }
            node = prev;
        }
        if (onEvict is not null)
            foreach (var (key, value) in evicted)
                onEvict(key, value);
        return evicted.Count;
    }

    public void Clear()
    {
        var all = new List<(TKey Key, TValue Value)>(_order);
        _nodes.Clear();
        _order.Clear();
        if (onEvict is not null) foreach (var (key, value) in all) onEvict(key, value);
    }
}

/// <summary>
/// For work of which only the last request matters. Each request gets a ticket, and what was started for an older one
/// finds out that it is no longer wanted. May be asked from any thread.
/// </summary>
public sealed class LatestRequest
{
    private int _current;

    public int Begin() => System.Threading.Interlocked.Increment(ref _current);
    public void Cancel() => System.Threading.Interlocked.Increment(ref _current);
    public bool IsCurrent(int ticket) => System.Threading.Volatile.Read(ref _current) == ticket;
}

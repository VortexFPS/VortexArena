namespace VortexArena.Common.Presentation;

/// <summary>[T65] A particle node's step settings, as <see cref="ParticleCapturePolicy.Pin"/> reads and writes them
/// (Godot's <c>fixed_fps</c>, <c>interpolate</c> and <c>preprocess</c>; the CPU node has no <c>interpolate</c> and
/// passes false).</summary>
public readonly record struct ParticleStep(int FixedFps, bool Interpolate, double Preprocess);

/// <summary>
/// [T65 hardening] What a video capture pins on a GPU or CPU particle node so its simulation repeats in every render
/// (planning/specs/video-capture.md §11.7 "GPU particles"). Godot-free; <c>DeterministicParticles</c> applies it.
///
/// <list type="bullet">
///   <item><b>Seed.</b> Every random draw of the particle shader (emission-time jitter from <c>randomness</c>, the
///   explosiveness spread, <c>lifetime_randomness</c>, every process-material range) derives from the node's seed when
///   <c>use_fixed_seed</c> is on, so a seeded node draws the same numbers in every render. Not here: the seed comes
///   from the <c>GpuParticleSeeds</c> stream.</item>
///   <item><b>Step.</b> A node with <c>fixed_fps</c> 0 steps by the frame delta and preprocesses at Godot's default
///   1/30 s; a node whose <c>fixed_fps</c> does not divide the capture rate steps a varying number of times per frame,
///   by a remainder carried across frames. Both are given the capture rate and no interpolation: exactly one step per
///   captured frame. A rate that divides the capture rate (30 in a 60 fps capture) is kept, it already steps on a
///   fixed frame pattern.</item>
///   <item><b>Preprocess.</b> Godot runs <c>while (todo &gt;= 0) { step(1/fixed_fps); todo -= 1/fixed_fps; }</c>. When
///   <c>preprocess</c> is a whole number of steps, <c>todo</c> lands on 0 up to float rounding, and whether the last
///   step runs depends on that rounding (one build or CPU may round the other way). The pinned value is
///   (n − ½) steps, n = the steps the node asked for (at least one): the loop then runs exactly n times with half a
///   step of margin either side.</item>
/// </list>
/// </summary>
public static class ParticleCapturePolicy
{
    /// <summary>The pinned step settings for a node with <paramref name="current"/> under a capture at
    /// <paramref name="captureFps"/> frames per second. Unchanged when <paramref name="captureFps"/> is not positive.</summary>
    public static ParticleStep Pin(ParticleStep current, int captureFps)
    {
        if (captureFps <= 0)
            return current;
        int fps = current.FixedFps;
        bool interpolate = current.Interpolate;
        if (fps <= 0 || captureFps % fps != 0)
        {
            fps = captureFps;
            interpolate = false;
        }
        return new ParticleStep(fps, interpolate, PinPreprocess(current.Preprocess, fps));
    }

    /// <summary>The preprocess seconds that make Godot's preprocess loop run a whole, rounding-proof number of steps
    /// at <paramref name="fixedFps"/> (see the class note). 0 (or anything not positive and finite) stays 0.</summary>
    public static double PinPreprocess(double preprocess, int fixedFps)
    {
        if (!(preprocess > 0) || !double.IsFinite(preprocess) || fixedFps <= 0)
            return 0;
        // The steps the node asked for: Godot's loop over an exact value runs floor(p·fps) + 1 times.
        double asked = System.Math.Floor(preprocess * fixedFps + 1e-9) + 1;
        double steps = System.Math.Min(asked, MaxPreprocessSteps);
        return (steps - 0.5) / fixedFps;
    }

    /// <summary>The longest preprocess the pin keeps, in steps (a minute at 240 fps): a longer one is a scene bug, and
    /// every extra GPU step multiplies any rounding difference between machines.</summary>
    public const int MaxPreprocessSteps = 240 * 60;

    /// <summary>How many steps Godot's preprocess loop runs for <paramref name="preprocess"/> seconds at
    /// <paramref name="fixedFps"/>, evaluated the way the engine does (float64 subtraction). For tests.</summary>
    public static int EngineSteps(double preprocess, int fixedFps)
    {
        if (!(preprocess > 0) || fixedFps <= 0)
            return 0;
        double frame = 1.0 / fixedFps;
        int n = 0;
        for (double todo = preprocess; todo >= 0 && n < 1_000_000; todo -= frame)
            n++;
        return n;
    }
}

/// <summary>
/// [T65 hardening] Which tracked particle nodes a scene (re)started, so a render child reseeds them
/// (<c>DeterministicParticles</c>). The node-added hook seeds a scene's particle node once, when it enters the tree;
/// a scene that later restarts it (a one-shot burst replayed, emitting switched off and on) would replay the same
/// seed forever, unlike live play. Each frame the host reports every tracked node's <c>emitting</c>; a rising edge
/// is a restart and gets a fresh seed from the stream before the frame is drawn.
///
/// The lists it fills are in tracking order, the order nodes entered the tree. That order is NOT promised to repeat:
/// a node instanced by content that finishes loading on a wall-clock-dependent frame can enter before or after
/// another. So the host puts every list in a render-independent order (<see cref="OrderStable"/>, keyed by node
/// path) before it draws seeds for it, and the seed each node gets does not depend on which arrived first.
///
/// [T65 hardening] A node that leaves the tree is forgotten, but remembered as once tracked
/// (<see cref="WasTracked"/>): a reparent is a removal then an addition, and the re-entering node already has the
/// fixed seed the hook gave it, so without this the host would no longer recognise it as one of its own and stop
/// watching it. Godot-free (ids are instance ids) so the edge logic is tested.
/// </summary>
public sealed class ParticleRestartWatch
{
    private readonly List<Entry> _entries = new();
    private readonly Dictionary<ulong, int> _index = new();
    private readonly HashSet<ulong> _known = new();
    private int _forgotten;

    private struct Entry
    {
        public ulong Id;
        public bool Emitting;
        public bool OneShot;
        public bool Gone;
    }

    /// <summary>Nodes tracked (forgotten ones excluded).</summary>
    public int Count => _entries.Count - _forgotten;

    /// <summary>Start watching <paramref name="id"/>, which is <paramref name="emitting"/> right now (no edge yet).
    /// Tracking an id twice updates its state and keeps its place.</summary>
    public void Track(ulong id, bool emitting, bool oneShot)
    {
        if (_index.TryGetValue(id, out int i) && !_entries[i].Gone)
        {
            Entry e = _entries[i];
            e.Emitting = emitting;
            e.OneShot = oneShot;
            _entries[i] = e;
            return;
        }
        _index[id] = _entries.Count;
        _entries.Add(new Entry { Id = id, Emitting = emitting, OneShot = oneShot });
        _known.Add(id);
    }

    /// <summary>True when <paramref name="id"/> was tracked at some point and has not been freed since (it may have
    /// left the tree): a node re-entering after a reparent is tracked again.</summary>
    public bool WasTracked(ulong id) => _known.Contains(id);

    /// <summary>Drop remembered ids whose node no longer exists (<paramref name="alive"/> false), so the memory of
    /// left-the-tree nodes stays bounded by the nodes still alive.</summary>
    public void PruneFreed(Func<ulong, bool> alive)
    {
        ArgumentNullException.ThrowIfNull(alive);
        _known.RemoveWhere(id => !_index.ContainsKey(id) && !alive(id));
    }

    /// <summary>Nodes remembered by <see cref="WasTracked"/> (tracked or not).</summary>
    public int KnownCount => _known.Count;

    /// <summary>
    /// Sort <paramref name="ids"/> by <paramref name="key"/> (ordinal), keeping the current order among equal keys:
    /// the render-independent order a host draws seeds in. The key is the node's path in the tree, which a scene's
    /// authored names make the same in every render.
    /// </summary>
    public static void OrderStable(List<ulong> ids, Func<ulong, string> key)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(key);
        if (ids.Count < 2)
            return;
        var keyed = new List<(string Key, int At, ulong Id)>(ids.Count);
        for (int i = 0; i < ids.Count; i++)
            keyed.Add((key(ids[i]) ?? "", i, ids[i]));
        keyed.Sort(static (a, b) =>
        {
            int c = string.CompareOrdinal(a.Key, b.Key);
            return c != 0 ? c : a.At.CompareTo(b.At);
        });
        for (int i = 0; i < ids.Count; i++)
            ids[i] = keyed[i].Id;
    }

    /// <summary>Stop watching <paramref name="id"/> (it left the tree; it stays <see cref="WasTracked"/>).</summary>
    public void Forget(ulong id)
    {
        if (!_index.Remove(id, out int i))
            return;
        Entry e = _entries[i];
        e.Gone = true;
        _entries[i] = e;
        _forgotten++;
    }

    /// <summary>
    /// One frame. <paramref name="read"/> returns a node's current <c>emitting</c>, or null when the node is gone (it
    /// is then forgotten). Ids whose <c>emitting</c> went from false to true since the last poll are appended to
    /// <paramref name="restarted"/> in tracking order.
    /// </summary>
    public void Poll(Func<ulong, bool?> read, List<ulong> restarted)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(restarted);
        Compact();
        for (int i = 0; i < _entries.Count; i++)
        {
            Entry e = _entries[i];
            if (e.Gone)
                continue;
            bool? now = read(e.Id);
            if (now is not { } emitting)
            {
                Forget(e.Id);
                _known.Remove(e.Id); // freed, not reparented
                continue;
            }
            if (emitting && !e.Emitting)
                restarted.Add(e.Id);
            e.Emitting = emitting;
            _entries[i] = e;
        }
    }

    /// <summary>
    /// A replay discontinuity (the capture's seek among them): every tracked node that is emitting and loops is
    /// restarted with a fresh seed, so its emission phase at a clip frame counts from the seek, not from however many
    /// frames it ran before it (which depends on load time). One-shot nodes are only reseeded: restarting one would
    /// fire a burst nobody asked for. Appends to the two lists in tracking order.
    /// </summary>
    public void AtDiscontinuity(List<ulong> restart, List<ulong> reseed)
    {
        ArgumentNullException.ThrowIfNull(restart);
        ArgumentNullException.ThrowIfNull(reseed);
        Compact();
        foreach (Entry e in _entries)
        {
            if (e.Gone)
                continue;
            if (e.Emitting && !e.OneShot)
                restart.Add(e.Id);
            else
                reseed.Add(e.Id);
        }
    }

    // Drop forgotten entries once they are a fair share, keeping the order of the rest.
    private void Compact()
    {
        if (_forgotten == 0 || _forgotten * 4 < _entries.Count)
            return;
        _entries.RemoveAll(e => e.Gone);
        _index.Clear();
        for (int i = 0; i < _entries.Count; i++)
            _index[_entries[i].Id] = i;
        _forgotten = 0;
    }
}

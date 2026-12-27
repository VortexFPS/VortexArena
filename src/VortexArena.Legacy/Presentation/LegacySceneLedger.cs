// Port of nothing in DarkPlaces: this is the bookkeeping that lets an immediate-mode scene
// (clvm_cmds.c VM_CL_R_ClearScene / VM_CL_R_AddEntities / VM_CL_R_RenderScene resubmit everything every
// frame into r_refdef.scene) drive a retained-mode renderer. DarkPlaces' own counterpart is
// "r_refdef.scene.numentities = 0" - it has nothing to keep.
namespace VortexArena.Legacy.Presentation;

/// <summary>
/// Mark-and-sweep over render proxies keyed by an integer (an edict number, or a made-up key for an
/// engine entity or a one-off). Each frame: <see cref="BeginFrame"/>, then <see cref="Touch"/> for
/// every submission, then <see cref="Sweep"/>, which reports the keys that were shown last frame and
/// not submitted in this one (to hide) and the ones that have gone unsubmitted for
/// <see cref="ReleaseAfterFrames"/> frames (to free). The owner keeps the nodes; this keeps the truth
/// about which are current, so that part is testable without a renderer.
/// </summary>
public sealed class LegacySceneLedger
{
    private sealed class Slot
    {
        public long LastFrame;
        public bool Shown;
        public string Model = "";
        public int Skin;
    }

    private readonly Dictionary<int, Slot> _slots = new();
    private long _frame;

    /// <summary>The most proxies kept alive. A submission past it is refused (R_AddEntity's "scene is full").</summary>
    public int Capacity { get; init; } = 4096;
    /// <summary>Frames a proxy may go unsubmitted before it is released. 0 releases at the first sweep.</summary>
    public int ReleaseAfterFrames { get; init; } = 120;

    public int Count => _slots.Count;
    /// <summary>Proxies submitted in the current frame.</summary>
    public int SubmittedThisFrame { get; private set; }
    /// <summary>Submissions refused over the ledger's lifetime because it was full.</summary>
    public long Refused { get; private set; }

    public void BeginFrame()
    {
        _frame++;
        SubmittedThisFrame = 0;
    }

    /// <summary>What a submission means for its proxy.</summary>
    public enum TouchResult
    {
        /// <summary>The scene is full; nothing was recorded.</summary>
        Refused,
        /// <summary>No proxy existed: build one.</summary>
        Create,
        /// <summary>A proxy exists but is for another model or skin: rebuild it.</summary>
        Rebuild,
        /// <summary>The proxy is current: update its transform and state.</summary>
        Update,
    }

    /// <summary>Records that <paramref name="key"/> was submitted this frame with that model and skin.</summary>
    public TouchResult Touch(int key, string model, int skin)
    {
        if (_slots.TryGetValue(key, out Slot? slot))
        {
            if (slot.LastFrame != _frame) SubmittedThisFrame++;
            slot.LastFrame = _frame;
            slot.Shown = true;
            if (slot.Skin == skin && string.Equals(slot.Model, model, StringComparison.Ordinal)) return TouchResult.Update;
            slot.Model = model;
            slot.Skin = skin;
            return TouchResult.Rebuild;
        }
        if (_slots.Count >= Capacity)
        {
            Refused++;
            return TouchResult.Refused;
        }
        _slots[key] = new Slot { LastFrame = _frame, Shown = true, Model = model, Skin = skin };
        SubmittedThisFrame++;
        return TouchResult.Create;
    }

    /// <summary>Whether <paramref name="key"/> was submitted in the current frame.</summary>
    public bool IsCurrent(int key) => _slots.TryGetValue(key, out Slot? slot) && slot.LastFrame == _frame;

    /// <summary>
    /// Ends the frame. <paramref name="hide"/> receives each key that was visible and was not
    /// submitted this frame; <paramref name="release"/> each key dropped from the ledger.
    /// </summary>
    public void Sweep(List<int> hide, List<int> release)
    {
        hide.Clear();
        release.Clear();
        foreach ((int key, Slot slot) in _slots)
        {
            if (slot.LastFrame == _frame) continue;
            if (slot.Shown)
            {
                slot.Shown = false;
                hide.Add(key);
            }
            if (_frame - slot.LastFrame > ReleaseAfterFrames) release.Add(key);
        }
        foreach (int key in release) _slots.Remove(key);
    }

    /// <summary>Drops one key at once (its edict was freed). True if it was known.</summary>
    public bool Release(int key) => _slots.Remove(key);

    /// <summary>Drops everything (a new level); <paramref name="released"/> receives every key.</summary>
    public void Clear(List<int> released)
    {
        released.Clear();
        released.AddRange(_slots.Keys);
        _slots.Clear();
    }

    /// <summary>
    /// True when <paramref name="a"/> and <paramref name="b"/> name the same model or two LOD levels of
    /// the same model (e.g. <c>models/player/erebus.iqm</c> and <c>models/player/erebus_lod1.iqm</c>).
    /// Used by the deferred model-swap path so an entity only keeps showing its old node while a new LOD
    /// or skin of the same model loads, never an unrelated entity's model.
    /// </summary>
    public static bool IsSameModelLodVariant(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        SplitBaseModel(a.AsSpan(), out ReadOnlySpan<char> stemA, out ReadOnlySpan<char> extA);
        SplitBaseModel(b.AsSpan(), out ReadOnlySpan<char> stemB, out ReadOnlySpan<char> extB);
        if (!extA.Equals(extB, StringComparison.OrdinalIgnoreCase)) return false;
        if (stemA.Length != stemB.Length) return false;
        for (int i = 0; i < stemA.Length; i++)
        {
            char ca = stemA[i] == '\\' ? '/' : char.ToLowerInvariant(stemA[i]);
            char cb = stemB[i] == '\\' ? '/' : char.ToLowerInvariant(stemB[i]);
            if (ca != cb) return false;
        }
        return true;

        static void SplitBaseModel(ReadOnlySpan<char> path, out ReadOnlySpan<char> stem, out ReadOnlySpan<char> ext)
        {
            int dot = path.LastIndexOf('.');
            int slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
            if (dot > slash)
            {
                stem = path[..dot];
                ext = path[dot..];
            }
            else
            {
                stem = path;
                ext = ReadOnlySpan<char>.Empty;
            }
            // Strip trailing "_lod<digit>" (e.g. _lod0, _lod1, _lod2, _lod3).
            if (stem.Length > 5
                && char.IsAsciiDigit(stem[^1])
                && stem[^5..^1].Equals("_lod", StringComparison.OrdinalIgnoreCase))
            {
                stem = stem[..^5];
            }
        }
    }
}

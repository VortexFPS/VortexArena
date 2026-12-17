// [T81] Legacy .dem timeline: what a recording did to the cvar store, so a backward seek can take it back.
//
// Design note: a backward seek restarts the playback with a new session, but the cvar store (and the console
// interpreter) is the game's and outlives sessions - DarkPlaces' own playdemo restart keeps it too. A recording's
// stuffed text (`set foo 1`), its client program (cvar_set, autocvars) and the program's localcmd text all write to
// it, so without this a seek back to 10 s from 250 s showed the program the cvars of 250 s. The journal remembers,
// for each cvar the recording changed, what it was before the recording first touched it, and restores that
// before the restarted session starts. The player's own changes are never journaled and never undone: a cvar the
// player sets after the recording did is the player's from then on.
using VortexArena.Engine.Simulation;

namespace VortexArena.Legacy.Replay;

/// <summary>
/// [T81] Undo log of the cvar changes a recording makes during playback (planning/specs/demo-replay-and-spectator.md
/// §19.3). A change counts as the recording's when the session tracked is running the recording's code at the time
/// (<see cref="LegacyClientSession.RunningRecordingCode"/>). Main thread only.
/// </summary>
public sealed class LegacyDemoCvarJournal : IDisposable
{
    private readonly CvarService _cvars;
    // Every cvar's value as the player last left it (the recording's own changes never land here).
    private readonly Dictionary<string, string> _shadow = new(StringComparer.Ordinal);
    // For each cvar the recording changed: whether it existed before, and its value then.
    private readonly Dictionary<string, (bool Existed, string Value)> _undo = new(StringComparer.Ordinal);
    private LegacyClientSession? _session;
    private bool _restoring, _disposed;

    /// <summary>Snapshot the store now (before the recording has run anything) and start listening.</summary>
    public LegacyDemoCvarJournal(CvarService cvars)
    {
        _cvars = cvars ?? throw new ArgumentNullException(nameof(cvars));
        foreach (string name in _cvars.Names) _shadow[name] = _cvars.GetString(name);
        _cvars.Changed += OnChanged;
    }

    /// <summary>The cvars the recording has changed since the last <see cref="Restore"/>.</summary>
    public IReadOnlyCollection<string> Changed => _undo.Keys;

    /// <summary>The session whose recording code counts as the recording's (the timeline's current one).</summary>
    public void Track(LegacyClientSession? session) => _session = session;

    /// <summary>While true, every change counts as the recording's: set around the disposal of a session the
    /// timeline replaces, whose program's CSQC_Shutdown may still set cvars linear play never saw.</summary>
    public bool AttributeAllToRecording { get; set; }

    /// <summary>
    /// Put back what the recording changed: each cvar to its value before the recording first changed it, and the
    /// cvars it created removed. Called before a restarted playback begins. Returns how many were restored.
    /// </summary>
    public int Restore()
    {
        if (_undo.Count == 0) return 0;
        int restored = 0;
        _restoring = true;
        try
        {
            foreach ((string name, (bool existed, string value)) in _undo)
            {
                if (existed) _cvars.Set(name, value);
                else _cvars.Remove(name);
                restored++;
            }
        }
        finally
        {
            _restoring = false;
            _undo.Clear();
        }
        return restored;
    }

    private void OnChanged(string name)
    {
        bool exists = _cvars.Has(name);
        if (!_restoring && (AttributeAllToRecording || _session is { RunningRecordingCode: true }))
        {
            // The first change the recording makes is the one to undo; the value before it is the shadow's.
            // A cvar the snapshot does not know was either created by the recording's own `set` (removed on
            // restore) or declared by code since, without a change (back to its declared default).
            if (!_undo.ContainsKey(name))
                _undo[name] = _shadow.TryGetValue(name, out string? before) ? (true, before)
                    : _cvars.IsAllocated(name) ? (false, "") : (true, _cvars.GetDefault(name));
            return;
        }
        // The player's (or the game's) own change: it stands, and a pending undo of the same cvar is dropped.
        if (!_restoring) _undo.Remove(name);
        if (exists) _shadow[name] = _cvars.GetString(name);
        else _shadow.Remove(name);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cvars.Changed -= OnChanged;
        _session = null;
    }
}

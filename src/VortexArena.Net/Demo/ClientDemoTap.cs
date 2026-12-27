using System;
using System.Collections.Generic;

namespace VortexArena.Net.Demo;

/// <summary>
/// Pure Godot-free client-side demo recorder tap (T62b): attaches to <c>ClientNet</c> so pure remote
/// (<c>--connect</c>) clients can record self-contained <c>.xgd</c> demos via <c>record &lt;name&gt;</c> /
/// <c>stop</c> and <c>cl_autodemo 1</c> against any dedicated server.
/// <para>
/// Feeds decoded client snapshots (which include the local player entity since protocol v14), received
/// event/sound/reliable/chat packets, and scoreboard roster updates directly into <see cref="DemoRecorder"/>,
/// producing standard <c>.xgd</c> files playable by <see cref="DemoPlayback"/>.
/// </para>
/// </summary>
public sealed class ClientDemoTap : IDisposable
{
    private readonly DemoRecorder _recorder;
    private readonly Dictionary<int, (string Name, int Team)> _rosterMeta = new();
    private bool _hasSnapshot;
    private float _lastServerTime;

    public ClientDemoTap(DemoRecorder recorder)
    {
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
    }

    /// <summary>The underlying <see cref="DemoRecorder"/> writing the <c>.xgd</c> stream.</summary>
    public DemoRecorder Recorder => _recorder;

    /// <summary>True while actively recording frames.</summary>
    public bool Recording => _recorder.Recording;

    /// <summary>Total frames written so far.</summary>
    public uint FrameCount => _recorder.FrameCount;

    /// <summary>Recorded match duration in seconds.</summary>
    public float DurationSeconds => _recorder.DurationSeconds;

    /// <summary>
    /// Absorb player names and teams from the latest decoded scoreboard so recorded follow-targets carry
    /// authentic player names in the demo trailer roster.
    /// </summary>
    public void UpdateRoster(ScoreboardWire? scoreboard)
    {
        if (scoreboard is null || !_recorder.Recording)
            return;

        for (int i = 0; i < scoreboard.Rows.Count; i++)
        {
            ScoreRowWire row = scoreboard.Rows[i];
            if (row.NetId <= 0 || row.IsSpectator)
                continue;

            string name = string.IsNullOrWhiteSpace(row.Name) ? $"Player {row.NetId}" : row.Name;
            _rosterMeta[row.NetId] = (name, row.Team);
            _recorder.AddRosterEntry(new DemoRosterEntry(row.NetId, name, row.Team, "", row.Team));
        }
    }

    /// <summary>
    /// Record one client-received world snapshot (entity dictionary decoded by <c>SnapshotHistory</c>).
    /// Non-monotonic or duplicate timestamps are ignored so out-of-order datagrams cannot corrupt timeline seeks.
    /// </summary>
    public void RecordSnapshot(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities)
    {
        if (!_recorder.Recording || entities is null || !float.IsFinite(serverTime))
            return;
        if (_hasSnapshot && serverTime <= _lastServerTime)
            return;

        // Ensure every visible player entity appears in the demo roster even before a scoreboard packet arrives.
        foreach (KeyValuePair<int, NetEntityState> kv in entities)
        {
            if (kv.Value.Kind != NetEntityKind.Player || kv.Key <= 0)
                continue;

            if (_rosterMeta.TryGetValue(kv.Key, out var meta))
                _recorder.AddRosterEntry(new DemoRosterEntry(kv.Key, meta.Name, meta.Team, kv.Value.Model ?? "", meta.Team));
            else
                _recorder.AddRosterEntry(new DemoRosterEntry(kv.Key, $"Player {kv.Key}", kv.Value.Colormap, kv.Value.Model ?? "", kv.Value.Colormap));
        }

        _recorder.RecordTick(serverTime, entities);
        _hasSnapshot = true;
        _lastServerTime = serverTime;
    }

    /// <summary>
    /// Record a received server→client packet (effect bundle, sound bundle, reliable notification bundle,
    /// or server print/chat line) verbatim onto the demo timeline.
    /// </summary>
    public void RecordPacket(ReadOnlySpan<byte> packet, bool reliable)
    {
        if (!_recorder.Recording || packet.IsEmpty)
            return;
        _recorder.RecordEventPacket(packet, reliable);
    }

    /// <summary>Finalize the underlying demo file (idempotent).</summary>
    public void Stop() => _recorder.Stop();

    public void Dispose() => Stop();
}

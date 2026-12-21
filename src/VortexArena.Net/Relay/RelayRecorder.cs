using System;
using System.Collections.Generic;
using System.IO;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Relay;

/// <summary>
/// [T80 F2] The relay's recording (spec §18.6): the stream it receives, written to <c>.xgd</c> v3 as it arrives. The
/// frames are already encoded by the match server's <see cref="DemoFrameEncoder"/>, so they are written as they are
/// (<see cref="DemoFormat.Writer.WriteRawFrame"/>), never re-encoded: the file is byte for byte the feed. It records the
/// UNDELAYED stream (the delay is a presentation rule, and the file is for afterwards), stamped
/// <see cref="DemoKind.Relay"/>.
///
/// <para>The file trailer is completed the way <see cref="DemoRecorder"/> completes its own: the keyframe index, the
/// final roster (with roster catch-up), the markers, the loop-sound index and the sound list read from the event
/// frames, and the model list read from keyframes (a model that appears and vanishes between two keyframes is missed;
/// the manifest is advisory). A relay that dies mid-match leaves a crash-truncated file, which the reader recovers by
/// scanning.</para>
/// </summary>
public sealed class RelayRecorder : IDisposable
{
    private readonly object _sync = new();
    private readonly DemoFormat.Writer _writer;
    private readonly DemoHeaderInfo _header;
    private readonly DemoLoopIndex _loops = new();
    private readonly List<SoundWire> _soundScratch = new();
    private readonly HashSet<string> _models = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sounds = new(StringComparer.Ordinal);
    private readonly Dictionary<int, NetEntityState> _keyScratch = new();
    private bool _stopped;

    public RelayRecorder(Stream stream, DemoHeaderInfo header, string path = "")
    {
        ArgumentNullException.ThrowIfNull(header);
        _header = DemoFormat.CloneHeader(header); // the writer grows this roster in place; the caller's stays as sent
        _header.Kind = DemoKind.Relay;
        _header.RecorderNetId = -1;
        _writer = new DemoFormat.Writer(stream, _header);
        Path = path;
    }

    /// <summary>Open <paramref name="path"/> (creating its directory) and start recording to it.</summary>
    public static RelayRecorder CreateFile(string path, DemoHeaderInfo header)
    {
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        // Never over an existing file: two streams on one map in the same second (a map restart right after a resume)
        // would otherwise truncate the recording the first one just finalized. The next free "_2", "_3", ... instead.
        string stem = System.IO.Path.ChangeExtension(path, null);
        string ext = System.IO.Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            string candidate = i == 1 ? path : $"{stem}_{i}{ext}";
            try
            {
                return new RelayRecorder(new FileStream(candidate, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read), header, candidate);
            }
            catch (IOException) when (i < MaxNameAttempts && File.Exists(candidate))
            {
            }
        }
    }

    /// <summary>[T80 F2] How many "_n" suffixes <see cref="CreateFile"/> tries before giving up (the IOException then
    /// reaches the caller, which runs the stream unrecorded).</summary>
    public const int MaxNameAttempts = 1000;

    public string Path { get; }

    public uint FrameCount => _writer.FrameCount;

    public float DurationSeconds => _writer.DurationSeconds;

    public bool Recording => !_stopped;

    public void WriteFrame(DemoFrameType type, uint tick, float serverTime, byte[] payload)
    {
        lock (_sync)
        {
            if (_stopped)
                return;
            _writer.WriteRawFrame(type, tick, serverTime, payload);
            if (type == DemoFrameType.Event)
            {
                (byte[] packet, _) = DemoFormat.DecodeEventFrame(payload);
                _soundScratch.Clear();
                if (DemoEventIndex.ReadSounds(packet, _soundScratch))
                    foreach (SoundWire s in _soundScratch)
                    {
                        _loops.Observe(serverTime, s);
                        if (!s.Stop && !string.IsNullOrEmpty(s.Sample))
                            _sounds.Add(s.Sample);
                    }
            }
            else if (type == DemoFrameType.MatchEvent)
            {
                // [match events] The relay's own recording gets the same trailer index a server recording has.
                if (_writer.Trailer.MatchEvents.Count < DemoFormat.MaxMatchEvents
                    && DemoMatchEvent.TryDecode(payload, tick, out DemoMatchEvent e))
                    _writer.Trailer.MatchEvents.Add(e);
            }
            else if (type == DemoFrameType.Keyframe)
            {
                _loops.Expire(serverTime);
                DemoFormat.DecodeKeyframe(payload, _keyScratch);
                foreach (NetEntityState s in _keyScratch.Values)
                    if (!string.IsNullOrEmpty(s.Model))
                        _models.Add(s.Model);
                _keyScratch.Clear();
            }
            else if (type == DemoFrameType.Snapshot)
            {
                _loops.Expire(serverTime);
            }
        }
    }

    public void AddMarker(in DemoMarker marker)
    {
        lock (_sync)
            if (!_stopped)
                _writer.Trailer.Markers.Add(marker);
    }

    public void AddRosterEntry(in DemoRosterEntry entry)
    {
        lock (_sync)
        {
            if (_stopped)
                return;
            foreach (DemoRosterEntry e in _header.Roster)
                if (e.NetId == entry.NetId)
                    return;
            _header.Roster.Add(entry);
        }
    }

    /// <summary>Finish the file (index, trailer, header patch). Idempotent.</summary>
    public void Stop()
    {
        lock (_sync)
        {
            if (_stopped)
                return;
            _stopped = true;
            _loops.Close();
            _writer.Trailer.Loops.AddRange(_loops.Intervals);
            DemoAssetManifest assets = _writer.Trailer.Assets;
            assets.MapName = _header.MapName;
            assets.MapHash = _header.MapHash;
            var models = new List<string>(_models);
            models.Sort(StringComparer.Ordinal);
            assets.Models.AddRange(models);
            var sounds = new List<string>(_sounds);
            sounds.Sort(StringComparer.Ordinal);
            assets.Sounds.AddRange(sounds);
            _writer.Dispose();
        }
    }

    public void Dispose() => Stop();
}

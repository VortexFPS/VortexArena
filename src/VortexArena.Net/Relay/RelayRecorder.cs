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
    private readonly DemoRecordingFile _file;
    private readonly Dictionary<int, NetEntityState> _keyScratch = new();

    public RelayRecorder(Stream stream, DemoHeaderInfo header, string path = "")
    {
        ArgumentNullException.ThrowIfNull(header);
        var copy = DemoFormat.CloneHeader(header); // the writer grows this roster in place; the caller's stays as sent
        copy.Kind = DemoKind.Relay;
        copy.RecorderNetId = -1;
        _file = new DemoRecordingFile(stream, copy);
        Path = path;
    }

    /// <summary>Create a new recording, suffixing an occupied name. <see cref="Path"/> is the actual file.</summary>
    public static RelayRecorder CreateFile(string path, DemoHeaderInfo header)
    {
        FileStream stream = DemoRecorder.CreateRecordingFile(path, out string actualPath);
        try
        {
            return new RelayRecorder(stream, header, actualPath);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public string Path { get; }

    public uint FrameCount => _file.FrameCount;

    public float DurationSeconds => _file.DurationSeconds;

    public bool Recording => _file.Recording;

    /// <summary>The first storage error, including a failure at Stop.</summary>
    public Exception? Fault => _file.Fault;

    /// <summary>Reported once after cleanup, on the writing thread.</summary>
    public event Action<Exception>? Faulted
    {
        add => _file.Faulted += value;
        remove => _file.Faulted -= value;
    }

    public void WriteFrame(DemoFrameType type, uint tick, float serverTime, byte[] payload)
    {
        lock (_file)
        {
            _file.WriteFrame(type, tick, serverTime, payload);
            if (!Recording)
                return;
            if (type == DemoFrameType.MatchEvent)
            {
                // [match events] The relay's own recording gets the same trailer index a server recording has.
                if (_file.Trailer.MatchEvents.Count < DemoFormat.MaxMatchEvents
                    && DemoMatchEvent.TryDecode(payload, tick, out DemoMatchEvent e))
                    _file.Trailer.MatchEvents.Add(e);
            }
            else if (type == DemoFrameType.Keyframe)
            {
                DemoFormat.DecodeKeyframe(payload, _keyScratch);
                foreach (NetEntityState s in _keyScratch.Values)
                    if (!string.IsNullOrEmpty(s.Model))
                        _file.Models.Add(s.Model);
                _keyScratch.Clear();
            }
        }
    }

    public void AddMarker(in DemoMarker marker)
    {
        lock (_file)
            if (Recording)
                _file.Trailer.Markers.Add(marker);
    }

    public void AddRosterEntry(in DemoRosterEntry entry) => _file.AddRosterEntry(entry);

    /// <summary>Finish the file (index, trailer, header patch). Idempotent.</summary>
    public void Stop() => _file.Stop();

    public void Dispose() => Stop();
}

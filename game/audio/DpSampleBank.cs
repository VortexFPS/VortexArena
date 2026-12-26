// Port of Base/darkplaces/snd_main.c S_FindName / S_PrecacheSound and snd_mem.c S_LoadSound: a sample name
// becomes a decoded sample, once. WAV files are decoded here (DpSoundFiles.LoadWav); Ogg Vorbis files are
// decoded by the engine's Vorbis decoder, run at the file's own rate so that what the mixer resamples is
// the same PCM DarkPlaces holds.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using VortexArena.Engine.Audio;

namespace VortexArena.Game.Audio;

/// <summary>
/// The samples of one set of game data (the native game's, or a legacy session's). <see cref="Get"/>
/// answers at once with a <see cref="DpSfx"/> whose format is known; the PCM of a compressed file is
/// filled in on <see cref="EngineDecodes"/> and the mixer holds a channel until its first frames are there (a sample that was
/// precached is decoded long before it is played, as in DarkPlaces, which decodes at precache).
/// </summary>
public sealed class DpSampleBank
{
    /// <summary>snd_streaming_length as Xonotic sets it: longer files are music. They are not decoded at precache, only when played.</summary>
    private const double PrecacheMaxSeconds = 40;
    // AudioStreamPlaybackResampled answers with its input delayed by this many frames (its interpolation history).
    private const int ResamplerDelay = 2;

    private sealed class Entry
    {
        public DpSfx Sfx = null!;
        public byte[]? Ogg;
        public int DecodeState;   // 0 not asked, 1 waiting for a background worker, 2 taken
    }

    private readonly Func<string, bool> _exists;
    private readonly Func<string, byte[]?> _read;
    private readonly Action<string>? _warn;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> _byRawName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<Entry>> _inFlight = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private long _decodedBytes;
    private int _decoded;

    public DpSampleBank(Func<string, bool> exists, Func<string, byte[]?> read, Action<string>? warn = null)
    {
        _exists = exists;
        _read = read;
        _warn = warn;
    }

    /// <summary>
    /// What a name without a sound file's extension is given before it is looked up, or null to look it up
    /// as it stands. DarkPlaces itself wants the extension (a legacy session passes the program's names
    /// through untouched); the native game's sound registry names its samples without one, as Xonotic's
    /// QuakeC does before _Sound_fixpath picks the file that exists - ".wav" here, and the look-up then
    /// tries the .ogg beside it as DarkPlaces does.
    /// </summary>
    public string? DefaultExtension { get; init; }

    /// <summary>
    /// The one thread every decode through the engine's Vorbis decoder runs on: every bank's, and the legacy
    /// presentation's PCM cache (<c>GodotLegacyPresentation.Decoded</c>). See <see cref="SerialDecodeQueue"/>.
    /// </summary>
    public static SerialDecodeQueue EngineDecodes { get; } = new("EngineDecode");

    /// <summary>Compressed samples decoded so far, and the bytes of PCM they take.</summary>
    public int DecodedSamples => Volatile.Read(ref _decoded);
    public long DecodedBytes => Interlocked.Read(ref _decodedBytes);

    /// <summary>
    /// S_PrecacheSound and S_LoadSound. Null for an empty name; otherwise a sample, which has
    /// <see cref="DpSfx.Failed"/> set if no file stands behind it (DarkPlaces says so once, as this does).
    /// <paramref name="forPlay"/>: the PCM is wanted now, not when a background worker gets to it.
    /// </summary>
    public DpSfx? Get(string name, bool forPlay)
    {
        if (string.IsNullOrEmpty(name)) return null;
        Entry? entry;
        string? resolved = null;
        TaskCompletionSource<Entry>? ownLoad = null;
        TaskCompletionSource<Entry>? waitLoad = null;
        lock (_lock)
        {
            if (!_byRawName.TryGetValue(name, out entry))
            {
                resolved = DpSoundFiles.WithDefaultExtension(name, DefaultExtension);
                if (_entries.TryGetValue(resolved, out entry))
                    _byRawName[name] = entry;
                else if (!_inFlight.TryGetValue(resolved, out waitLoad))
                    _inFlight[resolved] = ownLoad = new TaskCompletionSource<Entry>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        if (entry is null)
        {
            if (ownLoad is not null)
            {
                // Single-flight load outside _lock: unrelated samples never block each other, while concurrent
                // misses for the same resolved name share one VFS read, one WAV/OGG parse, and one missing warning.
                try
                {
                    Entry loaded = Load(resolved!);
                    lock (_lock)
                    {
                        _entries[resolved!] = loaded;
                        _byRawName[name] = loaded;
                        _inFlight.Remove(resolved!);
                    }
                    ownLoad.TrySetResult(loaded);
                    entry = loaded;
                }
                catch (Exception ex)
                {
                    lock (_lock)
                        _inFlight.Remove(resolved!);
                    ownLoad.TrySetException(ex);
                    throw;
                }
            }
            else
            {
                entry = waitLoad!.Task.GetAwaiter().GetResult();
                lock (_lock)
                    _byRawName[name] = entry;
            }
        }
        if (entry.Ogg is not null && Volatile.Read(ref entry.DecodeState) != 2)
        {
            if (forPlay)
            {
                if (Interlocked.Exchange(ref entry.DecodeState, 2) != 2)
                    EngineDecodes.Post(() => Decode(entry), urgent: true);
                // An offline capture is deterministic: the sample is whole before its channel starts.
                if (DpAudio.OfflineFrames > 0) SpinWait.SpinUntil(() => entry.Sfx.Complete, 5000);
            }
            else if (entry.Sfx.LengthSeconds <= PrecacheMaxSeconds && Interlocked.CompareExchange(ref entry.DecodeState, 1, 0) == 0)
            {
                EngineDecodes.Post(() =>
                {
                    if (Interlocked.Exchange(ref entry.DecodeState, 2) != 2) Decode(entry);
                }, urgent: false);
            }
        }
        return entry.Sfx;
    }

    /// <summary>True when <paramref name="name"/> is already registered and either decoded or queued/failed
    /// so <c>StartIdleWarmup</c> skips re-posting work items for already-precached combat samples.</summary>
    public bool IsCached(string name)
    {
        if (string.IsNullOrEmpty(name)) return true;
        lock (_lock)
        {
            if (_byRawName.TryGetValue(name, out Entry? e))
                return e.Ogg is null || Volatile.Read(ref e.DecodeState) != 0;
        }
        return false;
    }

    /// <summary>Does a file stand behind this name (precache_sound's answer)? Reads nothing.</summary>
    public bool Exists(string name)
    {
        name = DpSoundFiles.WithDefaultExtension(name, DefaultExtension);
        lock (_lock)
            if (_entries.TryGetValue(name, out Entry? entry)) return !entry.Sfx.Failed;
        foreach (string candidate in DpSoundFiles.Candidates(name))
            if (_exists(candidate)) return true;
        return false;
    }

    private Entry Load(string name)
    {
        DpSfx? sfx = null;
        byte[]? ogg = null;
        foreach (string candidate in DpSoundFiles.Candidates(name))
        {
            if (!_exists(candidate)) continue;
            byte[]? bytes;
            try { bytes = _read(candidate); }
            catch (Exception e) when (e is System.IO.IOException or InvalidOperationException or FormatException) { bytes = null; }
            if (bytes is null) continue;
            if (candidate.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
            {
                if (DpSoundFiles.ReadOggInfo(bytes) is not { } info) continue;
                sfx = new DpSfx(name) { VolumeMult = info.VolumeMult, VolumePeak = info.VolumePeak };
                sfx.SetFormat(info.Channels, info.Rate, info.Length, info.LoopStart);
                ogg = bytes;
            }
            else sfx = DpSoundFiles.LoadWav(name, bytes);
            if (sfx is not null) break;
        }
        if (sfx is null)
        {
            sfx = new DpSfx(name);
            sfx.Fail();
            _warn?.Invoke($"Could not find sound \"{name}\"");
        }
        return new Entry { Sfx = sfx, Ogg = ogg };
    }

    // The whole file through the engine's Vorbis decoder. Its playback resamples to the audio server's rate;
    // asked to play at (server rate / file rate) its step is exactly one input frame, and the cubic
    // interpolation at a zero fraction returns the input sample itself: the file's own PCM, two frames late.
    // Samples become 16 bit the way libvorbisfile's ov_read makes them (round to nearest, clamp), which is
    // what DarkPlaces holds.
    private void Decode(Entry entry)
    {
        DpSfx sfx = entry.Sfx;
        byte[]? bytes = entry.Ogg;
        entry.Ogg = null;
        try
        {
            if (bytes is null) return;
            using AudioStreamOggVorbis? stream = AudioStreamOggVorbis.LoadFromBuffer(bytes);
            using AudioStreamPlayback? playback = stream?.InstantiatePlayback();
            if (playback is null)
            {
                sfx.Publish(sfx.TotalLength);   // silence rather than a channel that waits for ever
                return;
            }
            float mixRate = AudioServer.GetMixRate();
            float rateScale = mixRate / sfx.Rate;
            if (sfx.Rate * rateScale < mixRate) rateScale = MathF.BitIncrement(rateScale);
            short[] data = sfx.Data;
            int channels = sfx.Channels, total = sfx.TotalLength, written = 0, skip = ResamplerDelay;
            playback.Start();
            while (written < total)
            {
                Vector2[] block = playback.MixAudio(rateScale, Math.Min(8192, total - written + skip));
                if (block.Length == 0) break;
                int from = Math.Min(skip, block.Length);
                skip -= from;
                for (int i = from; i < block.Length && written < total; i++, written++)
                {
                    if (channels == 2)
                    {
                        data[written * 2] = ToShort(block[i].X);
                        data[written * 2 + 1] = ToShort(block[i].Y);
                    }
                    else data[written] = ToShort(block[i].X);
                }
                sfx.Publish(written);
                if (!playback.IsPlaying() && written < total) break;
            }
            playback.Stop();
            sfx.Publish(total);   // whatever the decoder did not give stays silent
            Interlocked.Add(ref _decodedBytes, (long)total * channels * 2);
            Interlocked.Increment(ref _decoded);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            sfx.Publish(sfx.TotalLength);
        }
    }

    private static short ToShort(float sample) => (short)Math.Clamp((int)MathF.Floor(sample * 32768f + 0.5f), -32768, 32767);
}

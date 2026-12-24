using VortexArena.Net.Demo;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Capture;

/// <summary>[T65 hardening] One model a clip shows: its path, the skin it is drawn with, and whether it is a player
/// (or a player's body), which the client builds through the skeletal player path rather than the generic one.</summary>
public readonly record struct CaptureModelUse(string Model, int Skin, bool Player);

/// <summary>[T65 hardening] What a clip needs loaded before its first frame (<see cref="CaptureAssetScan"/>), each list
/// sorted and free of duplicates, so the preload runs the same work in the same order in every render.</summary>
public sealed class CaptureAssetList
{
    public IReadOnlyList<CaptureModelUse> Models { get; init; } = Array.Empty<CaptureModelUse>();
    public IReadOnlyList<string> Sounds { get; init; } = Array.Empty<string>();

    /// <summary>Registered effect ids (<c>EventBundle</c> records), for the log and a future per-effect warm.</summary>
    public IReadOnlyList<int> EffectIds { get; init; } = Array.Empty<int>();

    /// <summary>Effects sent by effectinfo name (the engine-fallback path).</summary>
    public IReadOnlyList<string> EffectNames { get; init; } = Array.Empty<string>();

    /// <summary>A list hit its cap (<see cref="CaptureAssetScan.MaxPerKind"/>); the rehearsal still loads the rest.</summary>
    public bool Truncated { get; init; }

    public override string ToString()
        => $"{Models.Count} model(s), {Sounds.Count} sound(s), {EffectIds.Count + EffectNames.Count} effect(s)"
           + (Truncated ? " (truncated)" : "");
}

/// <summary>
/// [T65 hardening] The asset list of a clip, read from the demo before the capture plays it
/// (planning/specs/video-capture.md §11.7 "Assets"). The render child plays the clip once uncaptured (the rehearsal)
/// so whatever it needs gets loaded, but a rehearsal only learns what to load by drawing it, and the first draw of a
/// model whose load is asynchronous (a player model streams in behind a placeholder) still lands on whichever frame
/// the loader finishes. Knowing the list up front lets the render child load and pipeline-warm every model and sound
/// during the warm-up, before the rehearsal and long before frame 0.
///
/// The scan plays a SEPARATE <see cref="DemoPlayback"/> of the demo (the replay's own playhead is never touched) from
/// the pre-roll start to the clip end, one recorded tick at a time, and collects the model of every entity it sees
/// and every sound and effect the event stream carries. Godot-free; bounded (<see cref="MaxPerKind"/> per list,
/// <see cref="MaxNameLength"/> per name, <see cref="MaxSteps"/> ticks), and a hostile or truncated event record ends
/// that packet's walk without throwing.
/// </summary>
public static class CaptureAssetScan
{
    public const int MaxPerKind = 1024;
    public const int MaxNameLength = 256;

    /// <summary>The most recorded ticks a scan walks (an hour at 72 Hz); a longer clip scans its first hour.</summary>
    public const int MaxSteps = 72 * 3600;

    /// <summary>Find a roster player on the first captured frame that has one (or the requested player).
    /// Sample the movie clock, not pre-roll, the exclusive end or a spawn between movie frames. The common
    /// case takes one copy; the same private playback is then re-seeked for the asset pass.</summary>
    internal static int FindFollowTarget(DemoPlayback playback, CaptureRenderJob job, int requested)
    {
        var roster = playback.Header.Roster;
        if (roster.Count == 0)
            return 0;
        var clock = new FixedStepClock(job.Start, job.Fps);
        int frames = FixedStepClock.FramesIn(Math.Min(job.End, playback.Duration) - job.Start, job.Fps);
        playback.Interpolate = false;
        if (!playback.Seek(job.Start))
            throw new InvalidDataException("could not seek to the start of the clip");
        playback.SetSpeed(1f);
        playback.Paused = false;
        var entities = new Dictionary<int, NetEntityState>();
        for (int frame = 0; frame < frames; frame++)
        {
            if (frame >= MaxSteps)
                throw new InvalidDataException($"no eligible player found in the first {MaxSteps} capture frames");
            if (frame > 0)
                playback.AdvanceTo(clock.TimeAt(frame));
            playback.ClearPendingEvents();
            entities.Clear();
            playback.CopyEntities(entities, 0f);
            if (requested != 0)
            {
                if (entities.TryGetValue(requested, out var target) && target.Kind == NetEntityKind.Player)
                    return requested;
                continue;
            }
            int first = 0;
            foreach (DemoRosterEntry entry in roster)
            {
                int id = DemoPlayback.RemapId(entry.NetId);
                if (ReplayFollowWire.IsFollowableId(id) && (first == 0 || id < first)
                    && entities.TryGetValue(id, out var body) && body.Kind == NetEntityKind.Player)
                    first = id;
            }
            if (first != 0)
                return first;
        }
        return 0;
    }

    /// <summary>Scan <paramref name="playback"/> (a fresh one: it is seeked and played) from <paramref name="from"/> to
    /// <paramref name="to"/> demo seconds.</summary>
    public static CaptureAssetList Scan(DemoPlayback playback, double from, double to)
    {
        ArgumentNullException.ThrowIfNull(playback);
        var models = new SortedSet<CaptureModelUse>(ModelOrder.Instance);
        var sounds = new SortedSet<string>(StringComparer.Ordinal);
        var effectIds = new SortedSet<int>();
        var effectNames = new SortedSet<string>(StringComparer.Ordinal);
        bool truncated = false;

        from = double.IsFinite(from) ? Math.Max(0, from) : 0;
        to = double.IsFinite(to) ? Math.Min(to, playback.Duration) : playback.Duration;
        var entities = new Dictionary<int, NetEntityState>();
        var events = new List<DemoEventPacket>();
        var soundScratch = new List<SoundWire>();
        playback.Interpolate = false;
        if (to > from && playback.Seek(from))
        {
            playback.SetSpeed(1f);
            playback.Paused = false;
            double tick = playback.TickSeconds > 0 ? playback.TickSeconds : 1.0 / 72;
            for (int step = 0; step <= MaxSteps; step++)
            {
                entities.Clear();
                playback.CopyEntities(entities, 0f);
                foreach (NetEntityState e in entities.Values)
                {
                    if (string.IsNullOrEmpty(e.Model) || e.Model.Length > MaxNameLength)
                        continue;
                    bool player = e.Kind is NetEntityKind.Player or NetEntityKind.Body;
                    truncated |= !AddBounded(models, new CaptureModelUse(e.Model, Math.Max(0, e.Skin), player));
                }
                events.Clear();
                playback.DrainEvents(events);
                foreach (DemoEventPacket packet in events)
                {
                    switch (DemoEventIndex.Classify(packet.Data))
                    {
                        case DemoEventKind.SoundBundle:
                            soundScratch.Clear();
                            DemoEventIndex.ReadSounds(packet.Data, soundScratch);
                            foreach (SoundWire s in soundScratch)
                                if (!s.Stop && !string.IsNullOrEmpty(s.Sample) && s.Sample.Length <= MaxNameLength)
                                    truncated |= !AddBounded(sounds, s.Sample);
                            break;
                        case DemoEventKind.EffectBundle:
                            truncated |= !ReadEffects(packet.Data, effectIds, effectNames);
                            break;
                    }
                }
                double t = playback.Time;
                if (t >= to || playback.EndReached)
                    break;
                // Land exactly on the clip end rather than a tick past it: nothing after the clip is preloaded.
                playback.AdvanceTo(Math.Min(to, from + (step + 1) * tick));
                if (playback.Time <= t)
                    break; // the playhead did not move (end of the recording): done
            }
        }
        return new CaptureAssetList
        {
            Models = models.ToArray(),
            Sounds = sounds.ToArray(),
            EffectIds = effectIds.ToArray(),
            EffectNames = effectNames.ToArray(),
            Truncated = truncated,
        };
    }

    // EventBundle: control byte, ushort count, then per record ushort effect id, ushort body length, body. A by-name
    // record (EffectNetProtocol.ByNameSentinelId) starts its body with the effectinfo name. Returns false when a list
    // hit its cap.
    private static bool ReadEffects(byte[] packet, SortedSet<int> ids, SortedSet<string> names)
    {
        const int ByName = 0xFFFF; // EffectNetProtocol.ByNameSentinelId (VortexArena.Common; mirrored, tested)
        bool fits = true;
        var r = new BitReader(packet.AsSpan(1));
        int count = r.ReadUShort();
        for (int i = 0; i < count && !r.BadRead; i++)
        {
            int id = r.ReadUShort();
            int length = r.ReadUShort();
            ReadOnlySpan<byte> body = r.ReadBytes(length);
            if (r.BadRead)
                break;
            if (id == ByName)
            {
                var b = new BitReader(body);
                string name = b.ReadString();
                if (!b.BadRead && name.Length is > 0 and <= MaxNameLength)
                    fits &= AddBounded(names, name);
            }
            else if (id != AttachedDamageWire.EffectRecordId)
            {
                fits &= AddBounded(ids, id);
            }
        }
        return fits;
    }

    private static bool AddBounded<T>(SortedSet<T> set, T item)
    {
        if (set.Count >= MaxPerKind && !set.Contains(item))
            return false;
        set.Add(item);
        return true;
    }

    private sealed class ModelOrder : IComparer<CaptureModelUse>
    {
        public static readonly ModelOrder Instance = new();

        public int Compare(CaptureModelUse a, CaptureModelUse b)
        {
            int c = string.CompareOrdinal(a.Model, b.Model);
            if (c != 0)
                return c;
            c = a.Skin.CompareTo(b.Skin);
            return c != 0 ? c : a.Player.CompareTo(b.Player);
        }
    }
}

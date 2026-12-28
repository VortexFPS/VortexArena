using System;

namespace VortexArena.Net.Replay;

/// <summary>
/// [T76] The viewer-side half of the "same picture after any seek" guarantee (spec §7), as the operations a viewer
/// must provide. The Godot client implements it in <c>NetGame.Replay.cs</c> over <c>ClientWorld</c>, the HUD feeds
/// and the spectator camera; tests implement it with a recorder.
/// </summary>
public interface IReplayPresentationSink
{
    /// <summary>Drop everything that belongs to the old instant: particles, decals, gibs, casings, beams, one-shot
    /// sounds, the kill feed, centerprints, queued announcements, damage numbers.</summary>
    void ClearTransients(ReplayDiscontinuityKind kind);

    /// <summary>Tell the spectator camera the timeline jumped, so it snaps to its target instead of gliding (the glide
    /// crosses walls). The Godot client forwards this to <c>CameraDirectorHost.TimelineDiscontinuity()</c>; it is a
    /// replay-to-camera signal only, and a camera cut never comes back the other way into
    /// <see cref="ClearTransients"/>.</summary>
    void CameraCut();

    /// <summary>Re-apply one recorded notification packet silently (no announcer, no sound, no particles),
    /// <paramref name="ageSeconds"/> into its lifetime.</summary>
    void RebuildPacket(byte[] packet, float ageSeconds);

    /// <summary>All rebuild packets for this discontinuity were applied. The hook for state that cannot be rebuilt
    /// from the notification window yet — active looping sounds need format v3's loop-sound index (T78).</summary>
    void RebuildFinished(in ReplayDiscontinuity discontinuity);
}

/// <summary>
/// Applies a decoded <see cref="ReplayDiscontinuityMarker"/> to an <see cref="IReplayPresentationSink"/> in the one
/// order that is correct: clear, cut, then rebuild oldest first. Also drops a marker it has already applied (same or
/// older generation), so a relay that re-sends its last marker to a late joiner cannot wipe a viewer twice.
/// </summary>
public sealed class ReplayPresentationReset
{
    private int _lastGeneration = int.MinValue;

    /// <summary>The generation of the last marker applied, or null before the first one.</summary>
    public int? LastGeneration => _lastGeneration == int.MinValue ? null : _lastGeneration;

    /// <summary>Forget the applied generation (a new replay session restarts generations at 1).</summary>
    public void Reset() => _lastGeneration = int.MinValue;

    /// <summary>Apply <paramref name="marker"/>. Returns false when it was a duplicate and nothing happened.</summary>
    public bool Apply(ReplayDiscontinuityMarker marker, IReplayPresentationSink sink)
    {
        ArgumentNullException.ThrowIfNull(marker);
        ArgumentNullException.ThrowIfNull(sink);
        ReplayDiscontinuity d = marker.Discontinuity;
        if (_lastGeneration != int.MinValue && d.Generation <= _lastGeneration)
            return false;
        _lastGeneration = d.Generation;

        if (ReplayDiscontinuityPolicy.ClearsTransients(d.Kind))
            sink.ClearTransients(d.Kind);
        if (ReplayDiscontinuityPolicy.CutsCamera(d.Kind))
            sink.CameraCut();
        if (ReplayDiscontinuityPolicy.RebuildsPresentation(d.Kind))
        {
            foreach (ReplayRebuildRecord r in marker.Rebuild)
                sink.RebuildPacket(r.Packet, r.AgeSeconds);
            sink.RebuildFinished(d);
        }
        return true;
    }
}

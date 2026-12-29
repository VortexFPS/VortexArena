using System;
using System.Buffers.Binary;

namespace VortexArena.Net.Demo;

/// <summary>
/// [T78] When a replay host re-sends the recorded match clock (<see cref="IReplayStateSource.RebasedMatchState"/>), and
/// with what game start. The rebased game start follows DemoPlayback's clock offset, which while paused or slowed is
/// re-derived about every tick (that is what freezes or slows the timer), so "resend whenever it moved" would mean a
/// reliable packet to every viewer some 18 times a second for as long as a pause lasts. The live path sends once a
/// second.
///
/// <para>While the clock is FROZEN (paused, rewinding, held at the end) the viewer's timer still counts its own clock
/// forward between packets, so a frozen display needs a resend before that count reaches the next whole second. The
/// game start sent then is biased so the viewer's elapsed time sits in the middle of the true whole second
/// (<see cref="FrozenBiasSeconds"/>): the displayed seconds stay right for <see cref="FrozenResendSeconds"/> whatever
/// the true sub-second phase, a viewer whose HUD clock trails the snapshot clock a little included. A resend every
/// 0.4 s instead of every tick, and no flicker between two seconds at a boundary, which the per-tick resend had.</para>
///
/// <para>While RUNNING the start only moves when the speed is not 1× (and by up to a tick at 1×, which the threshold
/// ignores); drift resends are rate-limited to <see cref="DriftResendSeconds"/>, except a jump of a second or more (a
/// seek), which goes at once. Any change of the rest of the block (warmup, intermission, overtime...) goes at once,
/// and a 1 s heartbeat serves late joiners, like the live send. Godot-free so the policy is tested directly.</para>
/// </summary>
public sealed class ReplayMatchClockGate
{
    public const float HeartbeatSeconds = 1f;
    public const float FrozenResendSeconds = 0.4f;
    public const float FrozenBiasSeconds = 0.5f;
    public const float DriftResendSeconds = 0.25f;
    public const float DriftThresholdSeconds = 0.05f;
    public const float JumpSeconds = 1f;

    private byte[]? _last;          // the block last sent, as rebased (true game start)
    private bool _lastFrozen;
    private float _lastSentAt = float.NegativeInfinity;
    private float _nextDue = float.NegativeInfinity;

    /// <summary>Forget what was sent (a new replay, or every viewer must get the next block now).</summary>
    public void Reset()
    {
        _last = null;
        _lastSentAt = float.NegativeInfinity;
        _nextDue = float.NegativeInfinity;
    }

    /// <summary>The packet to send at <paramref name="now"/> (the replay world's clock) for the rebased block
    /// <paramref name="rebased"/>, or null when nothing needs to go out.</summary>
    public byte[]? Next(byte[] rebased, float now, bool frozen)
    {
        float start = DemoStateIndex.MatchStateGameStart(rebased);
        bool restChanged = _last is null || frozen != _lastFrozen || _last.Length != rebased.Length
            || !_last.AsSpan(DemoStateIndex.MatchStateGameStartOffset + 4)
                .SequenceEqual(rebased.AsSpan(DemoStateIndex.MatchStateGameStartOffset + 4));
        if (!restChanged && now < _nextDue)
        {
            float lastStart = DemoStateIndex.MatchStateGameStart(_last!);
            if (frozen)
            {
                // A paused seek or single step can change the displayed second before the heartbeat.
                if (MathF.Floor(now - start) == MathF.Floor(_lastSentAt - lastStart))
                    return null;
            }
            else
            {
                float drift = MathF.Abs(start - lastStart);
                if (!(drift >= JumpSeconds || (drift >= DriftThresholdSeconds && now - _lastSentAt >= DriftResendSeconds)))
                    return null;
            }
        }

        _last = rebased;
        _lastFrozen = frozen;
        _lastSentAt = now;
        _nextDue = now + (frozen ? FrozenResendSeconds : HeartbeatSeconds);
        if (!frozen || !float.IsFinite(start) || now - start < 0f)
            return rebased;
        // Frozen: the viewer's elapsed time at this instant becomes the middle of the true whole second.
        float elapsed = now - start;
        byte[] packet = (byte[])rebased.Clone();
        BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(DemoStateIndex.MatchStateGameStartOffset, 4),
            now - (MathF.Floor(elapsed) + FrozenBiasSeconds));
        return packet;
    }
}

using System;
using System.Collections.Generic;

namespace VortexArena.Net;

/// <summary>
/// One direction of an artificially bad network link, for testing netcode on one machine: it holds packets
/// for a set time, varies that time, and loses some of them. The transport pushes every packet in and takes
/// out the ones that are due.
///
/// It keeps the promises the real transport makes. Packets of one channel never overtake each other, and a
/// reliable packet is never lost: "losing" one only makes it late by a resend, which also holds back the
/// reliable packets behind it.
///
/// Time comes from the caller, so tests can drive it with a fake clock. Not thread-safe: the transport is
/// main-thread only.
/// </summary>
public sealed class SimulatedLink
{
    private readonly record struct Held(double Due, int Channel, bool Reliable, byte[] Data);

    private readonly Queue<Held> _reliable = new();
    private readonly Queue<Held> _unreliable = new();
    private readonly Random _random;
    private double _lastReliableDue, _lastUnreliableDue;
    private float _delay, _jitter, _loss;

    /// <summary>Time a lost reliable packet takes to be sent again, on top of the link's own delay, in seconds.</summary>
    public const double MinResendSeconds = 0.03;

    public SimulatedLink(int seed = 1) => _random = new Random(seed);

    /// <summary>True when the link changes anything: packets must go through it while this is set, and while any are still held.</summary>
    public bool Enabled => _delay > 0f || _jitter > 0f || _loss > 0f;

    /// <summary>Packets waiting to come out.</summary>
    public int HeldCount => _reliable.Count + _unreliable.Count;

    /// <summary>True when the caller can bypass the link: it is off and empty.</summary>
    public bool Idle => !Enabled && HeldCount == 0;

    /// <summary>Unreliable packets thrown away so far.</summary>
    public int Lost { get; private set; }

    /// <summary>Set the one-way delay and extra random delay in seconds, and the share of packets lost (0 to 1).</summary>
    public void Configure(float delaySeconds, float jitterSeconds, float loss)
    {
        _delay = float.IsFinite(delaySeconds) ? Math.Clamp(delaySeconds, 0f, 2f) : 0f;
        _jitter = float.IsFinite(jitterSeconds) ? Math.Clamp(jitterSeconds, 0f, 2f) : 0f;
        _loss = float.IsFinite(loss) ? Math.Clamp(loss, 0f, 0.95f) : 0f;
    }

    /// <summary>Put a packet on the link at time <paramref name="now"/>. The array is kept, not copied.</summary>
    public void Push(double now, int channel, bool reliable, byte[] data)
    {
        double due = now + _delay + (_jitter > 0f ? _random.NextDouble() * _jitter : 0.0);
        bool lost = _loss > 0f && _random.NextDouble() < _loss;
        if (reliable)
        {
            double resend = Math.Max(MinResendSeconds, 2.0 * _delay);
            while (lost)
            {
                due += resend;
                lost = _random.NextDouble() < _loss;
            }
            _lastReliableDue = due = Math.Max(due, _lastReliableDue);
            _reliable.Enqueue(new Held(due, channel, true, data));
            return;
        }
        if (lost)
        {
            Lost++;
            return;
        }
        _lastUnreliableDue = due = Math.Max(due, _lastUnreliableDue);
        _unreliable.Enqueue(new Held(due, channel, false, data));
    }

    /// <summary>Take the next packet that has arrived by <paramref name="now"/>, earliest first.</summary>
    public bool TryPop(double now, out int channel, out bool reliable, out byte[] data)
    {
        bool r = _reliable.TryPeek(out Held a) && a.Due <= now;
        bool u = _unreliable.TryPeek(out Held b) && b.Due <= now;
        if (!r && !u)
        {
            channel = 0;
            reliable = false;
            data = Array.Empty<byte>();
            return false;
        }
        Held next = r && (!u || a.Due <= b.Due) ? _reliable.Dequeue() : _unreliable.Dequeue();
        channel = next.Channel;
        reliable = next.Reliable;
        data = next.Data;
        return true;
    }
}

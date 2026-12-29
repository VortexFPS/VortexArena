using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using VortexArena.Common.Services;

namespace VortexArena.Net;

/// <summary>
/// Canonical cvar names, defaults, presets, and config reader for synthetic network latency, jitter,
/// packet loss, and packet duplication (<c>net_fakelag*</c> / <c>net_fakeloss*</c> / <c>net_fakeduplicate</c>).
/// </summary>
public static class NetLagCvars
{
    public const string FakeLag = "net_fakelag";
    public const string LocalPingAlias = "cl_netlocalping";
    public const string FakeLagJitter = "net_fakelag_jitter";
    public const string FakeLoss = "net_fakeloss";
    public const string FakeLossSend = "net_fakeloss_send";
    public const string FakeLossReceive = "net_fakeloss_receive";
    public const string FakeDuplicate = "net_fakeduplicate";

    public const float MaxFakeLagMs = 1000f;
    public const float MaxJitterMs = 500f;
    public const float MaxPercent = 100f;

    public const string PresetOff = "off";
    public const string Preset40Ms = "40ms";
    public const string Preset80Ms = "80ms";
    public const string Preset150Ms = "150ms";
    public const string PresetPoorWifi = "wifi";
    public const string PresetCustom = "custom";

    /// <summary>Register all network simulation cvars with default 0 (zero overhead when inactive).</summary>
    public static void RegisterDefaults(ICvarService cvars)
    {
        if (cvars is null)
            return;

        cvars.Register(FakeLag, "0", CvarFlags.None,
            "simulated round-trip ping time in milliseconds (0-1000); split evenly across send and receive");
        cvars.Register(LocalPingAlias, "0", CvarFlags.None,
            "alias for net_fakelag: simulated local round-trip ping in milliseconds (0-1000)");
        cvars.Register(FakeLagJitter, "0", CvarFlags.None,
            "simulated round-trip latency jitter in milliseconds (0-500) applied on top of net_fakelag");
        cvars.Register(FakeLoss, "0", CvarFlags.None,
            "simulated symmetric unreliable packet loss percentage (0-100); combines with directional send/receive loss");
        cvars.Register(FakeLossSend, "0", CvarFlags.None,
            "simulated outgoing unreliable packet loss percentage (0-100)");
        cvars.Register(FakeLossReceive, "0", CvarFlags.None,
            "simulated incoming unreliable packet loss percentage (0-100)");
        cvars.Register(FakeDuplicate, "0", CvarFlags.None,
            "simulated unreliable packet duplication percentage (0-100)");
    }

    /// <summary>Read and clamp the live synthetic network condition settings from <paramref name="cvars"/>.</summary>
    public static NetSimConfig ReadConfig(ICvarService? cvars)
    {
        if (cvars is null)
            return default;

        float lag = cvars.GetFloat(FakeLag);
        float aliasLag = cvars.GetFloat(LocalPingAlias);
        if (lag <= 0f && aliasLag > 0f)
            lag = aliasLag;

        float jitter = cvars.GetFloat(FakeLagJitter);
        float symLoss = cvars.GetFloat(FakeLoss);
        float sendLoss = cvars.GetFloat(FakeLossSend);
        float recvLoss = cvars.GetFloat(FakeLossReceive);
        float dup = cvars.GetFloat(FakeDuplicate);

        // Prediction diagnostics use round-trip milliseconds and fractional loss. Prefer explicit fake-lag settings.
        if (lag == 0f) lag = cvars.GetFloat("net_sim_latency");
        if (jitter == 0f) jitter = cvars.GetFloat("net_sim_jitter");
        if (symLoss == 0f) symLoss = 100f * cvars.GetFloat("net_sim_loss");
        return NetSimConfig.Create(lag, jitter, symLoss, sendLoss, recvLoss, dup);
    }

    /// <summary>Apply a named quick preset (0ms / 40ms / 80ms / 150ms / poor Wi-Fi) to <paramref name="cvars"/>.</summary>
    public static void ApplyPreset(ICvarService cvars, string presetId)
    {
        if (cvars is null)
            return;

        static string F(float v) => v.ToString("0.##", CultureInfo.InvariantCulture);
        switch (presetId)
        {
            case PresetOff:
                SetAll(cvars, 0f, 0f, 0f, 0f, 0f, 0f);
                break;
            case Preset40Ms:
                SetAll(cvars, 40f, 4f, 0f, 0f, 0f, 0f);
                break;
            case Preset80Ms:
                SetAll(cvars, 80f, 10f, 0f, 0f, 0f, 0f);
                break;
            case Preset150Ms:
                SetAll(cvars, 150f, 20f, 0f, 0f, 0f, 0f);
                break;
            case PresetPoorWifi:
                SetAll(cvars, 120f, 35f, 3f, 0f, 0f, 1f);
                break;
        }

        static void SetAll(ICvarService c, float lag, float jitter, float loss, float sendLoss, float recvLoss, float dup)
        {
            c.Set(FakeLag, F(lag));
            c.Set(LocalPingAlias, F(lag));
            c.Set(FakeLagJitter, F(jitter));
            c.Set(FakeLoss, F(loss));
            c.Set(FakeLossSend, F(sendLoss));
            c.Set(FakeLossReceive, F(recvLoss));
            c.Set(FakeDuplicate, F(dup));
        }
    }

    /// <summary>Identify which preset matches <paramref name="cfg"/>, or <see cref="PresetCustom"/>.</summary>
    public static string DetectPreset(in NetSimConfig cfg)
    {
        static bool Eq(float a, float b) => MathF.Abs(a - b) < 0.05f;
        if (!cfg.IsActive)
            return PresetOff;
        if (Eq(cfg.FakeLagMs, 40f) && Eq(cfg.JitterMs, 4f) && Eq(cfg.EffectiveSendLossPercent, 0f) && Eq(cfg.EffectiveReceiveLossPercent, 0f) && Eq(cfg.DuplicatePercent, 0f))
            return Preset40Ms;
        if (Eq(cfg.FakeLagMs, 80f) && Eq(cfg.JitterMs, 10f) && Eq(cfg.EffectiveSendLossPercent, 0f) && Eq(cfg.EffectiveReceiveLossPercent, 0f) && Eq(cfg.DuplicatePercent, 0f))
            return Preset80Ms;
        if (Eq(cfg.FakeLagMs, 150f) && Eq(cfg.JitterMs, 20f) && Eq(cfg.EffectiveSendLossPercent, 0f) && Eq(cfg.EffectiveReceiveLossPercent, 0f) && Eq(cfg.DuplicatePercent, 0f))
            return Preset150Ms;
        if (Eq(cfg.FakeLagMs, 120f) && Eq(cfg.JitterMs, 35f) && Eq(cfg.EffectiveSendLossPercent, 3f) && Eq(cfg.EffectiveReceiveLossPercent, 3f) && Eq(cfg.DuplicatePercent, 1f))
            return PresetPoorWifi;
        return PresetCustom;
    }
}

/// <summary>Clamped immutable configuration snapshot for synthetic network impairment.</summary>
public readonly record struct NetSimConfig(
    float FakeLagMs,
    float JitterMs,
    float SymmetricLossPercent,
    float SendLossPercent,
    float ReceiveLossPercent,
    float DuplicatePercent)
{
    public static NetSimConfig Create(
        float fakeLagMs,
        float jitterMs = 0f,
        float symmetricLossPercent = 0f,
        float sendLossPercent = 0f,
        float receiveLossPercent = 0f,
        float duplicatePercent = 0f)
    {
        return new NetSimConfig(
            Math.Clamp(float.IsFinite(fakeLagMs) ? fakeLagMs : 0f, 0f, NetLagCvars.MaxFakeLagMs),
            Math.Clamp(float.IsFinite(jitterMs) ? jitterMs : 0f, 0f, NetLagCvars.MaxJitterMs),
            Math.Clamp(float.IsFinite(symmetricLossPercent) ? symmetricLossPercent : 0f, 0f, NetLagCvars.MaxPercent),
            Math.Clamp(float.IsFinite(sendLossPercent) ? sendLossPercent : 0f, 0f, NetLagCvars.MaxPercent),
            Math.Clamp(float.IsFinite(receiveLossPercent) ? receiveLossPercent : 0f, 0f, NetLagCvars.MaxPercent),
            Math.Clamp(float.IsFinite(duplicatePercent) ? duplicatePercent : 0f, 0f, NetLagCvars.MaxPercent));
    }

    /// <summary>One-way base latency in milliseconds (half of RTT <see cref="FakeLagMs"/>).</summary>
    public double OneWayBaseMs => FakeLagMs * 0.5;

    /// <summary>One-way jitter half-range in milliseconds (half of RTT <see cref="JitterMs"/>).</summary>
    public double OneWayJitterMs => JitterMs * 0.5;

    /// <summary>Combined send loss probability (0..100%), combining symmetric and outgoing loss independently.</summary>
    public float EffectiveSendLossPercent => CombinePercent(SymmetricLossPercent, SendLossPercent);

    /// <summary>Combined receive loss probability (0..100%), combining symmetric and incoming loss independently.</summary>
    public float EffectiveReceiveLossPercent => CombinePercent(SymmetricLossPercent, ReceiveLossPercent);

    /// <summary>True if any synthetic lag, jitter, loss, or duplication is active.</summary>
    public bool IsActive =>
        FakeLagMs > 0f || JitterMs > 0f || SymmetricLossPercent > 0f
        || SendLossPercent > 0f || ReceiveLossPercent > 0f || DuplicatePercent > 0f;

    /// <summary>Approximate average packet loss fraction (0..1) for loopback HUD/scoreboard readouts.</summary>
    public float CombinedLossFraction
    {
        get
        {
            float p = CombinePercent(EffectiveSendLossPercent, EffectiveReceiveLossPercent);
            return Math.Clamp(p / 100f, 0f, 1f);
        }
    }

    private static float CombinePercent(float a, float b)
    {
        if (a <= 0f) return Math.Clamp(b, 0f, 100f);
        if (b <= 0f) return Math.Clamp(a, 0f, 100f);
        double keep = (1.0 - a / 100.0) * (1.0 - b / 100.0);
        return (float)Math.Clamp((1.0 - keep) * 100.0, 0.0, 100.0);
    }
}

/// <summary>
/// Non-blocking time-ordered packet delay, jitter, loss, and duplication queue for one traffic direction
/// (client→server send OR server→client receive).
///
/// <para><b>Reliability safety:</b> Unreliable datagrams (inputs, snapshots, sounds) are dropped/duplicated
/// according to <c>net_fakeloss*</c> and <c>net_fakeduplicate</c>. Reliable packets (handshakes, chat,
/// scoreboards, control messages) are NEVER silently destroyed — they preserve FIFO ordering per queue and
/// instead experience a realistic retransmission delay bump when a loss event hits, keeping connections alive
/// while still feeling the stall of packet loss.</para>
///
/// <para><b>Zero-overhead when off:</b> Callers check <see cref="NetSimConfig.IsActive"/> and
/// <see cref="PendingCount"/>; when both are inactive/zero, packets bypass this queue completely.</para>
/// </summary>
public sealed class NetPacketDelayQueue : IDisposable
{
    private readonly struct QueuedPacket
    {
        public readonly double DeliverAtMs;
        public readonly long Sequence;
        public readonly int PeerId;
        public readonly int Channel;
        public readonly byte[] Buffer;
        public readonly int Length;
        public readonly bool Reliable;

        public QueuedPacket(double deliverAtMs, long sequence, int peerId, int channel, byte[] buffer, int length, bool reliable)
        {
            DeliverAtMs = deliverAtMs;
            Sequence = sequence;
            PeerId = peerId;
            Channel = channel;
            Buffer = buffer;
            Length = length;
            Reliable = reliable;
        }
    }

    private readonly object _gate = new();
    private readonly List<QueuedPacket> _pending = new(64);
    private readonly List<QueuedPacket> _readyScratch = new(64);
    private readonly Random _rng;
    private long _nextSeq;
    private double _lastReliableDeliverAtMs = double.NegativeInfinity;

    public long DelayedCount { get; private set; }
    public long DroppedCount { get; private set; }
    public long DuplicatedCount { get; private set; }

    public int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    public NetPacketDelayQueue(int? seed = null)
    {
        _rng = seed.HasValue ? new Random(seed.Value) : new Random();
    }

    /// <summary>
    /// Enqueue a packet under <paramref name="config"/> at monotonic timestamp <paramref name="nowMs"/>.
    /// Returns true if the packet was queued (or duplicated), false if it was dropped by simulated loss.
    /// </summary>
    public bool Enqueue(
        int peerId,
        int channel,
        ReadOnlySpan<byte> payload,
        bool reliable,
        double nowMs,
        in NetSimConfig config,
        bool isSend)
    {
        if (payload.IsEmpty)
            return false;

        float lossPct = isSend ? config.EffectiveSendLossPercent : config.EffectiveReceiveLossPercent;
        double baseDelay = config.OneWayBaseMs;
        double jitterRange = config.OneWayJitterMs;

        lock (_gate)
        {
            bool lost = lossPct > 0f && (lossPct >= 100f || _rng.NextDouble() * 100.0 < lossPct);
            if (lost && !reliable)
            {
                DroppedCount++;
                return false;
            }

            double jitter = jitterRange > 0.0 ? (_rng.NextDouble() * 2.0 - 1.0) * jitterRange : 0.0;
            double delay = Math.Max(0.0, baseDelay + jitter);
            if (lost && reliable)
            {
                // Reliable channel retransmission simulation: add ~1 RTT (min 35ms) instead of breaking the stream.
                delay += Math.Max(35.0, config.FakeLagMs > 0f ? config.FakeLagMs : 50.0);
            }

            double deliverAt = nowMs + delay;
            if (reliable)
            {
                if (deliverAt < _lastReliableDeliverAtMs)
                    deliverAt = _lastReliableDeliverAtMs;
                _lastReliableDeliverAtMs = deliverAt;
            }

            EnqueueCopyLocked(deliverAt, peerId, channel, payload, reliable);
            DelayedCount++;

            if (!reliable && config.DuplicatePercent > 0f &&
                (config.DuplicatePercent >= 100f || _rng.NextDouble() * 100.0 < config.DuplicatePercent))
            {
                double dupExtra = 1.0 + _rng.NextDouble() * 14.0;
                EnqueueCopyLocked(deliverAt + dupExtra, peerId, channel, payload, reliable: false);
                DuplicatedCount++;
            }

            return true;
        }
    }

    /// <summary>Deliver all packets whose scheduled release time is at or before <paramref name="nowMs"/>.</summary>
    public int DrainDue(double nowMs, Action<int, int, ReadOnlySpan<byte>, bool> deliver)
    {
        if (deliver is null)
            return 0;

        _readyScratch.Clear();
        lock (_gate)
        {
            if (_pending.Count == 0)
                return 0;

            int writeIdx = 0;
            for (int i = 0; i < _pending.Count; i++)
            {
                QueuedPacket pkt = _pending[i];
                if (pkt.DeliverAtMs <= nowMs)
                    _readyScratch.Add(pkt);
                else
                    _pending[writeIdx++] = pkt;
            }
            if (writeIdx < _pending.Count)
                _pending.RemoveRange(writeIdx, _pending.Count - writeIdx);
        }

        if (_readyScratch.Count == 0)
            return 0;

        if (_readyScratch.Count > 1)
        {
            _readyScratch.Sort(static (a, b) =>
            {
                int cmp = a.DeliverAtMs.CompareTo(b.DeliverAtMs);
                return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
            });
        }

        int count = _readyScratch.Count;
        for (int i = 0; i < count; i++)
        {
            QueuedPacket pkt = _readyScratch[i];
            try
            {
                deliver(pkt.PeerId, pkt.Channel, pkt.Buffer.AsSpan(0, pkt.Length), pkt.Reliable);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pkt.Buffer);
            }
        }
        _readyScratch.Clear();
        return count;
    }

    /// <summary>Immediately deliver every pending packet in order (used when fake lag is switched back to 0).</summary>
    public int FlushAll(Action<int, int, ReadOnlySpan<byte>, bool> deliver)
        => DrainDue(double.PositiveInfinity, deliver);

    /// <summary>Drop all pending packets and return pooled buffers to <see cref="ArrayPool{T}"/>.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            for (int i = 0; i < _pending.Count; i++)
                ArrayPool<byte>.Shared.Return(_pending[i].Buffer);
            _pending.Clear();
            _lastReliableDeliverAtMs = double.NegativeInfinity;
        }
    }

    public void Dispose() => Clear();

    private void EnqueueCopyLocked(double deliverAtMs, int peerId, int channel, ReadOnlySpan<byte> payload, bool reliable)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(buf);
        _pending.Add(new QueuedPacket(deliverAtMs, _nextSeq++, peerId, channel, buf, payload.Length, reliable));
    }
}

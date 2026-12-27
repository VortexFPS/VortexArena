using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VortexArena.Net;

/// <summary>
/// Server-side delta-compression history for ONE client — the C# successor to DP's per-client entity-delta
/// state (<c>EntityFrame</c>/<c>EntityState</c> baseline tracking). Each tick the server encodes the world's
/// entity set as a delta against the snapshot this client last <em>acked</em> (so a lost datagram never
/// corrupts the stream: the server keeps deltaing against the last confirmed baseline until a newer one is
/// acked). Only entities that spawned, changed a field, or were removed cost bytes — an idle world is nearly
/// free, versus the previous "every entity, every field, every tick" full snapshot.
///
/// Wire layout written by <see cref="EncodeSnapshot"/> (and read by <see cref="ClientSnapshotHistory"/>):
/// <code>
///   ushort snapshotSeq      // this snapshot's sequence (the client acks it)
///   ushort baselineSeq      // the snapshot it was delta'd against (0 = full / no baseline)
///   ushort removedCount; removedCount × ushort entnum            // entities gone since the baseline
///   ushort changedCount; changedCount × (ushort entnum + EntityStateCodec delta)  // spawns + updates
/// </code>
/// </summary>
public sealed class ServerSnapshotHistory
{
    /// <summary>How many recent snapshots to retain as possible baselines (~0.9s at 72 Hz).</summary>
    public const int Capacity = 64;

    private const int DirectIndexLimit = 4096;

    private struct Entry
    {
        public int Key;
        public NetEntityState State;
    }

    private sealed class SnapshotSlot
    {
        public ushort Seq;
        public Entry[] Entries = Array.Empty<Entry>();
        public int Count;
        public int[]? DirectIndex; // lazy-allocated on first use for 0 <= entnum < DirectIndexLimit
        public Dictionary<int, int>? Overflow;

        public void EnsureDirectIndex()
        {
            if (DirectIndex is not null)
                return;
            DirectIndex = new int[DirectIndexLimit];
            Array.Fill(DirectIndex, -1);
        }

        public void Clear()
        {
            int[]? idx = DirectIndex;
            Entry[] entries = Entries;
            int n = Count;
            if (idx is not null)
            {
                for (int i = 0; i < n; i++)
                {
                    int k = entries[i].Key;
                    if ((uint)k < (uint)idx.Length)
                        idx[k] = -1;
                }
            }
            if (n > 0)
                Array.Clear(entries, 0, n);
            Overflow?.Clear();
            Count = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int IndexOf(int key)
        {
            int[]? idx = DirectIndex;
            if (idx is not null && (uint)key < (uint)idx.Length)
                return idx[key];
            if (Overflow is not null && Overflow.TryGetValue(key, out int oi))
                return oi;
            return -1;
        }

        public void EnsureEntryCapacity(int needed)
        {
            if (Entries.Length < needed)
            {
                int cap = Entries.Length == 0 ? 64 : Entries.Length;
                while (cap < needed) cap *= 2;
                Array.Resize(ref Entries, cap);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int key, in NetEntityState state)
        {
            int pos = Count;
            if (pos >= Entries.Length)
                EnsureEntryCapacity(pos + 1);
            Entries[pos].Key = key;
            Entries[pos].State = state;
            Count = pos + 1;
            int[] idx = DirectIndex!;
            if ((uint)key < (uint)idx.Length)
                idx[key] = pos;
            else
                (Overflow ??= new Dictionary<int, int>())[key] = pos;
        }
    }

    private readonly SnapshotSlot[] _ring;
    private ushort _ackedSeq; // the newest snapshot this client confirmed receiving (0 = none yet)
    private static readonly NetEntityState s_emptyTemplate = NetEntityState.Empty(0);

    public ServerSnapshotHistory()
    {
        _ring = new SnapshotSlot[Capacity];
        for (int i = 0; i < Capacity; i++)
            _ring[i] = new SnapshotSlot();
    }

    /// <summary>The newest snapshot sequence this client has acked (0 = none — next encode is a full snapshot).</summary>
    public ushort AckedSeq => _ackedSeq;

    /// <summary>Record that the client acked <paramref name="seq"/> (newest wins; stale acks ignored).</summary>
    public void Ack(ushort seq)
    {
        if (seq != 0 && IsNewer(seq, _ackedSeq))
            _ackedSeq = seq;
    }

    private SnapshotSlot? Lookup(ushort seq)
    {
        if (seq == 0) return null;
        SnapshotSlot slot = _ring[seq % Capacity];
        return slot.Seq == seq ? slot : null;
    }

    /// <summary>
    /// Encode <paramref name="current"/> (the world's networked entities this tick) as a delta against the
    /// client's last-acked snapshot, under the new sequence <paramref name="snapshotSeq"/>, and retain it as a
    /// future baseline. Falls back to a full snapshot when no usable baseline is held.
    /// </summary>
    /// <summary>Zero-boxing fast overload for concrete <see cref="Dictionary{TKey, TValue}"/> entity sets.</summary>
    public void EncodeSnapshot(BitWriter w, Dictionary<int, NetEntityState> current, ushort snapshotSeq, int excludeEntNum = -1)
    {
        SnapshotSlot? baseline = Lookup(_ackedSeq);
        ushort baselineSeq = baseline is null ? (ushort)0 : _ackedSeq;
        SnapshotSlot store = _ring[snapshotSeq % Capacity];
        bool singlePassStore = !ReferenceEquals(store, baseline);

        w.WriteUShort(snapshotSeq);
        w.WriteUShort(baselineSeq);

        int removedAt = w.Length;
        w.WriteUShort(0);
        int removed = 0;
        if (baseline is not null)
        {
            Entry[] bEntries = baseline.Entries;
            int bCount = baseline.Count;
            for (int i = 0; i < bCount; i++)
            {
                int k = bEntries[i].Key;
                if (k != excludeEntNum && !current.ContainsKey(k))
                {
                    w.WriteUShort(k);
                    removed++;
                }
            }
        }
        w.PatchUShortAt(removedAt, removed);

        if (singlePassStore)
        {
            store.Seq = snapshotSeq;
            store.EnsureDirectIndex();
            store.Clear();
            store.EnsureEntryCapacity(current.Count);
        }

        int changedAt = w.Length;
        w.WriteUShort(0);
        int changed = 0;
        if (baseline is not null)
        {
            Entry[] bEntries = baseline.Entries;
            foreach (KeyValuePair<int, NetEntityState> kv in current)
            {
                int key = kv.Key;
                if (key == excludeEntNum)
                    continue;
                NetEntityState cur = kv.Value;
                if (singlePassStore)
                    store.Add(key, in cur);
                int bIdx = baseline.IndexOf(key);
                EntityField mask = bIdx >= 0
                    ? NetEntityState.Diff(in bEntries[bIdx].State, in cur)
                    : NetEntityState.Diff(in s_emptyTemplate, in cur);
                if (mask == EntityField.None)
                    continue;
                w.WriteUShort(key);
                EntityStateCodec.WriteDelta(w, in cur, mask);
                changed++;
            }
        }
        else
        {
            foreach (KeyValuePair<int, NetEntityState> kv in current)
            {
                int key = kv.Key;
                if (key == excludeEntNum)
                    continue;
                NetEntityState cur = kv.Value;
                if (singlePassStore)
                    store.Add(key, in cur);
                EntityField mask = NetEntityState.Diff(in s_emptyTemplate, in cur);
                if (mask == EntityField.None)
                    continue;
                w.WriteUShort(key);
                EntityStateCodec.WriteDelta(w, in cur, mask);
                changed++;
            }
        }
        w.PatchUShortAt(changedAt, changed);

        if (!singlePassStore)
        {
            store.Seq = snapshotSeq;
            store.EnsureDirectIndex();
            store.Clear();
            store.EnsureEntryCapacity(current.Count);
            foreach (KeyValuePair<int, NetEntityState> kv in current)
            {
                if (kv.Key == excludeEntNum) continue;
                NetEntityState cur = kv.Value;
                store.Add(kv.Key, in cur);
            }
        }
    }

    public void EncodeSnapshot(BitWriter w, IReadOnlyDictionary<int, NetEntityState> current, ushort snapshotSeq, int excludeEntNum = -1)
    {
        if (current is Dictionary<int, NetEntityState> concrete)
        {
            EncodeSnapshot(w, concrete, snapshotSeq, excludeEntNum);
            return;
        }
        SnapshotSlot? baseline = Lookup(_ackedSeq);
        ushort baselineSeq = baseline is null ? (ushort)0 : _ackedSeq;
        SnapshotSlot store = _ring[snapshotSeq % Capacity];
        bool singlePassStore = !ReferenceEquals(store, baseline);

        w.WriteUShort(snapshotSeq);
        w.WriteUShort(baselineSeq);

        // removed: present in the baseline but gone now.
        int removedAt = w.Length;
        w.WriteUShort(0);
        int removed = 0;
        if (baseline is not null)
        {
            Entry[] bEntries = baseline.Entries;
            int bCount = baseline.Count;
            for (int i = 0; i < bCount; i++)
            {
                int k = bEntries[i].Key;
                if (k != excludeEntNum && !current.ContainsKey(k))
                {
                    w.WriteUShort(k);
                    removed++;
                }
            }
        }
        w.PatchUShortAt(removedAt, removed);

        if (singlePassStore)
        {
            store.Seq = snapshotSeq;
            store.EnsureDirectIndex();
            store.Clear();
            store.EnsureEntryCapacity(current.Count);
        }

        // changed: spawned (absent in baseline) or any field differs.
        int changedAt = w.Length;
        w.WriteUShort(0);
        int changed = 0;
        foreach (KeyValuePair<int, NetEntityState> kv in current)
        {
            int key = kv.Key;
            if (key == excludeEntNum)
                continue; // the recipient's own entity — it predicts that locally, never interpolated
            NetEntityState cur = kv.Value;
            if (singlePassStore)
                store.Add(key, in cur);
            int bIdx = baseline is not null ? baseline.IndexOf(key) : -1;
            EntityField mask = bIdx >= 0
                ? NetEntityState.Diff(in baseline!.Entries[bIdx].State, in cur)
                : NetEntityState.Diff(in s_emptyTemplate, in cur);
            if (mask == EntityField.None)
                continue; // unchanged — costs nothing
            w.WriteUShort(key);
            EntityStateCodec.WriteDelta(w, in cur, mask);
            changed++;
        }
        w.PatchUShortAt(changedAt, changed);

        // retain this snapshot as a future baseline (reuse the ring slot's flat arrays — no per-tick allocation).
        if (!singlePassStore)
        {
            store.Seq = snapshotSeq;
            store.EnsureDirectIndex();
            store.Clear();
            store.EnsureEntryCapacity(current.Count);
            foreach (KeyValuePair<int, NetEntityState> kv in current)
            {
                if (kv.Key == excludeEntNum) continue;
                NetEntityState cur = kv.Value;
                store.Add(kv.Key, in cur);
            }
        }
    }

    /// <summary>Sequence comparison that tolerates 16-bit wraparound (a is newer than b).</summary>
    public static bool IsNewer(ushort a, ushort b) => (ushort)(a - b) < 0x8000;
}

/// <summary>
/// Client-side delta-decompression history — the inverse of <see cref="ServerSnapshotHistory"/>. Keeps a ring
/// of recently decoded snapshots so an incoming delta can be reconstructed against the baseline the server
/// named, then exposes the freshly decoded entity set for rendering/interpolation. Tracks the newest decoded
/// sequence so the client can ack it back to the server (closing the delta loop).
/// </summary>
public sealed class ClientSnapshotHistory
{
    private readonly (ushort Seq, Dictionary<int, NetEntityState> Map)[] _ring;
    private Dictionary<int, NetEntityState> _decodeScratch = new();
    private static readonly NetEntityState s_emptyTemplate = NetEntityState.Empty(0);

    public ClientSnapshotHistory()
    {
        _ring = new (ushort, Dictionary<int, NetEntityState>)[ServerSnapshotHistory.Capacity];
        for (int i = 0; i < _ring.Length; i++)
            _ring[i] = (0, new Dictionary<int, NetEntityState>());
    }

    /// <summary>The newest snapshot sequence successfully decoded (0 = none); the client acks this to the server.</summary>
    public ushort LastDecodedSeq { get; private set; }

    /// <summary>
    /// True when an incoming snapshot is strictly older than the latest already-applied snapshot
    /// (for example a retransmitted reliable baseline/scoreboard snapshot arriving after newer unreliable
    /// snapshots under packet loss). An in-place server restart resets <paramref name="serverTime"/> while
    /// <paramref name="ackedSeq"/> keeps advancing, so a strictly newer <paramref name="ackedSeq"/> is
    /// always treated as fresh.
    /// </summary>
    public static bool IsStaleSnapshot(
        bool hasSnapshot, float serverTime, float latestServerTime, uint ackedSeq, uint lastAckedSeq)
    {
        if (!hasSnapshot)
            return false;
        int ackDelta = unchecked((int)(ackedSeq - lastAckedSeq));
        return (serverTime < latestServerTime && ackDelta <= 0)
            || (serverTime == latestServerTime && ackDelta < 0);
    }

    private Dictionary<int, NetEntityState>? Lookup(ushort seq)
    {
        if (seq == 0) return null;
        ref var slot = ref _ring[seq % _ring.Length];
        return slot.Seq == seq ? slot.Map : null;
    }

    /// <summary>
    /// Decode one snapshot frame: reconstruct the full entity set from the named baseline + the delta, retain
    /// it in the ring, and return it. The returned dictionary is the ring's own slot — read it this frame; it is
    /// reused after <see cref="ServerSnapshotHistory.Capacity"/> further snapshots. Returns null on a bad read
    /// (truncated/garbled packet) or when the named baseline is no longer held (a desync the server resolves by
    /// sending a full snapshot once this client stops acking the lost baseline).
    /// </summary>
    public Dictionary<int, NetEntityState>? DecodeSnapshot(ref BitReader r)
    {
        ushort snapshotSeq = (ushort)r.ReadUShort();
        ushort baselineSeq = (ushort)r.ReadUShort();
        if (r.BadRead)
            return null;

        Dictionary<int, NetEntityState>? baseline = Lookup(baselineSeq);
        if (baselineSeq != 0 && baseline is null)
            return null; // we no longer hold that baseline — wait for the server to send a full snapshot

        // Decode before replacing the ring slot. Its map may be the baseline when a slow client
        // acknowledges a snapshot exactly one ring behind, and must survive a failed decode.
        Dictionary<int, NetEntityState> result = _decodeScratch;
        result.Clear();
        if (baseline is not null)
        {
            result.EnsureCapacity(baseline.Count);
            foreach (KeyValuePair<int, NetEntityState> kv in baseline)
                result[kv.Key] = kv.Value;
        }

        int removed = r.ReadUShort();
        if (r.BadRead) return null;
        for (int i = 0; i < removed; i++)
        {
            int entnum = r.ReadUShort();
            if (r.BadRead) return null;
            result.Remove(entnum);
        }

        int changed = r.ReadUShort();
        if (r.BadRead) return null;
        for (int i = 0; i < changed; i++)
        {
            int entnum = r.ReadUShort();
            if (r.BadRead) return null;
            ref NetEntityState dst = ref CollectionsMarshal.GetValueRefOrAddDefault(result, entnum, out _);
            if (baseline is not null)
            {
                ref NetEntityState bRef = ref CollectionsMarshal.GetValueRefOrNullRef(baseline, entnum);
                if (!Unsafe.IsNullRef(ref bRef))
                    EntityStateCodec.ReadDeltaInto(ref r, in bRef, out dst);
                else
                    EntityStateCodec.ReadDeltaInto(ref r, in s_emptyTemplate, out dst);
            }
            else
            {
                EntityStateCodec.ReadDeltaInto(ref r, in s_emptyTemplate, out dst);
            }
            dst.EntNum = entnum;
            if (r.BadRead) return null;
        }

        if (r.BadRead) return null;
        ref var slot = ref _ring[snapshotSeq % _ring.Length];
        _decodeScratch = slot.Map;
        slot = (snapshotSeq, result);
        LastDecodedSeq = snapshotSeq;
        return result;
    }
}

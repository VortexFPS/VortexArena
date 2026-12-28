using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VortexArena.Net.Demo;

/// <summary>
/// The frame kinds a <c>.xgd</c> demo stream carries (see <see cref="DemoFormat"/> for the container layout).
/// </summary>
public enum DemoFrameType : byte
{
    /// <summary>Full entity-set snapshot (self-contained; the seek anchor). Written every
    /// <see cref="DemoRecorder.DefaultKeyframeIntervalSeconds"/> and on the first frame.</summary>
    Keyframe = 1,

    /// <summary>Delta entity snapshot against the immediately preceding frame's set (removed + changed lists,
    /// per-entity fields via <see cref="EntityStateCodec"/> — the same codec the live wire uses).</summary>
    Snapshot = 2,

    /// <summary>An opaque server→client event packet (effect/sound/notification bundle) recorded verbatim in its
    /// wire framing, re-broadcast by playback when the playhead crosses its timestamp.</summary>
    Event = 3,

    /// <summary>Reserved: a recorded client input command (not written by the server recorder; the format slot
    /// exists so a client-side input recording can share the container without a version bump).</summary>
    Input = 4,

    /// <summary>[T78, v3] One sticky state block (<see cref="DemoStateChannel"/>): byte channel + the block bytes.
    /// Written when the block changes and re-emitted right after every keyframe, so the latest one at or before a
    /// time is that channel's state there and a seek needs no backward scan.</summary>
    State = 5,

    /// <summary>[T78, v3] Per-player VIEW angles (<see cref="DemoFormat.EncodeViewAngles"/>): every player right
    /// after a keyframe, then only the players whose quantized angles changed.</summary>
    ViewAngles = 6,

    /// <summary>[match events] One <see cref="DemoMatchEvent"/> (a frag, a flag taken, a mega picked up) at the tick it
    /// happened. Playback does not replay it (it is not world state); it feeds the timeline's event strip, and it
    /// rides the relay uplink like any frame. Readers that predate it ignore the type.</summary>
    MatchEvent = 7,
}

/// <summary>One roster entry in the demo header — a player present when recording started (the spectate
/// target list + scoreboard seed for playback).</summary>
public readonly struct DemoRosterEntry
{
    public readonly int NetId;
    public readonly string Name;
    public readonly int Team;
    public readonly string Model;
    public readonly int Colormap;

    public DemoRosterEntry(int netId, string name, int team, string model, int colormap)
    {
        NetId = netId;
        Name = name ?? "";
        Team = team;
        Model = model ?? "";
        Colormap = colormap;
    }
}

/// <summary>
/// The demo file header — everything playback needs to boot a replay host without reading a single frame:
/// the map/gametype to load, the recording build's parity stamp (playback rejects a mismatch), the tick rate,
/// and the player roster. Duration/frame-count/index-offset are patched in by
/// <see cref="DemoFormat.Writer.Finish"/>; a crash leaves them 0 and the reader falls back to a frame scan.
/// </summary>
public sealed class DemoHeaderInfo
{
    public uint BuildParity;
    public float TickRate = 72f;
    public string MapName = "";
    public string Gametype = "";
    public long StartWallclockUnixMs;
    public float KeyframeIntervalSeconds = DemoRecorder.DefaultKeyframeIntervalSeconds;
    public List<DemoRosterEntry> Roster { get; } = new();

    /// <summary>The container version the file was written with (set by the reader; the writer always writes
    /// <see cref="DemoFormat.FormatVersion"/>). A v2 file plays with reduced features: no scoreboard, view angles,
    /// markers, loop index or asset manifest.</summary>
    public ushort FormatVersion = DemoFormat.FormatVersion;

    /// <summary>[T78, v3] Server (omniscient) or client (PVS-limited) recording. v2 files were all server demos.</summary>
    public DemoKind Kind = DemoKind.Server;

    /// <summary>[T78, v3] The net id of the player whose view a client demo recorded; -1 for a server demo.</summary>
    public int RecorderNetId = -1;

    /// <summary>[T78, v3] Lower-case hex SHA-256 of the map file the recording ran on, known at record start (the
    /// full asset manifest, which grows during the match, is a trailer). "" = unknown.</summary>
    public string MapHash = "";

    // Patched at Finish (0 while recording / after a crash — the reader then scans the frame stream).
    public uint FrameCount;
    public float DurationSeconds;
}

/// <summary>One decoded demo frame (the reader's unit of consumption).</summary>
public struct DemoFrame
{
    public DemoFrameType Type;
    public uint Tick;
    public float ServerTime;
    public byte[] Payload;
}

/// <summary>
/// The <c>.xgd</c> binary demo container (planning/specs/demo-replay-and-spectator.md §5) — the VortexArena
/// demo format. Own format, deliberately NOT DP <c>.dem</c>-compatible (ADR-0011); it records the server's
/// omniscient per-tick entity set (keyframe + delta via the live wire's <see cref="EntityStateCodec"/>) plus
/// the event bundles, so free-cam replay works everywhere in the map. Pure C# (no Godot types) so a headless
/// round-trip test can assert exactness.
///
/// <code>
/// Header (fixed part at offset 0 — the patch fields sit BEFORE the variable strings so Finish can seek them):
///   0  magic "XGDM"
///   4  ushort formatVersion        (= FormatVersion; the reader also takes 2)
///   6  uint   buildParity          (NetProtocol.BuildParity at record time; playback rejects a mismatch)
///  10  float  tickRate             (72)
///  14  float  keyframeInterval     (seconds)
///  18  uint   frameCount           (patched at Finish; 0 = truncated)
///  22  float  durationSeconds      (patched at Finish)
///  26  long   indexOffset          (patched at Finish; 0 = truncated → reader rebuilds by scanning)
///  34  long   startWallclockUnixMs
///  42  ushort blobLength, then: string mapName, string gametype,
///        byte rosterCount × (ushort netId, string name, sbyte team, string model, byte colormap)
///        v3: byte demoKind, int recorderNetId, string mapHash
/// Frame stream (one record per entry):
///   byte frameType, uint tick, float serverTime, int payloadLength, payload…
///     Keyframe:   ushort count × (ushort entnum + EntityStateCodec delta vs Empty)
///     Snapshot:   ushort removed × ushort id; ushort changed × (ushort entnum + delta vs the previous frame)
///     Event:      byte flags (bit0 = reliable channel) + the raw wire packet (leading NetControl byte included)
///     State (v3): byte channel + the block bytes (DemoStateChannel; re-emitted after every keyframe)
///     ViewAngles (v3): byte flags (bit0 = full set), ushort count × (ushort netId, ushort pitch16, ushort yaw16)
///   Per tick the order is: entity frame, view angles, state blocks, events.
/// Keyframe index (at indexOffset):
///   magic "XGDX", uint count × (float serverTime, uint tick, long frameOffset)
///   then the FINAL roster (v2): byte count × the header's roster-entry codec. The header roster is only
///   the players present when recording STARTED (it is written before the first frame and cannot grow);
///   clients who join mid-recording are appended to the recorder's roster and land here at Finish. The
///   reader prefers this block when the index is intact; a crash-truncated file falls back to the header
///   roster, exactly like the index falls back to a frame scan.
///   then (v3) the section trailer: magic "XGDT", ushort sectionCount × (ushort id, uint length, bytes):
///     1 Markers:   uint count × (uint id, uint tick, byte source, byte kind, string label, int authorNetId,
///                  float preSeconds, float postSeconds)
///     2 LoopIndex: uint count × (ushort sourceNetId, sbyte channel, string sample, float volume,
///                  float attenuation, float originX, originY, originZ, float start, float end)
///     3 Assets:    string mapName, string mapHash, ushort count × string model, ushort count × string sound
///   Unknown section ids are skipped by length, so a later minor addition does not break this reader. All of it
///   is plain container data (spec §16 rule 1): no wire codec, no registry order.
/// </code>
///
/// Strings are the <see cref="BitWriter.WriteString"/> convention (ushort UTF-8 byte length + bytes); all
/// integers are little-endian.
/// </summary>
public static partial class DemoFormat
{
    public const uint Magic = 0x4D444758;      // "XGDM" little-endian
    public const uint IndexMagic = 0x58444758; // "XGDX" little-endian
    public const uint TrailerMagic = 0x54444758; // "XGDT" little-endian — the v3 section trailer

    /// <summary>v2: Finish appends the FINAL roster after the keyframe index. v3 ([T78], the one batched bump of
    /// spec §15): DemoKind + recorder net id + map hash in the header, State and ViewAngles frames, and the section
    /// trailer (markers, loop-sound index, asset manifest).</summary>
    public const ushort FormatVersion = 3;

    /// <summary>The oldest version this build still reads (owner decision 2026-12-16: keep a v2 reader; old demos
    /// play with reduced features).</summary>
    public const ushort MinReadableVersion = 2;

    /// <summary>Trailer section ids (see the layout above).</summary>
    public const ushort SectionMarkers = 1;
    public const ushort SectionLoopIndex = 2;
    public const ushort SectionAssets = 3;

    // Fixed header offsets of the fields Finish patches (see the layout above).
    private const long FrameCountOffset = 18;
    private const long DurationOffset = 22;
    private const long IndexOffsetOffset = 26;

    /// <summary>
    /// Recorded entity ids live in the ORIGINAL match's id space; a replay host assigns its own small ids
    /// (1..N) to the live viewers. To keep the two spaces from colliding, playback offsets every recorded id
    /// below <see cref="LiveEntityIdBase"/> (a recorded player) by this at inject time — the remapped range
    /// [8192, 16384) sits above any live viewer id and below the non-player entity id base.
    /// </summary>
    public const int ReplayPlayerIdOffset = 8192;

    /// <summary>Mirror of <c>ServerNet.EntityNetBase</c> — the net-id floor of non-player entities. Recorded ids
    /// at or above it are already collision-free against live viewer ids (a replay world scans no entities of
    /// its own), so only ids below it are remapped.</summary>
    public const int LiveEntityIdBase = 16384;

    /// <summary>One keyframe-index entry: where in the file the keyframe for a given time/tick starts.</summary>
    public readonly struct KeyframeIndexEntry
    {
        public readonly float ServerTime;
        public readonly uint Tick;
        public readonly long Offset;

        public KeyframeIndexEntry(float serverTime, uint tick, long offset)
        {
            ServerTime = serverTime;
            Tick = tick;
            Offset = offset;
        }
    }

    // =====================================================================================
    //  Shared string codec (the BitWriter/BitReader convention, over a raw stream)
    // =====================================================================================

    internal static void WriteString(BinaryWriter w, string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            w.Write((ushort)0);
            return;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    internal static string ReadString(BinaryReader r)
    {
        int n = r.ReadUInt16();
        return n == 0 ? string.Empty : Encoding.UTF8.GetString(r.ReadBytes(n));
    }

    // One roster entry on disk (shared by the header blob and the v2 final-roster trailer).
    internal static void WriteRosterEntry(BinaryWriter w, in DemoRosterEntry e)
    {
        w.Write((ushort)e.NetId);
        WriteString(w, e.Name);
        w.Write((sbyte)e.Team);
        WriteString(w, e.Model);
        w.Write((byte)e.Colormap);
    }

    internal static DemoRosterEntry ReadRosterEntry(BinaryReader r)
    {
        int netId = r.ReadUInt16();
        string name = ReadString(r);
        int team = r.ReadSByte();
        string model = ReadString(r);
        int colormap = r.ReadByte();
        return new DemoRosterEntry(netId, name, team, model, colormap);
    }

    // =====================================================================================
    //  Entity-section payload codecs (shared by the recorder and playback)
    // =====================================================================================

    /// <summary>Encode a full entity set (a keyframe): every entity as a spawn-delta from Empty.</summary>
    public static void EncodeKeyframe(BitWriter w, IReadOnlyDictionary<int, NetEntityState> set)
    {
        w.WriteUShort(set.Count);
        foreach (KeyValuePair<int, NetEntityState> kv in set)
        {
            w.WriteUShort(kv.Key);
            EntityStateCodec.WriteDelta(w, NetEntityState.Empty(kv.Key), kv.Value);
        }
    }

    /// <summary>Decode a keyframe payload into <paramref name="into"/> (cleared first).</summary>
    public static void DecodeKeyframe(ReadOnlySpan<byte> payload, Dictionary<int, NetEntityState> into)
        => TryDecodeKeyframe(payload, into);

    internal static bool TryDecodeKeyframe(ReadOnlySpan<byte> payload, Dictionary<int, NetEntityState> into)
    {
        into.Clear();
        var r = new BitReader(payload);
        int count = r.ReadUShort();
        for (int i = 0; i < count; i++)
        {
            int entNum = r.ReadUShort();
            NetEntityState s = EntityStateCodec.ReadDelta(ref r, NetEntityState.Empty(entNum));
            if (r.BadRead)
                return false; // truncated frame — keep what decoded cleanly
            s.EntNum = entNum;
            into[entNum] = s;
        }
        return !r.BadRead && r.Remaining == 0;
    }

    /// <summary>Encode <paramref name="current"/> as a delta snapshot against <paramref name="previous"/>
    /// (the immediately preceding recorded frame's set): removed ids + changed/spawned entities.</summary>
    public static void EncodeSnapshotDelta(BitWriter w,
        IReadOnlyDictionary<int, NetEntityState> current, IReadOnlyDictionary<int, NetEntityState> previous)
    {
        int removedAt = w.Length;
        w.WriteUShort(0);
        int removed = 0;
        foreach (KeyValuePair<int, NetEntityState> kv in previous)
            if (!current.ContainsKey(kv.Key))
            {
                w.WriteUShort(kv.Key);
                removed++;
            }
        w.PatchUShortAt(removedAt, removed);

        int changedAt = w.Length;
        w.WriteUShort(0);
        int changed = 0;
        foreach (KeyValuePair<int, NetEntityState> kv in current)
        {
            NetEntityState baseline = previous.TryGetValue(kv.Key, out NetEntityState b)
                ? b : NetEntityState.Empty(kv.Key);
            if (NetEntityState.Diff(baseline, kv.Value) == EntityField.None)
                continue; // unchanged — costs nothing (the delta-compression the acceptance criteria require)
            w.WriteUShort(kv.Key);
            EntityStateCodec.WriteDelta(w, baseline, kv.Value);
            changed++;
        }
        w.PatchUShortAt(changedAt, changed);
    }

    /// <summary>Apply a delta-snapshot payload onto <paramref name="state"/> (mutated in place).</summary>
    public static void ApplySnapshotDelta(ReadOnlySpan<byte> payload, Dictionary<int, NetEntityState> state)
        => ApplySnapshotDelta(payload, state, discontinuous: null);

    /// <summary>
    /// Apply a delta-snapshot payload onto <paramref name="state"/>, also reporting every id whose motion is
    /// DISCONTINUOUS across this frame into <paramref name="discontinuous"/>: removed, spawned (no baseline),
    /// or carrying <see cref="NetEntityFlags.Teleported"/> afterwards. Playback folds several recorded frames
    /// into one injected set on fast-forward, hitches and every rewind step ([T76]); without this the one-tick
    /// Teleported stamp of a skipped frame (a respawn) is lost and the client lerps the model across the map.
    /// </summary>
    public static void ApplySnapshotDelta(ReadOnlySpan<byte> payload, Dictionary<int, NetEntityState> state,
        ISet<int>? discontinuous)
    {
        var r = new BitReader(payload);
        int removed = r.ReadUShort();
        for (int i = 0; i < removed; i++)
        {
            int id = r.ReadUShort();
            if (r.BadRead) return;
            state.Remove(id);
            discontinuous?.Add(id);
        }
        int changed = r.ReadUShort();
        for (int i = 0; i < changed; i++)
        {
            int entNum = r.ReadUShort();
            bool had = state.TryGetValue(entNum, out NetEntityState b);
            NetEntityState baseline = had ? b : NetEntityState.Empty(entNum);
            NetEntityState s = EntityStateCodec.ReadDelta(ref r, baseline);
            if (r.BadRead) return;
            s.EntNum = entNum;
            state[entNum] = s;
            if (discontinuous is not null && (!had || (s.Flags & NetEntityFlags.Teleported) != 0))
                discontinuous.Add(entNum);
        }
    }

    /// <summary>
    /// Decode a delta-snapshot payload WITHOUT mutating its baseline: the entities it changes or spawns land in
    /// <paramref name="changed"/> (cleared first, full post-delta states) and the ids it removes in
    /// <paramref name="removed"/>. Playback uses this to peek the NEXT recorded frame for sub-tick
    /// interpolation ([T76]) — only the entities that actually move between two ticks are decoded, so the
    /// look-ahead costs one delta decode, not a copy of the whole entity set.
    /// </summary>
    public static void ReadSnapshotDelta(ReadOnlySpan<byte> payload, IReadOnlyDictionary<int, NetEntityState> baseline,
        Dictionary<int, NetEntityState> changed, ISet<int> removed)
    {
        changed.Clear();
        removed.Clear();
        var r = new BitReader(payload);
        int removedCount = r.ReadUShort();
        for (int i = 0; i < removedCount; i++)
        {
            int id = r.ReadUShort();
            if (r.BadRead) return;
            removed.Add(id);
        }
        int changedCount = r.ReadUShort();
        for (int i = 0; i < changedCount; i++)
        {
            int entNum = r.ReadUShort();
            NetEntityState b = baseline.TryGetValue(entNum, out NetEntityState have)
                ? have : NetEntityState.Empty(entNum);
            NetEntityState s = EntityStateCodec.ReadDelta(ref r, b);
            if (r.BadRead) return;
            s.EntNum = entNum;
            changed[entNum] = s;
        }
    }

    /// <summary>Decode an Event frame payload: the raw wire packet + which channel to re-broadcast it on.</summary>
    public static (byte[] Packet, bool Reliable) DecodeEventFrame(byte[] payload)
        => DecodeEventFrame(payload.AsSpan());

    internal static (byte[] Packet, bool Reliable) DecodeEventFrame(ReadOnlySpan<byte> payload)
        => payload.IsEmpty ? (Array.Empty<byte>(), false) : (payload[1..].ToArray(), (payload[0] & 1) != 0);

    // =====================================================================================
    //  [T78] v3 frame payload codecs
    // =====================================================================================

    /// <summary>Degrees → the 16-bit wire angle (360/65536° steps, about 0.0055°).</summary>
    public static ushort QuantizeAngle(float degrees)
        => float.IsFinite(degrees) ? (ushort)((int)MathF.Round(degrees * (65536f / 360f)) & 0xFFFF) : (ushort)0;

    /// <summary>The 16-bit wire angle → degrees in (-180, 180].</summary>
    public static float DequantizeAngle(ushort q)
    {
        float d = q * (360f / 65536f);
        return d > 180f ? d - 360f : d;
    }

    /// <summary>Encode a ViewAngles frame payload (pitch and yaw; view roll is a client effect, not recorded).</summary>
    public static void EncodeViewAngles(BitWriter w, IReadOnlyList<DemoViewAngle> angles, bool fullSet)
    {
        w.WriteByte(fullSet ? 1 : 0);
        int n = Math.Min(angles.Count, ushort.MaxValue);
        w.WriteUShort(n);
        for (int i = 0; i < n; i++)
        {
            w.WriteUShort(angles[i].NetId);
            w.WriteUShort(QuantizeAngle(angles[i].Angles.X));
            w.WriteUShort(QuantizeAngle(angles[i].Angles.Y));
        }
    }

    /// <summary>Apply a ViewAngles payload onto <paramref name="into"/> (keyed by recorded net id). A full set
    /// replaces the table (players that left drop out); a partial one updates the listed players. Returns false on
    /// a truncated payload (entries before the cut are applied).</summary>
    public static bool ApplyViewAngles(ReadOnlySpan<byte> payload, Dictionary<int, System.Numerics.Vector3> into)
    {
        var r = new BitReader(payload);
        bool full = (r.ReadByte() & 1) != 0;
        int n = r.ReadUShort();
        if (r.BadRead)
            return false;
        if (full)
            into.Clear();
        for (int i = 0; i < n; i++)
        {
            int id = r.ReadUShort();
            ushort pitch = (ushort)r.ReadUShort();
            ushort yaw = (ushort)r.ReadUShort();
            if (r.BadRead)
                return false;
            into[id] = new System.Numerics.Vector3(DequantizeAngle(pitch), DequantizeAngle(yaw), 0f);
        }
        return true;
    }

    /// <summary>Split a State frame payload into its channel and block bytes (block empty when malformed).</summary>
    public static (DemoStateChannel Channel, byte[] Block) DecodeStateFrame(byte[] payload)
    {
        if (payload.Length == 0)
            return (0, Array.Empty<byte>());
        byte[] block = new byte[payload.Length - 1];
        Array.Copy(payload, 1, block, 0, block.Length);
        return ((DemoStateChannel)payload[0], block);
    }

    // =====================================================================================
    //  [T78] v3 trailer sections
    // =====================================================================================

    private static void WriteMarkers(BinaryWriter w, IReadOnlyList<DemoMarker> markers)
    {
        w.Write((uint)markers.Count);
        foreach (DemoMarker m in markers)
        {
            w.Write(m.Id);
            w.Write(m.Tick);
            w.Write((byte)m.Source);
            w.Write((byte)m.Kind);
            WriteString(w, m.Label);
            w.Write(m.AuthorNetId);
            w.Write(m.PreSeconds);
            w.Write(m.PostSeconds);
        }
    }

    private static List<DemoMarker> ReadMarkers(BinaryReader r)
    {
        uint count = r.ReadUInt32();
        var list = new List<DemoMarker>((int)Math.Min(count, 4096u));
        for (uint i = 0; i < count; i++)
        {
            uint id = r.ReadUInt32();
            uint tick = r.ReadUInt32();
            var source = (DemoMarkerSource)r.ReadByte();
            var kind = (DemoMarkerKind)r.ReadByte();
            string label = ReadString(r);
            int author = r.ReadInt32();
            float pre = r.ReadSingle();
            float post = r.ReadSingle();
            list.Add(new DemoMarker(id, tick, source, kind, label, author,
                float.IsFinite(pre) ? Math.Max(0f, pre) : 0f, float.IsFinite(post) ? Math.Max(0f, post) : 0f));
        }
        return list;
    }

    private static void WriteLoops(BinaryWriter w, IReadOnlyList<DemoLoopInterval> loops)
    {
        w.Write((uint)loops.Count);
        foreach (DemoLoopInterval l in loops)
        {
            w.Write((ushort)l.SourceNetId);
            w.Write((sbyte)l.Channel);
            WriteString(w, l.Sample);
            w.Write(l.Volume);
            w.Write(l.Attenuation);
            w.Write(l.Origin.X);
            w.Write(l.Origin.Y);
            w.Write(l.Origin.Z);
            w.Write(l.Start);
            w.Write(l.End);
        }
    }

    private static List<DemoLoopInterval> ReadLoops(BinaryReader r)
    {
        uint count = r.ReadUInt32();
        var list = new List<DemoLoopInterval>((int)Math.Min(count, 4096u));
        for (uint i = 0; i < count; i++)
        {
            int source = r.ReadUInt16();
            int channel = r.ReadSByte();
            string sample = ReadString(r);
            float volume = r.ReadSingle();
            float atten = r.ReadSingle();
            var origin = new System.Numerics.Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            float start = r.ReadSingle();
            float end = r.ReadSingle();
            list.Add(new DemoLoopInterval(source, channel, sample, volume, atten, origin, start, end));
        }
        return list;
    }

    private static void WriteAssets(BinaryWriter w, DemoAssetManifest a)
    {
        WriteString(w, a.MapName);
        WriteString(w, a.MapHash);
        w.Write((ushort)Math.Min(a.Models.Count, ushort.MaxValue));
        for (int i = 0; i < a.Models.Count && i < ushort.MaxValue; i++)
            WriteString(w, a.Models[i]);
        w.Write((ushort)Math.Min(a.Sounds.Count, ushort.MaxValue));
        for (int i = 0; i < a.Sounds.Count && i < ushort.MaxValue; i++)
            WriteString(w, a.Sounds[i]);
    }

    private static DemoAssetManifest ReadAssets(BinaryReader r)
    {
        var a = new DemoAssetManifest { MapName = ReadString(r), MapHash = ReadString(r) };
        int models = r.ReadUInt16();
        for (int i = 0; i < models; i++)
            a.Models.Add(ReadString(r));
        int sounds = r.ReadUInt16();
        for (int i = 0; i < sounds; i++)
            a.Sounds.Add(ReadString(r));
        return a;
    }

    /// <summary>[T78] What a v3 writer appends at Finish beyond the index and roster. The recorder fills it while
    /// recording (markers as they happen, loop intervals as they close, assets as they are first seen).</summary>
    public sealed class TrailerData
    {
        public List<DemoMarker> Markers { get; } = new();
        public List<DemoLoopInterval> Loops { get; } = new();
        public DemoAssetManifest Assets { get; } = new();
        /// <summary>[match events] Every match event recorded, in order (the trailer's index of the MatchEvent frames).</summary>
        public List<DemoMatchEvent> MatchEvents { get; } = new();
    }

    // =====================================================================================
    //  Writer
    // =====================================================================================

    /// <summary>
    /// Streaming demo writer: header up front, frames appended per tick, keyframe index + patched
    /// duration/frame-count on <see cref="Finish"/>. Owns nothing above the stream — cadence (when a keyframe
    /// happens) is the <see cref="DemoRecorder"/>'s job.
    /// </summary>
    public sealed class Writer : IDemoFrameOutput, IDisposable
    {
        private readonly Stream _stream;
        private readonly BinaryWriter _out;
        private readonly BitWriter _payload = new(4096);
        private readonly List<KeyframeIndexEntry> _keyframes = new();
        private readonly DemoHeaderInfo _header; // kept live: joins appended to its Roster land in the Finish trailer
        private uint _frameCount;
        private float _firstServerTime = float.NaN;
        private float _lastServerTime;
        private bool _finished;
        private bool _closed;

        public Writer(Stream stream, DemoHeaderInfo header, bool leaveOpen = false)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            if (!stream.CanSeek)
                throw new ArgumentException("demo writer needs a seekable stream (Finish patches the header)", nameof(stream));
            _out = new BinaryWriter(stream, Encoding.UTF8, leaveOpen);
            _header = header;
            WriteHeader(header);
        }

        private void WriteHeader(DemoHeaderInfo h)
        {
            // [T80] Shared with the streaming writer and the relay uplink (DemoFormat.Streaming.cs): one header codec,
            // so a stream and a file can never disagree on the layout. The patch fields go out as 0 and Finish fills
            // them in.
            WriteHeaderTo(_out, h, frameCount: 0, durationSeconds: 0f, indexOffset: 0);
        }

        /// <summary>Write a full-state keyframe (also records it in the seek index).</summary>
        public void WriteKeyframe(uint tick, float serverTime, IReadOnlyDictionary<int, NetEntityState> entities)
        {
            _payload.Reset();
            EncodeKeyframe(_payload, entities);
            WriteRawFrame(DemoFrameType.Keyframe, tick, serverTime, _payload.WrittenSpan);
        }

        /// <summary>Write a delta snapshot against the previous frame's entity set.</summary>
        public void WriteSnapshotDelta(uint tick, float serverTime,
            IReadOnlyDictionary<int, NetEntityState> current, IReadOnlyDictionary<int, NetEntityState> previous)
        {
            _payload.Reset();
            EncodeSnapshotDelta(_payload, current, previous);
            WriteFrame(DemoFrameType.Snapshot, tick, serverTime, _payload.WrittenSpan);
        }

        /// <summary>[T78] Write one sticky state block (<see cref="DemoFrameType.State"/>).</summary>
        public void WriteState(uint tick, float serverTime, DemoStateChannel channel, ReadOnlySpan<byte> block)
        {
            _payload.Reset();
            _payload.WriteByte((byte)channel);
            _payload.WriteBytes(block);
            WriteFrame(DemoFrameType.State, tick, serverTime, _payload.WrittenSpan);
        }

        /// <summary>[T78] Write a ViewAngles frame (every player when <paramref name="fullSet"/>).</summary>
        public void WriteViewAngles(uint tick, float serverTime, IReadOnlyList<DemoViewAngle> angles, bool fullSet)
        {
            _payload.Reset();
            EncodeViewAngles(_payload, angles, fullSet);
            WriteFrame(DemoFrameType.ViewAngles, tick, serverTime, _payload.WrittenSpan);
        }

        /// <summary>[T78] The v3 trailer content, serialized at <see cref="Finish"/>.</summary>
        public TrailerData Trailer { get; } = new();

        /// <summary>Write a verbatim server→client event packet (effect/sound/notification bundle).</summary>
        public void WriteEventPacket(uint tick, float serverTime, ReadOnlySpan<byte> packet, bool reliable)
        {
            _payload.Reset();
            _payload.WriteByte(reliable ? 1 : 0);
            _payload.WriteBytes(packet);
            WriteFrame(DemoFrameType.Event, tick, serverTime, _payload.WrittenSpan);
        }

        /// <summary>
        /// [T80] Append one already-encoded frame record (any <see cref="DemoFrameType"/>), indexing it when it is a
        /// keyframe. The encode-and-write helpers above end here, and so does the relay's recorder, which receives
        /// frames already encoded by the match server's <see cref="DemoFrameEncoder"/> and must not re-encode them
        /// (a re-encode against a different baseline would not be the same file the stream describes).
        /// </summary>
        public void WriteRawFrame(DemoFrameType type, uint tick, float serverTime, ReadOnlySpan<byte> payload)
        {
            if (_finished)
                throw new InvalidOperationException("demo writer already finished");
            long offset = type == DemoFrameType.Keyframe ? _stream.Position : 0;
            WriteFrameRecord(_out, type, tick, serverTime, payload);
            if (type == DemoFrameType.Keyframe)
                _keyframes.Add(new KeyframeIndexEntry(serverTime, tick, offset));
            if (float.IsNaN(_firstServerTime))
                _firstServerTime = serverTime;
            _lastServerTime = serverTime;
            _frameCount++;
        }

        private void WriteFrame(DemoFrameType type, uint tick, float serverTime, ReadOnlySpan<byte> payload)
            => WriteRawFrame(type, tick, serverTime, payload);

        void IDemoFrameOutput.WriteFrame(DemoFrameType type, uint tick, float serverTime, ReadOnlySpan<byte> payload)
            => WriteRawFrame(type, tick, serverTime, payload);

        /// <summary>Frames written so far (diagnostics / the recorder's console feedback).</summary>
        public uint FrameCount => _frameCount;

        /// <summary>Seconds of demo time covered so far (0 until two frames exist).</summary>
        public float DurationSeconds => float.IsNaN(_firstServerTime) ? 0f : _lastServerTime - _firstServerTime;

        /// <summary>
        /// Finalize the file: append the keyframe index and patch frameCount/duration/indexOffset into the
        /// header. Idempotent; also run by <see cref="Dispose"/> so a normal teardown always leaves a seekable
        /// file (only a hard crash leaves the index missing, which the reader recovers from by scanning).
        /// </summary>
        public void Finish()
        {
            if (_finished)
                return;
            _finished = true;

            long indexOffset = _stream.Position;
            _out.Write(IndexMagic);
            _out.Write((uint)_keyframes.Count);
            for (int i = 0; i < _keyframes.Count; i++)
            {
                _out.Write(_keyframes[i].ServerTime);
                _out.Write(_keyframes[i].Tick);
                _out.Write(_keyframes[i].Offset);
            }

            // v2: the FINAL roster (header roster + everyone who joined mid-recording — the recorder appends
            // to _header.Roster as clients connect). The header blob was written before the first frame and
            // cannot grow, so the complete list rides the trailer; a crash loses it and the reader falls back
            // to the header roster, mirroring the index's fall-back-to-scan.
            _out.Write((byte)Math.Min(_header.Roster.Count, byte.MaxValue));
            for (int i = 0; i < _header.Roster.Count && i < byte.MaxValue; i++)
                WriteRosterEntry(_out, _header.Roster[i]);

            // v3 ([T78]): the section trailer. Each section is length-prefixed so a reader skips what it does not
            // know and a torn section costs only itself.
            _out.Write(TrailerMagic);
            _out.Write((ushort)4);
            WriteSection(SectionMarkers, w => WriteMarkers(w, Trailer.Markers));
            WriteSection(SectionLoopIndex, w => WriteLoops(w, Trailer.Loops));
            WriteSection(SectionAssets, w => WriteAssets(w, Trailer.Assets));
            WriteSection(SectionMatchEvents, w => WriteMatchEvents(w, Trailer.MatchEvents));

            _stream.Position = FrameCountOffset;
            _out.Write(_frameCount);
            _stream.Position = DurationOffset;
            _out.Write(DurationSeconds);
            _stream.Position = IndexOffsetOffset;
            _out.Write(indexOffset);
            _out.Flush();
        }

        private void WriteSection(ushort id, Action<BinaryWriter> body)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                body(w);
            _out.Write(id);
            _out.Write((uint)ms.Length);
            _out.Flush();
            ms.WriteTo(_stream);
        }

        // Release the stream without attempting a trailer after a torn frame. BinaryWriter owns
        // the stream unless leaveOpen was requested; in that case it only flushes it.
        internal void Close()
        {
            if (_closed)
                return;
            _closed = _finished = true;
            _out.Dispose();
        }

        public void Dispose()
        {
            try { Finish(); }
            finally { Close(); }
        }
    }

    // =====================================================================================
    //  Reader
    // =====================================================================================

    /// <summary>
    /// Streaming demo reader: header + keyframe index in memory, frames read from the stream on demand
    /// (a 10-minute 72 Hz match is ~43k frames — never all-in-RAM). Rebuilds the index by scanning when the
    /// trailer is missing (a crash-truncated recording).
    /// </summary>
    public sealed class Reader : IDemoFrameSource
    {
        private readonly Stream _stream;
        private readonly BinaryReader _in;
        private readonly bool _leaveOpen;
        private readonly List<KeyframeIndexEntry> _keyframes = new();
        private readonly long _framesStart;
        private long _framesEnd; // exclusive: the index trailer (or EOF when truncated)
        private long _checkedAnchor = -1;

        public DemoHeaderInfo Header { get; } = new();

        /// <summary>The keyframe seek index (ascending server time).</summary>
        public IReadOnlyList<KeyframeIndexEntry> Keyframes => _keyframes;

        /// <summary>[T78] The marker trailer (empty for v2 or a crash-truncated file).</summary>
        public IReadOnlyList<DemoMarker> Markers => _markers;
        private List<DemoMarker> _markers = new();

        /// <summary>[match events] The trailer's match-event index, or null when the file has none (an older recording,
        /// or one cut short before its trailer: <see cref="ScanMatchEvents"/> then reads them from the frames).</summary>
        public IReadOnlyList<DemoMatchEvent>? MatchEvents { get; private set; }

        /// <summary>[T78] The loop-sound index, or null when the file has none (v2, crash-truncated): playback then
        /// folds the keepalive window instead (<see cref="DemoLoopIndex.Fold"/>).</summary>
        public DemoLoopIndex? LoopIndex { get; private set; }

        /// <summary>[T78] The asset manifest trailer, or null when the file has none. The header's
        /// <see cref="DemoHeaderInfo.MapHash"/> survives a crash; this does not.</summary>
        public DemoAssetManifest? Assets { get; private set; }

        /// <summary>Byte offset of the first frame record.</summary>
        public long FirstFrameOffset => _framesStart;

        /// <summary>Server time of the first recorded frame (the demo's time origin).</summary>
        public float FirstServerTime { get; private set; }

        /// <summary>Server time of the last recorded frame.</summary>
        public float LastServerTime { get; private set; }

        /// <summary>Demo length in seconds.</summary>
        public float DurationSeconds => LastServerTime - FirstServerTime;

        /// <summary>[T80] A file keeps every frame, so the earliest seekable instant is the first frame.</summary>
        public float EarliestServerTime => FirstServerTime;

        public Reader(Stream stream, bool leaveOpen = false)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            if (!stream.CanSeek)
                throw new ArgumentException("demo reader needs a seekable stream", nameof(stream));
            _leaveOpen = leaveOpen;
            _in = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

            // [T80] The header codec is shared with the streaming reader (DemoFormat.Streaming.cs).
            long indexOffset = ReadHeaderFrom(_in, Header);
            _framesStart = _stream.Position;

            bool indexed = TryReadIndex(indexOffset);
            // A partially patched pointer can land inside a complete frame. Only a readable index
            // bounds the stream; otherwise scan until EOF, a torn record or XGDX at a frame boundary.
            _framesEnd = indexed ? indexOffset : _stream.Length;
            // Opening needs just the starting anchor and the one used by the duration scan. Verify
            // interior offsets on demand, not with a random read per keyframe on every menu peek.
            if (indexed && _keyframes.Count > 0)
                indexed = _keyframes[0].Offset == _framesStart && MatchesAnchor(_keyframes[0])
                    && (_keyframes.Count == 1 || MatchesAnchor(_keyframes[^1]));
            ScanTimeBounds(rebuildIndex: !indexed);
        }

        private bool MatchesAnchor(in KeyframeIndexEntry key)
            => TryPeekFrameHead(key.Offset, out DemoFrameType type, out uint tick, out float time, out _)
                && type == DemoFrameType.Keyframe && time == key.ServerTime && tick == key.Tick;

        private bool TryReadIndex(long indexOffset)
        {
            if (indexOffset < _framesStart || indexOffset > _stream.Length - 8)
                return false;
            _stream.Position = indexOffset;
            if (_in.ReadUInt32() != IndexMagic)
                return false;
            uint count = _in.ReadUInt32();
            const int EntryBytes = sizeof(float) + sizeof(uint) + sizeof(long);
            if ((count == 0 && indexOffset > _framesStart) || count > (_stream.Length - _stream.Position) / EntryBytes)
                return false; // even a partially written last entry invalidates the whole index
            for (uint i = 0; i < count; i++)
            {
                float t = _in.ReadSingle();
                uint tick = _in.ReadUInt32();
                long off = _in.ReadInt64();
                if (!float.IsFinite(t) || off < _framesStart || off > indexOffset - FrameHeadBytes
                    || (i > 0 && (off <= _keyframes[^1].Offset || t < _keyframes[^1].ServerTime)))
                    return false;
                _keyframes.Add(new KeyframeIndexEntry(t, tick, off));
            }

            // v2: the FINAL roster follows the index — prefer it over the header roster (which only lists the
            // players present when recording started). Tolerant of a corrupt tail: any misread keeps the
            // header roster, the same degrade-don't-fail stance as the index scan fallback.
            try
            {
                int finalCount = _in.ReadByte();
                var final = new List<DemoRosterEntry>(finalCount);
                for (int i = 0; i < finalCount; i++)
                    final.Add(ReadRosterEntry(_in));
                Header.Roster.Clear();
                Header.Roster.AddRange(final);
            }
            catch (EndOfStreamException)
            {
                // trailer roster truncated — the header (record-start) roster stands.
                return true;
            }
            if (Header.FormatVersion >= 3)
                TryReadSections();
            return true;
        }

        /// <summary>[T78] Read the v3 section trailer after the final roster. Degrade, never fail: a torn or corrupt
        /// section is dropped (the demo still plays; its markers or loop index are just missing), the same stance as
        /// the index scan fallback.</summary>
        private void TryReadSections()
        {
            try
            {
                if (_stream.Position + 6 > _stream.Length || _in.ReadUInt32() != TrailerMagic)
                    return;
                int sections = _in.ReadUInt16();
                for (int i = 0; i < sections; i++)
                {
                    if (_stream.Position + 6 > _stream.Length)
                        return;
                    ushort id = _in.ReadUInt16();
                    uint length = _in.ReadUInt32();
                    long start = _stream.Position;
                    long end = start + length;
                    if (end > _stream.Length)
                        return;
                    if (length > MaxSectionBytes)
                    {
                        // Far beyond anything a recorder writes: skipped by length, never allocated (an untrusted
                        // file must not make a menu peek allocate up to its own size, or overflow an int cast).
                        _stream.Position = end;
                        continue;
                    }
                    byte[] body = _in.ReadBytes((int)length);
                    try
                    {
                        using var r = new BinaryReader(new MemoryStream(body), Encoding.UTF8);
                        switch (id)
                        {
                            case SectionMarkers: _markers = ReadMarkers(r); break;
                            case SectionLoopIndex: LoopIndex = new DemoLoopIndex(ReadLoops(r)); break;
                            case SectionAssets: Assets = ReadAssets(r); break;
                            case SectionMatchEvents: MatchEvents = ReadMatchEvents(r); break;
                            // unknown section: skipped by length
                        }
                    }
                    catch (Exception ex) when (ex is EndOfStreamException or IOException or ArgumentException)
                    {
                        // a corrupt section: that section is missing, the rest still read
                    }
                    _stream.Position = end;
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or IOException or ArgumentException)
            {
                // truncated or unreadable trailer: what was read stands
            }
        }

        /// <summary>[T78] The largest trailer section a reader loads (64 MiB). A multi-hour recording's loop index or
        /// marker list is a few MB at most; a larger declared length is skipped as if unknown.</summary>
        public const uint MaxSectionBytes = 64u * 1024 * 1024;

        /// <summary>[match events] Read every MatchEvent frame (one pass over frame heads; only event payloads are
        /// read). For a file without the trailer index. Leaves the stream wherever the scan ended, like the other
        /// scans: callers that read frames position by offset.</summary>
        public List<DemoMatchEvent> ScanMatchEvents()
        {
            var list = new List<DemoMatchEvent>();
            long offset = _framesStart;
            while (TryPeekFrameHead(offset, out DemoFrameType type, out uint tick, out _, out long next))
            {
                if (type == DemoFrameType.MatchEvent)
                {
                    int length = (int)(next - offset - 13);
                    byte[] payload = _in.ReadBytes(length);
                    if (payload.Length == length && DemoMatchEvent.TryDecode(payload, tick, out DemoMatchEvent e))
                        list.Add(e);
                    if (list.Count >= MaxMatchEvents)
                        break;
                }
                offset = next;
            }
            return list;
        }

        // With a good index only the final keyframe interval needs scanning. On recovery, derive
        // both the seek index and the actual length from complete records in a single pass.
        private void ScanTimeBounds(bool rebuildIndex)
        {
            if (rebuildIndex)
            {
                _keyframes.Clear();
                Header.FrameCount = 0;
            }
            FirstServerTime = LastServerTime = _keyframes.Count > 0 ? _keyframes[0].ServerTime : 0f;
            long offset = _keyframes.Count > 0 ? _keyframes[^1].Offset : _framesStart;
            while (TryPeekFrameHead(offset, out DemoFrameType type, out uint tick, out float time, out long next))
            {
                // Finish appends the index before patching the header. A crash in between can leave
                // its magic at a frame boundary with no indexOffset to tell us where to stop.
                if (((uint)type | (tick << 8)) == IndexMagic)
                    break;
                if (rebuildIndex)
                {
                    if (offset == _framesStart)
                        FirstServerTime = time;
                    Header.FrameCount++;
                    if (type == DemoFrameType.Keyframe)
                        _keyframes.Add(new KeyframeIndexEntry(time, tick, offset));
                }
                LastServerTime = time;
                offset = next;
            }
            _framesEnd = offset;
            Header.DurationSeconds = DurationSeconds;
        }

        /// <summary>Peek a frame's head (type/tick/time) without decoding its payload; false at end-of-stream
        /// or on a truncated record. <paramref name="nextOffset"/> is where the following frame starts.</summary>
        public bool TryPeekFrameHead(long offset, out DemoFrameType type, out uint tick, out float serverTime, out long nextOffset)
        {
            type = default;
            tick = 0;
            serverTime = 0f;
            nextOffset = offset;
            if (offset < _framesStart || offset > _framesEnd - FrameHeadBytes)
                return false;
            _stream.Position = offset;
            type = (DemoFrameType)_in.ReadByte();
            tick = _in.ReadUInt32();
            serverTime = _in.ReadSingle();
            int payloadLength = _in.ReadInt32();
            if (payloadLength < 0 || payloadLength > MaxFramePayloadBytes
                || payloadLength > _framesEnd - _stream.Position || !float.IsFinite(serverTime))
                return false;
            nextOffset = _stream.Position + payloadLength;
            return true;
        }

        // Playback consumes a peeked payload immediately. Reuse one buffer rather than allocating a
        // frame array on every pass over the same deltas. ReadFrameAt still returns owned bytes.
        private byte[] _payload = Array.Empty<byte>();

        internal bool TryReadPayload(long offset, long next, out ReadOnlySpan<byte> payload)
        {
            int length = (int)(next - offset - FrameHeadBytes);
            if (_stream.Position != offset + FrameHeadBytes)
                _stream.Position = offset + FrameHeadBytes;
            if (length > _payload.Length)
                _payload = new byte[Math.Max(length, Math.Min(MaxFramePayloadBytes, _payload.Length * 2))];
            Span<byte> buffer = _payload.AsSpan(0, length);
            payload = buffer;
            return _stream.ReadAtLeast(buffer, length, throwOnEndOfStream: false) == length;
        }

        // Sparse, lazy index for overlapping rebuild windows. Each link skips only records proven not to
        // contain chat or notifications; split links at keyframes so a later seek can enter there too.
        // Never index a live source: its offsets can expire, or the visible horizon can change.
        private readonly Dictionary<long, long> _rebuildSkips = new();

        internal long SkipToRebuildEvent(long offset, double through)
        {
            long start = offset;
            Span<byte> prefix = stackalloc byte[2]; // event flags, control byte
            while (true)
            {
                if (offset == start && _rebuildSkips.TryGetValue(start, out long skip))
                {
                    start = offset = skip;
                    continue;
                }
                if (!TryPeekFrameHead(offset, out DemoFrameType type, out _, out float time, out long next)
                    || time > through)
                    break;
                if (type == DemoFrameType.Keyframe && offset != start)
                {
                    RememberSkip(start, offset);
                    start = offset;
                    continue;
                }
                if (type == DemoFrameType.Event && next - _stream.Position >= prefix.Length)
                {
                    _stream.ReadExactly(prefix);
                    if (DemoEventIndex.Classify(prefix[1..]) is DemoEventKind.ChatPrint or DemoEventKind.ReliableBundle)
                        break;
                }
                offset = next;
            }
            if (start != offset)
                RememberSkip(start, offset);
            return offset;
        }

        private void RememberSkip(long start, long end)
        {
            if (_rebuildSkips.Count >= 8192)
                _rebuildSkips.Clear();
            _rebuildSkips[start] = end;
        }

        /// <summary>Read the full frame at <paramref name="offset"/>, advancing it to the next frame.
        /// Returns false at end-of-stream / on truncation.</summary>
        public bool ReadFrameAt(ref long offset, out DemoFrame frame)
        {
            frame = default;
            if (!TryPeekFrameHead(offset, out DemoFrameType type, out uint tick, out float serverTime, out long next))
                return false;
            int payloadLength = (int)(next - offset - 13);
            frame.Type = type;
            frame.Tick = tick;
            frame.ServerTime = serverTime;
            frame.Payload = payloadLength > 0 ? _in.ReadBytes(payloadLength) : Array.Empty<byte>();
            offset = next;
            return frame.Payload.Length == payloadLength;
        }

        /// <summary>The latest keyframe whose server time is ≤ <paramref name="serverTime"/> (the seek anchor);
        /// falls back to the first keyframe. False only when the demo holds no keyframe at all.</summary>
        public bool TryFindKeyframeAtOrBefore(float serverTime, out KeyframeIndexEntry entry)
        {
            entry = default;
            if (_keyframes.Count == 0)
                return false;
            int best = FindKeyframeIndex(serverTime);
            if (best > 0 && best < _keyframes.Count - 1 && _checkedAnchor != _keyframes[best].Offset)
            {
                if (!MatchesAnchor(_keyframes[best]))
                {
                    ScanTimeBounds(rebuildIndex: true);
                    if (_keyframes.Count == 0)
                        return false;
                    best = FindKeyframeIndex(serverTime);
                }
                _checkedAnchor = _keyframes[best].Offset;
            }
            entry = _keyframes[best];
            return true;
        }

        private int FindKeyframeIndex(float serverTime)
        {
            int lo = 0, hi = _keyframes.Count - 1, best = 0;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (_keyframes[mid].ServerTime <= serverTime) { best = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return best;
        }

        public void Dispose()
        {
            _in.Dispose();
            if (!_leaveOpen)
                _stream.Dispose();
        }
    }

    /// <summary>Read the header and recovered duration (the menu/`playdemo` peek) without decoding any
    /// entity frames. Throws <see cref="InvalidDataException"/> on a non-demo file.</summary>
    public static DemoHeaderInfo ReadHeader(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new Reader(stream, leaveOpen: true);
        return reader.Header;
    }
}

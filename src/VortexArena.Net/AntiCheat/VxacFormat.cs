using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace VortexArena.Net.AntiCheat;

/// <summary>Record type tags for the versioned <c>.vxac</c> server-side anti-cheat telemetry stream.</summary>
public enum VxacRecordKind : byte
{
    None = 0,
    InputSubstep = 1,
    ShotEngagement = 2,
    VisibilityPair = 3,
    MatchEvent = 4,
}

[Flags]
public enum VxacHeaderFlags : byte
{
    None = 0,
    OfficialServer = 1 << 0,
    VettedCleanSession = 1 << 1,
}

[Flags]
public enum VxacInputFlags : ushort
{
    None = 0,
    FixAngleSuppressed = 1 << 0,
    TeleportedOrWarpzone = 1 << 1,
    OnGround = 1 << 2,
    Ducked = 1 << 3,
    DeadOrObserver = 1 << 4,
    StarvedRepeat = 1 << 5,
    InvalidSanitized = 1 << 6,
    ClockBudgetExceeded = 1 << 7,
}

[Flags]
public enum VxacShotFlags : byte
{
    None = 0,
    HitPlayer = 1 << 0,
    LagCompActive = 1 << 1,
    TargetInPvs = 1 << 2,
    TargetHasLos = 1 << 3,
}

[Flags]
public enum VxacVisFlags : byte
{
    None = 0,
    InPvs = 1 << 0,
    HasLos = 1 << 1,
    TargetAudibleRecent = 1 << 2,
}

public enum VxacEventKind : byte
{
    None = 0,
    Kill = 1,
    Death = 2,
    Spawn = 3,
    Teleport = 4,
    MatchEnd = 5,
}

/// <summary>
/// Header metadata for a <c>.vxac</c> server-side gameplay telemetry sidecar. Contains strictly zero PII:
/// no IP addresses, no player usernames, no chat text, and no account identifiers.
/// </summary>
public readonly record struct VxacHeader(
    uint BuildParity,
    float TickRate,
    long StartUnixMs,
    Guid MatchId,
    string MapName,
    string Gametype,
    string MapHash,
    VxacHeaderFlags Flags);

/// <summary>Per-substep human client input telemetry record (80 bytes little-endian payload).</summary>
public struct VxacInputSubstep
{
    public const int PayloadSize = 80;

    public uint Tick;
    public float ServerTime;
    public ushort SlotId;
    public VxacInputFlags Flags;
    public float ViewPitch;
    public float ViewYaw;
    public float ViewRoll;
    public float Forward;
    public float Side;
    public float Up;
    public ushort Buttons;
    public byte Impulse;
    public byte WeaponId;
    public float CmdDt;
    public float OriginX;
    public float OriginY;
    public float OriginZ;
    public float VelX;
    public float VelY;
    public float VelZ;
    public float SmoothedPingMs;
    public float PacketLossPct;
    public float JitterMs;
}

/// <summary>Per-shot lag-compensated engagement record (48 bytes little-endian payload).</summary>
public struct VxacShotEngagement
{
    public const int PayloadSize = 48;

    public uint Tick;
    public float ServerTime;
    public ushort ShooterSlot;
    public ushort TargetSlot;
    public byte WeaponId;
    public VxacShotFlags HitFlags;
    public ushort Reserved;
    public float HitboxNormX;
    public float HitboxNormY;
    public float Distance;
    public float ShooterSpeed;
    public float TargetSpeed;
    public float TargetFirstLosAgeMs;
    public float TargetLastSoundAgeMs;
    public float PreAimAngleErrorDeg;
}

/// <summary>Periodic viewer-to-enemy visibility &amp; acoustic awareness record (56 bytes little-endian payload).</summary>
public struct VxacVisibilityPair
{
    public const int PayloadSize = 56;

    public uint Tick;
    public float ServerTime;
    public ushort ViewerSlot;
    public ushort EnemySlot;
    public VxacVisFlags VisFlags;
    public byte Reserved0;
    public ushort Reserved1;
    public float Distance;
    public float CrosshairAngleDeg;
    public float LastLosAgeMs;
    public float LastSoundAgeMs;
    public float EnemyOriginX;
    public float EnemyOriginY;
    public float EnemyOriginZ;
    public float EnemyVelX;
    public float EnemyVelY;
    public float EnemyVelZ;
}

/// <summary>Lightweight match-timeline event synchronized with server <c>.xgd</c> ticks (16 bytes payload).</summary>
public struct VxacMatchEvent
{
    public const int PayloadSize = 16;

    public uint Tick;
    public float ServerTime;
    public VxacEventKind EventKind;
    public byte WeaponId;
    public ushort ActorSlot;
    public ushort TargetSlot;
    public ushort Reserved;
}

/// <summary>
/// Canonical binary codec and schema contract for <c>.vxac</c> v1 server-side defensive telemetry files.
/// Mirrors <c>NeuralLayoutDescriptor</c>'s version-lock philosophy: both C# writer/reader and offline
/// training consumers verify <see cref="Magic"/>, <see cref="FormatVersion"/>, and <see cref="SchemaDescriptor"/>.
/// </summary>
public static class VxacFormat
{
    /// <summary>ASCII "VXAC" (little-endian 0x43415856).</summary>
    public const uint Magic = 0x43415856u;

    public const ushort FormatVersion = 1;

    /// <summary>Exact fixed byte length of <see cref="VxacInputSubstep"/> on disk.</summary>
    public const int InputSubstepBytes = 80;

    /// <summary>Exact fixed byte length of <see cref="VxacShotEngagement"/> on disk.</summary>
    public const int ShotEngagementBytes = 48;

    /// <summary>Exact fixed byte length of <see cref="VxacVisibilityPair"/> on disk.</summary>
    public const int VisibilityPairBytes = 56;

    /// <summary>Exact fixed byte length of <see cref="VxacMatchEvent"/> on disk.</summary>
    public const int MatchEventBytes = 16;

    /// <summary>Maximum byte length of any single record payload (used for stack buffers).</summary>
    public const int MaxRecordPayloadBytes = InputSubstepBytes;

    /// <summary>
    /// Canonical schema descriptor verified by offline readers so C# and Python never silently disagree on
    /// record widths or field ordering.
    /// </summary>
    public const string SchemaDescriptor =
        "vxac.v1|input:80(u32,f32,u16,u16,f32*6,u16,u8,u8,f32*10)"
        + "|shot:48(u32,f32,u16,u16,u8,u8,u16,f32*8)"
        + "|vis:56(u32,f32,u16,u16,u8,u8,u16,f32*10)"
        + "|event:16(u32,f32,u8,u8,u16,u16,u16)";

    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static void WriteHeader(Stream s, in VxacHeader h)
    {
        Span<byte> fixedHead = stackalloc byte[4 + 2 + 2 + 4 + 4 + 8 + 16 + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(fixedHead[0..4], Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(fixedHead[4..6], FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(fixedHead[6..8], 0); // reserved header flags
        BinaryPrimitives.WriteUInt32LittleEndian(fixedHead[8..12], h.BuildParity);
        BinaryPrimitives.WriteSingleLittleEndian(fixedHead[12..16], h.TickRate);
        BinaryPrimitives.WriteInt64LittleEndian(fixedHead[16..24], h.StartUnixMs);
        h.MatchId.TryWriteBytes(fixedHead[24..40]);
        fixedHead[40] = (byte)h.Flags;
        s.Write(fixedHead);

        WriteShortString(s, SchemaDescriptor, 512);
        WriteShortString(s, h.MapName ?? "", 128);
        WriteShortString(s, h.Gametype ?? "", 64);
        WriteShortString(s, h.MapHash ?? "", 64);
    }

    public static VxacHeader ReadHeader(Stream s)
    {
        Span<byte> fixedHead = stackalloc byte[41];
        ReadExactly(s, fixedHead);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(fixedHead[0..4]);
        if (magic != Magic)
            throw new InvalidDataException($"Invalid VXAC magic 0x{magic:X8} (expected 0x{Magic:X8}).");
        ushort ver = BinaryPrimitives.ReadUInt16LittleEndian(fixedHead[4..6]);
        if (ver != FormatVersion)
            throw new InvalidDataException($"Unsupported VXAC version {ver} (expected {FormatVersion}).");

        uint buildParity = BinaryPrimitives.ReadUInt32LittleEndian(fixedHead[8..12]);
        float tickRate = BinaryPrimitives.ReadSingleLittleEndian(fixedHead[12..16]);
        long startUnixMs = BinaryPrimitives.ReadInt64LittleEndian(fixedHead[16..24]);
        var matchId = new Guid(fixedHead[24..40]);
        var flags = (VxacHeaderFlags)fixedHead[40];

        string schema = ReadShortString(s, 512);
        if (!string.Equals(schema, SchemaDescriptor, StringComparison.Ordinal))
            throw new InvalidDataException($"VXAC schema mismatch: got '{schema}', expected '{SchemaDescriptor}'.");

        string mapName = ReadShortString(s, 128);
        string gametype = ReadShortString(s, 64);
        string mapHash = ReadShortString(s, 64);
        return new VxacHeader(buildParity, tickRate, startUnixMs, matchId, mapName, gametype, mapHash, flags);
    }

    public static void EncodeInputSubstep(in VxacInputSubstep r, Span<byte> dst)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst[0..4], r.Tick);
        BinaryPrimitives.WriteSingleLittleEndian(dst[4..8], r.ServerTime);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[8..10], r.SlotId);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[10..12], (ushort)r.Flags);
        BinaryPrimitives.WriteSingleLittleEndian(dst[12..16], r.ViewPitch);
        BinaryPrimitives.WriteSingleLittleEndian(dst[16..20], r.ViewYaw);
        BinaryPrimitives.WriteSingleLittleEndian(dst[20..24], r.ViewRoll);
        BinaryPrimitives.WriteSingleLittleEndian(dst[24..28], r.Forward);
        BinaryPrimitives.WriteSingleLittleEndian(dst[28..32], r.Side);
        BinaryPrimitives.WriteSingleLittleEndian(dst[32..36], r.Up);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[36..38], r.Buttons);
        dst[38] = r.Impulse;
        dst[39] = r.WeaponId;
        BinaryPrimitives.WriteSingleLittleEndian(dst[40..44], r.CmdDt);
        BinaryPrimitives.WriteSingleLittleEndian(dst[44..48], r.OriginX);
        BinaryPrimitives.WriteSingleLittleEndian(dst[48..52], r.OriginY);
        BinaryPrimitives.WriteSingleLittleEndian(dst[52..56], r.OriginZ);
        BinaryPrimitives.WriteSingleLittleEndian(dst[56..60], r.VelX);
        BinaryPrimitives.WriteSingleLittleEndian(dst[60..64], r.VelY);
        BinaryPrimitives.WriteSingleLittleEndian(dst[64..68], r.VelZ);
        BinaryPrimitives.WriteSingleLittleEndian(dst[68..72], r.SmoothedPingMs);
        BinaryPrimitives.WriteSingleLittleEndian(dst[72..76], r.PacketLossPct);
        BinaryPrimitives.WriteSingleLittleEndian(dst[76..80], r.JitterMs);
    }

    public static VxacInputSubstep DecodeInputSubstep(ReadOnlySpan<byte> src) => new()
    {
        Tick = BinaryPrimitives.ReadUInt32LittleEndian(src[0..4]),
        ServerTime = BinaryPrimitives.ReadSingleLittleEndian(src[4..8]),
        SlotId = BinaryPrimitives.ReadUInt16LittleEndian(src[8..10]),
        Flags = (VxacInputFlags)BinaryPrimitives.ReadUInt16LittleEndian(src[10..12]),
        ViewPitch = BinaryPrimitives.ReadSingleLittleEndian(src[12..16]),
        ViewYaw = BinaryPrimitives.ReadSingleLittleEndian(src[16..20]),
        ViewRoll = BinaryPrimitives.ReadSingleLittleEndian(src[20..24]),
        Forward = BinaryPrimitives.ReadSingleLittleEndian(src[24..28]),
        Side = BinaryPrimitives.ReadSingleLittleEndian(src[28..32]),
        Up = BinaryPrimitives.ReadSingleLittleEndian(src[32..36]),
        Buttons = BinaryPrimitives.ReadUInt16LittleEndian(src[36..38]),
        Impulse = src[38],
        WeaponId = src[39],
        CmdDt = BinaryPrimitives.ReadSingleLittleEndian(src[40..44]),
        OriginX = BinaryPrimitives.ReadSingleLittleEndian(src[44..48]),
        OriginY = BinaryPrimitives.ReadSingleLittleEndian(src[48..52]),
        OriginZ = BinaryPrimitives.ReadSingleLittleEndian(src[52..56]),
        VelX = BinaryPrimitives.ReadSingleLittleEndian(src[56..60]),
        VelY = BinaryPrimitives.ReadSingleLittleEndian(src[60..64]),
        VelZ = BinaryPrimitives.ReadSingleLittleEndian(src[64..68]),
        SmoothedPingMs = BinaryPrimitives.ReadSingleLittleEndian(src[68..72]),
        PacketLossPct = BinaryPrimitives.ReadSingleLittleEndian(src[72..76]),
        JitterMs = BinaryPrimitives.ReadSingleLittleEndian(src[76..80]),
    };

    public static void EncodeShotEngagement(in VxacShotEngagement r, Span<byte> dst)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst[0..4], r.Tick);
        BinaryPrimitives.WriteSingleLittleEndian(dst[4..8], r.ServerTime);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[8..10], r.ShooterSlot);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[10..12], r.TargetSlot);
        dst[12] = r.WeaponId;
        dst[13] = (byte)r.HitFlags;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[14..16], r.Reserved);
        BinaryPrimitives.WriteSingleLittleEndian(dst[16..20], r.HitboxNormX);
        BinaryPrimitives.WriteSingleLittleEndian(dst[20..24], r.HitboxNormY);
        BinaryPrimitives.WriteSingleLittleEndian(dst[24..28], r.Distance);
        BinaryPrimitives.WriteSingleLittleEndian(dst[28..32], r.ShooterSpeed);
        BinaryPrimitives.WriteSingleLittleEndian(dst[32..36], r.TargetSpeed);
        BinaryPrimitives.WriteSingleLittleEndian(dst[36..40], r.TargetFirstLosAgeMs);
        BinaryPrimitives.WriteSingleLittleEndian(dst[40..44], r.TargetLastSoundAgeMs);
        BinaryPrimitives.WriteSingleLittleEndian(dst[44..48], r.PreAimAngleErrorDeg);
    }

    public static VxacShotEngagement DecodeShotEngagement(ReadOnlySpan<byte> src) => new()
    {
        Tick = BinaryPrimitives.ReadUInt32LittleEndian(src[0..4]),
        ServerTime = BinaryPrimitives.ReadSingleLittleEndian(src[4..8]),
        ShooterSlot = BinaryPrimitives.ReadUInt16LittleEndian(src[8..10]),
        TargetSlot = BinaryPrimitives.ReadUInt16LittleEndian(src[10..12]),
        WeaponId = src[12],
        HitFlags = (VxacShotFlags)src[13],
        Reserved = BinaryPrimitives.ReadUInt16LittleEndian(src[14..16]),
        HitboxNormX = BinaryPrimitives.ReadSingleLittleEndian(src[16..20]),
        HitboxNormY = BinaryPrimitives.ReadSingleLittleEndian(src[20..24]),
        Distance = BinaryPrimitives.ReadSingleLittleEndian(src[24..28]),
        ShooterSpeed = BinaryPrimitives.ReadSingleLittleEndian(src[28..32]),
        TargetSpeed = BinaryPrimitives.ReadSingleLittleEndian(src[32..36]),
        TargetFirstLosAgeMs = BinaryPrimitives.ReadSingleLittleEndian(src[36..40]),
        TargetLastSoundAgeMs = BinaryPrimitives.ReadSingleLittleEndian(src[40..44]),
        PreAimAngleErrorDeg = BinaryPrimitives.ReadSingleLittleEndian(src[44..48]),
    };

    public static void EncodeVisibilityPair(in VxacVisibilityPair r, Span<byte> dst)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst[0..4], r.Tick);
        BinaryPrimitives.WriteSingleLittleEndian(dst[4..8], r.ServerTime);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[8..10], r.ViewerSlot);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[10..12], r.EnemySlot);
        dst[12] = (byte)r.VisFlags;
        dst[13] = r.Reserved0;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[14..16], r.Reserved1);
        BinaryPrimitives.WriteSingleLittleEndian(dst[16..20], r.Distance);
        BinaryPrimitives.WriteSingleLittleEndian(dst[20..24], r.CrosshairAngleDeg);
        BinaryPrimitives.WriteSingleLittleEndian(dst[24..28], r.LastLosAgeMs);
        BinaryPrimitives.WriteSingleLittleEndian(dst[28..32], r.LastSoundAgeMs);
        BinaryPrimitives.WriteSingleLittleEndian(dst[32..36], r.EnemyOriginX);
        BinaryPrimitives.WriteSingleLittleEndian(dst[36..40], r.EnemyOriginY);
        BinaryPrimitives.WriteSingleLittleEndian(dst[40..44], r.EnemyOriginZ);
        BinaryPrimitives.WriteSingleLittleEndian(dst[44..48], r.EnemyVelX);
        BinaryPrimitives.WriteSingleLittleEndian(dst[48..52], r.EnemyVelY);
        BinaryPrimitives.WriteSingleLittleEndian(dst[52..56], r.EnemyVelZ);
    }

    public static VxacVisibilityPair DecodeVisibilityPair(ReadOnlySpan<byte> src) => new()
    {
        Tick = BinaryPrimitives.ReadUInt32LittleEndian(src[0..4]),
        ServerTime = BinaryPrimitives.ReadSingleLittleEndian(src[4..8]),
        ViewerSlot = BinaryPrimitives.ReadUInt16LittleEndian(src[8..10]),
        EnemySlot = BinaryPrimitives.ReadUInt16LittleEndian(src[10..12]),
        VisFlags = (VxacVisFlags)src[12],
        Reserved0 = src[13],
        Reserved1 = BinaryPrimitives.ReadUInt16LittleEndian(src[14..16]),
        Distance = BinaryPrimitives.ReadSingleLittleEndian(src[16..20]),
        CrosshairAngleDeg = BinaryPrimitives.ReadSingleLittleEndian(src[20..24]),
        LastLosAgeMs = BinaryPrimitives.ReadSingleLittleEndian(src[24..28]),
        LastSoundAgeMs = BinaryPrimitives.ReadSingleLittleEndian(src[28..32]),
        EnemyOriginX = BinaryPrimitives.ReadSingleLittleEndian(src[32..36]),
        EnemyOriginY = BinaryPrimitives.ReadSingleLittleEndian(src[36..40]),
        EnemyOriginZ = BinaryPrimitives.ReadSingleLittleEndian(src[40..44]),
        EnemyVelX = BinaryPrimitives.ReadSingleLittleEndian(src[44..48]),
        EnemyVelY = BinaryPrimitives.ReadSingleLittleEndian(src[48..52]),
        EnemyVelZ = BinaryPrimitives.ReadSingleLittleEndian(src[52..56]),
    };

    public static void EncodeMatchEvent(in VxacMatchEvent r, Span<byte> dst)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst[0..4], r.Tick);
        BinaryPrimitives.WriteSingleLittleEndian(dst[4..8], r.ServerTime);
        dst[8] = (byte)r.EventKind;
        dst[9] = r.WeaponId;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[10..12], r.ActorSlot);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[12..14], r.TargetSlot);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[14..16], r.Reserved);
    }

    public static VxacMatchEvent DecodeMatchEvent(ReadOnlySpan<byte> src) => new()
    {
        Tick = BinaryPrimitives.ReadUInt32LittleEndian(src[0..4]),
        ServerTime = BinaryPrimitives.ReadSingleLittleEndian(src[4..8]),
        EventKind = (VxacEventKind)src[8],
        WeaponId = src[9],
        ActorSlot = BinaryPrimitives.ReadUInt16LittleEndian(src[10..12]),
        TargetSlot = BinaryPrimitives.ReadUInt16LittleEndian(src[12..14]),
        Reserved = BinaryPrimitives.ReadUInt16LittleEndian(src[14..16]),
    };

    private static void WriteShortString(Stream s, string text, int maxBytes)
    {
        byte[] bytes = Utf8.GetBytes(text);
        int len = Math.Min(bytes.Length, maxBytes);
        Span<byte> lenBuf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(lenBuf, (ushort)len);
        s.Write(lenBuf);
        if (len > 0)
            s.Write(bytes, 0, len);
    }

    private static string ReadShortString(Stream s, int maxBytes)
    {
        Span<byte> lenBuf = stackalloc byte[2];
        ReadExactly(s, lenBuf);
        int len = BinaryPrimitives.ReadUInt16LittleEndian(lenBuf);
        if (len > maxBytes)
            throw new InvalidDataException($"VXAC string length {len} exceeds bound {maxBytes}.");
        if (len == 0)
            return "";
        byte[] buf = new byte[len];
        ReadExactly(s, buf);
        return Utf8.GetString(buf);
    }

    internal static void ReadExactly(Stream s, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = s.Read(buffer[offset..]);
            if (n <= 0)
                throw new EndOfStreamException("Unexpected end of VXAC stream.");
            offset += n;
        }
    }
}

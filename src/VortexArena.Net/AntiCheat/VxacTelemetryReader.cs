using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace VortexArena.Net.AntiCheat;

/// <summary>Decoded contents of a <c>.vxac</c> or <c>.vxac.gz</c> server telemetry file.</summary>
public sealed class VxacRecording
{
    public VxacHeader Header { get; init; }
    public List<VxacInputSubstep> Inputs { get; } = new();
    public List<VxacShotEngagement> Shots { get; } = new();
    public List<VxacVisibilityPair> VisibilityPairs { get; } = new();
    public List<VxacMatchEvent> Events { get; } = new();
}

/// <summary>Reads and validates raw <c>.vxac</c> or gzipped <c>.vxac.gz</c> server telemetry files.</summary>
public static class VxacTelemetryReader
{
    public static VxacRecording ReadFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadStream(fs);
    }

    public static VxacRecording ReadStream(Stream input)
    {
        // Peek first 2 bytes to auto-detect gzip magic (0x1F 0x8B) vs raw VXAC.
        Span<byte> peek = stackalloc byte[2];
        int got = input.Read(peek);
        if (got < 2)
            throw new EndOfStreamException("VXAC stream too short.");

        Stream stream = input.CanSeek
            ? RewindAndMaybeDecompress(input, peek)
            : PrependAndMaybeDecompress(input, peek);

        bool ownsStream = !ReferenceEquals(stream, input);
        try
        {
            VxacHeader header = VxacFormat.ReadHeader(stream);
            var rec = new VxacRecording { Header = header };
            Span<byte> payload = stackalloc byte[VxacFormat.MaxRecordPayloadBytes];
            while (true)
            {
                int tag = stream.ReadByte();
                if (tag < 0)
                    break;
                switch ((VxacRecordKind)tag)
                {
                    case VxacRecordKind.InputSubstep:
                        VxacFormat.ReadExactly(stream, payload[..VxacFormat.InputSubstepBytes]);
                        rec.Inputs.Add(VxacFormat.DecodeInputSubstep(payload[..VxacFormat.InputSubstepBytes]));
                        break;
                    case VxacRecordKind.ShotEngagement:
                        VxacFormat.ReadExactly(stream, payload[..VxacFormat.ShotEngagementBytes]);
                        rec.Shots.Add(VxacFormat.DecodeShotEngagement(payload[..VxacFormat.ShotEngagementBytes]));
                        break;
                    case VxacRecordKind.VisibilityPair:
                        VxacFormat.ReadExactly(stream, payload[..VxacFormat.VisibilityPairBytes]);
                        rec.VisibilityPairs.Add(VxacFormat.DecodeVisibilityPair(payload[..VxacFormat.VisibilityPairBytes]));
                        break;
                    case VxacRecordKind.MatchEvent:
                        VxacFormat.ReadExactly(stream, payload[..VxacFormat.MatchEventBytes]);
                        rec.Events.Add(VxacFormat.DecodeMatchEvent(payload[..VxacFormat.MatchEventBytes]));
                        break;
                    default:
                        throw new InvalidDataException($"Unknown VXAC record tag {tag}.");
                }
            }
            return rec;
        }
        finally
        {
            if (ownsStream)
                stream.Dispose();
        }
    }

    private static Stream RewindAndMaybeDecompress(Stream input, ReadOnlySpan<byte> peek)
    {
        input.Seek(-2, SeekOrigin.Current);
        if (peek[0] == 0x1F && peek[1] == 0x8B)
            return new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        return input;
    }

    private static Stream PrependAndMaybeDecompress(Stream input, ReadOnlySpan<byte> peek)
    {
        var ms = new MemoryStream();
        ms.Write(peek);
        input.CopyTo(ms);
        ms.Position = 0;
        if (peek[0] == 0x1F && peek[1] == 0x8B)
            return new GZipStream(ms, CompressionMode.Decompress, leaveOpen: false);
        return ms;
    }
}

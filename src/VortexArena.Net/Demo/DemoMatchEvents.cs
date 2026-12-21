using System;
using System.Collections.Generic;
using System.IO;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net.Demo;

/// <summary>
/// One recorded match moment (<see cref="MatchEventKind"/>) in net terms: player net ids (0 = nobody, or someone
/// with no net id such as a monster), team numbers, and a short detail. Written as a
/// <see cref="DemoFrameType.MatchEvent"/> frame at the tick it happened, so a relay uplink carries it live, and
/// gathered again into the <see cref="DemoFormat.SectionMatchEvents"/> trailer section when the recording stops.
/// </summary>
public readonly record struct DemoMatchEvent(
    uint Tick,
    MatchEventKind Kind,
    ushort Actor,
    ushort Other,
    byte ActorTeam,
    byte OtherTeam,
    ObjectiveType Object,
    byte ObjectTeam,
    string Detail)
{
    /// <summary>The longest detail kept, in UTF-16 chars (a weapon or buff name, a race time): a bound so a broken or
    /// hostile stream cannot make every event carry kilobytes.</summary>
    public const int MaxDetailChars = 48;

    /// <summary>Payload of a MatchEvent frame (the tick is the frame's own).</summary>
    public void Encode(BitWriter w)
    {
        w.WriteByte((byte)Kind);
        w.WriteUShort(Actor);
        w.WriteUShort(Other);
        w.WriteByte(ActorTeam);
        w.WriteByte(OtherTeam);
        w.WriteByte((byte)Object);
        w.WriteByte(ObjectTeam);
        w.WriteString(Clip(Detail));
    }

    /// <summary>Decode a MatchEvent frame payload; false when it is malformed.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> payload, uint tick, out DemoMatchEvent e)
    {
        var r = new BitReader(payload);
        var kind = (MatchEventKind)r.ReadByte();
        int actor = r.ReadUShort();
        int other = r.ReadUShort();
        int actorTeam = r.ReadByte();
        int otherTeam = r.ReadByte();
        var obj = (ObjectiveType)r.ReadByte();
        int objTeam = r.ReadByte();
        string detail = r.ReadString();
        if (r.BadRead || kind == MatchEventKind.None)
        {
            e = default;
            return false;
        }
        e = new DemoMatchEvent(tick, kind, (ushort)actor, (ushort)other, (byte)actorTeam, (byte)otherTeam, obj,
            (byte)objTeam, Clip(detail));
        return true;
    }

    internal static string Clip(string? s)
        => string.IsNullOrEmpty(s) ? "" : s.Length <= MaxDetailChars ? s : s[..MaxDetailChars];

    /// <summary>Clamp a gameplay team number into a byte (<see cref="Teams"/>: 0, or 4/13/12/9; anything else is 0).</summary>
    public static byte TeamByte(float team) => team is >= 0f and <= 255f ? (byte)team : (byte)0;

    /// <summary>Clamp a net id into the ushort the event carries (a negative or huge id is nobody).</summary>
    public static ushort IdUShort(int netId) => netId is > 0 and <= ushort.MaxValue ? (ushort)netId : (ushort)0;
}

public static partial class DemoFormat
{
    /// <summary>[match events] Trailer section: every <see cref="DemoMatchEvent"/> of the recording, in order. An
    /// index for opening a file (the frames hold the same events); older readers skip it by length.</summary>
    public const ushort SectionMatchEvents = 4;

    /// <summary>The most match events a section carries (a bound on what a file may make a reader allocate; a 3-hour
    /// 16-player match records a few thousand).</summary>
    public const int MaxMatchEvents = 200_000;

    internal static void WriteMatchEvents(BinaryWriter w, IReadOnlyList<DemoMatchEvent> events)
    {
        int n = Math.Min(events.Count, MaxMatchEvents);
        w.Write((uint)n);
        for (int i = 0; i < n; i++)
        {
            DemoMatchEvent e = events[i];
            w.Write(e.Tick);
            w.Write((byte)e.Kind);
            w.Write(e.Actor);
            w.Write(e.Other);
            w.Write(e.ActorTeam);
            w.Write(e.OtherTeam);
            w.Write((byte)e.Object);
            w.Write(e.ObjectTeam);
            WriteString(w, DemoMatchEvent.Clip(e.Detail));
        }
    }

    internal static List<DemoMatchEvent> ReadMatchEvents(BinaryReader r)
    {
        uint count = r.ReadUInt32();
        if (count > MaxMatchEvents)
            throw new InvalidDataException("match event section too large");
        var list = new List<DemoMatchEvent>((int)Math.Min(count, 4096u));
        for (uint i = 0; i < count; i++)
        {
            uint tick = r.ReadUInt32();
            var kind = (MatchEventKind)r.ReadByte();
            ushort actor = r.ReadUInt16();
            ushort other = r.ReadUInt16();
            byte actorTeam = r.ReadByte();
            byte otherTeam = r.ReadByte();
            var obj = (ObjectiveType)r.ReadByte();
            byte objTeam = r.ReadByte();
            string detail = DemoMatchEvent.Clip(ReadString(r));
            if (kind != MatchEventKind.None)
                list.Add(new DemoMatchEvent(tick, kind, actor, other, actorTeam, otherTeam, obj, objTeam, detail));
        }
        return list;
    }
}

/// <summary>[match events] The round-end event a broadcast round notification stands for: the rounds have no typed
/// end hook shared by every mode, but every mode announces the end with the same INFO notifications.</summary>
public static class DemoRoundEndEvent
{
    /// <summary>The <see cref="MatchEventKind.RoundEnd"/> event for INFO notification <paramref name="registryName"/>
    /// (winning team, or 0 with detail "tied"/"over"/the winner's name), or null when it is not a round end.</summary>
    public static (int Team, string Detail)? Classify(string? registryName, string? firstArg = null)
        => registryName switch
        {
            "INFO_ROUND_TEAM_WIN_RED" => (Teams.Red, ""),
            "INFO_ROUND_TEAM_WIN_BLUE" => (Teams.Blue, ""),
            "INFO_ROUND_TEAM_WIN_YELLOW" => (Teams.Yellow, ""),
            "INFO_ROUND_TEAM_WIN_PINK" => (Teams.Pink, ""),
            "INFO_ROUND_PLAYER_WIN" => (0, DemoMarkerClassifier.PlainLabel(firstArg ?? "", DemoMatchEvent.MaxDetailChars)),
            "INFO_ROUND_TIED" => (0, "tied"),
            "INFO_ROUND_OVER" => (0, "over"),
            _ => null,
        };
}

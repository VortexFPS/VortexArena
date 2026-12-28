using System;
using System.Collections.Generic;
using System.Globalization;
using VortexArena.Common.Diagnostics;

namespace VortexArena.Engine.Console;

/// <summary>
/// Works out which <see cref="ConsoleChannel"/> a log line belongs to. A channel named at the call site wins,
/// then warnings and errors go to <see cref="ConsoleChannel.Errors"/>, then the <c>[Tag]</c> at the start of the
/// line decides. Anything left is <see cref="ConsoleChannel.System"/>.
/// </summary>
public static class ConsoleChannels
{
    /// <summary>The order the filter rail lists them in.</summary>
    public static readonly ConsoleChannel[] Filterable =
        { ConsoleChannel.Chat, ConsoleChannel.Net, ConsoleChannel.Perf, ConsoleChannel.Errors, ConsoleChannel.Legacy };

    /// <summary>How many channels there are, for arrays indexed by channel.</summary>
    public static readonly int Count = Enum.GetValues<ConsoleChannel>().Length;

    // The part of a tag before the first '.', ':', '-' or space, or the whole tag.
    private static readonly Dictionary<string, ConsoleChannel> Tags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chat"] = ConsoleChannel.Chat, ["say"] = ConsoleChannel.Chat,

        ["net"] = ConsoleChannel.Net, ["netgame"] = ConsoleChannel.Net, ["clientnet"] = ConsoleChannel.Net,
        ["servernet"] = ConsoleChannel.Net, ["nettransport"] = ConsoleChannel.Net, ["netloopback"] = ConsoleChannel.Net,
        ["nettrace"] = ConsoleChannel.Net, ["reconcile"] = ConsoleChannel.Net, ["rcon"] = ConsoleChannel.Net,
        ["master"] = ConsoleChannel.Net, ["serverbrowser"] = ConsoleChannel.Net, ["enet"] = ConsoleChannel.Net,

        ["perf"] = ConsoleChannel.Perf, ["frameprofiler"] = ConsoleChannel.Perf, ["frameprofile"] = ConsoleChannel.Perf,
        ["hitch"] = ConsoleChannel.Perf, ["bench"] = ConsoleChannel.Perf, ["r_frametimes"] = ConsoleChannel.Perf,
        ["loadtimeline"] = ConsoleChannel.Perf, ["vram census"] = ConsoleChannel.Perf, ["governor"] = ConsoleChannel.Perf,
        ["motiontrace"] = ConsoleChannel.Perf,

        ["error"] = ConsoleChannel.Errors, ["warning"] = ConsoleChannel.Errors,

        ["legacy"] = ConsoleChannel.Legacy, ["legacymenu"] = ConsoleChannel.Legacy, ["legacygame"] = ConsoleChannel.Legacy,
        ["csqc"] = ConsoleChannel.Legacy,
    };

    private static readonly char[] TagBreaks = { '.', ':', '-', ' ' };

    public static ConsoleChannel Classify(in LogEntry entry) => Classify(entry.Level, entry.Message, entry.Channel);

    public static ConsoleChannel Classify(LogLevel level, string message, ConsoleChannel? named = null)
    {
        if (named is { } channel)
            return channel;
        if (level is LogLevel.Fatal or LogLevel.Severe or LogLevel.Warn)
            return ConsoleChannel.Errors;
        if (string.IsNullOrEmpty(message))
            return ConsoleChannel.System;
        if (message[0] == '\x01')                       // DarkPlaces marks a chat line with a leading \x01
            return ConsoleChannel.Chat;

        // Only the start of the line matters, so a long dump is not stripped of its colours to find that out.
        string head = Log.StripColors(message.Length > 96 ? message[..96] : message).TrimStart();
        if (head.Length > 2 && head[0] == '[')
        {
            int end = head.IndexOf(']');
            if (end > 1)
            {
                string tag = head[1..end];
                if (Tags.TryGetValue(tag, out ConsoleChannel whole))
                    return whole;
                int cut = tag.IndexOfAny(TagBreaks);
                if (cut > 0 && Tags.TryGetValue(tag[..cut], out ConsoleChannel part))
                    return part;
            }
            return ConsoleChannel.System;
        }
        if (head.StartsWith("error:", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("warning:", StringComparison.OrdinalIgnoreCase))
            return ConsoleChannel.Errors;
        if (head.StartsWith("legacy:", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("legacy ", StringComparison.OrdinalIgnoreCase))
            return ConsoleChannel.Legacy;
        return ConsoleChannel.System;
    }

    /// <summary>The caption on the filter rail (null = every channel).</summary>
    public static string Label(ConsoleChannel? channel) => channel switch
    {
        null => "All",
        ConsoleChannel.System => "Sys",
        ConsoleChannel.Chat => "Chat",
        ConsoleChannel.Net => "Net",
        ConsoleChannel.Perf => "Perf",
        ConsoleChannel.Errors => "Err",
        _ => "Leg",
    };

    /// <summary>A pill's count: nothing for zero, and never wider than three characters.</summary>
    public static string Badge(int count) => count switch
    {
        <= 0 => "",
        > 99 => "99+",
        _ => count.ToString(CultureInfo.InvariantCulture),
    };
}

/// <summary>How <c>con_timestamps</c> writes the time a line was logged.</summary>
public static class ConsoleTimestamps
{
    /// <summary>The modes of <c>con_timestamps</c>: 0 = none, 1 = seconds, 2 = milliseconds.</summary>
    public const int Off = 0, Seconds = 1, Milliseconds = 2;

    /// <summary><paramref name="local"/> as <c>HH:mm:ss</c> or <c>HH:mm:ss.fff</c>, or "" when they are off.</summary>
    public static string Format(DateTime local, int mode) => mode switch
    {
        <= Off => "",
        Seconds => local.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
        _ => local.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
    };

    /// <summary>What the next press of the Time button sets: off, seconds, milliseconds, off again.</summary>
    public static int Next(int mode) => mode is < Off or >= Milliseconds ? Off : mode + 1;
}

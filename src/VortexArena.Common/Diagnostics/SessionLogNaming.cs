using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace VortexArena.Common.Diagnostics;

/// <summary>
/// Pure filename generation and retention helpers for <c>FrameProfiler</c>'s per-session log/CSV pairs
/// (<c>session-YYYYMMDD-HHMMSS-p&lt;pid&gt;.{log,csv}</c>). Lives in <c>VortexArena.Common</c> so the naming and
/// pruning contract is directly unit-tested without Godot.
/// </summary>
public static class SessionLogNaming
{
    /// <summary>
    /// Build a collision-free session file stem for <paramref name="launchWall"/> and <paramref name="processId"/>.
    /// The <c>-p&lt;pid&gt;</c> suffix prevents simultaneous game processes launched in the same second (e.g. a
    /// local server and multiple test clients sharing <c>&lt;userdir&gt;/logs/</c>) from failing to open the same
    /// file while keeping <c>session-YYYYMMDD-HHMMSS…</c> lexicographically ordered by launch time.
    /// </summary>
    public static string BuildStem(DateTime launchWall, int processId)
    {
        string stamp = launchWall.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return $"session-{stamp}-p{processId.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Return the oldest session stems (ascending chronological order) beyond <paramref name="keepSessions"/> from a
    /// directory listing of <c>session-*.*</c> files. Pairs a <c>.log</c> and <c>.csv</c> with the same stem into one
    /// session and works identically across both legacy <c>session-YYYYMMDD-HHMMSS</c> and PID-suffixed stems.
    /// </summary>
    public static IReadOnlyList<string> SelectStemsToPrune(IEnumerable<string> filePaths, int keepSessions)
    {
        if (keepSessions < 0)
            keepSessions = 0;

        var stems = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string path in filePaths)
        {
            string ext = Path.GetExtension(path);
            if (!ext.Equals(".log", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".csv", StringComparison.OrdinalIgnoreCase))
                continue;

            string stem = Path.GetFileNameWithoutExtension(path);
            if (!stem.StartsWith("session-", StringComparison.Ordinal))
                continue;

            stems.Add(stem);
        }

        if (stems.Count <= keepSessions)
            return Array.Empty<string>();

        int toDelete = stems.Count - keepSessions;
        var result = new List<string>(toDelete);
        foreach (string stem in stems)
        {
            if (result.Count >= toDelete)
                break;
            result.Add(stem);
        }
        return result;
    }
}

// Camera paths (T75 part 2) — the Demos menu's "Play with script" handoff to the next replay. Godot-free.
using System;
using System.IO;

namespace VortexArena.Net.Cinematic;

/// <summary>
/// [T75] A one-shot "load this script into the replay of that demo". The menu sets it, then starts the replay; the
/// replay is a new game node, so the request has to cross a static. Two rules keep a stale request from leaking into a
/// replay it was not meant for: the request names its demo, and <see cref="Take"/> clears it whichever demo asks — so a
/// replay that fails before its camera is set up (a parity refusal, an unreadable file) cannot leave it for the next
/// `playdemo` of a different recording.
/// </summary>
public sealed class ReplayScriptHandoff
{
    private (string Demo, string Script)? _pending;
    private readonly object _lock = new();

    /// <summary>The handoff the Demos menu and the native replay share.</summary>
    public static ReplayScriptHandoff Shared { get; } = new();

    /// <summary>Whether a request is waiting (for tests and diagnostics).</summary>
    public bool HasPending
    {
        get { lock (_lock) return _pending is not null; }
    }

    /// <summary>Ask the next replay of <paramref name="demoPath"/> to load <paramref name="scriptPath"/>.</summary>
    public void Set(string demoPath, string scriptPath)
    {
        ArgumentNullException.ThrowIfNull(demoPath);
        ArgumentNullException.ThrowIfNull(scriptPath);
        lock (_lock) _pending = (demoPath, scriptPath);
    }

    /// <summary>Drop any request (a plain Play).</summary>
    public void Clear()
    {
        lock (_lock) _pending = null;
    }

    /// <summary>
    /// Called by every replay as it starts: the script meant for <paramref name="demoPath"/>, or null. The request is
    /// gone afterwards either way.
    /// </summary>
    public string? Take(string demoPath)
    {
        (string Demo, string Script)? p;
        lock (_lock)
        {
            p = _pending;
            _pending = null;
        }
        if (p is not { } req || string.IsNullOrEmpty(demoPath))
            return null;
        return SamePath(req.Demo, demoPath) ? req.Script : null;
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            a = Path.GetFullPath(a);
            b = Path.GetFullPath(b);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        StringComparison cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(a, b, cmp);
    }
}

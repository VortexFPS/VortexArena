using System;

namespace VortexArena.Engine.Audio;

/// <summary>
/// Tracks window focus/minimize idle-mute state and guards against one-shot / announcer sound bursts
/// when returning from a minimized or unfocused window (or after a large catch-up frame gap where
/// backlogged network packets drain in a single frame). Shared by both legacy mode and native mode.
/// </summary>
public sealed class AudioFocusGuard
{
    /// <summary>A frame delta at or above this threshold (seconds) is treated as a pause/minimize catch-up frame.</summary>
    public const double DefaultCatchUpGapSeconds = 0.5;

    /// <summary>Suppress backlogged one-shots for this many seconds after focus/unminimize returns.</summary>
    public const double DefaultRefocusSuppressSeconds = 0.25;

    /// <summary>Minimum spacing (seconds) between distinct announcer triggers so a packet burst never stacks them.</summary>
    public const double DefaultAnnouncerBurstSpacingSeconds = 0.15;

    /// <summary>Anti-spam window (seconds) for identical announcer samples (matches QC <c>cl_announcer_antispam</c>).</summary>
    public const double DefaultAnnouncerDuplicateWindowSeconds = 2.0;

    public double CatchUpGapSeconds { get; set; } = DefaultCatchUpGapSeconds;
    public double RefocusSuppressSeconds { get; set; } = DefaultRefocusSuppressSeconds;
    public double AnnouncerBurstSpacingSeconds { get; set; } = DefaultAnnouncerBurstSpacingSeconds;
    public double AnnouncerDuplicateWindowSeconds { get; set; } = DefaultAnnouncerDuplicateWindowSeconds;

    public bool WindowFocused { get; private set; } = true;
    public bool WindowMinimized { get; private set; }
    public bool IsBlocked { get; private set; }

    private double _suppressUntil = double.NegativeInfinity;
    private double _lastAnnouncerAt = double.NegativeInfinity;
    private string _lastAnnouncerSample = "";

    /// <summary>
    /// Computes DarkPlaces' <c>snd_mutewhenidle</c> block condition:
    /// 1 = muted while unfocused, 2 = muted only while minimized, anything else = never muted.
    /// </summary>
    public static bool ComputeBlocked(bool focused, bool minimized, int muteWhenIdle, bool noIdleMute = false)
    {
        if (noIdleMute) return false;
        return muteWhenIdle switch
        {
            1 => !focused || minimized,
            2 => minimized,
            _ => false,
        };
    }

    /// <summary>True when a sample path belongs to the announcer voice pack (<c>announcer/...</c>).</summary>
    public static bool IsAnnouncerSample(string? sample)
    {
        if (string.IsNullOrWhiteSpace(sample)) return false;
        string s = sample.Trim().Replace('\\', '/');
        if (s.StartsWith("sound/", StringComparison.OrdinalIgnoreCase))
            s = s["sound/".Length..];
        return s.StartsWith("announcer/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Update window focus/minimize state and <c>snd_mutewhenidle</c>. Returns true when the caller should
    /// immediately flush stale non-looping sounds (e.g., returning from minimized/unfocused or un-blocking audio).
    /// </summary>
    public bool UpdateFocus(bool focused, bool minimized, int muteWhenIdle, double nowSeconds, bool noIdleMute = false)
    {
        bool wasFocused = WindowFocused;
        bool wasMinimized = WindowMinimized;
        bool wasBlocked = IsBlocked;

        WindowFocused = focused;
        WindowMinimized = minimized;
        IsBlocked = ComputeBlocked(focused, minimized, muteWhenIdle, noIdleMute);

        bool regainedFocus = (!wasFocused && focused) || (wasMinimized && !minimized);
        bool unblocked = wasBlocked && !IsBlocked;
        if (regainedFocus || unblocked)
        {
            _suppressUntil = Math.Max(_suppressUntil, nowSeconds + RefocusSuppressSeconds);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Begin a game frame with wall-clock time <paramref name="nowSeconds"/> and elapsed delta
    /// <paramref name="frameDeltaSeconds"/>. Returns true if the frame is a large catch-up gap and the caller
    /// should flush stale non-looping sounds before processing backlogged packets.
    /// </summary>
    public bool BeginFrame(double nowSeconds, double frameDeltaSeconds)
    {
        if (double.IsFinite(frameDeltaSeconds) && frameDeltaSeconds >= CatchUpGapSeconds)
        {
            _suppressUntil = Math.Max(_suppressUntil, nowSeconds + RefocusSuppressSeconds);
            return true;
        }
        return false;
    }

    /// <summary>True while one-shot sounds are currently suppressed (blocked or inside the post-refocus drain window).</summary>
    public bool IsSuppressingOneShots(double nowSeconds) => IsBlocked || nowSeconds < _suppressUntil;

    /// <summary>
    /// Decide whether a sound trigger should be suppressed. Looping sounds are never suppressed so ambient
    /// level audio and music survive focus transitions cleanly. Non-looping one-shots are dropped while audio is
    /// blocked or during a post-minimize/catch-up drain window; announcer samples additionally enforce burst
    /// pacing and duplicate deduplication.
    /// </summary>
    public bool ShouldSuppress(string? sample, double nowSeconds, bool isLooping)
    {
        if (isLooping)
            return false;

        if (IsSuppressingOneShots(nowSeconds))
            return true;

        if (IsAnnouncerSample(sample))
        {
            string normalized = NormalizeSample(sample!);
            if (nowSeconds - _lastAnnouncerAt < AnnouncerBurstSpacingSeconds)
                return true;
            if (normalized.Equals(_lastAnnouncerSample, StringComparison.OrdinalIgnoreCase)
                && nowSeconds - _lastAnnouncerAt < AnnouncerDuplicateWindowSeconds)
                return true;

            _lastAnnouncerSample = normalized;
            _lastAnnouncerAt = nowSeconds;
        }

        return false;
    }

    /// <summary>Reset dedup/suppression state (e.g., on disconnect or level change).</summary>
    public void Reset()
    {
        _suppressUntil = double.NegativeInfinity;
        _lastAnnouncerAt = double.NegativeInfinity;
        _lastAnnouncerSample = "";
    }

    private static string NormalizeSample(string sample)
    {
        string s = sample.Trim().Replace('\\', '/');
        if (s.StartsWith("sound/", StringComparison.OrdinalIgnoreCase))
            s = s["sound/".Length..];
        if (s.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];
        return s;
    }
}

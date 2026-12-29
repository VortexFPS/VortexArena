using System;
using System.Collections.Generic;

namespace VortexArena.Common.Diagnostics;

/// <summary>Control kind for a Developer Settings entry.</summary>
public enum DevSettingControlKind
{
    Toggle,
    Choice,
    Slide,
    Action,
}

/// <summary>
/// Pure-C# descriptor for a Developer Settings menu binding. Used by both <c>SettingsData.Developer</c>
/// (UI layout) and xUnit tests (verifying every exposed cvar is registered, bounded, and documented).
/// </summary>
public sealed record DevSettingBinding(
    string Section,
    string Label,
    string CvarName,
    DevSettingControlKind Kind,
    float Min = 0f,
    float Max = 0f,
    float Step = 0f);

/// <summary>
/// Single source of truth for the cvars surfaced under <b>Settings → Developer</b>.
/// </summary>
public static class DeveloperSettingsCatalog
{
    public const string SectionFrameProfiler = "Frame Profiler";
    public const string SectionHitchDetection = "Hitch Detection & Logging";
    public const string SectionNetworkSim = "Network Simulation / Fake Lag";
    public const string SectionConsole = "Console";
    public const string SectionScreenshotsAndDev = "Screenshots & Developer Tools";

    /// <summary>All cvar-backed controls exposed in Settings → Developer.</summary>
    public static IReadOnlyList<DevSettingBinding> Bindings { get; } = new DevSettingBinding[]
    {
        // Frame Profiler
        new(SectionFrameProfiler, "Frame profiler overlay", HitchProfilerCvars.FrameProfiler, DevSettingControlKind.Choice),
        new(SectionFrameProfiler, "Expanded live scope tree", HitchProfilerCvars.Expanded, DevSettingControlKind.Toggle),
        new(SectionFrameProfiler, "Show FPS counter", "showfps", DevSettingControlKind.Toggle),
        new(SectionFrameProfiler, "Show ping readout", "showping", DevSettingControlKind.Toggle),
        new(SectionFrameProfiler, "Show world position", "showposition", DevSettingControlKind.Toggle),
        new(SectionFrameProfiler, "Show netgraph", "shownetgraph", DevSettingControlKind.Toggle),
        new(SectionFrameProfiler, "Render CPU / GPU timing", HitchProfilerCvars.RenderTime, DevSettingControlKind.Toggle),
        new(SectionFrameProfiler, "Sampling watchdog thread", HitchProfilerCvars.Watchdog, DevSettingControlKind.Toggle),

        // Hitch Detection & Logging
        new(SectionHitchDetection, "Hitch detection", HitchProfilerCvars.HitchDetect, DevSettingControlKind.Toggle),
        new(SectionHitchDetection, "Quiet hitch file logging", HitchProfilerCvars.HitchLog, DevSettingControlKind.Toggle),
        new(SectionHitchDetection, "Print hitches to console", HitchProfilerCvars.HitchConsole, DevSettingControlKind.Toggle),
        new(SectionHitchDetection, "On-screen hitch alert flash", HitchProfilerCvars.Alert, DevSettingControlKind.Toggle),
        new(SectionHitchDetection, "Hitch threshold (ms)", HitchProfilerCvars.HitchMs, DevSettingControlKind.Slide, 4f, 100f, 1f),
        new(SectionHitchDetection, "Hitch spike multiplier", HitchProfilerCvars.HitchFactor, DevSettingControlKind.Slide, 1.2f, 5.0f, 0.1f),
        new(SectionHitchDetection, "Hitch collapse window", HitchProfilerCvars.HitchWindow, DevSettingControlKind.Slide, 0.2f, 5.0f, 0.2f),
        new(SectionHitchDetection, "Post-hitch movement hold", "cl_movement_hitch_hold", DevSettingControlKind.Toggle),

        // Network Simulation / Fake Lag
        new(SectionNetworkSim, "Simulated ping (RTT)", "net_fakelag", DevSettingControlKind.Slide, 0f, 500f, 5f),
        new(SectionNetworkSim, "Latency jitter", "net_fakelag_jitter", DevSettingControlKind.Slide, 0f, 150f, 5f),
        new(SectionNetworkSim, "Packet loss (both ways)", "net_fakeloss", DevSettingControlKind.Slide, 0f, 50f, 1f),
        new(SectionNetworkSim, "Outgoing packet loss", "net_fakeloss_send", DevSettingControlKind.Slide, 0f, 50f, 1f),
        new(SectionNetworkSim, "Incoming packet loss", "net_fakeloss_receive", DevSettingControlKind.Slide, 0f, 50f, 1f),
        new(SectionNetworkSim, "Duplicate packets", "net_fakeduplicate", DevSettingControlKind.Slide, 0f, 25f, 1f),
        new(SectionNetworkSim, "Net input pipeline trace", "net_input_trace", DevSettingControlKind.Toggle),
        new(SectionNetworkSim, "Client send rate", "cl_netfps", DevSettingControlKind.Choice),
        new(SectionNetworkSim, "Motion trace CSV", "cl_motion_trace", DevSettingControlKind.Toggle),

        // Console
        new(SectionConsole, "Autocomplete suggestion drawer", "con_autocomplete_drawer", DevSettingControlKind.Toggle),
        new(SectionConsole, "Console timestamps", "con_timestamps", DevSettingControlKind.Choice),
        new(SectionConsole, "Side live inspector panel", "con_inspector", DevSettingControlKind.Toggle),
        new(SectionConsole, "Pinned watches & macros bar", "con_watchbar", DevSettingControlKind.Toggle),
        new(SectionConsole, "Console emblem opacity", "scr_conlogo_alpha", DevSettingControlKind.Slide, 0f, 1f, 0.02f),

        // Screenshots & Developer Tools
        new(SectionScreenshotsAndDev, "Screenshot comments prompt", "screenshotcomments", DevSettingControlKind.Toggle),
        new(SectionScreenshotsAndDev, "Developer log verbosity", "developer", DevSettingControlKind.Choice),
        new(SectionScreenshotsAndDev, "Camera frustum error probe", "r_debug_frustum_probe", DevSettingControlKind.Toggle),
    };
}

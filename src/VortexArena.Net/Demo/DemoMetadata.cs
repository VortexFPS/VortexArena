using System;
using System.Collections.Generic;
using System.Numerics;

namespace VortexArena.Net.Demo;

// [T78] The format-v3 additions to the .xgd container (planning/specs/demo-replay-and-spectator.md §5, §15 "Format
// v3"): who recorded the demo, the typed marker sidecar, the loop-sound index, the asset manifest, and the per-tick
// state channels and view angles. Everything in this file that lands in the HEADER or a TRAILER is plain data the
// container owns (ids, ticks, names, hashes): spec §16 rule 1 says the menu must be able to list, preview and gate a
// demo with any engine version and no game code, so none of it may depend on a wire codec or a registry order.

/// <summary>[T78] Who produced a demo (spec §15 v3 item 4). The 2026-06-13 decision: a client demo is PVS-limited
/// (it holds only what the server sent that one viewer) but still supports every view mode; the menu warns, it does
/// not refuse.</summary>
public enum DemoKind : byte
{
    /// <summary>The server's omniscient tap (sv_autodemo / <c>record</c> on a listen or dedicated server).</summary>
    Server = 0,

    /// <summary>A client's recording of the stream it received (T62b, not written by any recorder yet).</summary>
    Client = 1,

    /// <summary>[T80] The match server's feed as a relay received it (the uplink sink, and the relay's own recording,
    /// spec §18.6). Omniscient like a server demo, but it leaves the match server for an audience, so it keeps only
    /// PUBLIC chat: team chat and private messages never leave the match server (§18.7).</summary>
    Relay = 2,
}

/// <summary>
/// [T78] The sticky, game-scoped state a v3 demo records "when changed" (a <see cref="DemoFrameType.State"/> frame):
/// the latest frame of a channel at or before the playhead IS that channel's state. The recorder re-emits every
/// channel right after each keyframe, so a seek rebuilds the state from the keyframe forward with no backward scan.
/// The payloads are wire blocks, i.e. content-scoped (§16): the container stores them opaquely.
/// </summary>
public enum DemoStateChannel : byte
{
    /// <summary>The <see cref="ScoreInfoBlock"/> bytes (column labels/flags, gametype, teamplay).</summary>
    ScoreInfo = 1,

    /// <summary>The <see cref="ScoreboardBlock"/> bytes (per-player columns — frags, deaths, score — and the team
    /// totals). Recorded without any per-viewer item-pickup tally.</summary>
    Scoreboard = 2,

    /// <summary>The <c>NetControl.MatchState</c> packet (match clock: game start, time limit, warmup, overtime,
    /// intermission), control byte included. Its game-start time is on the recording's clock; playback rebases it.</summary>
    MatchState = 3,

    /// <summary>The Onslaught radar link graph: the <c>NetControl.RadarLinks</c> body after its per-sender sequence
    /// (count byte + segments). Playback prefixes the replay host's own sequence.</summary>
    RadarLinks = 4,

    // [T78 recorder gaps, 2026-12-17] Additive v3 channels: no version bump. An older v3 reader drops an unknown
    // channel as malformed and plays on without it (DemoStateIndex.IsWellFormed's default), and a file without them
    // plays as before, so old and new v3 files stay playable both ways. Each one records what a LIVE SPECTATOR
    // receives, never one player's private view, so a relay feed built from them leaks nothing a spectator could not
    // see live (spec §18.10). Layouts: DemoLiveState.

    /// <summary>The <see cref="GametypeStatusBlock"/> bytes as a live spectator gets them (the mode HUD: CA/FT alive
    /// counts, CTF flag states, KH keys, Domination pps, Keepaway/NexBall carriers, LMS leaders, Survival roles —
    /// hunters only once the round is over). Player ids are remapped on playback like the scoreboard's.</summary>
    GametypeStatus = 5,

    /// <summary>The whole <c>NetControl.ItemsTime</c> packet a spectator gets (tier + the respawn-time table),
    /// control byte included. Its times are on the recording's clock; playback rebases them.</summary>
    ItemsTime = 6,

    /// <summary>The <c>NetControl.Waypoints</c> body after the per-peer sequence (time, count, sprites) for the
    /// spectator rule set. Playback re-heads it under its own sequence and rebases the time.</summary>
    Waypoints = 7,

    /// <summary>The whole <c>NetControl.MapVote</c> packet with no own vote (-1), control byte included. Its sample
    /// time and deadline are on the recording's clock; playback rebases them.</summary>
    MapVote = 8,

    /// <summary>KEYED by player: ushort recorded net id + that player's first-person HUD (<see cref="DemoPlayerView"/>):
    /// health, armor, held weapon, respawn countdown, pressed keys, weapon rings, ammo and weapons. A replay host sends
    /// it in the owner block of a viewer who follows that player, as a live server does for a spectator. A block of
    /// just the id is a tombstone (the player left). The recorder writes each player's block when it changes and
    /// re-emits every live one after a keyframe.</summary>
    PlayerView = 9,

    /// <summary>KEYED by player like <see cref="PlayerView"/>: ushort recorded net id + that player's
    /// <see cref="ModeHud"/> (Race / CTS timer, checkpoint splits, records and medal; Assault role). Its absolute times
    /// are on the recording's clock; a replay rebases them when it sends the block to a viewer following the player.</summary>
    PlayerModeHud = 10,

    /// <summary>Onslaught's generator destruction: the <see cref="OnslaughtDestructionWire"/> body without the camera (a
    /// free observer's). Its time is on the recording's clock. Recorded all through an Onslaught match ("none" too), so a
    /// seek back across an explosion takes it away.</summary>
    OnslaughtDestruction = 11,
}

/// <summary>[T78] Where a marker came from (spec §17.3 <c>source</c>).</summary>
public enum DemoMarkerSource : byte
{
    /// <summary>Captured by the recorder from the typed match events (kills, flag events, round edges).</summary>
    Auto = 0,

    /// <summary>A person pressed <c>demo_bookmark</c>.</summary>
    User = 1,
}

/// <summary>[T78] What a marker marks. <see cref="UserBookmark"/> is the §17 keypress; the rest are automatic
/// moments (§15 "marker sidecar") captured from typed notifications and round state before encoding.</summary>
public enum DemoMarkerKind : byte
{
    UserBookmark = 1,
    Kill = 2,
    FlagEvent = 3,
    RoundStart = 4,
    RoundEnd = 5,
    MatchStart = 6,
}

/// <summary>
/// [T78] One timeline marker (spec §17.3): the record shared by the demo's marker trailer and (T63) the
/// <c>.xgb</c> sidecar. A tick, a kind, a short label and a net id — no wire or registry dependency, so the menu
/// can list a demo's moments without game code (§16 rule 1).
/// </summary>
public readonly record struct DemoMarker(
    uint Id,
    uint Tick,
    DemoMarkerSource Source,
    DemoMarkerKind Kind,
    string Label,
    int AuthorNetId,
    float PreSeconds = 0f,
    float PostSeconds = 0f)
{
    /// <summary>The recorded server time of <see cref="Tick"/> (the recorder derives ticks as
    /// <c>round(serverTime × tickRate)</c>, so this is within half a tick of the moment).</summary>
    public double ServerTime(float tickRate) => tickRate > 0f ? Tick / (double)tickRate : 0.0;

    /// <summary>
    /// The marker's position on the playhead's clock: its server time less the demo's first frame time, clamped to
    /// <c>[0, duration]</c>. The one conversion both <c>DemoPlayback.MarkerSeconds</c> (seek targets) and the video
    /// capture's marker source (clip windows) use, so a bookmark jump and a bookmark clip land on the same instant.
    /// </summary>
    public double DemoSeconds(float tickRate, double firstServerTime, double durationSeconds)
        => Math.Clamp(ServerTime(tickRate) - firstServerTime, 0.0, Math.Max(0.0, durationSeconds));

    /// <summary>
    /// Spec §17.4: a marker is an interval, not a point — <c>[tick − pre, tick + post]</c> in demo seconds, clamped
    /// to <c>[0, duration]</c>. A per-marker override (non-zero <see cref="PreSeconds"/>/<see cref="PostSeconds"/>)
    /// wins over the cvar defaults.
    /// </summary>
    public (double Start, double End) Window(double markerDemoSeconds, double defaultPre, double defaultPost,
        double duration)
    {
        double pre = PreSeconds > 0f ? PreSeconds : Math.Max(0.0, defaultPre);
        double post = PostSeconds > 0f ? PostSeconds : Math.Max(0.0, defaultPost);
        double end = Math.Max(0.0, duration);
        return (Math.Clamp(markerDemoSeconds - pre, 0.0, end), Math.Clamp(markerDemoSeconds + post, 0.0, end));
    }
}

/// <summary>
/// [T78] One looping sound's lifetime (spec §7 "loop-sound index"): the emitter's (net id, channel) key, what it
/// played, and the recorded server-time interval it was active over. A loop is active at T iff
/// <c>Start ≤ T &lt; End</c>. <see cref="End"/> is the stop record, a different sample replacing it on the same key,
/// or the last keepalive plus <see cref="DemoLoopIndex.KeepaliveLapseSeconds"/> when the emitter just stopped
/// re-emitting (the viewer's own auto-stop rule).
/// </summary>
public readonly record struct DemoLoopInterval(
    int SourceNetId,
    int Channel,
    string Sample,
    float Volume,
    float Attenuation,
    Vector3 Origin,
    float Start,
    float End);

/// <summary>
/// [T78] What content the recording referenced (spec §15 v3 item 6): the map with its content hash, and the model
/// and sound names seen. Lets playback say "this demo needs assets you don't have" instead of misrendering
/// (§16 rule 2). Names only for models and sounds: per-asset hashes arrive with the WASM track's manifest (§16).
/// </summary>
public sealed class DemoAssetManifest
{
    public string MapName = "";

    /// <summary>Lower-case hex SHA-256 of the map file the recording ran on; "" when the recorder could not read it.</summary>
    public string MapHash = "";

    public List<string> Models { get; } = new();
    public List<string> Sounds { get; } = new();
}

/// <summary>[T78] One player's true view angles at a tick (spec §15 v3 item 2): QC <c>v_angle</c>, pitch included —
/// body yaw is networked, view pitch is not, and first-person follow and the action camera need where the player
/// LOOKS.</summary>
public readonly record struct DemoViewAngle(int NetId, Vector3 Angles);

/// <summary>[T78] Which recorded chat a demo may keep. Private messages are never recorded; team and spectator chat
/// only in an omniscient server recording (where the viewer already sees everything — free cam, any player's
/// view); a client recording keeps only what any client would see: public chat.</summary>
public enum DemoChatScope : byte
{
    Public = 0,
    Team = 1,
    Spectator = 2,
    Private = 3,
}

/// <summary>[T78] The chat privacy rule (plan doc T78 note, owner decision 2026-12-16). [T80] A relay feed is
/// public-only: <see cref="DemoKind.Relay"/> falls in the "not a server demo" arm.</summary>
public static class DemoChatPolicy
{
    public static bool ShouldRecord(DemoChatScope scope, DemoKind kind) => scope switch
    {
        DemoChatScope.Public => true,
        DemoChatScope.Team or DemoChatScope.Spectator => kind == DemoKind.Server,
        _ => false,
    };
}

/// <summary>
/// [T78] Which typed match events become automatic markers (spec §15: captured from ServerNet's typed notifications
/// BEFORE encoding, so no decode round trip). Keys on the notification's registry name, which is plain text and
/// stable across builds. Only the INFO half of an event counts: a frag fans out to INFO + CENTER + ANNCE, and one
/// moment is one marker. Suicides and environment deaths are left out (a marker trail is for highlights).
/// Round STARTS have no notification of their own; the host raises them from the round state's edge.
/// </summary>
public static class DemoMarkerClassifier
{
    public static DemoMarkerKind? Classify(string registryName)
    {
        if (string.IsNullOrEmpty(registryName) || !registryName.StartsWith("INFO_", StringComparison.Ordinal))
            return null;
        ReadOnlySpan<char> n = registryName.AsSpan(5);
        if (n.StartsWith("DEATH_MURDER_"))
            return DemoMarkerKind.Kill;
        if (n.StartsWith("CTF_CAPTURE") || n.StartsWith("CTF_PICKUP") || n.StartsWith("CTF_LOST")
            || n.StartsWith("CTF_FLAGRETURN"))
            return DemoMarkerKind.FlagEvent;
        if (n.StartsWith("ROUND_"))
            return DemoMarkerKind.RoundEnd;
        return null;
    }

    /// <summary>Strip Xonotic <c>^N</c> / <c>^xRGB</c> colour codes and newlines so a marker label reads as plain
    /// text in any menu (labels are container data, §16 rule 1), capped at <paramref name="max"/> characters.</summary>
    public static string PlainLabel(string text, int max = 96)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var sb = new System.Text.StringBuilder(Math.Min(text.Length, max));
        for (int i = 0; i < text.Length && sb.Length < max; i++)
        {
            char c = text[i];
            if (c == '^' && i + 1 < text.Length)
            {
                char d = text[i + 1];
                if (char.IsDigit(d)) { i++; continue; }
                if (d == 'x' && i + 4 < text.Length) { i += 4; continue; }
                if (d == '^') { sb.Append('^'); i++; continue; }
            }
            if (c is '\n' or '\r')
                c = ' ';
            if (c >= ' ')
                sb.Append(c);
        }
        return sb.ToString().Trim();
    }
}

/// <summary>[T78] Bookmark navigation and the asset gate, kept pure for the console commands that use them.</summary>
public static class DemoMarkerNavigation
{
    /// <summary>Slack that keeps "next" from landing on the window start the playhead already sits at.</summary>
    public const double NextSlack = 0.05;

    /// <summary>"Previous" skips a window start less than this far behind the playhead, so pressing it repeatedly
    /// walks back through the marks instead of re-seeking to the one just jumped to (spec §17.5 PageUp).</summary>
    public const double PrevGrace = 0.5;

    /// <summary>
    /// The seek target for the next (<paramref name="direction"/> &gt; 0) or previous marker from
    /// <paramref name="playhead"/>: the marker's window start, <c>marker − pre</c> clamped to 0 (spec §17.5: a jump
    /// lands before the moment, never on it). <paramref name="markerSeconds"/> are demo seconds, any order. Null when
    /// there is none that way.
    /// </summary>
    public static double? Target(IReadOnlyList<(double Seconds, double PreSeconds)> markerSeconds, double playhead,
        int direction)
    {
        double? best = null;
        foreach ((double seconds, double pre) in markerSeconds)
        {
            double start = Math.Max(0.0, seconds - Math.Max(0.0, pre));
            if (direction > 0 ? start > playhead + NextSlack && (best is null || start < best)
                              : start < playhead - PrevGrace && (best is null || start > best))
                best = start;
        }
        return best;
    }

    /// <summary>
    /// Spec §16 rule 2 for the map: an honest message instead of a silent misrender. Null when the demo's map is
    /// present and identical (or the demo did not record a hash, v2); otherwise what is wrong, for the console.
    /// </summary>
    public static string? MapProblem(string mapName, string recordedHash, string? localHash)
    {
        if (localHash is null)
            return $"this demo needs the map '{mapName}', which is not installed";
        if (string.IsNullOrEmpty(recordedHash) || string.Equals(recordedHash, localHash, StringComparison.OrdinalIgnoreCase))
            return null;
        return $"this demo was recorded on a different version of '{mapName}' (map hash {Short(recordedHash)}, installed "
               + $"{Short(localHash)}); entities may float or clip through walls";
    }

    private static string Short(string hash) => hash.Length > 12 ? hash[..12] : hash;
}

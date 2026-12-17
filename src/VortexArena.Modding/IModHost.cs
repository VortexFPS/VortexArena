namespace VortexArena.Modding;

/// <summary>
/// Everything a guest can make the host do. This interface IS the capability list: a guest has no
/// filesystem, socket, clock or process access because no member here provides one, not because a
/// check somewhere forbids it. Adding a member widens what a stranger's code can reach, so each one
/// needs the same scrutiny as a new network message.
///
/// Every member is called synchronously from inside a guest call, on the thread that called into the
/// sandbox. Implementations must not block and must not call back into the sandbox: the watchdog
/// cannot interrupt a guest that is parked inside the host.
/// </summary>
public interface IModHost : IModCommandSink
{
    void Log(ModLogLevel level, string message);

    /// <summary>
    /// Copies the record for <paramref name="kind"/> (one of the <c>Mod*State</c> structs) into
    /// <paramref name="destination"/> and returns the bytes written, or -1 when there is no such record
    /// (an entity index out of range). A destination shorter than the record receives a prefix.
    /// </summary>
    int ReadState(ModStateKind kind, int index, Span<byte> destination);

    /// <summary>Number of entities <see cref="ModStateKind.Entity"/> can currently be indexed over.</summary>
    int EntityCount { get; }

    /// <summary>Reads a cvar the mod is allowed to see. Returns false for anything not on the allow-list.</summary>
    bool TryGetCvar(string name, out string value);

    /// <summary>Resolves a path inside the mod's own packs to an id, or 0 when it does not exist there.</summary>
    int ResolveAsset(ModAssetKind kind, string path);

    float MeasureText(int fontId, float size, string text);

    /// <summary>Game time in seconds. The only clock a guest gets.</summary>
    double Time { get; }

    /// <summary>Queues a message for the server half of the mod. Returns false when it was dropped (rate limit).</summary>
    bool SendToServer(ReadOnlySpan<byte> payload);

    // ---- [T75] camera (capability "camera"; owner approval 2026-12-17, demo-replay-and-spectator.md §8) ----------
    //
    // Presentation only: these move the local viewer's view and nothing else - no input, no simulation, no server
    // traffic, nothing a recording sees. Refused (0), never queued, while the player is playing; every refusal is a
    // plain 0 and never disables the mod. The defaults refuse, so a host that has no camera grants nothing.
    // The policy (gate, rate limits, value checks, release on unload) is ModPresentationControl.

    /// <summary>Ask for a REGISTERED camera director by name (<c>freefly</c>, <c>follow</c>, <c>campath</c>, ...), as if
    /// the user had typed <c>camera_director</c>, for as long as the mod runs. 1 = accepted, 0 = refused (gate, unknown
    /// name, rate: 2 a second, burst 4).</summary>
    int CameraRequestDirector(string name) => 0;

    /// <summary>Present <paramref name="pose"/> through the host's own <c>mod</c> director. <paramref name="blendMs"/>
    /// 0 = cut, else a blend clamped to 2000 ms. NaN or infinite values are refused; the origin is clamped to the map,
    /// the fov to 10..130 (0 = the viewer's). The last call in a rendered frame wins. 1 = accepted, 0 = refused.</summary>
    int CameraSetPose(in ModCameraPose pose, int blendMs) => 0;

    /// <summary>Give the view back to the user's own director or the game camera. Also implicit when the mod stops,
    /// on a map change and when the gate closes. 1 = the mod had the camera, 0 = it did not.</summary>
    int CameraRelease() => 0;

    // ---- [T75] local replay time control (capability "replay_control"; owner approval 2026-12-17) ----------------
    //
    // Only while the client is playing a demo on its own: never on a relay, a shared replay, a live match, or in a
    // video-capture render (which owns the playhead). Rate limited; refusals are 0.

    /// <summary>Jump the playhead to <paramref name="seconds"/> (clamped to the demo). 1 = done, 0 = refused.</summary>
    int ReplaySeek(double seconds) => 0;

    /// <summary>Set the playhead rate (negative rewinds; 0 pauses; clamped to ±4). 1 = done, 0 = refused.</summary>
    int ReplaySetSpeed(float speed) => 0;

    /// <summary>Pause (non-zero) or resume forward play (0). 1 = done, 0 = refused.</summary>
    int ReplaySetPaused(bool paused) => 0;

    /// <summary>Pause and step by recorded ticks (clamped to ±720). 1 = moved, 0 = refused or nothing moved.</summary>
    int ReplayStep(int ticks) => 0;

    /// <summary>Deliver <see cref="ModClientEvent.ReplayTrigger"/> with <paramref name="tag"/> when forward play crosses
    /// <paramref name="seconds"/> (re-armed by seeking back before it, like <c>demo_at</c>). At most 64 at once.
    /// 1 = registered, 0 = refused.</summary>
    int ReplayAt(double seconds, int tag) => 0;

    /// <summary>Remove every trigger this mod registered. Returns how many there were.</summary>
    int ReplayAtClear() => 0;
}

/// <summary>Receives the decoded per-frame command buffer. Coordinates are in the virtual 2D space.</summary>
public interface IModCommandSink
{
    void DrawRect(float x, float y, float width, float height, uint rgba);
    void DrawPic(int assetId, float x, float y, float width, float height, uint rgba);
    void DrawText(int fontId, float x, float y, float size, uint rgba, ReadOnlySpan<byte> utf8);
    void SetClip(float x, float y, float width, float height);
    void ResetClip();
    void PlaySound(int assetId, int channel, float volume, float pitch);
}

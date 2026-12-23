using System.Runtime.InteropServices;

namespace VortexArena.Modding;

/// <summary>
/// The names and numbers of the guest ABI, version 1. This file is the machine-readable half of
/// <c>modding-sdk/ABI.md</c>; the two must change together, and a change that is not purely additive
/// needs a new import module name (<c>vortex_2</c>) rather than an edit here, because a guest built
/// against <c>vortex_1</c> is a file on somebody's server that we cannot recompile.
/// </summary>
public static class ModAbi
{
    /// <summary>Import module every host capability lives under. The version is part of the name.</summary>
    public const string ImportModule = "vortex_1";

    /// <summary>
    /// The only other import module a guest may name. C# guests cannot avoid it: the .NET runtime that
    /// NativeAOT-LLVM links into the module imports a handful of WASI functions for its own startup.
    /// They are answered by <see cref="WasiStubs"/>, which grants nothing.
    /// </summary>
    public const string WasiModule = "wasi_snapshot_preview1";

    public const string ExportMemory = "memory";
    /// <summary>WASI "reactor" initialiser. Present in C# guests; must run before any other export.</summary>
    public const string ExportInitialize = "_initialize";
    public const string ExportInit = "mod_init";
    public const string ExportFrame = "mod_frame";
    public const string ExportEvent = "mod_event";
    public const string ExportAlloc = "mod_alloc";
    public const string ExportShutdown = "mod_shutdown";

    /// <summary>Linear memory page size, fixed by the WebAssembly specification.</summary>
    public const int PageSize = 65536;
}

/// <summary>Opcodes of the per-frame command buffer (see <see cref="ModCommandDecoder"/>).</summary>
public enum ModCommand : ushort
{
    DrawRect = 1,
    DrawPic = 2,
    DrawText = 3,
    SetClip = 4,
    ResetClip = 5,
    PlaySound = 6,
}

/// <summary>What <c>state_read</c> can be asked for. The record layouts are the structs below.</summary>
public enum ModStateKind
{
    Screen = 1,
    LocalPlayer = 2,
    Entity = 3,
    Match = 4,
    /// <summary>[T75] The presented camera (<see cref="ModCameraState"/>). Needs the <c>camera</c> capability.</summary>
    Camera = 5,
    /// <summary>[T75] The local replay timeline (<see cref="ModReplayState"/>). Needs the <c>replay_control</c>
    /// capability, and answers only while the client is playing a demo on its own.</summary>
    Replay = 6,
}

/// <summary>
/// [T75] Event ids the client itself raises through <c>mod_event</c>. They are below zero so they can never collide
/// with a server half's ids (zero and above).
/// </summary>
public static class ModClientEvent
{
    /// <summary>A <c>demo_at</c> trigger the mod registered was crossed by forward play. Payload:
    /// <see cref="ModReplayTriggerEvent"/>.</summary>
    public const int ReplayTrigger = -1;
}

/// <summary>[T75] What a mod asked the camera director host for most recently; values of <see cref="ModCameraState.Director"/>.
/// Names are fixed numbers so a guest needs no string reads; an unlisted director reads as <see cref="Other"/>.</summary>
public enum ModCameraDirectorId
{
    /// <summary>No director: the game's own camera (first person while playing).</summary>
    None = 0,
    FreeFly = 1,
    Follow = 2,
    /// <summary>A camera-path script (<c>campath</c>).</summary>
    Campath = 3,
    /// <summary>The action camera (T79), once it exists.</summary>
    Action = 4,
    /// <summary>The pose a mod set with <c>camera_set_pose</c>.</summary>
    Mod = 5,
    Other = 255,
}

/// <summary>[T75] Bits of <see cref="ModCameraState.Flags"/>.</summary>
[Flags]
public enum ModCameraFlags
{
    None = 0,
    /// <summary>The presented pose is a deliberate discontinuity this frame (a camera cut, presentation only).</summary>
    CutThisFrame = 1,
    /// <summary>The pose sits at the followed player's own eye.</summary>
    FirstPerson = 2,
    /// <summary>A director (not the game's first-person view) is placing the camera.</summary>
    DirectorDriving = 4,
    /// <summary>Right now the client would accept a camera request from a mod (replay, relay viewing, or spectating -
    /// never while the player is playing).</summary>
    Controllable = 8,
    /// <summary>The view is the mod's (a director it requested, or its own pose).</summary>
    ModControlled = 16,
}

/// <summary>[T75] Bits of <see cref="ModReplayState.Flags"/>.</summary>
[Flags]
public enum ModReplayFlags
{
    None = 0,
    Paused = 1,
    EndReached = 2,
    /// <summary>The time controls would be accepted now (a local, single-viewer replay that no video capture owns).</summary>
    Controllable = 4,
}

public enum ModLogLevel
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// <summary>What an asset id handed to the guest refers to; the namespaces are separate.</summary>
public enum ModAssetKind
{
    Picture = 1,
    Sound = 2,
    Font = 3,
}

// The state records. Little-endian, 4-byte aligned, no padding, no pointers: they are copied into
// guest memory byte for byte, so anything added goes at the END and the guest reads only as many
// bytes as it asked for.

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModScreenState
{
    public float Width, Height;
    /// <summary>The 2D coordinate space draw commands use (DarkPlaces' vid_conwidth/vid_conheight).</summary>
    public float VirtualWidth, VirtualHeight;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModLocalPlayerState
{
    public float OriginX, OriginY, OriginZ;
    public float VelocityX, VelocityY, VelocityZ;
    public float Pitch, Yaw, Roll;
    public float Health, Armor;
    public int Team;
    public int Flags;
    public int EntityIndex;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModEntityState
{
    public int EntityIndex;
    public int ModelId;
    public float OriginX, OriginY, OriginZ;
    public float Pitch, Yaw, Roll;
    public int Team;
    public int Frame;
    public int Flags;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModMatchState
{
    public float Time;
    public float TimeLimit;
    public int ScoreLimit;
    public int PlayerCount;
    public int Flags;
}

/// <summary>
/// [T75] The camera as presented this frame, Quake space (x forward, y left, z up; positive pitch looks down).
/// <see cref="Fov"/> is the <c>fov</c> cvar's unit (horizontal at 4:3); 0 = the viewer's own.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModCameraState
{
    public float OriginX, OriginY, OriginZ;
    public float Pitch, Yaw, Roll;
    public float Fov;
    /// <summary>A <see cref="ModCameraDirectorId"/>.</summary>
    public int Director;
    /// <summary>The entity the camera follows (network id), or 0.</summary>
    public int FollowedId;
    /// <summary><see cref="ModCameraFlags"/>.</summary>
    public int Flags;
}

/// <summary>[T75] The argument record of <c>camera_set_pose</c>, read from guest memory. Same space as <see cref="ModCameraState"/>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModCameraPose
{
    public float OriginX, OriginY, OriginZ;
    public float Pitch, Yaw, Roll;
    /// <summary>0 = the viewer's own fov; otherwise clamped to 10..130.</summary>
    public float Fov;
}

/// <summary>[T75] The local replay timeline. Seconds from the start of the demo.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModReplayState
{
    public double Time;
    public double Duration;
    /// <summary>Playhead rate; negative = rewinding. Never 0 (pause is a flag).</summary>
    public float Speed;
    /// <summary>Seconds per recorded tick: the unit of <c>demo_step</c>.</summary>
    public float TickSeconds;
    /// <summary><see cref="ModReplayFlags"/>.</summary>
    public int Flags;
    /// <summary>Counts seeks and other jumps; changes whenever the playhead stopped being continuous.</summary>
    public int DiscontinuityGeneration;
}

/// <summary>[T75] Payload of <see cref="ModClientEvent.ReplayTrigger"/>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModReplayTriggerEvent
{
    /// <summary>The tag the mod passed to <c>demo_at</c>.</summary>
    public int Tag;
    public int Reserved;
    /// <summary>The demo time the trigger was registered at.</summary>
    public double Seconds;
}

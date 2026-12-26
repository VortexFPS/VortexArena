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

    /// <summary>Surface slots <c>viewmodel_screen_bind</c> accepts: 0 to this minus one.</summary>
    public const int ViewmodelScreenSlots = 8;

    /// <summary>Channels <c>audio_pcm_push</c> accepts: 0 to this minus one.</summary>
    public const int PcmChannels = 4;
    public const int MinPcmSampleRate = 8000;
    public const int MaxPcmSampleRate = 48000;

    // mod_event ids below zero are the client's own events. A server cannot send one (ModOfferClient and
    // ModOfferServer refuse it, and WasmModSandbox.Event does too); only DeliverClientEvent does.

    /// <summary>A key went down or up while the mod has the keyboard: <c>i32</c> <see cref="ModKeyCode"/>, <c>i32</c> <see cref="ModKeyFlags"/>.</summary>
    public const int ClientEventKey = -1;
    /// <summary>Printable text typed while the mod has the keyboard: UTF-8, 1 to <see cref="MaxClientTextBytes"/> bytes.</summary>
    public const int ClientEventText = -2;

    public const int ClientKeyEventBytes = 8;
    public const int MaxClientTextBytes = 64;
    /// <summary>Client events one mod is given per rendered frame, both kinds together; the rest are dropped.</summary>
    public const int MaxClientEventsPerFrame = 32;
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
    /// <summary>A texture made by <c>texture_create</c>, always drawn with nearest-neighbour filtering.</summary>
    DrawDynamicTex = 7,
    /// <summary>Part of a picture: the source rectangle is in texture coordinates, 0 to 1.</summary>
    DrawSubPic = 8,
    DrawLine = 9,
}

/// <summary>What <c>state_read</c> can be asked for. The record layouts are the structs below.</summary>
public enum ModStateKind
{
    Screen = 1,
    LocalPlayer = 2,
    Entity = 3,
    Match = 4,
    Input = 5,
    HudExtra = 6,
}

/// <summary>
/// Bits of <see cref="ModInputState.Buttons"/>. They name what the player means, never which key did it. A
/// guest is told about keys only while it holds the keyboard (<see cref="ModInputCapture.Keyboard"/>). Escape
/// has no bit and never will.
/// </summary>
[Flags]
public enum ModInputButtons
{
    None = 0,
    Up = 1 << 0,
    Down = 1 << 1,
    Left = 1 << 2,
    Right = 1 << 3,
    /// <summary>PICO-8's O button.</summary>
    Action1 = 1 << 4,
    /// <summary>PICO-8's X button.</summary>
    Action2 = 1 << 5,
    P2Up = 1 << 6,
    P2Down = 1 << 7,
    P2Left = 1 << 8,
    P2Right = 1 << 9,
    P2Action1 = 1 << 10,
    P2Action2 = 1 << 11,
    Menu = 1 << 12,
    NextCart = 1 << 13,
    PrevCart = 1 << 14,
    ToggleView = 1 << 15,
    Pause = 1 << 16,
    Shop = 1 << 17,
    RadialMenu = 1 << 18,
    PrimaryFire = 1 << 19,
    SecondaryFire = 1 << 20,
    Favorite = 1 << 21,
    Back = 1 << 22,
}

/// <summary>Bits of <see cref="ModInputState.MouseButtons"/>.</summary>
[Flags]
public enum ModMouseButtons
{
    None = 0,
    Left = 1 << 0,
    Right = 1 << 1,
    Middle = 1 << 2,
}

/// <summary>What <c>input_capture</c> can take away from the game while the mod runs. Unknown bits are ignored.</summary>
[Flags]
public enum ModInputCapture
{
    None = 0,
    /// <summary>Key presses go to the mod instead of the game's binds. Escape and the console key never do.</summary>
    GameplayKeys = 1 << 0,
    /// <summary>Mouse movement, buttons and wheel drive the mod's cursor instead of the view and the weapon.</summary>
    MouseCursor = 1 << 1,
    /// <summary>
    /// The mod reads typed text. It takes key presses exactly as <see cref="GameplayKeys"/> does, so that
    /// nothing typed for the mod also plays the game, and nothing is reported that the mod did not take.
    /// </summary>
    TextInput = 1 << 2,
    /// <summary>Either of these takes the keyboard, and with it come the key and text events.</summary>
    Keyboard = GameplayKeys | TextInput,
    All = GameplayKeys | MouseCursor | TextInput,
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

/// <summary>The player's input for this frame. The same for every read within one <c>mod_frame</c>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModInputState
{
    /// <summary><see cref="ModInputButtons"/> held, or pressed and released again since the last frame.</summary>
    public int Buttons;
    public int JustPressed;
    public int JustReleased;
    /// <summary>The mod's cursor in the virtual 2D space. It moves only while the mouse is captured.</summary>
    public float MouseX, MouseY;
    /// <summary><see cref="ModMouseButtons"/>.</summary>
    public int MouseButtons;
    /// <summary>Wheel notches since the last frame; positive is away from the player.</summary>
    public float MouseWheelDelta;
    /// <summary><see cref="ModInputCapture"/> in force right now: 0 while a menu, the console or chat has the input.</summary>
    public int CaptureFlags;
}

/// <summary>What a full HUD needs beyond <see cref="ModLocalPlayerState"/>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModHudExtraState
{
    public int ActiveWeaponId, ActiveWeaponFlags;
    public int AmmoShells, AmmoNails, AmmoRockets, AmmoCells;
    public int ItemsMask, PowerupsMask, KeysMask;
    /// <summary>Seconds of each powerup left; 0 when the player does not have it.</summary>
    public float QuadTime, InvulnTime, InvisTime, SuitTime;
    public int Frags, Score, AliveState, SpectatingEntityIndex;
    /// <summary>0 to 1.</summary>
    public float DamageFlash, UnderwaterFraction;
}

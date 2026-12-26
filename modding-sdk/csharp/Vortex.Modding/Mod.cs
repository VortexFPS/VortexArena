// The C# guest library for the Vortex mod interface, version 1. Reference: ../../ABI.md.
// [T75] Camera and Replay: the camera / replay_control capabilities (2026-12-17).
// This code runs INSIDE the sandbox, compiled to WebAssembly by NativeAOT-LLVM. It is not part of the
// game's own build (the host project excludes modding-sdk/ from compilation).
using System.Runtime.InteropServices;
using System.Text;

namespace Vortex.Modding;

/// <summary>The raw imports. Prefer <see cref="Mod"/> and <see cref="Draw"/>.</summary>
public static unsafe partial class Native
{
    private const string Module = "vortex_1";

    [DllImport(Module, EntryPoint = "log"), WasmImportLinkage]
    public static extern void Log(int level, byte* ptr, int len);

    [DllImport(Module, EntryPoint = "commands"), WasmImportLinkage]
    public static extern void Commands(byte* ptr, int len);

    [DllImport(Module, EntryPoint = "state_read"), WasmImportLinkage]
    public static extern int StateRead(int kind, int index, void* ptr, int capacity);

    [DllImport(Module, EntryPoint = "entity_count"), WasmImportLinkage]
    public static extern int EntityCount();

    [DllImport(Module, EntryPoint = "cvar_get"), WasmImportLinkage]
    public static extern int CvarGet(byte* name, int nameLen, byte* output, int capacity);

    [DllImport(Module, EntryPoint = "asset_id"), WasmImportLinkage]
    public static extern int AssetId(int kind, byte* ptr, int len);

    [DllImport(Module, EntryPoint = "text_width"), WasmImportLinkage]
    public static extern float TextWidth(int font, float size, byte* ptr, int len);

    [DllImport(Module, EntryPoint = "time_now"), WasmImportLinkage]
    public static extern double TimeNow();

    [DllImport(Module, EntryPoint = "send_to_server"), WasmImportLinkage]
    public static extern int SendToServer(byte* ptr, int len);

    // Camera ("camera" capability) and local replay control ("replay_control"). See ABI.md, "Camera and replay
    // control". A module that imports these loads on any client that provides them; without the capability they
    // answer 0.

    [DllImport(Module, EntryPoint = "camera_request_director"), WasmImportLinkage]
    public static extern int CameraRequestDirector(byte* ptr, int len);

    [DllImport(Module, EntryPoint = "camera_set_pose"), WasmImportLinkage]
    public static extern int CameraSetPose(CameraPose* pose, int blendMs);

    [DllImport(Module, EntryPoint = "camera_release"), WasmImportLinkage]
    public static extern int CameraRelease();

    [DllImport(Module, EntryPoint = "demo_seek"), WasmImportLinkage]
    public static extern int DemoSeek(double seconds);

    [DllImport(Module, EntryPoint = "demo_speed"), WasmImportLinkage]
    public static extern int DemoSpeed(float speed);

    [DllImport(Module, EntryPoint = "demo_pause"), WasmImportLinkage]
    public static extern int DemoPause(int paused);

    [DllImport(Module, EntryPoint = "demo_step"), WasmImportLinkage]
    public static extern int DemoStep(int ticks);

    [DllImport(Module, EntryPoint = "demo_at"), WasmImportLinkage]
    public static extern int DemoAt(double seconds, int tag);

    [DllImport(Module, EntryPoint = "demo_at_clear"), WasmImportLinkage]
    public static extern int DemoAtClear();
}

/// <summary>The view as presented this frame (state_read kind 7). Quake axes; positive pitch looks down.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct CameraState
{
    public float OriginX, OriginY, OriginZ;
    public float Pitch, Yaw, Roll;
    /// <summary>The fov cvar's unit (horizontal at 4:3); 0 = unknown.</summary>
    public float Fov;
    /// <summary>A <see cref="CameraDirector"/>.</summary>
    public int Director;
    public int FollowedId;
    /// <summary><see cref="CameraFlags"/>.</summary>
    public int Flags;

    public readonly bool Controllable => (Flags & (int)CameraFlags.Controllable) != 0;
    public readonly bool Mine => (Flags & (int)CameraFlags.ModControlled) != 0;
}

/// <summary>The argument of <see cref="Camera.SetPose"/>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct CameraPose
{
    public float OriginX, OriginY, OriginZ;
    public float Pitch, Yaw, Roll;
    /// <summary>0 = the player's own fov; otherwise 10..130.</summary>
    public float Fov;
}

public enum CameraDirector { None = 0, FreeFly = 1, Follow = 2, Campath = 3, Action = 4, Mod = 5, Other = 255 }

[Flags]
public enum CameraFlags { None = 0, CutThisFrame = 1, FirstPerson = 2, DirectorDriving = 4, Controllable = 8, ModControlled = 16 }

/// <summary>The local demo playhead (state_read kind 8). Seconds from the start of the demo.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ReplayState
{
    public double Time, Duration;
    public float Speed, TickSeconds;
    public int Flags, DiscontinuityGeneration;

    public readonly bool Paused => (Flags & 1) != 0;
    public readonly bool EndReached => (Flags & 2) != 0;
    public readonly bool Controllable => (Flags & 4) != 0;
}

/// <summary>The payload of client event -3 (<see cref="ClientEvents.ReplayTrigger"/>).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ReplayTriggerEvent
{
    public int Tag, Reserved;
    public double Seconds;
}

/// <summary>Event ids the client raises through mod_event (below zero; a server half's ids are zero or above).</summary>
public static class ClientEvents
{
    public const int ReplayTrigger = -3;
}

/// <summary>
/// The viewer's camera ("camera" capability). Works while the player spectates, watches a relay or plays a demo -
/// never while they play. Every method returns false when refused; a refusal is never fatal.
/// </summary>
public static unsafe class Camera
{
    /// <summary>The view this frame, or false without the capability.</summary>
    public static bool TryGet(out CameraState state)
    {
        CameraState value = default;
        int written = Native.StateRead(7, 0, &value, sizeof(CameraState));
        state = value;
        return written > 0;
    }

    /// <summary>Run a registered director: "freefly", "follow", "campath" (2 a second at most).</summary>
    public static bool RequestDirector(string name)
    {
        Span<byte> utf8 = stackalloc byte[64];
        int length = Mod.Encode(name, utf8);
        fixed (byte* p = utf8) return Native.CameraRequestDirector(p, length) != 0;
    }

    /// <summary>Show this pose; <paramref name="blendMs"/> 0 cuts, else glides (at most 2000 ms). Once a frame.</summary>
    public static bool SetPose(in CameraPose pose, int blendMs = 0)
    {
        CameraPose copy = pose;
        return Native.CameraSetPose(&copy, blendMs) != 0;
    }

    /// <summary>Give the view back to the player.</summary>
    public static bool Release() => Native.CameraRelease() != 0;
}

/// <summary>
/// The demo playhead ("replay_control" capability), only while the player watches a demo on their own: never on a
/// relay, a shared replay or a live match. Every method returns false when refused.
/// </summary>
public static unsafe class Replay
{
    public static bool TryGet(out ReplayState state)
    {
        ReplayState value = default;
        int written = Native.StateRead(8, 0, &value, sizeof(ReplayState));
        state = value;
        return written > 0;
    }

    public static bool Seek(double seconds) => Native.DemoSeek(seconds) != 0;
    public static bool SetSpeed(float speed) => Native.DemoSpeed(speed) != 0;
    public static bool Pause(bool paused = true) => Native.DemoPause(paused ? 1 : 0) != 0;
    public static bool Step(int ticks = 1) => Native.DemoStep(ticks) != 0;

    /// <summary>Get <see cref="ClientEvents.ReplayTrigger"/> with <paramref name="tag"/> when play crosses <paramref name="seconds"/>.</summary>
    public static bool At(double seconds, int tag) => Native.DemoAt(seconds, tag) != 0;

    /// <summary>Remove this mod's triggers; returns how many there were.</summary>
    public static int ClearTriggers() => Native.DemoAtClear();

    /// <summary>Decode a <see cref="ClientEvents.ReplayTrigger"/> payload.</summary>
    public static bool TryReadTrigger(int id, byte* payload, int length, out ReplayTriggerEvent trigger)
    {
        trigger = default;
        if (id != ClientEvents.ReplayTrigger || length < sizeof(ReplayTriggerEvent)) return false;
        trigger = *(ReplayTriggerEvent*)payload;
        return true;
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ScreenState
{
    public float Width, Height, VirtualWidth, VirtualHeight;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct LocalPlayerState
{
    public float OriginX, OriginY, OriginZ;
    public float VelocityX, VelocityY, VelocityZ;
    public float Pitch, Yaw, Roll;
    public float Health, Armor;
    public int Team, Flags, EntityIndex;

    /// <summary>Horizontal speed in Quake units per second - what a speedometer shows.</summary>
    public readonly float Speed => MathF.Sqrt(VelocityX * VelocityX + VelocityY * VelocityY);
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct EntityState
{
    public int EntityIndex, ModelId;
    public float OriginX, OriginY, OriginZ;
    public float Pitch, Yaw, Roll;
    public int Team, Frame, Flags;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct MatchState
{
    public float Time, TimeLimit;
    public int ScoreLimit, PlayerCount, Flags;
}

public enum AssetKind { Picture = 1, Sound = 2, Font = 3 }

public static class Color
{
    public const uint White = 0xFFFFFFFF;
    public const uint Black = 0x000000FF;
    public static uint Rgba(byte r, byte g, byte b, byte a = 255) => (uint)(r << 24 | g << 16 | b << 8 | a);
}

public static class Fonts
{
    /// <summary>Font id 0 is the client's default HUD font.</summary>
    public const int Default = 0;
}

/// <summary>State, logging, assets and messaging.</summary>
public static unsafe partial class Mod
{
    public static ScreenState Screen => Read<ScreenState>(1, 0, out _);
    public static LocalPlayerState LocalPlayer => Read<LocalPlayerState>(2, 0, out _);
    public static MatchState Match => Read<MatchState>(4, 0, out _);
    public static int EntityCount => Native.EntityCount();
    public static double Time => Native.TimeNow();

    public static bool TryGetEntity(int index, out EntityState entity)
    {
        entity = Read<EntityState>(3, index, out int written);
        return written > 0;
    }

    private static T Read<T>(int kind, int index, out int written) where T : unmanaged
    {
        T value = default;
        written = Native.StateRead(kind, index, &value, sizeof(T));
        return value;
    }

    public static void Log(string message, int level = 0)
    {
        // Stack space for short lines; anything longer than the host's 4096-byte string limit would
        // disable the mod, so it is truncated here instead.
        Span<byte> utf8 = stackalloc byte[1024];
        int length = Encode(message, utf8);
        fixed (byte* p = utf8) Native.Log(level, p, length);
    }

    /// <summary>Resolves a path inside this mod's packs. Call once at start-up and keep the id.</summary>
    public static int Asset(AssetKind kind, string path)
    {
        Span<byte> utf8 = stackalloc byte[512];
        int length = Encode(path, utf8);
        fixed (byte* p = utf8) return Native.AssetId((int)kind, p, length);
    }

    public static bool TryGetCvar(string name, out string value)
    {
        Span<byte> nameUtf8 = stackalloc byte[256];
        Span<byte> output = stackalloc byte[1024];
        int nameLength = Encode(name, nameUtf8);
        int length;
        fixed (byte* n = nameUtf8)
        fixed (byte* o = output)
            length = Native.CvarGet(n, nameLength, o, output.Length);
        value = length < 0 ? "" : Encoding.UTF8.GetString(output[..Math.Min(length, output.Length)]);
        return length >= 0;
    }

    public static bool SendToServer(ReadOnlySpan<byte> payload)
    {
        fixed (byte* p = payload) return Native.SendToServer(p, payload.Length) != 0;
    }

    internal static int Encode(ReadOnlySpan<char> text, Span<byte> destination)
    {
        // Encode as much as fits. GetBytes throws when the destination is too small, so trim the input
        // to a length that cannot overflow it (UTF-8 is at most 3 bytes per UTF-16 unit).
        int maxChars = destination.Length / 3;
        if (text.Length > maxChars) text = text[..maxChars];
        return Encoding.UTF8.GetBytes(text, destination);
    }

    /// <summary>
    /// The host calls this to obtain a buffer for an event payload. Export it from your mod if you handle
    /// <c>mod_event</c>: <c>[UnmanagedCallersOnly(EntryPoint = "mod_alloc")] static int Alloc(int n) => Mod.Alloc(n);</c>
    /// </summary>
    public static int Alloc(int size) => (int)(nint)NativeMemory.Alloc((nuint)Math.Max(size, 1));

    public static void Free(int pointer) => NativeMemory.Free((void*)(nint)pointer);
}

/// <summary>
/// The per-frame command buffer. Calls here only write into this module's own memory;
/// <see cref="Flush"/> is the single call that crosses the sandbox boundary.
/// </summary>
public static unsafe partial class Draw
{
    // Native memory rather than a managed array: the pointer handed to the host must not move, and
    // nothing here should give the garbage collector work during a frame.
    private static byte* s_buffer;
    private static int s_capacity;
    private static int s_length;

    public static void Rect(float x, float y, float w, float h, uint rgba)
    {
        byte* p = Begin(1, 20);
        *(float*)p = x; *(float*)(p + 4) = y; *(float*)(p + 8) = w; *(float*)(p + 12) = h; *(uint*)(p + 16) = rgba;
    }

    public static void Pic(int assetId, float x, float y, float w, float h, uint rgba = Color.White)
    {
        byte* p = Begin(2, 24);
        *(int*)p = assetId; *(float*)(p + 4) = x; *(float*)(p + 8) = y; *(float*)(p + 12) = w; *(float*)(p + 16) = h; *(uint*)(p + 20) = rgba;
    }

    public static void Text(int fontId, float x, float y, float size, uint rgba, ReadOnlySpan<char> text)
    {
        Span<byte> utf8 = stackalloc byte[1536];
        int length = Mod.Encode(text, utf8);
        int padded = (length + 3) & ~3;
        byte* p = Begin(3, 24 + padded);
        *(int*)p = fontId; *(float*)(p + 4) = x; *(float*)(p + 8) = y; *(float*)(p + 12) = size; *(uint*)(p + 16) = rgba; *(uint*)(p + 20) = (uint)length;
        utf8[..length].CopyTo(new Span<byte>(p + 24, length));
        new Span<byte>(p + 24 + length, padded - length).Clear();
    }

    public static void SetClip(float x, float y, float w, float h)
    {
        byte* p = Begin(4, 16);
        *(float*)p = x; *(float*)(p + 4) = y; *(float*)(p + 8) = w; *(float*)(p + 12) = h;
    }

    public static void ResetClip() => Begin(5, 0);

    public static void Sound(int assetId, int channel = 0, float volume = 1f, float pitch = 1f)
    {
        byte* p = Begin(6, 16);
        *(int*)p = assetId; *(int*)(p + 4) = channel; *(float*)(p + 8) = volume; *(float*)(p + 12) = pitch;
    }

    /// <summary>Sends everything written since the last flush to the host. Call once at the end of <c>mod_frame</c>.</summary>
    public static void Flush()
    {
        if (s_length > 0) Native.Commands(s_buffer, s_length);
        s_length = 0;
    }

    private static byte* Begin(ushort opcode, int payload)
    {
        int size = 4 + payload;
        if (s_length + size > s_capacity)
        {
            s_capacity = Math.Max(Math.Max(s_capacity * 2, 64 * 1024), s_length + size);
            s_buffer = (byte*)NativeMemory.Realloc(s_buffer, (nuint)s_capacity);
        }
        byte* record = s_buffer + s_length;
        *(ushort*)record = opcode;
        *(ushort*)(record + 2) = (ushort)size;
        s_length += size;
        return record + 4;
    }
}

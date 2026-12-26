// Bindings for what vortex_1 gained after its first release: dynamic textures, input, keys and text, the HUD record,
// files from the mod's own packs, streamed sound. Reference: ../../ABI.md.
//
// A module only imports the functions it uses (the compiler drops the rest), so a mod that touches nothing
// here still loads on a client from before these existed. One that does is refused there, by name.
using System.Runtime.InteropServices;
using System.Text;

namespace Vortex.Modding;

public static unsafe partial class Native
{
    [DllImport(Module, EntryPoint = "texture_create"), WasmImportLinkage]
    public static extern int TextureCreate(int width, int height);

    [DllImport(Module, EntryPoint = "texture_update"), WasmImportLinkage]
    public static extern int TextureUpdate(int texId, byte* ptr, int len);

    [DllImport(Module, EntryPoint = "texture_destroy"), WasmImportLinkage]
    public static extern void TextureDestroy(int texId);

    [DllImport(Module, EntryPoint = "viewmodel_screen_bind"), WasmImportLinkage]
    public static extern void ViewmodelScreenBind(int texId, int surfaceSlot);

    [DllImport(Module, EntryPoint = "data_read"), WasmImportLinkage]
    public static extern int DataRead(byte* path, int pathLen, byte* output, int capacity);

    [DllImport(Module, EntryPoint = "data_list"), WasmImportLinkage]
    public static extern int DataList(byte* prefix, int prefixLen, byte* output, int capacity);

    [DllImport(Module, EntryPoint = "input_capture"), WasmImportLinkage]
    public static extern void InputCapture(int flags);

    [DllImport(Module, EntryPoint = "audio_pcm_push"), WasmImportLinkage]
    public static extern int AudioPcmPush(int channel, int sampleRate, byte* ptr, int len);
}

/// <summary>What the player means, not which key they used. The keys behind each one are listed in ABI.md, "Input".</summary>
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

[Flags]
public enum ModMouseButtons { None = 0, Left = 1 << 0, Right = 1 << 1, Middle = 1 << 2 }

[Flags]
public enum ModInputCapture
{
    None = 0,
    /// <summary>Key presses go to the mod instead of the game. Never Escape, the console key or the function keys.</summary>
    GameplayKeys = 1 << 0,
    /// <summary>The mouse moves the mod's cursor instead of the view, and its buttons and wheel stay with the mod.</summary>
    MouseCursor = 1 << 1,
    /// <summary>
    /// Takes key presses as <see cref="GameplayKeys"/> does, and says that the mod reads typed text. A client from
    /// before this flag ignores it, so ask for both.
    /// </summary>
    TextInput = 1 << 2,
}

/// <summary>
/// The <c>mod_event</c> ids of the client's own events. They come only while the mod captures
/// <see cref="ModInputCapture.GameplayKeys"/> or <see cref="ModInputCapture.TextInput"/>, just before
/// <c>mod_frame</c>, at most 32 a frame. No server can send them. Ignore ids below zero that you do not know.
/// The mod must export <c>mod_alloc</c> beside <c>mod_event</c> (see <see cref="Mod.Alloc"/>), or it is sent nothing.
/// </summary>
public static class ModClientEvent
{
    /// <summary>A key went down or up: <see cref="Mod.TryDecodeKeyEvent(int, int, int, out ModKeyEvent)"/>.</summary>
    public const int Key = -1;
    /// <summary>Text was typed: <see cref="Mod.TryDecodeTextEvent(int, int, int, out string)"/>.</summary>
    public const int Text = -2;
    /// <summary>A <c>demo_at</c> trigger fired: <see cref="Replay.TryReadTrigger"/>.</summary>
    public const int ReplayTrigger = -3;
}

[Flags]
public enum ModKeyFlags
{
    None = 0,
    /// <summary>The key went down; without it, the key came up.</summary>
    Pressed = 1 << 0,
    /// <summary>The key is held and the keyboard is repeating it.</summary>
    Repeat = 1 << 1,
}

/// <summary>
/// SDL key codes: the character the key types without modifiers, in lower case, where that is printable ASCII
/// (<c>(ModKeyCode)'a'</c>), and the names below for the rest. For those of 0x40000000 and up, the low 9 bits
/// are the USB HID usage number (SDL scancode). There is no code for Escape, the console key, the function keys, Alt
/// or the system key: a mod never hears of them.
/// </summary>
public enum ModKeyCode
{
    None = 0,
    Backspace = 8,
    Tab = 9,
    Enter = 13,
    Space = 32,
    Delete = 127,

    CapsLock = 0x40000039,
    Insert = 0x40000049,
    Home = 0x4000004A,
    PageUp = 0x4000004B,
    End = 0x4000004D,
    PageDown = 0x4000004E,
    Right = 0x4000004F,
    Left = 0x40000050,
    Down = 0x40000051,
    Up = 0x40000052,
    KpDivide = 0x40000054,
    KpMultiply = 0x40000055,
    KpMinus = 0x40000056,
    KpPlus = 0x40000057,
    KpEnter = 0x40000058,
    Kp1 = 0x40000059,
    Kp2 = 0x4000005A,
    Kp3 = 0x4000005B,
    Kp4 = 0x4000005C,
    Kp5 = 0x4000005D,
    Kp6 = 0x4000005E,
    Kp7 = 0x4000005F,
    Kp8 = 0x40000060,
    Kp9 = 0x40000061,
    Kp0 = 0x40000062,
    KpPeriod = 0x40000063,
    /// <summary>Either Ctrl key.</summary>
    Ctrl = 0x400000E0,
    /// <summary>Either Shift key.</summary>
    Shift = 0x400000E1,
}

/// <summary>The payload of <see cref="ModClientEvent.Key"/>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModKeyEvent
{
    public ModKeyCode KeyCode;
    public ModKeyFlags Flags;

    /// <summary>True for a press and for each repeat of a held key; false for the release.</summary>
    public readonly bool IsPressed => (Flags & ModKeyFlags.Pressed) != 0;
    public readonly bool IsRepeat => (Flags & ModKeyFlags.Repeat) != 0;
}

/// <summary>The player's input for this frame.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModInputState
{
    public ModInputButtons Buttons, JustPressed, JustReleased;
    /// <summary>The mod's cursor in the virtual 2D space. The client draws none: draw your own.</summary>
    public float MouseX, MouseY;
    public ModMouseButtons MouseButtons;
    /// <summary>Wheel notches this frame; positive is away from the player.</summary>
    public float MouseWheelDelta;
    /// <summary>What is captured right now: nothing while a menu, the console or chat has the input.</summary>
    public ModInputCapture CaptureFlags;

    public readonly bool IsDown(ModInputButtons button) => (Buttons & button) != 0;
    public readonly bool WasPressed(ModInputButtons button) => (JustPressed & button) != 0;
    public readonly bool WasReleased(ModInputButtons button) => (JustReleased & button) != 0;
}

/// <summary>What a full HUD needs beyond <see cref="LocalPlayerState"/>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ModHudExtraState
{
    public int ActiveWeaponId, ActiveWeaponFlags;
    public int AmmoShells, AmmoNails, AmmoRockets, AmmoCells;
    public int ItemsMask, PowerupsMask, KeysMask;
    /// <summary>Seconds left of each powerup, 0 without it.</summary>
    public float QuadTime, InvulnTime, InvisTime, SuitTime;
    public int Frags, Score, AliveState, SpectatingEntityIndex;
    /// <summary>0 to 1.</summary>
    public float DamageFlash, UnderwaterFraction;
}

/// <summary>
/// A texture the mod paints itself. Draw it with <see cref="Draw.DynamicTex(in DynamicTexture, float, float, float, float, uint)"/>
/// or show it on the weapon with <see cref="Mod.BindViewmodelScreen(in DynamicTexture, int)"/>. The client frees
/// whatever is left when the mod stops.
/// </summary>
public readonly unsafe struct DynamicTexture
{
    public readonly int Id, Width, Height;

    private DynamicTexture(int id, int width, int height) => (Id, Width, Height) = (id, width, height);

    /// <summary>False when the client refused: over 512 pixels a side, or 16 textures already held.</summary>
    public bool IsValid => Id > 0;

    public static DynamicTexture Create(int width, int height) => new(Native.TextureCreate(width, height), width, height);

    /// <summary>
    /// Replaces every pixel: rows from the top, four bytes each in the order R, G, B, A. False when the
    /// length is not exactly Width * Height * 4.
    /// </summary>
    public bool Update(ReadOnlySpan<byte> rgba8)
    {
        fixed (byte* p = rgba8) return Native.TextureUpdate(Id, p, rgba8.Length) != 0;
    }

    /// <summary>
    /// The same from one uint per pixel. The bytes in memory are R, G, B, A, so the value is 0xAABBGGRR - NOT
    /// the 0xRRGGBBAA that <see cref="Color"/> makes; build it with <see cref="Pixel"/>.
    /// </summary>
    public bool Update(ReadOnlySpan<uint> pixels) => Update(MemoryMarshal.AsBytes(pixels));

    public static uint Pixel(byte r, byte g, byte b, byte a = 255) => (uint)(a << 24 | b << 16 | g << 8 | r);

    public void Destroy() => Native.TextureDestroy(Id);
}

public static unsafe partial class Mod
{
    /// <summary>The input for this frame. Asking for it is what makes the client start to collect it.</summary>
    public static ModInputState Input => Read<ModInputState>(5, 0, out _);

    /// <summary>All zero when there is no match; <see cref="TryGetHudExtra"/> tells the two apart.</summary>
    public static ModHudExtraState HudExtra => Read<ModHudExtraState>(6, 0, out _);

    public static bool TryGetHudExtra(out ModHudExtraState state)
    {
        state = Read<ModHudExtraState>(6, 0, out int written);
        return written > 0;
    }

    /// <summary>Takes input from the game until called again with <see cref="ModInputCapture.None"/>.</summary>
    public static void SetInputCapture(ModInputCapture flags) => Native.InputCapture((int)flags);

    /// <summary>
    /// Reads the arguments of <c>mod_event</c> as a key event; false when it is something else. The buffer is
    /// still yours to <see cref="Free"/> afterwards, whatever this returns.
    /// </summary>
    public static bool TryDecodeKeyEvent(int id, int pointer, int length, out ModKeyEvent key) => TryDecodeKeyEvent(id, Payload(pointer, length), out key);

    public static bool TryDecodeKeyEvent(int id, ReadOnlySpan<byte> payload, out ModKeyEvent key)
    {
        key = default;
        // Longer is fine: a later client may add fields at the end.
        return id == ModClientEvent.Key && MemoryMarshal.TryRead(payload, out key);
    }

    /// <summary>The same for a text event. <paramref name="text"/> is a new string, usually of one character.</summary>
    public static bool TryDecodeTextEvent(int id, int pointer, int length, out string text)
    {
        bool isText = id == ModClientEvent.Text;
        text = isText ? Encoding.UTF8.GetString(Payload(pointer, length)) : "";
        return isText;
    }

    private static ReadOnlySpan<byte> Payload(int pointer, int length) => new((void*)(nint)pointer, length);

    /// <summary>Shows a texture on the active weapon's screen surface.</summary>
    public static void BindViewmodelScreen(in DynamicTexture texture, int surfaceSlot = 0) => Native.ViewmodelScreenBind(texture.Id, surfaceSlot);

    public static void UnbindViewmodelScreen() => Native.ViewmodelScreenBind(0, 0);

    /// <summary>
    /// Reads a file from the mod's own packs into <paramref name="destination"/>, as much as fits. Returns the
    /// file's full length, or -1 when there is no such file. An empty destination just asks for the length.
    /// </summary>
    public static int ReadData(string path, Span<byte> destination)
    {
        Span<byte> utf8 = stackalloc byte[1024];
        int length = Encode(path, utf8);
        fixed (byte* p = utf8)
        fixed (byte* o = destination)
            return Native.DataRead(p, length, o, destination.Length);
    }

    /// <summary>A whole file in a new array, or null when it is absent or over the 4 MiB one read can copy. For start-up, not for every frame.</summary>
    public static byte[]? ReadData(string path)
    {
        int length = ReadData(path, Span<byte>.Empty);
        if (length is < 0 or > MaxDataReadBytes) return null;
        byte[] bytes = new byte[length];
        return ReadData(path, bytes) == length ? bytes : null;
    }

    public const int MaxDataReadBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Writes the paths in the mod's own packs that start with <paramref name="prefix"/>, separated by
    /// newlines, as much as fits. Returns the full length in bytes, or -1 on error.
    /// </summary>
    public static int ListData(string prefix, Span<byte> destination)
    {
        Span<byte> utf8 = stackalloc byte[1024];
        int length = Encode(prefix, utf8);
        fixed (byte* p = utf8)
        fixed (byte* o = destination)
            return Native.DataList(p, length, o, destination.Length);
    }

    /// <summary>The same as an array; empty when nothing matches. For start-up, not for every frame.</summary>
    public static string[] ListData(string prefix)
    {
        int length = ListData(prefix, Span<byte>.Empty);
        if (length is <= 0 or > MaxDataReadBytes) return Array.Empty<string>();
        byte[] bytes = new byte[length];
        return ListData(prefix, bytes) == length ? Encoding.UTF8.GetString(bytes).Split('\n') : Array.Empty<string>();
    }

    /// <summary>
    /// Queues mono 16-bit samples on a channel (0 to 3) at 8000 to 48000 Hz, at most 16,384 at a time. False
    /// when they were dropped: the queue is full, or the mod did not declare the "sound" capability.
    /// </summary>
    public static bool PushAudioPcm(int channel, int sampleRate, ReadOnlySpan<short> samples)
    {
        fixed (short* p = samples) return Native.AudioPcmPush(channel, sampleRate, (byte*)p, samples.Length * 2) != 0;
    }
}

public static unsafe partial class Draw
{
    /// <summary>Draws a <see cref="DynamicTexture"/> at any size with hard pixel edges.</summary>
    public static void DynamicTex(in DynamicTexture texture, float x, float y, float w, float h, uint rgba = Color.White) =>
        DynamicTex(texture.Id, x, y, w, h, rgba);

    public static void DynamicTex(int texId, float x, float y, float w, float h, uint rgba = Color.White)
    {
        byte* p = Begin(7, 24);
        *(int*)p = texId; *(float*)(p + 4) = x; *(float*)(p + 8) = y; *(float*)(p + 12) = w; *(float*)(p + 16) = h; *(uint*)(p + 20) = rgba;
    }

    /// <summary>
    /// Draws part of a picture: (u0, v0) to (u1, v1), from 0 to 1 across the whole of it. Swap u0 and u1 (or
    /// v0 and v1) to mirror.
    /// </summary>
    public static void SubPic(int assetId, float x, float y, float w, float h, float u0, float v0, float u1, float v1, uint rgba = Color.White)
    {
        byte* p = Begin(8, 40);
        *(int*)p = assetId; *(float*)(p + 4) = x; *(float*)(p + 8) = y; *(float*)(p + 12) = w; *(float*)(p + 16) = h;
        *(float*)(p + 20) = u0; *(float*)(p + 24) = v0; *(float*)(p + 28) = u1; *(float*)(p + 32) = v1; *(uint*)(p + 36) = rgba;
    }

    public static void Line(float x0, float y0, float x1, float y1, float thickness, uint rgba)
    {
        byte* p = Begin(9, 24);
        *(float*)p = x0; *(float*)(p + 4) = y0; *(float*)(p + 8) = x1; *(float*)(p + 12) = y1; *(float*)(p + 16) = thickness; *(uint*)(p + 20) = rgba;
    }
}

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace VortexArena.Modding;

/// <summary>
/// The key codes of <see cref="ModAbi.ClientEventKey"/>. They are SDL key codes: the character the key types
/// without modifiers, in lower case, for a key that has a printable ASCII one, and otherwise
/// 0x40000000 plus the key's USB HID usage number. Only the keys that are not a plain character are named here.
///
/// This is also the allow-list (<see cref="ModKeyboard.IsDeliverable"/>). Escape, the console key, the function
/// keys, Alt and the system key have no code ON PURPOSE: they stay with the player, and a key without a code
/// cannot be reported. Do not add them.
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

/// <summary>The second word of a <see cref="ModAbi.ClientEventKey"/> payload.</summary>
[Flags]
public enum ModKeyFlags
{
    None = 0,
    /// <summary>The key went down; without it, the key came up.</summary>
    Pressed = 1 << 0,
    /// <summary>The key is being held and the keyboard is repeating it. Only together with <see cref="Pressed"/>.</summary>
    Repeat = 1 << 1,
}

/// <summary>What the client's own keyboard events may contain. The sandbox checks every one against this.</summary>
public static class ModKeyboard
{
    /// <summary>True for a key a mod may be told about. Everything not known to be harmless is refused.</summary>
    public static bool IsDeliverable(ModKeyCode key) => (int)key switch
    {
        '`' or '~' or >= 'A' and <= 'Z' => false, // the console key; and letters are reported in lower case
        > 32 and < 127 => true,
        0 => false,
        _ => Enum.IsDefined(key),
    };

    /// <summary>True for a character that puts something on the screen (or a space): no control, format or unassigned ones.</summary>
    public static bool IsPrintable(Rune rune) => Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format
        or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
        or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    internal static bool IsKeyPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != ModAbi.ClientKeyEventBytes) return false;
        ModKeyFlags flags = (ModKeyFlags)BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);
        return IsDeliverable((ModKeyCode)BinaryPrimitives.ReadInt32LittleEndian(payload))
            && flags is ModKeyFlags.None or ModKeyFlags.Pressed or (ModKeyFlags.Pressed | ModKeyFlags.Repeat);
    }

    internal static bool IsTextPayload(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty || utf8.Length > ModAbi.MaxClientTextBytes) return false;
        while (!utf8.IsEmpty)
        {
            if (Rune.DecodeFromUtf8(utf8, out Rune rune, out int used) != OperationStatus.Done || !IsPrintable(rune)) return false;
            utf8 = utf8[used..];
        }
        return true;
    }
}

/// <summary>
/// Turns the key presses the host sees while a mod has the keyboard into <see cref="ModAbi.ClientEventKey"/>
/// and <see cref="ModAbi.ClientEventText"/> events, once a frame. It remembers which keys the mod believes are
/// down, so that every press the mod was told about is followed by exactly one release, however the release
/// was lost: a full queue, a dropped event, or the console opening in between.
///
/// It decides nothing about WHEN a mod may be told; the host does (game/modding, <c>InputBelongsToTheClient</c>),
/// and calls <see cref="Suspend"/> while it may not.
/// </summary>
public sealed class ModKeyboardFeed
{
    /// <summary>Hands one event to the mod. False when it was dropped.</summary>
    public delegate bool Sink(int eventId, ReadOnlySpan<byte> payload);

    // Text is default (U+0000) for a key event. For text, Key is the key that typed it.
    private readonly record struct Pending(ModKeyCode Key, ModKeyFlags Flags, Rune Text);

    private readonly Queue<Pending> _pending = new(ModAbi.MaxClientEventsPerFrame);
    private readonly HashSet<ModKeyCode> _down = new(128);
    private bool _releaseAll;
    private int _generation;

    public bool HasPending => _releaseAll || _pending.Count > 0;

    /// <param name="key">The key, or <see cref="ModKeyCode.None"/> for one without a code: then only what it typed is reported.</param>
    /// <param name="unicode">The character it typed, or 0.</param>
    /// <param name="repeat">True when the keyboard is repeating a held key.</param>
    public void KeyDown(ModKeyCode key, uint unicode, bool repeat)
    {
        if (key == ModKeyCode.None)
        {
            // Nobody can say whether the mod saw the press that is being repeated, so it is not told.
            if (repeat) return;
        }
        else
        {
            if (!ModKeyboard.IsDeliverable(key)) return;
            Add(new Pending(key, repeat ? ModKeyFlags.Pressed | ModKeyFlags.Repeat : ModKeyFlags.Pressed, default));
        }
        if (Rune.TryCreate(unicode, out Rune typed) && ModKeyboard.IsPrintable(typed)) Add(new Pending(key, ModKeyFlags.None, typed));
    }

    public void KeyUp(ModKeyCode key)
    {
        if (ModKeyboard.IsDeliverable(key)) Add(new Pending(key, ModKeyFlags.None, default));
    }

    /// <summary>Releases what the mod still believes is down although it is not.</summary>
    public void Reconcile(Func<ModKeyCode, bool> isPressed)
    {
        if (_releaseAll) return;
        foreach (ModKeyCode key in _down)
            if (!isPressed(key)) KeyUp(key);
    }

    /// <summary>
    /// Hands over what has collected, in order, and forgets it: an event the mod could not take now is not kept.
    /// The mod may give up the keyboard in the middle of this (<see cref="Reset"/>); the rest is then dropped.
    /// </summary>
    public void Deliver(Sink sink)
    {
        Span<byte> payload = stackalloc byte[ModAbi.ClientKeyEventBytes];
        // A key held now may have been re-pressed in chat. End the previous capture before
        // considering any repeats or text, even if the OS still reports the same key down.
        if (_releaseAll)
        {
            int before = _generation;
            payload.Clear();
            foreach (ModKeyCode key in _down)
            {
                BinaryPrimitives.WriteInt32LittleEndian(payload, (int)key);
                if (!sink(ModAbi.ClientEventKey, payload) || before != _generation)
                {
                    _pending.Clear();
                    return;
                }
                _down.Remove(key); // Remove does not invalidate a HashSet enumerator on .NET Core.
            }
            _releaseAll = false;
        }
        while (_pending.TryDequeue(out Pending next))
        {
            bool known = _down.Contains(next.Key);
            int generation = _generation;
            if (next.Text != default)
            {
                // Text whose key press was dropped, or was made before the mod had the keyboard, goes with it.
                if (known || next.Key == ModKeyCode.None) sink(ModAbi.ClientEventText, payload[..next.Text.EncodeToUtf8(payload)]);
                continue;
            }

            bool pressed = (next.Flags & ModKeyFlags.Pressed) != 0;
            if (!known && (!pressed || (next.Flags & ModKeyFlags.Repeat) != 0)) continue;
            BinaryPrimitives.WriteInt32LittleEndian(payload, (int)next.Key);
            BinaryPrimitives.WriteInt32LittleEndian(payload[4..], (int)next.Flags);
            if (!sink(ModAbi.ClientEventKey, payload) || generation != _generation) continue;
            if (pressed) _down.Add(next.Key);
            else _down.Remove(next.Key);
        }
    }

    /// <summary>The client has the keyboard now: drops what was not delivered yet. Releases follow once the mod has it back.</summary>
    public void Suspend()
    {
        _pending.Clear();
        _releaseAll = _down.Count != 0;
    }

    /// <summary>The mod gave the keyboard up, or stopped.</summary>
    public void Reset()
    {
        _generation++;
        _releaseAll = false;
        _pending.Clear();
        _down.Clear();
    }

    // No more than one frame can deliver anyway.
    private void Add(in Pending next)
    {
        if (_pending.Count < ModAbi.MaxClientEventsPerFrame) _pending.Enqueue(next);
    }
}

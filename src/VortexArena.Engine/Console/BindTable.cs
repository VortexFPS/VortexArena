using System;
using System.Collections;
using System.Collections.Generic;

namespace VortexArena.Engine.Console;

/// <summary>
/// The runtime keybind table + the DP <c>+</c>/<c>-</c> button system — the C# successor to the engine's
/// <c>key bindings</c> map (<c>Key_SetBinding</c>) plus <c>cl_input.c</c>'s <c>kbutton_t</c> press/release
/// state. Godot-free AND dependency-light (keys are canonical strings — "W"/"Space"/"MOUSE1", case-insensitive;
/// held buttons are <see cref="KeyButton"/>s so this needn't reference the net <c>InputButtons</c> enum) so it is the single
/// testable source of truth the gameplay sampler reads and the console <c>bind</c>/<c>unbind</c>/<c>bindlist</c>
/// commands edit. The Godot <c>InputEvent</c> → key-string glue lives in the client (<c>Game.Console.BindInput</c>);
/// the consumer assembles the held-button bools into an <c>InputCommand</c>'s button bits.
///
/// <para>On a key event <see cref="HandleBind"/> looks up the command:</para>
/// <list type="bullet">
///   <item>a <c>+command</c> (<c>+forward</c>, <c>+attack</c>, …) presses a held button on press and lets go of it
///         on release, per key (<see cref="KeyButton"/>: it is up only once every key holding it is) — the level-triggered movement/fire state read via
///         <see cref="Forward"/>/<see cref="Side"/>/<see cref="Up"/> and the <c>*Held</c> properties.</item>
///   <item>anything else (<c>kill</c>, <c>weapon_next</c>, <c>impulse 1</c>) is a one-shot run once on the press
///         edge through the supplied command runner (the console interpreter).</item>
/// </list>
///
/// Static, matching the codebase's process-global table pattern (<c>KeyBindings</c>/<c>MenuCommand</c>/<c>Cvars</c>).
/// <see cref="Reset"/> clears all state for test isolation.
/// </summary>
public static class BindTable
{
    /// <summary>key string → command. Case-insensitive so a typed lowercase name matches the encoder's casing.</summary>
    private static readonly Dictionary<string, string> _table = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Strictly immutable read-only wrapper over a cached snapshot array (does not implement
    /// non-generic <see cref="ICollection"/> or expose <c>SyncRoot</c>, so callers cannot cast and mutate
    /// the backing array out from under <see cref="CommandKey"/>).</summary>
    private sealed class ImmutableBindList : IReadOnlyList<KeyValuePair<string, string>>
    {
        private readonly KeyValuePair<string, string>[] _items;

        public ImmutableBindList(KeyValuePair<string, string>[] items) => _items = items;

        public int Count => _items.Length;

        public KeyValuePair<string, string> this[int index] => _items[index];

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            for (int i = 0; i < _items.Length; i++)
                yield return _items[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static readonly object _tableLock = new();
    private static int _version;
    private static readonly IReadOnlyList<KeyValuePair<string, string>> _emptyPublicList
        = new ImmutableBindList(Array.Empty<KeyValuePair<string, string>>());
    private static (int Version, KeyValuePair<string, string>[] Entries, IReadOnlyList<KeyValuePair<string, string>> PublicList)? _orderedSnapshot;

    private static readonly Dictionary<string, string> _releaseCommands = new(StringComparer.OrdinalIgnoreCase);

    // Keys currently holding +hook via the context-aware +weapon_last_or_hook bind, so a release always frees the
    // hook cleanly even if offhand hook state changes while the key is held down.
    private static readonly HashSet<string> _contextHookKeys = new(StringComparer.OrdinalIgnoreCase);

    private static volatile Func<bool>? _offhandHookEnabled;

    /// <summary>
    /// Host-supplied predicate indicating whether the offhand grappling hook mutator (<c>g_grappling_hook</c>)
    /// is active in the current match. Drives <c>+weapon_last_or_hook</c>: when true the key holds <c>+hook</c>,
    /// otherwise pressing it fires <c>weapon_last</c>.
    /// </summary>
    public static Func<bool>? OffhandHookEnabled
    {
        get => _offhandHookEnabled;
        set => _offhandHookEnabled = value;
    }

    // held-button state (cl_input.c kbutton_t), pressed/released by +/- commands. Each remembers WHICH keys hold
    // it (DP KeyDown/KeyUp), so releasing one of two keys bound to the same +command leaves the button down.
    private static readonly KeyButton _fwd = new(), _back = new(), _left = new(), _right = new(), _up = new(),
        _down = new(), _attack = new(), _attack2 = new(), _zoom = new(), _use = new(), _hook = new(), _drag = new(),
        _showScores = new();

    private static readonly KeyButton[] AllButtons =
        { _fwd, _back, _left, _right, _up, _down, _attack, _attack2, _zoom, _use, _hook, _drag, _showScores };

    /// <summary>True while the scoreboard key (<c>+showscores</c>) is held — read by the HUD, not the sampler.</summary>
    public static bool ShowScores => _showScores.Down;

    // =============================================================================================
    //  bind table (DP bind / unbind / unbindall / bindlist)
    // =============================================================================================

    /// <summary>Monotonically incremented whenever a binding is added, removed, or reset.</summary>
    public static int Version => System.Threading.Volatile.Read(ref _version);

    /// <summary>DP <c>bind &lt;key&gt; &lt;command&gt;</c>: set the command run while/when <paramref name="key"/> is pressed.</summary>
    public static void Bind(string key, string command)
    {
        if (!string.IsNullOrEmpty(key))
        {
            lock (_tableLock)
            {
                _table[key] = command ?? "";
                _orderedSnapshot = null;
                System.Threading.Volatile.Write(ref _version, _version + 1);
            }
        }
    }

    /// <summary>DP <c>unbind &lt;key&gt;</c>: drop a single bind. Returns true if one was removed.</summary>
    public static bool Unbind(string key)
    {
        lock (_tableLock)
        {
            if (!_table.Remove(key)) return false;
            _orderedSnapshot = null;
            System.Threading.Volatile.Write(ref _version, _version + 1);
            return true;
        }
    }

    /// <summary>DP <c>unbindall</c>: clear every bind (leaves held-button state alone).</summary>
    public static void UnbindAll()
    {
        lock (_tableLock)
        {
            if (_table.Count == 0) return;
            _table.Clear();
            _orderedSnapshot = null;
            System.Threading.Volatile.Write(ref _version, _version + 1);
        }
    }

    /// <summary>DP <c>bind &lt;key&gt;</c> with no command: the current binding, or "" if unbound.</summary>
    public static string Get(string key)
    {
        lock (_tableLock)
            return _table.TryGetValue(key, out string? c) ? c : "";
    }

    /// <summary>
    /// Return a synchronized immutable ordered snapshot of all bindings paired with the exact
    /// <see cref="Version"/> at capture time. Cached across calls while bindings remain unchanged.
    /// </summary>
    private static (int Version, KeyValuePair<string, string>[] Entries, IReadOnlyList<KeyValuePair<string, string>> PublicList) SnapshotOrderedCore()
    {
        lock (_tableLock)
        {
            if (_orderedSnapshot is { } snap && snap.Version == _version)
                return snap;
            KeyValuePair<string, string>[] entries;
            IReadOnlyList<KeyValuePair<string, string>> publicList;
            if (_table.Count == 0)
            {
                entries = Array.Empty<KeyValuePair<string, string>>();
                publicList = _emptyPublicList;
            }
            else
            {
                entries = new KeyValuePair<string, string>[_table.Count];
                int idx = 0;
                foreach (KeyValuePair<string, string> kv in _table)
                    entries[idx++] = kv;
                Array.Sort(entries, static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key));
                publicList = new ImmutableBindList(entries);
            }
            var built = (_version, entries, publicList);
            _orderedSnapshot = built;
            return built;
        }
    }

    internal static (int Version, KeyValuePair<string, string>[] Entries) SnapshotOrdered()
    {
        var snap = SnapshotOrderedCore();
        return (snap.Version, snap.Entries);
    }

    /// <summary>
    /// DP <c>getcommandkey(descriptivename, command)</c>: the display name of the first key bound to
    /// <paramref name="command"/> (e.g. "+jump" → "SPACE"); when no key is bound to it, returns the
    /// human-readable <paramref name="descriptiveName"/> fallback (QC's first arg). Matching is exact on the
    /// bound command string, like DP's bind table lookup.
    /// </summary>
    public static string CommandKey(string descriptiveName, string command)
    {
        if (!string.IsNullOrEmpty(command))
        {
            KeyValuePair<string, string>[] entries = SnapshotOrderedCore().Entries;
            for (int i = 0; i < entries.Length; i++)
                if (string.Equals(entries[i].Value, command, StringComparison.Ordinal))
                    return entries[i].Key;
        }
        return descriptiveName ?? "";
    }

    /// <summary>DP <c>bindlist</c>: every (key, command) pair, ordered by key.</summary>
    public static IEnumerable<KeyValuePair<string, string>> List()
        => SnapshotOrderedCore().PublicList;

    /// <summary>Clear the table AND all held-button state — for a clean slate (tests, profile reload).</summary>
    public static void Reset()
    {
        lock (_tableLock)
        {
            _table.Clear();
            _orderedSnapshot = null;
            System.Threading.Volatile.Write(ref _version, _version + 1);
            _releaseCommands.Clear();
            _contextHookKeys.Clear();
            OffhandHookEnabled = null;
        }
        ReleaseAll();
        SetStick(0f, 0f);
    }

    // =============================================================================================
    //  event handling (cl_input.c IN_*: key press/release → button state / one-shot command)
    // =============================================================================================

    /// <summary>
    /// Process a press/release of the canonical <paramref name="key"/> against the table. A bound
    /// <c>+command</c> sets/clears its held button; any other bound command runs once on the press edge via
    /// <paramref name="runCommand"/>. Unbound keys are ignored. (Echo/repeat filtering is the caller's job.)
    /// </summary>
    public static void HandleBind(string key, bool pressed, Action<string> runCommand)
    {
        if (key is null)
            return;
        bool releaseContextHook = false;
        string? release = null;
        string? command = null;
        lock (_tableLock)
        {
            if (!pressed && _contextHookKeys.Remove(key))
            {
                releaseContextHook = true;
            }
            else if (!pressed && _releaseCommands.Remove(key, out release))
            {
                // Run release command outside _tableLock below so re-entrant bind/unbind commands cannot deadlock.
            }
            else if (!_table.TryGetValue(key, out command) || string.IsNullOrEmpty(command))
            {
                return;
            }
        }
        if (releaseContextHook)
        {
            _hook.Release(key);
            return;
        }
        if (release is not null)
        {
            runCommand(release);
            return;
        }
        if (string.IsNullOrEmpty(command))
            return;

        // Context-aware bind: acts as held +hook while offhand grappling hook is enabled, otherwise switches to
        // last weapon on press (Vortex Default's Q bind).
        if (command.Equals("+weapon_last_or_hook", StringComparison.OrdinalIgnoreCase))
        {
            if (pressed)
            {
                if (OffhandHookEnabled?.Invoke() == true)
                {
                    lock (_tableLock)
                        _contextHookKeys.Add(key);
                    _hook.Press(key);
                }
                else
                {
                    runCommand("weapon_last");
                }
            }
            return;
        }

        if (command[0] == '+' || command[0] == '-')
        {
            // A '+'/'-' bind is normally a held engine BUTTON (movement/fire/zoom/use/hook/showscores) tracked by
            // ButtonFor. But a few '+'-aliases are press-TOGGLES the engine runs as commands, not held buttons —
            // notably +hud_panel_radar_maximized (the stock `m` bind → maximize the radar). ButtonFor has no case
            // for those, so left here they would be silently swallowed and the bind would do nothing. Route any
            // '+'/'-' command ButtonFor doesn't recognise to runCommand so the bound alias actually fires (the
            // command sink — e.g. NetGame.RunBoundCommand — handles the press toggle and ignores the '-' release).
            if (ButtonFor(command) is { } button)
            {
                // The key rides along (DP Key_Event appends the key number to a '+' bind's press and release), so
                // the button stays down until every key that pressed it is up. A key bound to the bare '-form' is
                // not a button bind in DP (only '+' gets the key appended): its press runs `-jump` as typed, which
                // lets go whatever holds the button, and its release does nothing.
                if (command[0] == '-')
                {
                    if (pressed) button.Release(null);
                }
                else if (pressed) button.Press(key);
                else button.Release(key);
                return;
            }
            if (pressed)
            {
                if (command[0] == '+')
                    lock (_tableLock) _releaseCommands[key] = "-" + command[1..];
                runCommand(command);
            }
            return;
        }
        // QC togglezoom alias (binds-xonotic.cfg: bind MOUSE3 togglezoom -> ${_togglezoom}zoom -> +button4):
        // a press EDGE flips the held-zoom latch, so the stock MOUSE3 bind actually drives BUTTON_ZOOM.
        // The alias runs +zoom / -zoom with no key (xonotic-client.cfg:388-389 → +button4 / -button4), which is DP's
        // "typed" form: the press holds zoom like one more key, the release clears zoom whatever else holds it.
        if (command == "togglezoom")
        {
            if (pressed)
            {
                if (_zoom.Down) _zoom.Release(null);
                else _zoom.Press(null);
            }
            return;
        }
        if (pressed)
            runCommand(command);
    }

    /// <summary>DP <c>in_releaseall</c>: clear every held button. Called when the console opens or the match
    /// pauses so a key held at that moment doesn't stay "down" once input resumes.</summary>
    public static void ReleaseAll() => ReleaseAll(keepShowScores: false);

    /// <summary><paramref name="keepShowScores"/>: the scoreboard key is what took the input (Tab frees the cursor in a
    /// replay), so it stays held until it is let go; releasing it here would give the input straight back.</summary>
    public static void ReleaseAll(bool keepShowScores)
    {
        lock (_tableLock)
            _contextHookKeys.Clear();
        foreach (KeyButton b in AllButtons)
            if (!keepShowScores || !ReferenceEquals(b, _showScores))
                b.Clear();
    }

    /// <summary>
    /// DP <c>IN_*Down</c> / <c>IN_*Up</c> run as a command rather than from a key: <c>+jump</c> / <c>-jump</c> typed at
    /// the console or deferred, or with an explicit key id (<c>+jump 32</c>, the form DP's Key_Event itself sends).
    /// With no <paramref name="key"/> a press holds the button like one more key and a release clears every key
    /// holding it (cl_input.c KeyUp: "typed manually at the console, assume for unsticking, so clear all").
    /// Returns false, doing nothing, when <paramref name="command"/> is not a held engine button.
    /// </summary>
    public static bool ButtonCommand(string command, string? key)
    {
        if (string.IsNullOrEmpty(command) || (command[0] != '+' && command[0] != '-')
            || ButtonFor(command) is not { } button)
            return false;
        if (command[0] == '+') button.Press(key);
        else button.Release(key);
        return true;
    }

    /// <summary>The held buttons registered as <c>+name</c> / <c>-name</c> console commands: the names DarkPlaces
    /// (cl_input.c, sbar.c) and Xonotic's aliases (xonotic-client.cfg: fire, fire2, attack2, crouch, zoom, hook)
    /// define. <see cref="ButtonFor"/> also takes a few port-only spellings in binds (left/right as strafes,
    /// backward, altattack, score); those stay out of the console, where DP's <c>+left</c> means turn left.</summary>
    public static IReadOnlyList<string> ButtonNames { get; } = new[]
    {
        "forward", "back", "moveleft", "moveright", "jump", "moveup", "movedown", "crouch",
        "attack", "fire", "attack2", "fire2", "zoom", "use", "hook", "button8", "showscores",
    };

    /// <summary>Release just the attack buttons (DP <c>-fire</c>/<c>-fire2</c> — what Base's
    /// <c>cl_unpress_attack_on_weapon_switch</c> localcmds do): the buttons stay up until the key is physically
    /// re-pressed. Used when a forced out-of-ammo weapon switch arrives with the trigger still down, so the
    /// switched-to weapon doesn't surprise-fire the moment it raises.</summary>
    public static void ReleaseAttack()
    {
        _attack.Clear();
        _attack2.Clear();
    }

    /// <summary>
    /// Lets go of the trigger when a weapon runs dry and the game picks another one, so that the new weapon does not
    /// open fire unasked. Only the press that emptied the old weapon is let go: a press made after the switch began is
    /// meant for the new weapon, and so is a trigger held while the player picks the weapon. The switch can
    /// take the lowering of the old weapon plus the connection's delay to show, which is ample time for either.
    /// </summary>
    public sealed class EmptySwitchRelease
    {
        /// <summary>How long after a weapon key a switch still counts as the player's own, in seconds.</summary>
        public const double ChoiceMemory = .5;

        private double _choseAt = double.NegativeInfinity, _beganAt;
        private bool _switching, _done;
        private uint _attackPress, _attack2Press;

        /// <summary>The player asked for a weapon at <paramref name="now"/> (seconds).</summary>
        public void Chose(double now) => _choseAt = now;

        /// <summary>Call every frame with whether a switch is under way.</summary>
        public void Watch(bool switching, double now)
        {
            if (!switching)
                _switching = _done = false;
            else if (!_switching)
                (_switching, _beganAt, _attackPress, _attack2Press) = (true, now, _attack.Presses, _attack2.Presses);
        }

        /// <summary>The dry weapon is being replaced. Returns which of the two triggers were let go.</summary>
        public (bool Attack, bool Attack2) Release(double now)
        {
            Watch(true, now);
            if (_done)
                return default;
            _done = true;
            if (_choseAt >= _beganAt - ChoiceMemory)
                return default;
            (bool, bool) released = (_attack.Down && _attack.Presses == _attackPress,
                _attack2.Down && _attack2.Presses == _attack2Press);
            if (released.Item1) _attack.Clear();
            if (released.Item2) _attack2.Clear();
            return released;
        }
    }

    /// <summary>Release zoom (DP <c>-zoom</c>, what Base's <c>cl_unpress_zoom_on_*</c> run) until it is pressed again.</summary>
    public static void ReleaseZoom() => _zoom.Clear();

    /// <summary>
    /// Release the <c>+showscores</c> button (QC <c>HUD_Scoreboard_UI_Disable</c> sets <c>sb_showscores = false</c>,
    /// scoreboard.qc:184). Closing the interactive scoreboard while the scoreboard key is still HELD must clear the
    /// held state, or the board stays up, its fade never reaches 0, and the UI never finishes tearing down — it sits
    /// in "disabling" limbo ignoring input until the key is physically released. Re-latches on the next press.
    /// </summary>
    public static void ReleaseShowScores() => _showScores.Clear();

    /// <summary>The held engine BUTTON a '+'/'-' command drives (movement/fire/zoom/use/hook/showscores), from the bare
    /// action name of either the +form (press) or the -form (matching release); null for anything else (e.g.
    /// +hud_panel_radar_maximized), a press-toggle alias that <see cref="HandleBind"/> hands to the command sink
    /// instead of holding as a button.</summary>
    private static KeyButton? ButtonFor(string command) => command.Substring(1).ToLowerInvariant() switch
    {
        "forward" => _fwd,
        "back" or "backward" => _back,
        "moveleft" or "left" => _left,
        "moveright" or "right" => _right,
        "jump" or "moveup" => _up,
        "crouch" or "movedown" => _down,
        "attack" or "fire" => _attack,
        "attack2" or "altattack" or "fire2" => _attack2,
        "zoom" => _zoom,
        "use" => _use,
        // QC +hook (binds-xonotic.cfg: bind h +hook) -> PHYS_INPUT_BUTTON_HOOK. The +hook / offhand-fire
        // button: drives the grapple hook, the offhand blaster, and the nade prime/throw each frame.
        "hook" => _hook,
        "button8" => _drag,
        "showscores" or "score" => _showScores,
        _ => null,
    };

    /// <summary>Bind a key unless the player gave it something to do. False when it was taken.</summary>
    public static bool BindIfFree(string key, string command)
    {
        if (string.IsNullOrEmpty(key)) return false;
        lock (_tableLock)
        {
            if (_table.TryGetValue(key, out string? bound) && !string.IsNullOrEmpty(bound)) return false;
            _table[key] = command ?? "";
            _orderedSnapshot = null;
            System.Threading.Volatile.Write(ref _version, _version + 1);
            return true;
        }
    }

    /// <summary>True when two binds do the same thing: the same text, or two names of one button (+fire, +attack).</summary>
    public static bool SameCommand(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
        || (a.Length > 1 && b.Length > 1 && a[0] == '+' && b[0] == '+' && ButtonFor(a) is { } button && ReferenceEquals(button, ButtonFor(b)));

    /// <summary>The held buttons that become bits of a move, the ones DP packs from <c>state &amp; 3</c>
    /// (cl_input.c:1801-1817): attack, jump, button3 (+fire2), button4 (+zoom), button5 (+crouch), button6 (+hook),
    /// use. The movement axes are left out, as DP's are (CL_KeyState gives a tap a quarter of a frame's move).</summary>
    public enum MoveButton { Attack, Attack2, Jump, Crouch, Zoom, Use, Hook, Drag }

    private static KeyButton Of(MoveButton b) => b switch
    {
        MoveButton.Attack => _attack,
        MoveButton.Attack2 => _attack2,
        MoveButton.Jump => _up,
        MoveButton.Crouch => _down,
        MoveButton.Zoom => _zoom,
        MoveButton.Use => _use,
        MoveButton.Drag => _drag,
        _ => _hook,
    };

    /// <summary>
    /// DP's impulse-down bit for one reader of the buttons: a button pressed since this latch last sampled it
    /// counts as held for this sample, even if the key is already back up. DP sets <c>state |= 2</c> in KeyDown,
    /// packs <c>state &amp; 3</c> into the move and clears bit 2 only after the move is sent (cl_input.c:91, :1801,
    /// :2180), so a tap shorter than one move still reaches the server. That is what makes a <c>+jump</c> or
    /// <c>+fire</c> bound to the mouse wheel work at all — the wheel's press and release arrive back to back,
    /// before any move is built — and it keeps a quick side-button click from vanishing in a long frame.
    ///
    /// <para>Owned by whoever builds the move (one per sampler) and asked once per move.</para>
    /// </summary>
    public sealed class TapLatch
    {
        private readonly uint[] _seen = new uint[Enum.GetValues<MoveButton>().Length];

        /// <summary>Held now, or pressed at least once since the last call for this button.</summary>
        public bool Sample(MoveButton button)
        {
            KeyButton b = Of(button);
            bool tapped = b.Presses != _seen[(int)button];
            _seen[(int)button] = b.Presses;
            return b.Down || tapped;
        }

        /// <summary>Forget presses made while nobody was sampling (input owned by the menu or console), so
        /// they do not turn up as a tap when sampling resumes.</summary>
        public void Skip()
        {
            foreach (MoveButton b in Enum.GetValues<MoveButton>())
                _seen[(int)b] = Of(b).Presses;
        }
    }

    /// <summary>
    /// Lets one key be both "fly down" and the Shift of the map editor's shortcuts. Shift is <c>+crouch</c> by
    /// default, so Ctrl+Shift+Z and Shift+click also sank the camera. Once Shift has been part of a shortcut it
    /// stays out of the flying until it is let go, so a row of Shift+clicks does not sink between the clicks.
    /// Shift goes down before the key or button it belongs to, so while a click is likely the flying waits a moment.
    /// </summary>
    public sealed class ShiftFlyGuard
    {
        /// <summary>How long Shift alone has to be down before it flies, in seconds, when it can also start a shortcut.</summary>
        public const double Wait = .3;

        private bool _shortcut;
        private double? _since;

        /// <summary>True when Shift means "with Shift" now, not "fly down".</summary>
        /// <param name="cursorFree">The mouse points at things instead of looking around, so a click may follow.</param>
        /// <param name="now">The time in seconds.</param>
        public bool Sample(bool shiftHeld, bool ctrlHeld, bool clicking, bool cursorFree, double now)
        {
            if (!shiftHeld || Get("SHIFT").ToLowerInvariant() is not ("+crouch" or "+movedown"))
            {
                (_shortcut, _since) = (false, null);
                return false;
            }
            _since ??= now;
            _shortcut |= ctrlHeld || clicking;
            return _shortcut || cursorFree && now - _since < Wait;
        }
    }

    // =============================================================================================
    //  sampled state (read by NetGame.SampleInput; consumer assembles InputButtons from the *Held bools)
    // =============================================================================================

    /// <summary>Forward axis: +forward minus +back, plus the stick, in [-1, 1] (the sampler rescales against sv_maxspeed).</summary>
    public static float Forward => Math.Clamp(KeyForward + StickForward, -1f, 1f);

    /// <summary>Side axis: +moveright minus +moveleft, plus the stick.</summary>
    public static float Side => Math.Clamp(KeySide + StickSide, -1f, 1f);

    /// <summary>The keys' share of <see cref="Forward"/> and <see cref="Side"/>: -1, 0 or 1.</summary>
    public static float KeyForward => (_fwd.Down ? 1f : 0f) - (_back.Down ? 1f : 0f);
    public static float KeySide => (_right.Down ? 1f : 0f) - (_left.Down ? 1f : 0f);

    /// <summary>The gamepad's share, anywhere between -1 and 1. Its owner sets it every frame.</summary>
    public static float StickForward { get; private set; }
    public static float StickSide { get; private set; }

    public static void SetStick(float forward, float side) => (StickForward, StickSide) = (forward, side);

    /// <summary>Up axis: +jump minus +crouch (jump/swim-up vs crouch/down).</summary>
    public static float Up => (_up.Down ? 1f : 0f) - (_down.Down ? 1f : 0f);

    /// <summary>Up/down for a free-flying spectator camera, where Shift means "faster". Shift is also the stock
    /// <c>+crouch</c> key, so while <paramref name="fast"/> is held crouch does not fly down.</summary>
    public static float FlyUp(bool fast) => _up.Down ? 1f : _down.Down && !fast ? -1f : 0f;

    /// <summary>True while primary fire is held (InputButtons.Attack). The sampler edge-detects this for the muzzle flash.</summary>
    public static bool AttackHeld => _attack.Down;

    /// <summary>True while secondary fire is held (InputButtons.Attack2).</summary>
    public static bool Attack2Held => _attack2.Down;

    /// <summary>True while jump is held (InputButtons.Jump; also raises the up axis).</summary>
    public static bool JumpHeld => _up.Down;

    /// <summary>True while crouch is held (InputButtons.Crouch; also lowers the up axis).</summary>
    public static bool CrouchHeld => _down.Down;

    /// <summary>True while zoom is held (InputButtons.Zoom).</summary>
    public static bool ZoomHeld => _zoom.Down;

    /// <summary>True while use is held (InputButtons.Use).</summary>
    public static bool UseHeld => _use.Down;

    /// <summary>True while the +hook / offhand-fire button is held (InputButtons.Hook / PHYS_INPUT_BUTTON_HOOK).
    /// Drives the offhand-weapon think (grapple hook, offhand blaster, nade prime/throw).</summary>
    public static bool HookHeld => _hook.Down;
    public static bool DragHeld => _drag.Down;
}

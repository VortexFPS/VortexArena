using System;
using System.Collections.Generic;
using System.Text;
using Godot;
using VortexArena.Engine.Console;
using VortexArena.Game.Console;
using VortexArena.Game.Hud;
using VortexArena.Modding;

namespace VortexArena.Game.Modding;

/// <summary>
/// The half of <see cref="ModLayer"/> that holds something on a mod's behalf: textures it paints itself, the
/// weapon screen one of them is shown on, the player's input while the mod has captured it, streamed sound,
/// and reads from the mod's own packs.
///
/// The sandbox checks every size, count and id before it calls here, and gives back what a mod leaves behind
/// when it stops for any reason (<c>WasmModSandbox.ReleaseHostResources</c>). <see cref="ClearDevices"/> is
/// the second line behind that.
/// </summary>
public partial class ModLayer
{
    // ---- which mod is calling ------------------------------------------------------------------------

    // Two sandboxes can exist for a moment: a server's mod runs its mod_init before the developer-loaded one
    // is unloaded. True while a call into the DEVELOPER-loaded one is on the stack, so that its clean-up does
    // not take away what the server's mod has just set up, and so that the sound gate knows whose rules apply.
    private bool _devGuestCalling;

    /// <summary>A server's mod may make sound only if its manifest said so; a module from the player's own mods/ folder always may.</summary>
    private bool SoundAllowed => _devGuestCalling || _session?.Offer.Manifest?.HasCapability(ModCapabilities.Sound) == true;

    /// <summary>
    /// Start of a mod's frame. Forgets last frame's commands first: only then can nothing refer to a texture
    /// the mod destroyed after drawing it.
    /// </summary>
    private void BeginModFrame()
    {
        _ops.Clear();
        _pendingSounds.Clear();
        DisposeRetiredTextures();
        _lastReadPath = null;
        _lastRead = null;
        SampleInput();
    }

    private void ClearDevices()
    {
        SetScreen(null, 0, 0);
        _capture = 0;
        StopListening();
        foreach (DynamicTexture texture in _dynamicTextures.Values) _retiredTextures.Add(texture);
        _dynamicTextures.Clear();
        DisposeRetiredTextures();
        for (int i = 0; i < _pcm.Length; i++)
        {
            _pcm[i]?.Stop();
            _pcm[i] = null;
        }
        _lastReadPath = null;
        _lastRead = null;
    }

    // ---- dynamic textures ----------------------------------------------------------------------------

    private sealed class DynamicTexture : IDisposable
    {
        public readonly Image Pixels;
        /// <summary>The texture itself, for a 3D material.</summary>
        public readonly ImageTexture Texture;
        /// <summary>
        /// The same texture for 2D drawing, with its own filter setting. The filter is otherwise a property of
        /// the canvas item, so crisp and smooth pictures in one draw list would need an item each.
        /// </summary>
        public readonly CanvasTexture Canvas;
        /// <summary>New pixels wait here until the guest has returned (<see cref="UploadDynamicTextures"/>).</summary>
        public bool Dirty;

        public DynamicTexture(int width, int height)
        {
            Pixels = Image.CreateEmpty(width, height, false, Image.Format.Rgba8);
            Texture = ImageTexture.CreateFromImage(Pixels);
            Canvas = new CanvasTexture { DiffuseTexture = Texture, TextureFilter = TextureFilterEnum.Nearest };
        }

        // Drops this side's references. A material that still shows the texture holds its own.
        public void Dispose()
        {
            Canvas.Dispose();
            Texture.Dispose();
            Pixels.Dispose();
        }
    }

    private readonly Dictionary<int, DynamicTexture> _dynamicTextures = new();
    private readonly List<DynamicTexture> _retiredTextures = new();
    private int _nextDynamicId = 1;   // never reused, so a stale id cannot name somebody else's texture

    int IModHost.CreateDynamicTexture(int width, int height)
    {
        int id = _nextDynamicId++;
        _dynamicTextures[id] = new DynamicTexture(width, height);
        return id;
    }

    // Copies the pixels and no more. However often a guest updates a texture in one frame, the renderer is
    // given it once, after the guest has returned.
    bool IModHost.UpdateDynamicTexture(int texId, ReadOnlySpan<byte> rgba8)
    {
        if (!_dynamicTextures.TryGetValue(texId, out DynamicTexture? texture)) return false;
        texture.Pixels.SetData(texture.Pixels.GetWidth(), texture.Pixels.GetHeight(), false, Image.Format.Rgba8, rgba8);
        texture.Dirty = true;
        return true;
    }

    void IModHost.DestroyDynamicTexture(int texId)
    {
        if (!_dynamicTextures.Remove(texId, out DynamicTexture? texture)) return;
        if (_screenTexId == texId) SetScreen(null, 0, 0);
        // This frame's recorded commands may draw it, and they are replayed later: let go of it next frame.
        _retiredTextures.Add(texture);
    }

    private void UploadDynamicTextures()
    {
        foreach (DynamicTexture texture in _dynamicTextures.Values)
        {
            if (!texture.Dirty) continue;
            texture.Dirty = false;
            texture.Texture.Update(texture.Pixels);
        }
    }

    private void DisposeRetiredTextures()
    {
        foreach (DynamicTexture texture in _retiredTextures) texture.Dispose();
        _retiredTextures.Clear();
    }

    void IModCommandSink.DrawDynamicTex(int texId, float x, float y, float width, float height, uint rgba)
    {
        if (!_dynamicTextures.TryGetValue(texId, out DynamicTexture? texture)) return;
        Record(new ModDrawOp { Kind = ModDrawKind.Pic, Rect = SaneRect(x, y, width, height), Color = ToColor(rgba), Texture = texture.Canvas });
    }

    void IModCommandSink.DrawSubPic(int assetId, float x, float y, float width, float height, float u0, float v0, float u1, float v1, uint rgba)
    {
        if (assetId <= 0 || assetId > _pictures.Count) return;
        Vector2 from = new(Math.Clamp(u0, 0f, 1f), Math.Clamp(v0, 0f, 1f)), to = new(Math.Clamp(u1, 0f, 1f), Math.Clamp(v1, 0f, 1f));
        Record(new ModDrawOp
        {
            Kind = ModDrawKind.SubPic, Rect = SaneRect(x, y, width, height), Color = ToColor(rgba), Texture = _pictures[assetId - 1],
            // A source rectangle given backwards mirrors the picture. Godot asks for that as the smaller corner
            // with a negative size.
            Source = new Rect2(new Vector2(Math.Min(from.X, to.X), Math.Min(from.Y, to.Y)), to - from),
        });
    }

    void IModCommandSink.DrawLine(float x0, float y0, float x1, float y1, float thickness, uint rgba)
    {
        if (thickness <= 0f) return;
        Record(new ModDrawOp
        {
            Kind = ModDrawKind.Line, Color = ToColor(rgba), Size = Math.Min(thickness, 1024f),
            Rect = SaneRect(x0, y0, 0f, 0f), To = SaneRect(x1, y1, 0f, 0f).Position,
        });
    }

    // ---- the weapon screen ---------------------------------------------------------------------------

    private int _screenTexId;
    private bool _screenByDevGuest;

    /// <summary>
    /// The texture the running mod wants on the active weapon view model's screen, or null. Its pixels change
    /// in place; <see cref="ViewmodelScreenChanged"/> is raised only when this property or
    /// <see cref="ViewmodelScreenSlot"/> does. Put it in the material's albedo or emission with nearest
    /// filtering, and drop it when the event says null: the mod may be gone.
    /// </summary>
    public Texture2D? ViewmodelScreenTexture { get; private set; }

    /// <summary>Which of the model's surfaces the mod means, 0 to <see cref="ModAbi.ViewmodelScreenSlots"/> - 1.</summary>
    public int ViewmodelScreenSlot { get; private set; }

    /// <summary>
    /// Raised when the bound texture or slot changes, the unbinding when a mod stops included. It can be raised
    /// from inside a guest call, so a handler only takes note or swaps a material parameter.
    /// </summary>
    public event Action? ViewmodelScreenChanged;

    void IModHost.BindViewmodelScreenTexture(int texId, int surfaceSlot)
    {
        if (texId == 0)
        {
            if (_screenByDevGuest == _devGuestCalling) SetScreen(null, 0, 0);
            return;
        }
        if (!_dynamicTextures.TryGetValue(texId, out DynamicTexture? texture)) return;
        _screenByDevGuest = _devGuestCalling;
        SetScreen(texture.Texture, texId, surfaceSlot);
    }

    private void SetScreen(Texture2D? texture, int texId, int slot)
    {
        if (_screenTexId == texId && ViewmodelScreenSlot == slot) return;
        _screenTexId = texId;
        ViewmodelScreenTexture = texture;
        ViewmodelScreenSlot = slot;
        ViewmodelScreenChanged?.Invoke();
    }

    // ---- input ---------------------------------------------------------------------------------------

    private int _capture;             // ModInputCapture the mod asked for
    private bool _captureByDevGuest;
    private bool _listening;          // from the first time a mod asks for input until it stops
    private readonly List<(Key Key, MouseButton Button, int Bits)> _held = new(16);
    private int _tapped;              // bits pressed since the last sample, for presses shorter than a frame
    private int _mouseTapped;
    private float _wheel;
    private Vector2 _cursor;
    private ModInputState _input;

    /// <summary>
    /// What the running mod is taking from the game at this moment: 0 while a menu, the console, chat or
    /// anything else that owns the pointer has the input, whatever the mod asked for.
    /// </summary>
    public ModInputCapture ActiveInputCapture =>
        _capture != 0 && !InputBelongsToTheClient() ? (ModInputCapture)_capture : ModInputCapture.None;

    void IModHost.SetInputCapture(int flags)
    {
        flags &= (int)ModInputCapture.All;
        if (flags == 0 && _captureByDevGuest != _devGuestCalling) return;
        _captureByDevGuest = _devGuestCalling;
        int added = flags & ~_capture;
        _capture = flags;
        if (flags != 0) Listen();
        // A key held at this moment would otherwise stay down for the game (the console does the same).
        if ((added & (int)ModInputCapture.GameplayKeys) != 0) BindTable.ReleaseAll();
        if ((added & (int)ModInputCapture.MouseCursor) != 0) _cursor = VirtualSize / 2f;
    }

    private Vector2 VirtualSize => new(Size.Y > 0f ? VirtualHeight * Size.X / Size.Y : VirtualHeight * 4f / 3f, VirtualHeight);

    private void Listen()
    {
        if (_listening) return;
        _listening = true;
        _cursor = VirtualSize / 2f;
        SetProcessInput(true);
    }

    private void StopListening()
    {
        _listening = false;
        SetProcessInput(false);
        ForgetInput();
        _input = default;
    }

    private void ForgetInput()
    {
        _held.Clear();
        _tapped = _mouseTapped = 0;
        _wheel = 0f;
    }

    /// <summary>
    /// True while the client itself is using the keyboard or pointer. A mod then sees nothing pressed and
    /// captures nothing, so it cannot read what is typed into chat or the console, nor hold the player in the
    /// mod. The game grabs the pointer exactly while it is in play and focused, so a free pointer means that some
    /// part of the client's own interface has it.
    /// </summary>
    private bool InputBelongsToTheClient() =>
        ConsoleState.IsOpen || ChatPrompt.IsOpen || _promptFor is not null || MouseCapture.MenuWantsCursor
        || Shell.IsTreePaused || LocalPlayerProvider is null || Input.MouseMode != Input.MouseModeEnum.Captured;

    /// <summary>
    /// Notes what the player pressed and, when the mod has captured it, keeps the PRESS from the game. Releases
    /// always go through, so nothing the game saw pressed can stick. Runs only while a mod uses input.
    /// </summary>
    public override void _Input(InputEvent @event)
    {
        if (!_listening || !IsRunning) return;
        if (InputBelongsToTheClient())
        {
            ForgetInput();
            return;
        }

        switch (@event)
        {
            case InputEventMouseMotion motion when (_capture & (int)ModInputCapture.MouseCursor) != 0:
            {
                Vector2 limit = VirtualSize;
                float unitsPerPixel = Size.Y > 0f ? VirtualHeight / Size.Y : 1f;
                _cursor = (_cursor + motion.Relative * unitsPerPixel).Clamp(Vector2.Zero, limit);
                GetViewport().SetInputAsHandled();
                break;
            }
            case InputEventMouseButton { Pressed: false } up:
                Release(Key.None, up.ButtonIndex);
                break;
            case InputEventMouseButton down:
                if (down.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown)
                    _wheel += (down.ButtonIndex == MouseButton.WheelUp ? 1f : -1f) * (down.Factor > 0f ? down.Factor : 1f);
                else
                    _mouseTapped |= MouseBit(down.ButtonIndex);
                Press(Key.None, down.ButtonIndex, CommandBits(BindInput.ResolvePress(down)));
                if ((_capture & (int)ModInputCapture.MouseCursor) != 0) GetViewport().SetInputAsHandled();
                break;
            case InputEventKey { Pressed: false } up:
                Release(up.Keycode, MouseButton.None);
                break;
            case InputEventKey { Echo: false } down:
            {
                // Always the player's: the way out, the console, the function keys (votes, screenshots) and
                // window-manager combinations.
                string? command = BindInput.ResolvePress(down);
                if (down.Keycode is Key.Escape or Key.Quoteleft or (>= Key.F1 and <= Key.F35) || down.AltPressed || down.MetaPressed
                    || string.Equals(command, "toggleconsole", StringComparison.OrdinalIgnoreCase)) break;
                Press(down.Keycode, MouseButton.None, KeyBits(down.Keycode) | CommandBits(command));
                if ((_capture & (int)ModInputCapture.GameplayKeys) != 0) GetViewport().SetInputAsHandled();
                break;
            }
        }
    }

    private void Press(Key key, MouseButton button, int bits)
    {
        if (bits == 0) return;
        int held = 0;
        foreach ((Key _, MouseButton _, int other) in _held) held |= other;
        _tapped |= bits & ~held;
        // The wheel has no "held": Godot releases it at once.
        if (button is not (MouseButton.WheelUp or MouseButton.WheelDown)) _held.Add((key, button, bits));
    }

    private void Release(Key key, MouseButton button)
    {
        for (int i = _held.Count - 1; i >= 0; i--)
            if (_held[i].Key == key && _held[i].Button == button) _held.RemoveAt(i);
    }

    /// <summary>Makes this frame's <see cref="ModInputState"/>, once, so that every read in the frame agrees about what was just pressed.</summary>
    private void SampleInput()
    {
        if (!_listening) return;
        bool client = InputBelongsToTheClient();
        if (client) ForgetInput();

        int buttons = _tapped, mouse = _mouseTapped;
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            (Key key, MouseButton button, int bits) = _held[i];
            // A release this node never saw (focus lost, another node took the event) must not leave a button down.
            if (key != Key.None ? Input.IsKeyPressed(key) : Input.IsMouseButtonPressed(button)) buttons |= bits;
            else _held.RemoveAt(i);
        }
        if (!client)
        {
            if (Input.IsMouseButtonPressed(MouseButton.Left)) mouse |= (int)ModMouseButtons.Left;
            if (Input.IsMouseButtonPressed(MouseButton.Right)) mouse |= (int)ModMouseButtons.Right;
            if (Input.IsMouseButtonPressed(MouseButton.Middle)) mouse |= (int)ModMouseButtons.Middle;
        }

        int before = _input.Buttons;
        _input = new ModInputState
        {
            Buttons = buttons,
            JustPressed = _tapped | (buttons & ~before),
            JustReleased = before & ~buttons,
            MouseX = _cursor.X,
            MouseY = _cursor.Y,
            MouseButtons = mouse,
            MouseWheelDelta = _wheel,
            CaptureFlags = client ? 0 : _capture,
        };
        _tapped = _mouseTapped = 0;
        _wheel = 0f;
    }

    private static int MouseBit(MouseButton button) => (int)(button switch
    {
        MouseButton.Left => ModMouseButtons.Left,
        MouseButton.Right => ModMouseButtons.Right,
        MouseButton.Middle => ModMouseButtons.Middle,
        _ => ModMouseButtons.None,
    });

    // The player's own movement and fire binds count as the matching buttons, whatever keys they are on.
    private static int CommandBits(string? command) => (int)(command?.ToLowerInvariant() switch
    {
        "+forward" => ModInputButtons.Up,
        "+back" or "+backward" => ModInputButtons.Down,
        "+moveleft" or "+left" => ModInputButtons.Left,
        "+moveright" or "+right" => ModInputButtons.Right,
        "+fire" or "+attack" => ModInputButtons.PrimaryFire,
        "+fire2" or "+attack2" or "+altattack" => ModInputButtons.SecondaryFire,
        _ => ModInputButtons.None,
    });

    // Fixed keys; the table in modding-sdk/ABI.md ("Input") is this one.
    private static int KeyBits(Key key) => (int)(key switch
    {
        Key.Up => ModInputButtons.Up,
        Key.Down => ModInputButtons.Down,
        Key.Left => ModInputButtons.Left,
        Key.Right => ModInputButtons.Right,
        Key.Z or Key.C => ModInputButtons.Action1,
        Key.X => ModInputButtons.Action2,
        Key.I => ModInputButtons.P2Up,
        Key.K => ModInputButtons.P2Down,
        Key.J => ModInputButtons.P2Left,
        Key.L => ModInputButtons.P2Right,
        Key.U => ModInputButtons.P2Action1,
        Key.O => ModInputButtons.P2Action2,
        Key.Enter or Key.KpEnter => ModInputButtons.Menu,
        Key.Bracketright or Key.Pagedown => ModInputButtons.NextCart,
        Key.Bracketleft or Key.Pageup => ModInputButtons.PrevCart,
        Key.V => ModInputButtons.ToggleView,
        Key.P => ModInputButtons.Pause,
        Key.B => ModInputButtons.Shop,
        Key.Q => ModInputButtons.RadialMenu,
        _ => ModInputButtons.None,
    });

    // ---- streamed sound ------------------------------------------------------------------------------

    /// <summary>One <c>audio_pcm_push</c> channel: a player fed by hand, made when a mod first pushes to it.</summary>
    private sealed class PcmChannel
    {
        private readonly AudioStreamPlayer _player;
        private AudioStreamGeneratorPlayback? _playback;
        private int _rate;

        public PcmChannel(Node parent)
        {
            _player = new AudioStreamPlayer { Bus = "SFX" };
            parent.AddChild(_player);
        }

        public bool Push(int rate, ReadOnlySpan<Vector2> frames)
        {
            if (_playback is null || _rate != rate || !_player.Playing)
            {
                _playback?.Dispose();
                _player.Stream = new AudioStreamGenerator
                {
                    MixRateMode = AudioStreamGenerator.AudioStreamGeneratorMixRate.Custom,
                    MixRate = rate,
                    // At least half a second, and always room for one push of the largest size.
                    BufferLength = Math.Max(0.5f, (MaxPcmFrames + 1024f) / rate),
                };
                _player.Play();
                _playback = _player.GetStreamPlayback() as AudioStreamGeneratorPlayback;
                _rate = rate;
            }
            // All or nothing: half a buffer would click, and the guest could not tell which half.
            return _playback is not null && _playback.CanPushBuffer(frames.Length) && _playback.PushBuffer(frames);
        }

        public void Stop()
        {
            _player.Stop();
            _playback?.Dispose();
            _playback = null;
            _player.QueueFree();
        }
    }

    private const int MaxPcmFrames = 16384;
    private readonly PcmChannel?[] _pcm = new PcmChannel?[ModAbi.PcmChannels];
    private Vector2[]? _pcmFrames;

    // Unlike everything else a mod asks for, this happens inside its call: the answer says whether there was
    // room. It is a copy into a ring buffer the audio thread reads from.
    bool IModHost.PushAudioPcm(int channel, int sampleRate, ReadOnlySpan<byte> pcm16)
    {
        int count = pcm16.Length / 2;
        if (!SoundAllowed || !IsInsideTree() || (uint)channel >= (uint)_pcm.Length || count is 0 or > MaxPcmFrames) return false;
        Vector2[] frames = _pcmFrames ??= new Vector2[MaxPcmFrames];
        for (int i = 0; i < count; i++)
        {
            float sample = (short)(pcm16[i * 2] | pcm16[i * 2 + 1] << 8) / 32768f;
            frames[i] = new Vector2(sample, sample);
        }
        return (_pcm[channel] ??= new PcmChannel(this)).Push(sampleRate, frames.AsSpan(0, count));
    }

    // ---- the mod's own files -------------------------------------------------------------------------

    /// <summary>
    /// Returns a file from the running mod's own packs, or null when they do not hold it. The path has been
    /// checked to be a plain relative one. Until the pack mounting sets this, mods find no files.
    /// </summary>
    public Func<string, byte[]?>? ModDataReader { get; set; }

    /// <summary>Returns the paths in the running mod's own packs that start with the given prefix (which may be empty), or null on error.</summary>
    public Func<string, IEnumerable<string>?>? ModDataLister { get; set; }

    // A guest usually asks twice, first for the length and then for the bytes. Kept for one frame only.
    private string? _lastReadPath;
    private byte[]? _lastRead;

    int IModHost.ReadModData(string path, Span<byte> destination)
    {
        if (ModDataReader is null || !IsSafeAssetPath(path)) return -1;
        if (path != _lastReadPath)
        {
            _lastRead = ModDataReader(path);
            _lastReadPath = path;
        }
        if (_lastRead is not { } bytes) return -1;
        bytes.AsSpan(0, Math.Min(bytes.Length, destination.Length)).CopyTo(destination);
        return bytes.Length;
    }

    int IModHost.ListModData(string prefix, Span<byte> destination)
    {
        if (ModDataLister is null || (prefix.Length > 0 && !IsSafeAssetPath(prefix))) return -1;
        if (ModDataLister(prefix) is not { } paths) return -1;

        int total = 0;
        foreach (string path in paths)
        {
            // A name a mod could not ask for anyway; one with a line break in it would also break the list.
            if (!IsSafeAssetPath(path)) continue;
            if (total > 0)
            {
                if (total < destination.Length) destination[total] = (byte)'\n';
                total++;
            }
            // Safe paths are plain ASCII: one byte per character.
            if (total < destination.Length)
            {
                int fits = Math.Min(path.Length, destination.Length - total);
                Encoding.ASCII.GetBytes(path.AsSpan(0, fits), destination[total..]);
            }
            total += path.Length;
        }
        return total;
    }
}

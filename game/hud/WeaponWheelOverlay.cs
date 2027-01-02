using System;
using Godot;
using VortexArena.Common.Input;
using VortexArena.Game.Client;
using VortexArena.Game.Console;
using VortexArena.Game.Menu;

namespace VortexArena.Game.Hud;

/// <summary>
/// Live in-match radial weapon wheel overlay (bound to <c>+weapon_wheel</c> / <c>E</c> in Vortex Default).
/// Keeps the FPS mouse captured while open — accumulating mouse deltas into a bounded virtual pointer so fast
/// flicks feel instant and movement (WASD / Jump / Crouch / Hook) stays 100% responsive underneath.
/// Supports Hold, Toggle, and Smart (tap-to-toggle / hold-to-flick) modes plus multi-layer switching.
/// </summary>
public partial class WeaponWheelOverlay : Control
{
    private const float OpenAnimSpeed = 13.5f;   // ~75ms snappy open
    private const float CloseAnimSpeed = 16.0f;  // ~60ms crisp close
    private const float HoverAnimSpeed = 20.0f;
    private const float SmartTapThreshold = 0.22f;
    private const ulong HoverSoundGapMsec = 70;

    /// <summary>Resolves ownership, equipped state, and live ammo for a wheel slot.</summary>
    public Func<WheelSlot, WheelSlotState>? ResolveSlotState { get; set; }

    /// <summary>Executes the chosen weapon command (<c>weapon_&lt;netname&gt;</c>, <c>weapon_last</c>, <c>weapon_best</c>).</summary>
    public Action<string>? SelectCommand { get; set; }

    /// <summary>True while the wheel is open and intercepting mouse-look / fire / wheel scroll.</summary>
    public bool IsOpen => _isOpen;

    private bool _isOpen;
    private bool _keyHeld;
    private bool _latchedOpen;      // stays open after a Hold-mode layer switch or Smart quick tap
    private bool _movedPastDeadzone;
    private float _openElapsed;
    private float _openAnim;
    private int _activeLayer;
    private int _hoveredSlot = -1;
    private Vector2 _pointerOffset;
    private readonly float[] _slotHover = new float[WeaponWheelConfig.MaxSlots];

    // Swallow the matching mouse button release after clicking a slice or right-clicking to cancel, so
    // releasing MOUSE1/MOUSE2 never leaks into BindTable / weapon fire.
    private bool _swallowLeftRelease;
    private bool _swallowRightRelease;

    // Cached config (re-parsed only when cl_weaponwheel_layout or cl_weaponwheel_preset changes).
    private WeaponWheelConfig _config = WeaponWheelConfig.CreateCore10();
    private string _cachedLayout = "\0";
    private string _cachedPreset = "\0";
    private AudioStreamPlayer? _soundPlayer;
    private ulong _lastHoverSoundMsec;

    public override void _Ready()
    {
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        Visible = false;
        SetProcess(false);
    }

    public override void _Process(double delta)
    {
        using var _prof = FrameProfiler.Scope("weaponwheel");
        float dt = MathF.Min((float)delta, 0.05f);

        if (_isOpen)
        {
            _openElapsed += dt;
            _openAnim = Mathf.Min(1f, _openAnim + dt * OpenAnimSpeed);

            // Gamepad right-stick aiming: pointing the look stick directly selects the slice in that direction.
            Vector2 padStick = PadInput.RawLookStick();
            if (padStick.LengthSquared() > 0.04f)
            {
                ComputeRadii(out float outerR, out _);
                _pointerOffset = padStick * (outerR * 0.82f);
                UpdateHoverFromPointer();
            }
        }
        else
        {
            _openAnim = Mathf.Max(0f, _openAnim - dt * CloseAnimSpeed);
            if (_openAnim <= 0.001f)
            {
                _openAnim = 0f;
                Visible = false;
                SetProcess(false);
                return;
            }
        }

        // Smooth per-slice hover spring animation.
        for (int i = 0; i < _slotHover.Length; i++)
        {
            float target = (_isOpen && i == _hoveredSlot) ? 1f : 0f;
            float rate = 1f - MathF.Exp(-HoverAnimSpeed * dt);
            _slotHover[i] = Mathf.Lerp(_slotHover[i], target, rate);
            if (MathF.Abs(_slotHover[i] - target) < 0.003f)
                _slotHover[i] = target;
        }

        QueueRedraw();
    }

    /// <summary>Called when the <c>+weapon_wheel</c> bind is pressed.</summary>
    public void OnBindPressed()
    {
        RefreshConfig();
        WeaponWheelMode mode = CurrentMode();

        if (_isOpen)
        {
            // Toggle mode (or latched-open after Smart tap / layer switch): pressing Q again commits hovered slice or closes.
            if (mode == WeaponWheelMode.Toggle || _latchedOpen)
                ActivateHovered(fromKeyRelease: false);
            return;
        }

        OpenFresh();
        _keyHeld = true;
        _latchedOpen = mode == WeaponWheelMode.Toggle;
    }

    /// <summary>Called when the <c>-weapon_wheel</c> bind is released.</summary>
    public void OnBindReleased()
    {
        _keyHeld = false;
        if (!_isOpen)
            return;

        WeaponWheelMode mode = CurrentMode();
        if (mode == WeaponWheelMode.Toggle || _latchedOpen)
            return;

        if (mode == WeaponWheelMode.Smart && !_movedPastDeadzone && _openElapsed < SmartTapThreshold)
        {
            // Quick tap without flicking: stay open in toggle mode until the player clicks or presses Q again.
            _latchedOpen = true;
            QueueRedraw();
            return;
        }

        // Hold mode (or Smart mode after holding/flicking): commit hovered option on release.
        ActivateHovered(fromKeyRelease: true);
    }

    /// <summary>Immediately cancel and close the wheel without changing weapons (Escape, death, pause, console).</summary>
    public void Cancel()
    {
        if (!_isOpen && !Visible)
            return;
        _isOpen = false;
        _keyHeld = false;
        _latchedOpen = false;
        _hoveredSlot = -1;
        _pointerOffset = Vector2.Zero;
        QueueRedraw();
    }

    /// <summary>
    /// Swallow a lingering mouse button release event immediately after a click-to-select/cancel closed the wheel,
    /// so releasing MOUSE1/MOUSE2 never fires a weapon on the frame after closing.
    /// </summary>
    public bool ConsumeSuppressedRelease(InputEvent @event)
    {
        if (@event is not InputEventMouseButton { Pressed: false } mb)
            return false;
        if (mb.ButtonIndex == MouseButton.Left && _swallowLeftRelease)
        {
            _swallowLeftRelease = false;
            return true;
        }
        if (mb.ButtonIndex == MouseButton.Right && _swallowRightRelease)
        {
            _swallowRightRelease = false;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Intercept mouse motion, fire/cancel clicks, scroll-wheel layer cycling, and 1–4 layer jumps while open.
    /// Returns true if the event was consumed (movement keys return false so WASD/Jump/Crouch keep working).
    /// </summary>
    public bool HandleInput(InputEvent @event)
    {
        if (!_isOpen)
            return false;

        switch (@event)
        {
            case InputEventMouseMotion mm:
            {
                ComputeRadii(out float outerR, out _);
                float sens = Mathf.Clamp(MenuState.Cvars.GetFloat(WeaponWheelCvars.Sensitivity), 0.4f, 2.5f);
                if (sens <= 0f) sens = 1f;
                Vector2 next = _pointerOffset + mm.Relative * sens;
                (float cx, float cy) = WeaponWheelMath.ClampPointer(next.X, next.Y, outerR * 1.15f);
                _pointerOffset = new Vector2(cx, cy);
                UpdateHoverFromPointer();
                QueueRedraw();
                return true;
            }

            case InputEventMouseButton mb:
            {
                if (mb.ButtonIndex == MouseButton.Left)
                {
                    if (mb.Pressed)
                    {
                        _swallowLeftRelease = true;
                        ActivateHovered(fromKeyRelease: false);
                        return true;
                    }
                    if (_swallowLeftRelease)
                    {
                        _swallowLeftRelease = false;
                        return true;
                    }
                    // Left mouse was already held before the wheel opened: let the release reach BindTable.
                    return false;
                }
                if (mb.ButtonIndex == MouseButton.Right)
                {
                    if (mb.Pressed)
                    {
                        _swallowRightRelease = true;
                        Cancel();
                        return true;
                    }
                    if (_swallowRightRelease)
                    {
                        _swallowRightRelease = false;
                        return true;
                    }
                    return false;
                }
                if (mb.Pressed && mb.ButtonIndex == MouseButton.WheelUp && _config.Layers.Count > 1)
                {
                    SwitchLayer((_activeLayer - 1 + _config.Layers.Count) % _config.Layers.Count);
                    return true;
                }
                if (mb.Pressed && mb.ButtonIndex == MouseButton.WheelDown && _config.Layers.Count > 1)
                {
                    SwitchLayer((_activeLayer + 1) % _config.Layers.Count);
                    return true;
                }
                return false;
            }

            case InputEventKey { Pressed: true, Echo: false } k when _config.Layers.Count > 1:
            {
                int target = k.Keycode switch
                {
                    Key.Key1 => 0,
                    Key.Key2 => 1,
                    Key.Key3 => 2,
                    Key.Key4 => 3,
                    _ => -1,
                };
                if (target >= 0 && target < _config.Layers.Count)
                {
                    SwitchLayer(target);
                    return true;
                }
                return false;
            }
        }

        return false;
    }

    public override void _Draw()
    {
        if (_openAnim <= 0.005f || _config.Layers.Count == 0)
            return;

        Vector2 viewport = GetViewportRect().Size;
        if (viewport.X <= 0f || viewport.Y <= 0f)
            return;

        ComputeRadii(out float outerR, out float innerR);
        Vector2 center = viewport * 0.5f;
        float alpha = Mathf.Clamp(MenuState.Cvars.GetFloat(WeaponWheelCvars.Alpha), 0.4f, 1f);
        if (alpha <= 0f) alpha = 0.92f;

        var display = (WeaponWheelDisplay)Math.Clamp((int)MenuState.Cvars.GetFloat(WeaponWheelCvars.Display), 0, 3);
        var unowned = (WeaponWheelUnownedStyle)Math.Clamp((int)MenuState.Cvars.GetFloat(WeaponWheelCvars.Unowned), 0, 2);
        bool showAmmo = MenuState.Cvars.GetFloat(WeaponWheelCvars.AmmoBar) != 0f;

        string hint = _config.Layers.Count > 1
            ? "SCROLL: LAYER  •  RMB: CANCEL"
            : "RMB / ESC: CANCEL";

        var renderParams = new WheelRenderParams
        {
            Center = center,
            OuterRadius = outerR,
            InnerRadius = innerR,
            Config = _config,
            LayerIndex = _activeLayer,
            HoveredSlot = _hoveredSlot,
            SelectedSlot = -1,
            DragSourceSlot = -1,
            PointerOffset = _pointerOffset,
            ShowPointer = _isOpen,
            OpenProgress = _openAnim,
            Alpha = alpha,
            Display = display,
            UnownedStyle = unowned,
            ShowAmmoBar = showAmmo,
            EditorMode = false,
            ResolveState = ResolveSlotState,
            SlotHoverAnims = _slotHover,
            BottomHint = hint,
        };

        WeaponWheelRenderer.Draw(this, in renderParams);
    }

    // ----------------------------------------------------------------------------------------------- internals

    private void OpenFresh()
    {
        bool remember = MenuState.Cvars.GetFloat(WeaponWheelCvars.RememberLayer) != 0f;
        if (!remember || _activeLayer < 0 || _activeLayer >= _config.Layers.Count)
            _activeLayer = 0;

        _isOpen = true;
        _openElapsed = 0f;
        _movedPastDeadzone = false;
        _pointerOffset = Vector2.Zero;
        _hoveredSlot = -1;
        Array.Clear(_slotHover);
        Visible = true;
        SetProcess(true);
        QueueRedraw();
    }

    private void SwitchLayer(int targetIndex)
    {
        if (targetIndex < 0 || targetIndex >= _config.Layers.Count || targetIndex == _activeLayer)
            return;
        _activeLayer = targetIndex;
        _pointerOffset = Vector2.Zero;
        _hoveredSlot = -1;
        Array.Clear(_slotHover);
        if (SoundMode() >= 1)
            PlayWheelSound("menu/select", 0.40f, 1.08f);
        QueueRedraw();
    }

    private void ActivateHovered(bool fromKeyRelease)
    {
        if (_activeLayer < 0 || _activeLayer >= _config.Layers.Count)
        {
            Cancel();
            return;
        }

        WheelLayer layer = _config.Layers[_activeLayer];
        if (_hoveredSlot < 0 || _hoveredSlot >= layer.Slots.Count)
        {
            Cancel();
            return;
        }

        WheelSlot slot = layer.Slots[_hoveredSlot];
        switch (slot.Kind)
        {
            case WheelSlotKind.Layer:
                int target = slot.TargetLayerIndex;
                if (target >= 0 && target < _config.Layers.Count)
                {
                    SwitchLayer(target);
                    // If the player released the Hold key while pointing at a Layer wedge, keep the wheel
                    // latched open on the new layer so they can immediately pick a weapon and click / press Q.
                    if (fromKeyRelease)
                        _latchedOpen = true;
                }
                return;

            case WheelSlotKind.Weapon:
                if (SoundMode() >= 1)
                    PlayWheelSound("menu/execute", 0.42f, 1.0f);
                SelectCommand?.Invoke("weapon_" + slot.Value);
                CloseCommit();
                return;

            case WheelSlotKind.SpecialLast:
                if (SoundMode() >= 1)
                    PlayWheelSound("menu/execute", 0.42f, 1.0f);
                SelectCommand?.Invoke("weapon_last");
                CloseCommit();
                return;

            case WheelSlotKind.SpecialBest:
                if (SoundMode() >= 1)
                    PlayWheelSound("menu/execute", 0.42f, 1.0f);
                SelectCommand?.Invoke("weapon_best");
                CloseCommit();
                return;

            default:
                Cancel();
                return;
        }
    }

    private void CloseCommit()
    {
        _isOpen = false;
        _keyHeld = false;
        _latchedOpen = false;
        _hoveredSlot = -1;
        _pointerOffset = Vector2.Zero;
        QueueRedraw();
    }

    private void UpdateHoverFromPointer()
    {
        if (_activeLayer < 0 || _activeLayer >= _config.Layers.Count)
        {
            _hoveredSlot = -1;
            return;
        }

        ComputeRadii(out float outerR, out _);
        float deadzoneFrac = Mathf.Clamp(MenuState.Cvars.GetFloat(WeaponWheelCvars.Deadzone), 0.12f, 0.45f);
        if (deadzoneFrac <= 0f) deadzoneFrac = 0.24f;
        float deadzonePx = outerR * deadzoneFrac;

        int slotCount = _config.Layers[_activeLayer].Slots.Count;
        int prev = _hoveredSlot;
        int hit = WeaponWheelMath.HitTest(_pointerOffset.X, _pointerOffset.Y, slotCount, deadzonePx);
        if (hit >= 0)
            _movedPastDeadzone = true;
        _hoveredSlot = hit;

        if (hit >= 0 && hit != prev && SoundMode() >= 2)
        {
            ulong now = Time.GetTicksMsec(); // capture-audit: interactive weapon wheel hold debounce; closed under capture
            if (now - _lastHoverSoundMsec >= HoverSoundGapMsec)
            {
                _lastHoverSoundMsec = now;
                PlayWheelSound("menu/focus", 0.28f, 1.15f);
            }
        }
    }

    private void PlayWheelSound(string soundName, float volume, float pitch)
    {
        if (volume <= 0.0001f || MenuState.SharedAssets is not { } assets)
            return;

        if (VortexArena.Game.Audio.DpNative.Active
            && VortexArena.Game.Audio.DpNative.Local(assets.LoadSound, soundName, 0, volume, pitch) >= 0)
            return;

        AudioStream? stream = assets.LoadSound(soundName);
        if (stream is null)
            return;

        if (_soundPlayer is null || !IsInstanceValid(_soundPlayer))
        {
            _soundPlayer = new AudioStreamPlayer
            {
                Name = "WeaponWheelAudio",
                Bus = "SFX",
                ProcessMode = ProcessModeEnum.Always,
                Stream = new AudioStreamPolyphonic { Polyphony = 4 },
            };
            AddChild(_soundPlayer);
        }
        if (!_soundPlayer.Playing)
            _soundPlayer.Play();
        using var playback = _soundPlayer.GetStreamPlayback();
        if (playback is AudioStreamPlaybackPolyphonic pb)
            pb.PlayStream(stream, volumeDb: Mathf.LinearToDb(Mathf.Clamp(volume, 0.01f, 1f)), pitchScale: pitch);
    }

    private static int SoundMode()
    {
        int raw = (int)MenuState.Cvars.GetFloat(WeaponWheelCvars.Sound);
        return Math.Clamp(raw, 0, 2);
    }

    private void ComputeRadii(out float outerR, out float innerR)
    {
        Vector2 viewport = GetViewportRect().Size;
        if (viewport.X <= 0f || viewport.Y <= 0f)
            viewport = Size;
        float minDim = Mathf.Min(viewport.X, viewport.Y);
        if (minDim <= 0f) minDim = 1080f;
        float scale = Mathf.Clamp(MenuState.Cvars.GetFloat(WeaponWheelCvars.Scale), 0.7f, 1.5f);
        if (scale <= 0f) scale = 1f;
        outerR = Mathf.Clamp(minDim * 0.255f * scale, 130f, minDim * 0.44f);
        innerR = outerR * 0.37f;
    }

    private void RefreshConfig()
    {
        string preset = MenuState.Cvars.GetString(WeaponWheelCvars.Preset);
        string layout = MenuState.Cvars.GetString(WeaponWheelCvars.Layout);
        if (string.Equals(preset, _cachedPreset, StringComparison.Ordinal)
            && string.Equals(layout, _cachedLayout, StringComparison.Ordinal))
            return;
        _cachedPreset = preset;
        _cachedLayout = layout;
        _config = WeaponWheelConfig.Load(MenuState.Cvars);
        if (_activeLayer >= _config.Layers.Count)
            _activeLayer = 0;
    }

    private static WeaponWheelMode CurrentMode()
    {
        int raw = (int)MenuState.Cvars.GetFloat(WeaponWheelCvars.Mode);
        return (WeaponWheelMode)Math.Clamp(raw, 0, 2);
    }
}

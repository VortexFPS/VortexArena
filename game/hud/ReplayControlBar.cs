using System;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Game.Menu;
using VortexArena.Game.Menu.Vortex;
using VortexArena.Net.Demo;

namespace VortexArena.Game.Hud;

/// <summary>
/// The controls of a replay (demo-replay-and-spectator.md §9), along the bottom of the screen: a timeline to click or
/// drag, play and speed buttons, and the keys that do the same. It drives the <see cref="DemoPlayback"/> directly.
///
/// <para>The mouse turns the camera, so the pointer is only free after Tab (<see cref="WantsCursor"/>); every control has
/// a key that does not collide with flying around: P, the arrows, [ ], comma, period, R. H hides the bar.</para>
/// </summary>
public partial class ReplayControlBar : Control
{
    public DemoPlayback? Playback { get; set; }
    /// <summary>The recorded player the camera follows, or 0.</summary>
    public Func<int>? Following { get; set; }
    /// <summary>The player asked for the mouse pointer.</summary>
    public bool WantsCursor { get; private set; }

    private static readonly float[] SpeedLadder = { 0.25f, 0.5f, 1f, 2f, 4f };
    private const float SeekStep = 5f, FrameStep = 1f / 72f;
    private static readonly (string Key, string Text)[] Keys =
        { ("P", "Pause"), ("Left", "Back 5 s"), ("Right", "Forward 5 s"), ("[", "Slower"), ("]", "Faster"), ("F", "Follow a player"), ("Tab", "Mouse pointer"), ("H", "Hide") };

    private int _rung = 2;
    private bool _dragging, _hidden;
    private Vector2 _window;
    private VxItem _line = null!;
    private VxButton _play = null!;
    private Label _time = null!, _speed = null!, _who = null!;

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;       // the timeline works under the pause menu too
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        Build();
    }

    private void Build()
    {
        foreach (Node n in GetChildren()) { RemoveChild(n); n.QueueFree(); }
        _window = GetViewportRect().Size;
        Vx.Fit(_window);
        Theme = Vx.Theme;
        float w = Mathf.Min(1240f, _window.X / Vx.S - 96f);
        var panel = new VxPanel(gap: 12f, fill: Vx.Solid, pad: 24f) { AnchorLeft = 0.5f, AnchorRight = 0.5f, AnchorTop = 1f, AnchorBottom = 1f, GrowVertical = GrowDirection.Begin };
        panel.OffsetLeft = -Vx.F(w * 0.5f);
        panel.OffsetRight = Vx.F(w * 0.5f);
        panel.OffsetTop = panel.OffsetBottom = -Vx.F(28);
        AddChild(panel);

        _line = new VxItem(0f, 26f, PaintLine) { FocusMode = FocusModeEnum.None, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _line.GuiInput += OnLine;
        _time = Vx.Data("", Vx.Face.Semi, 20f);
        _time.CustomMinimumSize = new Vector2(Vx.F(130), 0f);
        _speed = Vx.Data("", Vx.Face.Semi, 20f);
        _speed.HorizontalAlignment = HorizontalAlignment.Center;
        _speed.CustomMinimumSize = new Vector2(Vx.F(64), 0f);
        _who = Vx.Data("", Vx.Face.Semi, 20f, Vx.Muted);
        VxButton Small(string text, Action act, float width = 0f, bool words = true) => new(text, VxButton.Kind.Plain, 3, act, width, words) { FocusMode = FocusModeEnum.None };
        _play = Small("Pause", TogglePause, 110f);
        panel.Body.AddChild(Vx.Row(16f, _time, _line));
        panel.Body.AddChild(Vx.Row(8f, _play, Small("Rewind", Rewind, 110f), Vx.Gap(12f), Small("-", Slower, 40f, false), _speed, Small("+", Faster, 40f, false), Vx.Gap(12f), _who));
        var hints = new VxItem(0f, 30f, x =>
        {
            float at = 0f, cy = x.Size.Y * 0.5f;
            foreach ((string key, string text) in Keys)
            {
                at += VxPaint.KeyCap(x, at, cy, key, 17f) + Vx.F(7);
                at += Vx.Text(x, at, cy, Localization.Tr(text), Vx.Face.Semi, 18f, Vx.Muted) + Vx.F(20);
            }
        }) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore };
        panel.Body.AddChild(hints);
        Visible = Playback is not null && !_hidden;
    }

    private float Share => Playback is null || Playback.DurationSeconds <= 0f ? 0f : Mathf.Clamp(Playback.PlayheadSeconds / Playback.DurationSeconds, 0f, 1f);

    private void PaintLine(VxItem x)
    {
        float cy = Mathf.Round(x.Size.Y * 0.5f), h = Vx.F(x.Hot || _dragging ? 8 : 5), at = Mathf.Round(x.Size.X * Share);
        x.DrawRect(new Rect2(0f, cy - h * 0.5f, x.Size.X, h), Vx.Light(0.22f));
        x.DrawRect(new Rect2(0f, cy - h * 0.5f, at, h), Vx.Blue);
        x.DrawRect(new Rect2(at - Vx.F(3), cy - Vx.F(10), Vx.F(6), Vx.F(20)), Vx.Frost);
    }

    private void OnLine(InputEvent e)
    {
        if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left } b) { _dragging = b.Pressed; if (b.Pressed) SeekTo(b.Position.X); }
        else if (e is InputEventMouseMotion m && _dragging) SeekTo(m.Position.X);
    }

    private void SeekTo(float x) => Playback?.Seek(Mathf.Clamp(x / Mathf.Max(1f, _line.Size.X), 0f, 1f) * Playback.DurationSeconds);

    public override void _Process(double delta)
    {
        if (Playback is null) return;
        using var _ = Prof.Sample("replaybar");
        if (_hidden) return;
        if (GetViewportRect().Size != _window) Build();
        _time.Text = $"{Clock(Playback.PlayheadSeconds)} / {Clock(Playback.DurationSeconds)}";
        _speed.Text = Playback.Speed < 0f ? Localization.Tr("Back") : $"{Playback.Speed:0.##}×";
        _play.Caption = Localization.Tr(Playback.Paused ? "Play" : "Pause");
        int id = Following?.Invoke() ?? 0;
        _who.Text = id == 0 ? Localization.Tr("Free camera") : $"{Localization.Tr("Following")} {NameOf(id)}";
        _line.QueueRedraw();
    }

    private string NameOf(int id)
    {
        foreach (DemoRosterEntry r in Playback!.Header.Roster)
            if (DemoPlayback.RemapId(r.NetId) == id) return MenuColorCodes.Strip(r.Name);
        return "";
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (Playback is null || @event is not InputEventKey { Pressed: true } k || Console.ConsoleState.IsOpen) return;
        if (k.Echo && k.Keycode is not (Key.Left or Key.Right or Key.Comma or Key.Period)) return;
        switch (k.Keycode)
        {
            case Key.P: TogglePause(); break;
            case Key.Left: Seek(-SeekStep); break;
            case Key.Right: Seek(SeekStep); break;
            case Key.Bracketleft: Slower(); break;
            case Key.Bracketright: Faster(); break;
            case Key.R: Rewind(); break;
            case Key.Comma: StepFrame(-FrameStep); break;
            case Key.Period: StepFrame(FrameStep); break;
            case Key.Tab: WantsCursor = !WantsCursor; break;
            case Key.H: _hidden = !_hidden; Visible = !_hidden; if (_hidden) WantsCursor = false; break;
            default: return;
        }
        GetViewport().SetInputAsHandled();
    }

    private void TogglePause()
    {
        if (Playback is null) return;
        Playback.Paused = !Playback.Paused;
        if (!Playback.Paused && Playback.Speed < 0f) Playback.Speed = SpeedLadder[_rung];   // on from a rewind means forward
    }

    private void Slower() => Rung(-1);
    private void Faster() => Rung(1);

    private void Rung(int by)
    {
        if (Playback is null) return;
        _rung = Math.Clamp(_rung + by, 0, SpeedLadder.Length - 1);
        Playback.Speed = SpeedLadder[_rung];
    }

    private void Rewind()
    {
        if (Playback is null) return;
        Playback.Speed = -1f;
        Playback.Paused = false;
    }

    private void Seek(float by) => Playback?.Seek(Playback.PlayheadSeconds + by);

    private void StepFrame(float by)
    {
        if (Playback is null) return;
        Playback.Paused = true;
        Seek(by);
    }

    private static string Clock(float seconds)
    {
        int t = Math.Max(0, (int)seconds);
        return $"{t / 60}:{t % 60:00}";
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Game.Menu;
using VortexArena.Game.Menu.Vortex;

namespace VortexArena.Game;

/// <summary>
/// What is on screen while a match loads: the menu scene behind a centered band with the map preview
/// that says where you are going (map, mode, server), how far along it is, what wins the mode, and a tip.
///
/// <para>Created by <see cref="Shell"/> before a match enters the tree, and passed to
/// <see cref="Net.NetGame"/> (or <see cref="GameDemo"/>) which updates progress during its load
/// sequence and dismisses it when the player spawns.</para>
/// </summary>
public sealed partial class LoadingScreen : Control
{
    private const int Blocks = 40;

    private Control _band = null!;
    private string _map = "", _gametype = "", _server = "";
    private int _shownBlocks = -1, _shownPercent = -1;
    private string _shownStatus = "";
    private readonly string _tip = Tips[(int)(GD.Randi() % (uint)Tips.Length)]; // capture-audit: loading curtain tip; dismissed before capture frames begin

    private float _progress;
    private string _status = "Loading";

    // Stage animation state — see BeginStage. When _animating is true, _Process advances _progress
    // asymptotically from _stageStartProgress toward _stageTargetProgress over _stageExpectedSeconds:
    // ~80% of the way to the target at the expected time, then slowing further (never quite reaching).
    // UpdateProgress disables animation and snaps to its value (used for the final dismiss).
    private bool _animating;
    private ulong _stageStartMsec;
    private float _stageStartProgress;
    private float _stageTargetProgress;
    private float _stageExpectedSeconds = 1f;
    // ln(1 / (1 - 0.8)) — picks tau so that elapsed=expected → fraction=0.80 of the way to target.
    private const double DefaultStageK = 1.6094379124341003;
    // Cap fraction so we never quite touch the target — gives the visual "slow down, almost there" pause
    // until the next stage explicitly takes over. Roughly 96% of the allotted range.
    private const float StageMaxFraction = 0.96f;

    /// <summary>What wins each mode, in a sentence.</summary>
    private static readonly Dictionary<string, string> Goals = new(StringComparer.Ordinal)
    {
        ["dm"] = "Everyone against everyone. The most frags wins.",
        ["duel"] = "One against one. Control the armor and the health, and the frags follow.",
        ["tdm"] = "Your team against theirs. The team with the most frags wins.",
        ["ctf"] = "Take the enemy flag to your own base. Your flag has to be at home for the capture to count.",
        ["ca"] = "Rounds without pickups: everyone starts with all weapons and nobody comes back until the next round.",
        ["ft"] = "A fragged player freezes. Stand next to a frozen teammate to thaw them, and freeze the whole enemy team to win the round.",
        ["kh"] = "Every team starts with a key. Bring all the keys together on your team to score.",
        ["ka"] = "Hold the ball: frags only count for the player who has it.",
        ["tka"] = "Hold the ball: frags only count for the team that has it.",
        ["lms"] = "Everyone has a number of lives. The last one with any left wins.",
        ["dom"] = "Hold the control points. They score for your team as long as they are yours.",
        ["ons"] = "Capture the control points that lead to the enemy generator, then destroy it.",
        ["as"] = "One team attacks a line of objectives against the clock, the other defends. Then they change sides.",
        ["nb"] = "Shoot the ball into the other team's goal.",
        ["rc"] = "The fastest around the track wins.",
        ["cts"] = "Alone against the clock, from start to finish as fast as you can.",
        ["inv"] = "Work together and survive the waves of monsters.",
        ["surv"] = "Hunters hide among the survivors. Find out who they are before nobody is left.",
        ["mayhem"] = "Damage and frags both score. Everyone starts with all weapons.",
        ["tmayhem"] = "Damage and frags both score for your team. Everyone starts with all weapons.",
    };

    /// <summary>One of these a load. <c>{command}</c> becomes the key it is on; a tip whose command has none is told without it.</summary>
    private static readonly string[] Tips =
    {
        "Hold {+jump} before you land and you jump again at once, without losing speed.",
        "Fire the Blaster at the ground while you jump to get much higher.",
        "Turn in the air while you hold a strafe key and you gain speed with every jump.",
        "Mega Health and Mega Armor come back on a fixed time. Whoever is there when they do leads the fight.",
        "The Vortex does its damage in one shot. Take your time to aim it.",
        "The Devastator's rocket follows your aim while you hold the fire button.",
        "The Mortar bounces: use it around corners and down stairs.",
        "Health above 100 drains away slowly. Do not wait to use it.",
        "Listen. Jumps, pickups and steps tell you where somebody is.",
        "A crouched player makes no steps. {+crouch} is for when you want to be quiet.",
        "Hold {+showscores} to see how the match stands.",
        "Press {messagemode} to write to everyone, {messagemode2} to write to your team.",
        "Every key can be changed under Settings, Keys.",
    };

    private static string FillTip(string tip)
    {
        string s = Localization.Tr(tip);
        for (int at; (at = s.IndexOf('{')) >= 0;)
        {
            int end = s.IndexOf('}', at);
            if (end < 0) break;
            string command = s[(at + 1)..end];
            string key = QcKeyBinder.KeysFor(command) is { Count: > 0 } keys ? keys[0] : "";
            s = s[..at] + (key.Length == 0 ? Localization.Tr("the key for it") : key.Length == 1 ? key.ToUpperInvariant() : char.ToUpperInvariant(key[0]) + key[1..].ToLowerInvariant()) + s[(end + 1)..];
        }
        return s;
    }

    /// <summary>Called once, when the player asks to stop loading. Null when nobody may (an unattended run):
    /// the button is then not shown and Escape is left alone.</summary>
    public Action? CancelRequested { get; set; }

    /// <summary>What the button says; it depends on what would be stopped.</summary>
    public string CancelLabel { get; set; } = "Cancel";

    private bool _escapeDown, _cancelled;

    /// <summary>Stop loading and go back to the menu. Only the first call counts.</summary>
    public void Cancel()
    {
        if (_cancelled || CancelRequested is null) return;
        _cancelled = true;
        UpdateProgress(_progress, "Cancelling");
        CancelRequested();
    }

    /// <summary>
    /// Escape and the gamepad's B stop loading. Both halves of Escape are taken here and the release acts, as in the
    /// shell: a press alone would leave its release to whatever is on screen next. A release without its press counts
    /// only while the mouse is captured, when the system keeps the press to itself; otherwise it belongs to a press
    /// made before this screen came up.
    /// </summary>
    public override void _Input(InputEvent e)
    {
        if (CancelRequested is null || !IsVisibleInTree()
            || VortexArena.Game.Console.ConsoleState.IsOpen || Hud.ChatPrompt.IsOpen) return;
        if (e is InputEventJoypadButton { Pressed: true, ButtonIndex: JoyButton.B })
        {
            GetViewport().SetInputAsHandled();
            Cancel();
        }
        else if (e is InputEventKey { Keycode: Key.Escape } esc)
        {
            GetViewport().SetInputAsHandled();
            if (esc.Pressed) { _escapeDown = true; return; }
            bool ours = _escapeDown || Input.MouseMode == Input.MouseModeEnum.Captured;
            _escapeDown = false;
            if (ours) Cancel();
        }
    }

    private Control? CancelRow()
    {
        if (CancelRequested is null) return null;
        // Neither takes the focus: a stray Enter or Space while waiting must not throw the match away.
        var button = new VxButton(CancelLabel, VxButton.Kind.Plain, 1, Cancel, w: 240f) { FocusMode = FocusModeEnum.None };
        string esc = Localization.Tr("Esc");
        var key = new VxItem(Vx.Width(esc, Vx.Face.Semi, 19f) / Vx.S + 14f, 54f, x => VxPaint.KeyCap(x, 0f, x.Size.Y * 0.5f, esc))
            { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore };
        return Vx.Pad(Vx.Row(16f, Vx.Spring(), key, button), 0f, 22f, 0f, 0f);
    }

    public override void _Ready()
    {
        // The parent is a CanvasLayer without a size: only the variant that also sets the offsets fills the window.
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        Resized += Build;
        Build();
    }

    /// <summary>Where the player is going. Any part may be empty and told later, once the server says so.</summary>
    public void Describe(string map, string gametype, string server)
    {
        if ((map, gametype, server) == (_map, _gametype, _server)) return;
        (_map, _gametype, _server) = (map, gametype, server);
        if (IsInsideTree()) Build();
    }

    /// <summary>The server has said which map and mode it is; its name stays as the menu knew it, unless it had none.</summary>
    public void Found(string map, string gametype, string server) => Describe(map, gametype, _server.Length > 0 && !_server.Contains(':') ? _server : server);

    private void Build()
    {
        foreach (Node n in GetChildren()) { RemoveChild(n); n.QueueFree(); }
        Vector2 window = GetViewportRect().Size;
        Vx.Fit(window);
        Theme = Vx.Theme;

        AddChild(new ColorRect { Color = Vx.Ink, MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f));
        Texture2D? map = Vx.MapPicture(_map);
        AddChild(new TextureRect
        {
            Texture = MenuSkin.Image("menu/stage/pickup"), StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, MouseFilter = MouseFilterEnum.Ignore, Modulate = new Color(0.67f, 0.67f, 0.72f),
        }.At(0f, 0f, 0f, 0f));

        float wide = window.X / Vx.S, inner = Mathf.Min(1600f, wide - 128f), side = (wide - inner) * 0.5f;
        var logo = Vx.Row(12f, Mark("emblem", 40f), Mark("wordmark", 34f));
        var top = new ColorRect { Color = Vx.A(Vx.Ink, 0.96f) }.At(0f, 0f, 0f, null, h: VortexMenu.TopBar);
        top.AddChild(logo.At(48f, 0f, null, 0f));
        AddChild(top);

        string title = VxServers.MapTitle(_map), mode = VxServers.ModeName(_gametype), below = string.Join(", ", new[] { title.Length > 0 ? mode : "", _server }.Where(x => x.Length > 0));
        if (title.Length == 0) title = mode.Length > 0 ? mode : Localization.Tr("Loading");
        Texture2D? icon = _gametype.Length > 0 ? Vx.ModeIcon(_gametype) : null;

        const float head = 206f;
        _band = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(head)), MouseFilter = MouseFilterEnum.Ignore };
        _band.Draw += () =>
        {
            float x = 0f, end = _band.Size.X, cy = Vx.F(90);
            if (icon is not null)
            {
                float size = Vx.F(78);
                _band.DrawTextureRect(icon, new Rect2(0f, Mathf.Round(cy - size * 0.5f), size, size), false, Vx.Frost);
                x = size + Vx.F(26);
            }
            float right = Vx.F(480);
            Vx.Text(_band, x, below.Length > 0 ? cy - Vx.F(19) : cy, title, Vx.Face.Display, 50f, Vx.Frost, end - x - right);
            Vx.Text(_band, x, cy + Vx.F(32), below, Vx.Face.Semi, 23f, Vx.ChipText, end - x - right);
            Vx.Text(_band, end - right, cy - Vx.F(19), $"{_shownPercent}%", Vx.Face.Display, 60f, Vx.Frost, right, 1);
            Vx.Text(_band, end - right, cy + Vx.F(36), _shownStatus, Vx.Face.Semi, 23f, Vx.ChipText, right, 1);
            float gap = Vx.L(4), w = (end + gap) / Blocks, y = Vx.F(162), h = Vx.F(12);
            for (int i = 0; i < Blocks; i++)
            {
                float a = Mathf.Round(i * w), b = Mathf.Round((i + 1) * w - gap);
                _band.DrawRect(new Rect2(a, y, b - a, h), i < _shownBlocks ? Vx.Cyan : Vx.Light(0.16f));
            }
        };

        string goal = Goals.GetValueOrDefault(_gametype == "freezetag" ? "ft" : _gametype, "");
        Control words = Vx.Row(64f, goal.Length > 0 ? Words("How to win", Localization.Tr(goal)) : null, Words("Tip", FillTip(_tip)), goal.Length > 0 ? null : Vx.Spring());
        Control? cancel = CancelRow();
        VBoxContainer col = Vx.Col(0f, _band, words, cancel);
        MarginContainer pad = Vx.Pad(col, side, 0f, side, cancel is null ? 52f : 34f);

        var back = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
        back.AddThemeStyleboxOverride("panel", new StyleBoxEmpty());
        back.Draw += () =>
        {
            var area = new Rect2(Vector2.Zero, back.Size);
            back.DrawRect(area, Vx.A(Vx.Ink, 0.97f));
            if (map is not null)
            {
                var preview = new Rect2(area.Size.X * 0.49f, 0f, area.Size.X * 0.51f, area.Size.Y);
                VxPaint.Cover(back, map, preview);
                Vx.GradientFill(back, preview, Vx.Ink, Vx.A(Vx.Ink, 0.45f));
                Vx.GradientFill(back, preview, Vx.A(Vx.Ink, 0.02f), Vx.A(Vx.Ink, 0.94f), vertical: true);
            }
            back.DrawRect(new Rect2(0f, 0f, area.Size.X, Vx.L(4)), Vx.Blue);
            back.DrawRect(new Rect2(0f, area.Size.Y - 1f, area.Size.X, 1f), Vx.Line);
        };
        back.AddChild(pad);
        AddChild(Vx.Col(0f, Vx.Spring(), back, Vx.Spring()).At(0f, 0f, 0f, 0f));
        _shownBlocks = _shownPercent = -1;
        ApplyProgress();
    }

    private static Control Mark(string name, float h) => new TextureRect
    {
        Texture = Vx.Svg(name, h), StretchMode = TextureRect.StretchModeEnum.KeepCentered, MouseFilter = MouseFilterEnum.Ignore, SizeFlagsVertical = SizeFlags.ShrinkCenter,
    };

    private static Control Words(string label, string text)
    {
        Label body = Vx.Data(text, Vx.Face.Body, 21f, Vx.ChipText, wrap: true);
        body.VerticalAlignment = VerticalAlignment.Top;
        body.CustomMinimumSize = new Vector2(0f, Vx.F(62));       // two lines, so nothing moves when a text is short
        VBoxContainer c = Vx.Col(6f, Vx.T(label, Vx.Face.Display, 22f, Vx.Cyan), body);
        c.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        return c;
    }

    /// <summary>Update the progress bar and status text. <paramref name="fraction"/> is 0..1.
    /// Cancels any active stage animation — the bar snaps to <paramref name="fraction"/>. Use this for the
    /// final dismiss or any time the caller wants exact control. Prefer <see cref="BeginStage"/> for the
    /// load sequence so the bar advances smoothly even when the main thread is briefly busy between steps.</summary>
    public void UpdateProgress(float fraction, string status)
    {
        _progress = Mathf.Clamp(fraction, 0f, 1f);
        _status = status ?? "";
        _animating = false;
        SetProcess(false);
        if (IsInsideTree())
            ApplyProgress();
    }

    /// <summary>
    /// Begin a new loading stage. The bar smoothly animates from its current position toward
    /// <paramref name="targetProgress"/> over <paramref name="expectedSeconds"/>, then slows asymptotically
    /// (the bar reaches ~80% of the allotted range at the expected time, ~96% by the time the next stage
    /// begins, never quite touching the target). Each subsequent <see cref="BeginStage"/> jumps the start
    /// position to wherever the bar is now and aims at the new target — so a stage that finishes early just
    /// hands a partial range to the next one cleanly, with no visual snap-back.
    /// </summary>
    /// <param name="status">User-facing status line ("Loading the map", "Loading weapons").</param>
    /// <param name="targetProgress">0..1 — where this stage WANTS to end up (the next stage will start here).</param>
    /// <param name="expectedSeconds">Best-guess duration. Tunes the curve so the bar paces itself; if the stage
    /// runs long, the bar slows but keeps creeping forward (never stalls — that's the asymptote).</param>
    public void BeginStage(string status, float targetProgress, float expectedSeconds = 2.0f)
    {
        _stageStartProgress = _progress;
        _stageTargetProgress = Mathf.Clamp(targetProgress, 0f, 1f);
        _stageExpectedSeconds = Mathf.Max(0.1f, expectedSeconds);
        _stageStartMsec = Time.GetTicksMsec(); // capture-audit: loading-bar easing; the clip never starts while the loading curtain is up (CaptureReplayReady)
        _status = status ?? "";
        _animating = _stageTargetProgress > _stageStartProgress;
        SetProcess(_animating);
        if (IsInsideTree())
            ApplyProgress();
    }

    public override void _Process(double delta)
    {
        if (!_animating || !IsVisibleInTree())
        {
            if (!_animating) SetProcess(false);
            return;
        }

        double elapsed = (Time.GetTicksMsec() - _stageStartMsec) / 1000.0; // capture-audit: loading-bar easing (never on a captured frame)
        double tau = _stageExpectedSeconds / DefaultStageK;
        float fraction = (float)(1.0 - System.Math.Exp(-elapsed / tau));
        if (fraction > StageMaxFraction) fraction = StageMaxFraction;
        float next = _stageStartProgress + (_stageTargetProgress - _stageStartProgress) * fraction;
        if (next > _progress)
        {
            _progress = next;
            ApplyProgress();
        }
    }

    private void ApplyProgress()
    {
        if (_band is null) return;
        // Redrawn only when something on it reads differently.
        int blocks = Mathf.RoundToInt(_progress * Blocks), percent = Mathf.RoundToInt(_progress * 100f);
        string status = Localization.Tr(_status);
        if (blocks == _shownBlocks && percent == _shownPercent && status == _shownStatus) return;
        (_shownBlocks, _shownPercent, _shownStatus) = (blocks, percent, status);
        _band.QueueRedraw();
    }
}

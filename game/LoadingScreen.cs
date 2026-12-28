using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Loading;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Menu;
using VortexArena.Game.Menu.Vortex;

namespace VortexArena.Game;

/// <summary>
/// What is on screen while a match loads: a picture of the map over the whole window, and on it where you are going (map,
/// mode, server), which step the load is at, what a server is sending, and a tip. <c>cl_loading_style</c> picks one of two
/// looks (<see cref="LoadingStyle"/>); how they are drawn is in LoadingScreen.Draw.cs.
///
/// <para>Created by <see cref="Shell"/> before a match enters the tree, and passed to <see cref="Net.NetGame"/> or
/// <see cref="Legacy.LegacyGame"/>, which update it during their load and dismiss it when the player spawns.</para>
/// </summary>
public sealed partial class LoadingScreen : Control
{
    private string _map = "", _gametype = "", _server = "";

    // Where the load is, and where the bar is drawn: the second glides after the first.
    private float _progress, _shown;
    private string _status = "Loading";
    private readonly LoadingStageTracker _stages = new();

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

    // The download on top of the load. The state is kept while its card closes, so the card does not empty first.
    private LoadingDownloadState? _download;
    private bool _downloadOpen, _downloadChanged;
    private float _drawer;
    private double _downloadDrawnAt;
    private const double DrawerSeconds = 0.28, DownloadRedrawSeconds = 0.05;

    private readonly int _firstTip = (int)(GD.Randi() % (uint)Tips.Length); // capture-audit: loading curtain tip; dismissed before capture frames begin
    private readonly ulong _createdMsec = Time.GetTicksMsec(); // capture-audit: loading curtain clock; dismissed before capture frames begin
    private double Age => (Time.GetTicksMsec() - _createdMsec) / 1000.0; // capture-audit: loading curtain clock; dismissed before capture frames begin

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

    /// <summary>The round trip to the server as the server list measured it, or -1.</summary>
    public int Ping { get; set; } = -1;

    /// <summary>One more fact about the server, already translated: "11 of 16 players".</summary>
    public string ServerNote { get; set; } = "";

    /// <summary>The server has answered. Until then the screen does not claim to be connected.</summary>
    public bool Connected
    {
        get => _connected;
        set { if (_connected == value) return; _connected = value; _board?.QueueRedraw(); }
    }
    private bool _connected;

    public override void _Ready()
    {
        // The parent is a CanvasLayer without a size: only the variant that also sets the offsets fills the window.
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        Resized += Build;
        Build();
    }

    public override void _ExitTree()
    {
        _backdrop?.Dispose();
        _backdrop = null;
        _pictureOf = null;
    }

    /// <summary>Where the player is going. Any part may be empty and told later, once the server says so.</summary>
    public void Describe(string map, string gametype, string server)
    {
        if ((map, gametype, server) == (_map, _gametype, _server)) return;
        (_map, _gametype, _server) = (map, gametype, server);
        if (IsInsideTree()) Build();
    }

    /// <summary>The server has said which map and mode it is; its name stays as the menu knew it, unless it had none.</summary>
    public void Found(string map, string gametype, string server) => Describe(
        map.Length > 0 ? map : _map, gametype.Length > 0 ? gametype : _gametype, _server.Length > 0 && !_server.Contains(':') ? _server : server);

    /// <summary>
    /// Files the game itself does not have, where the picture of the map may be: what a Xonotic session has mounted. Call
    /// it again after a package arrives, since the map's picture usually comes in the package with the map.
    /// </summary>
    public void LookForPictureIn(VirtualFileSystem files)
    {
        _alsoIn = files;
        if (_backdrop is not null) return;
        _pictureOf = null;
        if (IsInsideTree()) Build();
    }

    // ------------------------------------------------------------------------------------------------- progress

    /// <summary>Which steps this load has, before it starts. A load that is not told shows all but the download.</summary>
    public void PlanStages(params LoadingStage[] stages)
    {
        _stages.Restart(stages);
        _board?.QueueRedraw();
    }

    /// <summary>Update the progress bar and status text. <paramref name="fraction"/> is 0..1.
    /// Cancels any active stage animation — the bar goes to <paramref name="fraction"/>. Use this for the
    /// final dismiss or any time the caller wants exact control. Prefer <see cref="BeginStage"/> for the
    /// load sequence so the bar advances smoothly even when the main thread is briefly busy between steps.</summary>
    public void UpdateProgress(float fraction, string status, LoadingStage? stage = null)
    {
        _progress = Mathf.Clamp(fraction, 0f, 1f);
        _status = status ?? "";
        _animating = false;
        if (stage is { } s) _stages.Enter(s);
        if (!IsInsideTree()) _shown = _progress;
        _board?.QueueRedraw();
    }

    /// <summary>
    /// Begin a new loading stage. The bar smoothly animates from its current position toward
    /// <paramref name="targetProgress"/> over <paramref name="expectedSeconds"/>, then slows asymptotically
    /// (the bar reaches ~80% of the allotted range at the expected time, ~96% by the time the next stage
    /// begins, never quite touching the target). Each subsequent <see cref="BeginStage"/> jumps the start
    /// position to wherever the bar is now and aims at the new target — so a stage that finishes early just
    /// hands a partial range to the next one cleanly, with no visual snap-back.
    /// </summary>
    /// <param name="stage">The step this work belongs to. Several pieces of work can share one.</param>
    /// <param name="status">User-facing status line ("Loading the map", "Loading weapons").</param>
    /// <param name="targetProgress">0..1 — where this stage WANTS to end up (the next stage will start here).</param>
    /// <param name="expectedSeconds">Best-guess duration. Tunes the curve so the bar paces itself; if the stage
    /// runs long, the bar slows but keeps creeping forward (never stalls — that's the asymptote).</param>
    public void BeginStage(LoadingStage stage, string status, float targetProgress, float expectedSeconds = 2.0f)
    {
        _stages.Enter(stage);
        _stageStartProgress = _progress;
        _stageTargetProgress = Mathf.Clamp(targetProgress, 0f, 1f);
        _stageExpectedSeconds = Mathf.Max(0.1f, expectedSeconds);
        _stageStartMsec = Time.GetTicksMsec(); // capture-audit: loading-bar easing; the clip never starts while the loading curtain is up (CaptureReplayReady)
        _status = status ?? "";
        _animating = _stageTargetProgress > _stageStartProgress;
        _board?.QueueRedraw();
    }

    /// <summary>
    /// A file is on its way from the server. Call it as often as you like, every frame if that is simplest; the first call
    /// opens the download display and adds its step, and <see cref="ClearDownloadProgress"/> closes it. The bar of the
    /// whole load is not touched. Texts in <paramref name="state"/> must already be safe to show.
    /// </summary>
    public void SetDownloadProgress(LoadingDownloadState state)
    {
        bool opened = _stages.BeginDownload() || !_downloadOpen;
        _downloadOpen = true;
        if (opened) _board?.QueueRedraw();
        else if (state == _download) return;
        _download = state;
        _downloadChanged = true;
    }

    /// <summary>Nothing is being downloaded any more. Does nothing when nothing was.</summary>
    public void ClearDownloadProgress()
    {
        if (!_downloadOpen) return;
        _downloadOpen = false;
        _stages.EndDownload();
        _board?.QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if (_board is null || !IsVisibleInTree()) return;
        using var _prof = Prof.Sample("loadscreen");

        if (_animating)
        {
            double elapsed = (Time.GetTicksMsec() - _stageStartMsec) / 1000.0; // capture-audit: loading-bar easing (never on a captured frame)
            double tau = _stageExpectedSeconds / DefaultStageK;
            float fraction = Mathf.Min((float)(1.0 - System.Math.Exp(-elapsed / tau)), StageMaxFraction);
            _progress = Mathf.Max(_progress, _stageStartProgress + (_stageTargetProgress - _stageStartProgress) * fraction);
        }

        bool redraw = false;
        if (_shown != _progress)
        {
            float before = _shown;
            _shown = Mathf.Lerp(_shown, _progress, 1f - Mathf.Exp(-12f * (float)delta));
            if (Mathf.Abs(_shown - _progress) < 0.0005f) _shown = _progress;
            // Only when the bar or the number reads differently.
            redraw = Mathf.RoundToInt(before * Size.X) != Mathf.RoundToInt(_shown * Size.X);
        }
        float open = _downloadOpen ? 1f : 0f;
        if (_drawer != open)
        {
            _drawer = Mathf.MoveToward(_drawer, open, (float)(delta / DrawerSeconds));
            redraw = true;
        }
        double age = Age;
        if (_downloadChanged && age - _downloadDrawnAt >= DownloadRedrawSeconds)
        {
            _downloadChanged = false;
            _downloadDrawnAt = age;
            redraw = true;
        }
        int tip = LoadingTipClock.IndexAt(_firstTip, age, Tips.Length);
        float tipAlpha = LoadingTipClock.AlphaAt(age);
        if (tip != _tipShown || tipAlpha != _tipAlpha)
        {
            if (tip != _tipShown) _tipText = FillTip(Tips[tip]);
            (_tipShown, _tipAlpha) = (tip, tipAlpha);
            redraw = true;
        }
        if (redraw) _board.QueueRedraw();
    }
}

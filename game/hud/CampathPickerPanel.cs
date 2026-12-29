using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Net.Cinematic;

namespace VortexArena.Game.Hud;

/// <summary>
/// [T75 follow-up] The camera-path panel over a legacy <c>.dem</c> playback (owner decision 2026-12-17: the player
/// picker works in native AND legacy playback). The native replay's <see cref="CinematicEditor"/> hangs off its replay
/// bar (the keyframe strip, the editor key layer); a DarkPlaces playback has neither, so this is the part of that
/// editor that does not need them: the script line, the player picker (Follow / Action shots, a shot's subject, key and
/// shot look-at), Save As / Load, preview and undo. The popups are the native editor's own
/// (<see cref="CinematicEditorPopup"/>), so a pick, a save or a rename is the same campath line in both.
///
/// <para>Wiring only, like the editor: what a row says and what a button runs come from <see cref="CampathPicker"/> and
/// <see cref="CampathFileDialog"/> (Godot-free, tested). It redraws only when <see cref="CampathSession.Revision"/>
/// or the selection changed.</para>
/// </summary>
public partial class CampathPickerPanel : Control, ICampathPanel
{
    public CampathSession Session { get; init; } = null!;
    public Action<string> RunCommand { get; init; } = null!;
    public Func<double> ScreenTime { get; init; } = null!;
    public required Func<IReadOnlyList<CampathPlayer>> Players { get; init; }
    public required Func<CinematicDemoBinding> PlayingDemo { get; init; }
    public required string ScriptsDirectory { get; init; }
    public required Func<int, string> DescribeSubject { get; init; }

    private CinematicEditorPopup _popup = null!;
    private Label _title = null!;
    private Label _selected = null!;
    private Label _note = null!;
    private Button _keyLookAt = null!;
    private Button _shotLookAt = null!;
    private Button _subject = null!;
    private int _shownRevision = -1;
    private (int, int) _shownSelection = (-2, -2);
    private int _shownShot = -2;

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect); // anchors alone keep the 0x0 rect: everything below lands off screen
        MouseFilter = MouseFilterEnum.Ignore;
        var panel = new PanelContainer
        {
            AnchorLeft = 1f, AnchorRight = 1f, AnchorTop = 0f, AnchorBottom = 0f,
            OffsetLeft = -340, OffsetRight = -12, OffsetTop = 80, OffsetBottom = 80,
            MouseFilter = MouseFilterEnum.Stop,
        };
        var bg = new StyleBoxFlat { BgColor = new Color(0f, 0f, 0f, 0.6f), CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6 };
        bg.SetContentMarginAll(8);
        panel.AddThemeStyleboxOverride("panel", bg);
        AddChild(panel);
        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 6);
        panel.AddChild(col);

        _title = new Label { ClipText = true };
        col.AddChild(_title);
        _subject = Btn("Subject…", "Who the shot at the playhead watches (a follow, action or director shot)", () => _popup.Pick(CampathPickTarget.ShotSubject));
        col.AddChild(Row(
            Btn("+ Follow…", "Add a shot following a player from the playhead (chase or first person)", () => _popup.Pick(CampathPickTarget.FollowShot)),
            Btn("+ Action…", "Add an action-camera shot on a player from the playhead", () => _popup.Pick(CampathPickTarget.ActionShot)),
            _subject));
        _keyLookAt = Btn("Key look-at…", "Aim the selected keyframe at a player (again: back to its stored angles)", () => _popup.ToggleLookAt(CampathPickTarget.KeyLookAt));
        _shotLookAt = Btn("Shot look-at…", "Aim every keyframe of the shot at a player (again: back to the stored angles)", () => _popup.ToggleLookAt(CampathPickTarget.ShotLookAt));
        col.AddChild(Row(_keyLookAt, _shotLookAt));
        col.AddChild(Row(
            Btn("+ Key", "Add a keyframe at the camera, at the playhead (campath_key add)", () => RunCommand("campath_key add")),
            Btn("◀ Key", "Select the previous keyframe (campath_select prev)", () => RunCommand("campath_select prev")),
            Btn("Key ▶", "Select the next keyframe (campath_select next)", () => RunCommand("campath_select next"))));
        col.AddChild(Row(
            Btn("Save As…", "Save the script under a name (asks before overwriting another script)", () => _popup.OpenSaveAs()),
            Btn("Load…", "Open a script made for this demo; rename one", () => _popup.OpenLoad()),
            Btn("Save", "Save the script (campath_save)", () => RunCommand("campath_save"))));
        col.AddChild(Row(
            Btn("Undo", "Undo the last camera-path edit (campath_undo)", () => RunCommand("campath_undo")),
            Btn("Redo", "Redo (campath_redo)", () => RunCommand("campath_redo")),
            Btn("Preview", "Play the script through the camera (again: stop) (campath_play toggle)", () => RunCommand("campath_play toggle")),
            Btn("Close", "Close this panel (campath_edit 0)", () => RunCommand("campath_edit 0"))));
        _selected = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        col.AddChild(_selected);
        _note = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = new Color(1f, 0.8f, 0.5f) };
        col.AddChild(_note);

        _popup = new CinematicEditorPopup { Name = "CampathPickerPopup", Editor = this };
        AddChild(_popup);
    }

    /// <summary>A one-line note under the buttons (cleared at the next redraw).</summary>
    public void Hint(string text) => _note.Text = text;

    /// <summary>Force a full redraw next frame.</summary>
    public void Invalidate() => _shownRevision = -1;

    public override void _Process(double delta)
    {
        using var _scope = VortexArena.Game.Client.FrameProfiler.Scope("campath.panel"); // house rule: per-frame node → scoped
        // The shot buttons act on the shot at the playhead: redraw when it changes too.
        int shotAtPlayhead = Session.Script?.ShotIndexAt(ScreenTime()) ?? -1;
        if (Session.Revision == _shownRevision && Session.SelectedKey == _shownSelection && shotAtPlayhead == _shownShot)
            return;
        _shownRevision = Session.Revision;
        _shownSelection = Session.SelectedKey;
        _shownShot = shotAtPlayhead;
        CinematicScript? s = Session.Script;
        _title.Text = s is null ? "Camera path: (none — + Key or + Follow starts one)"
            : $"Camera path: {(s.Name.Length > 0 ? s.Name : "(unnamed)")}{(Session.Dirty ? " *" : "")}  ({s.Shots.Count} shots)";
        (int si, int ki) = Session.SelectedKey;
        _selected.Text = s is not null && si >= 0 && si < s.Shots.Count && ki >= 0 && ki < s.Shots[si].Keys.Count
            ? $"Key {si}.{ki} selected" + (s.Shots[si].Keys[ki].LookAtId != 0 ? $", looks at {DescribeSubject(s.Shots[si].Keys[ki].LookAtId)}" : "")
            : "No keyframe selected (◀ Key / Key ▶)";
        _note.Text = "";
        int keyLook = CampathPicker.SelectedKeyLookAt(s, Session.SelectedKey);
        _keyLookAt.Text = keyLook != 0 ? $"Key looks at {keyLook} ×" : "Key look-at…";
        int target = _popup.TargetShot();
        int shotLook = s is not null && target >= 0 ? CampathPicker.ShotLookAt(s.Shots[target]) : 0;
        _shotLookAt.Text = shotLook > 0 ? $"Shot looks at {shotLook} ×" : shotLook < 0 ? "Shot look-at (mixed) ×" : "Shot look-at…";
        _subject.Text = s is not null && target >= 0 && s.Shots[target].SubjectId > 0 ? $"Subject {s.Shots[target].SubjectId}…" : "Subject…";
    }

    /// <summary>Close the panel and any popup it has open.</summary>
    public void CloseAll()
    {
        _popup?.Close();
        Visible = false;
    }

    private static Button Btn(string text, string tooltip, Action pressed)
    {
        var b = new Button { Text = text, FocusMode = FocusModeEnum.None, ClipText = true, TooltipText = tooltip };
        b.Pressed += pressed;
        return b;
    }

    private static HBoxContainer Row(params Control[] items)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 4);
        foreach (Control c in items)
        {
            c.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            row.AddChild(c);
        }
        return row;
    }
}

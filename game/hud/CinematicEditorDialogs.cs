using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Net.Cinematic;

namespace VortexArena.Game.Hud;

/// <summary>
/// [T75 follow-up] What the camera-path popups need from the panel that opens them: the native replay's full editor
/// (<see cref="CinematicEditor"/>) or the legacy <c>.dem</c> playback's compact one (<see cref="CampathPickerPanel"/>).
/// </summary>
public interface ICampathPanel
{
    CampathSession Session { get; }
    /// <summary>Runs one campath console line (it undoes, prints and binds like one typed).</summary>
    Action<string> RunCommand { get; }
    /// <summary>The playhead the shot targets are taken at.</summary>
    Func<double> ScreenTime { get; }
    Func<IReadOnlyList<CampathPlayer>> Players { get; }
    Func<CinematicDemoBinding> PlayingDemo { get; }
    string ScriptsDirectory { get; }
    /// <summary>A one-line note in the panel (why a button did nothing).</summary>
    void Hint(string text);
}

/// <summary>
/// [T75 follow-up] The camera-path editor's popups (owner decision 2026-12-17 "Camera-path editor UX"): the player
/// picker (Follow / Action shots, a shot's subject, key and shot look-at) and the Save As / Load dialogs. Wiring only,
/// like the panel: what a row says, what a pick or a save runs and when to ask first come from
/// <see cref="CampathPicker"/> and <see cref="CampathFileDialog"/> (Godot-free, tested), and every action is a campath
/// console line run through the editor, so it undoes, prints and binds like one typed.
/// </summary>
public partial class CinematicEditorPopup : PanelContainer
{
    public ICampathPanel Editor { get; init; } = null!;

    private VBoxContainer _body = null!;
    private Label _title = null!;
    private Label _status = null!;

    public override void _Ready()
    {
        AnchorLeft = 1f; AnchorRight = 1f; AnchorTop = 0f; AnchorBottom = 1f;
        OffsetLeft = -700; OffsetRight = -352; OffsetTop = 80; OffsetBottom = -96;
        MouseFilter = MouseFilterEnum.Stop;
        var bg = new StyleBoxFlat { BgColor = new Color(0.05f, 0.05f, 0.08f, 0.85f), CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6 };
        bg.SetContentMarginAll(8);
        AddThemeStyleboxOverride("panel", bg);
        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 6);
        AddChild(col);
        var head = new HBoxContainer();
        _title = new Label { SizeFlagsHorizontal = SizeFlags.ExpandFill, ClipText = true };
        head.AddChild(_title);
        var close = new Button { Text = "×", FocusMode = FocusModeEnum.None, TooltipText = "Close" };
        close.Pressed += Close;
        head.AddChild(close);
        col.AddChild(head);
        _status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = new Color(1f, 0.8f, 0.5f) };
        col.AddChild(_status);
        var scroll = new ScrollContainer { SizeFlagsVertical = SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _body = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        scroll.AddChild(_body);
        col.AddChild(scroll);
        Visible = false;
    }

    public void Close()
    {
        Visible = false;
        Clear();
    }

    private void Clear()
    {
        foreach (Node child in _body.GetChildren())
        {
            _body.RemoveChild(child);
            child.QueueFree();
        }
        _status.Text = "";
    }

    private void Open(string title)
    {
        Clear();
        _title.Text = title;
        Visible = true;
    }

    private static Button Btn(string text, Action pressed, string tooltip = "")
    {
        var b = new Button { Text = text, FocusMode = FocusModeEnum.None, ClipText = true, TooltipText = tooltip };
        b.Pressed += pressed;
        return b;
    }

    // =====================================================================================
    //  Player picker
    // =====================================================================================

    /// <summary>[T75] The shot the picker's shot targets act on (pinned, the selected key's, or at the playhead).</summary>
    public int TargetShot()
        => CampathPicker.TargetShot(Editor.Session.Script, Editor.Session.SelectedShot, Editor.Session.SelectedKey, Editor.ScreenTime());

    /// <summary>[T75] A picker button: check there is something to pick for, then open the picker on it.</summary>
    public void Pick(CampathPickTarget target)
    {
        CampathSession session = Editor.Session;
        int shot = target is CampathPickTarget.ShotSubject or CampathPickTarget.ShotLookAt ? TargetShot() : -1;
        CinematicScript? s = session.Script;
        int current = 0;
        switch (target)
        {
            case CampathPickTarget.ShotSubject:
                if (s is null || shot < 0 || !CampathPicker.TakesSubject(s.Shots[shot]))
                {
                    Editor.Hint("select a follow, action or director shot first");
                    return;
                }
                current = s.Shots[shot].SubjectId;
                break;
            case CampathPickTarget.ShotLookAt:
                if (s is null || shot < 0 || !CampathPicker.HasKeys(s.Shots[shot]))
                {
                    Editor.Hint("select a cinematic or static shot first");
                    return;
                }
                current = Math.Max(0, CampathPicker.ShotLookAt(s.Shots[shot]));
                break;
            case CampathPickTarget.KeyLookAt:
                current = CampathPicker.SelectedKeyLookAt(s, session.SelectedKey);
                break;
        }
        OpenPicker(target, shot, current);
    }

    /// <summary>[T75] The look-at toggles: set → clear it; unset → pick who.</summary>
    public void ToggleLookAt(CampathPickTarget target)
    {
        CampathSession session = Editor.Session;
        if (target == CampathPickTarget.KeyLookAt && CampathPicker.SelectedKeyLookAt(session.Script, session.SelectedKey) == 0
            && (session.SelectedKey.Shot < 0 || session.Script is null))
        {
            Editor.Hint("select a keyframe first (campath_select)");
            return;
        }
        if (CampathPicker.ToggleLookAt(session.Script, target, session.SelectedKey, TargetShot()) is { } clear)
            Editor.RunCommand(clear);
        else
            Pick(target);
    }

    /// <summary>Open the picker for <paramref name="target"/> on shot <paramref name="shot"/> (−1 for the targets
    /// that need none). <paramref name="current"/> is the player set now (marked).</summary>
    public void OpenPicker(CampathPickTarget target, int shot, int current)
    {
        string what = target switch
        {
            CampathPickTarget.FollowShot => "Follow shot at the playhead: pick a player",
            CampathPickTarget.ActionShot => "Action-camera shot at the playhead: pick a player",
            CampathPickTarget.ShotSubject => $"Shot {shot}: who it watches",
            CampathPickTarget.KeyLookAt => "Selected keyframe: look at",
            _ => $"Shot {shot}: every keyframe looks at",
        };
        Open(what);
        CheckBox? firstPerson = null;
        if (target == CampathPickTarget.FollowShot)
        {
            firstPerson = new CheckBox { Text = "First person (else chase)", FocusMode = FocusModeEnum.None };
            _body.AddChild(firstPerson);
        }
        if (target is CampathPickTarget.KeyLookAt or CampathPickTarget.ShotLookAt)
            _body.AddChild(Btn("Nobody (stored angles)", () =>
            {
                Editor.RunCommand(CampathPicker.ClearLookAtCommand(target, shot));
                Close();
            }));
        List<CampathPickerRow> rows = CampathPicker.Rows(Editor.Players(), current);
        if (rows.Count == 0)
            _status.Text = "No players known for this demo (campath_players).";
        foreach (CampathPickerRow row in rows)
        {
            var line = new HBoxContainer();
            line.AddChild(new ColorRect
            {
                Color = new Color(row.Color.X, row.Color.Y, row.Color.Z), CustomMinimumSize = new Vector2(14, 14),
                SizeFlagsVertical = SizeFlags.ShrinkCenter, MouseFilter = MouseFilterEnum.Ignore,
            });
            int id = row.Id;
            Button pick = Btn((row.Current ? "▶ " : "") + row.Label + (row.Present ? "" : "  (not in view now)"), () =>
            {
                if (CampathPicker.Command(target, id, shot, firstPerson?.ButtonPressed ?? false) is { } line2)
                    Editor.RunCommand(line2);
                Close();
            }, $"campath id {id}");
            pick.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            pick.Alignment = HorizontalAlignment.Left;
            if (!row.Present)
                pick.Modulate = new Color(1, 1, 1, 0.55f);
            line.AddChild(pick);
            _body.AddChild(line);
        }
    }

    // =====================================================================================
    //  Save As
    // =====================================================================================

    public void OpenSaveAs()
    {
        Open("Save the camera path as…");
        var name = new LineEdit
        {
            Text = CampathFileDialog.SuggestedName(Editor.Session, Editor.PlayingDemo()),
            PlaceholderText = "script name", SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        var row = new HBoxContainer();
        row.AddChild(name);
        var confirm = new HBoxContainer { Visible = false };
        string pendingCommand = "";
        void Save()
        {
            CampathSavePlan plan = CampathFileDialog.PlanSaveAs(Editor.ScriptsDirectory, name.Text, Editor.Session.Path);
            if (!plan.Ok)
            {
                _status.Text = plan.Error;
                return;
            }
            if (plan.Overwrites)
            {
                pendingCommand = plan.Command;
                _status.Text = $"{System.IO.Path.GetFileName(plan.Path)} exists. Overwrite it?";
                confirm.Visible = true;
                return;
            }
            Editor.RunCommand(plan.Command);
            Close();
        }
        name.TextSubmitted += _ => Save();
        name.TextChanged += _ => { confirm.Visible = false; _status.Text = ""; };
        row.AddChild(Btn("Save", Save, "campath_save <name>"));
        _body.AddChild(row);
        confirm.AddChild(Btn("Overwrite", () => { Editor.RunCommand(pendingCommand); Close(); }));
        confirm.AddChild(Btn("Cancel", () => { confirm.Visible = false; _status.Text = ""; }));
        _body.AddChild(confirm);
        _body.AddChild(new Label { Text = $"In {Editor.ScriptsDirectory}", Modulate = new Color(1, 1, 1, 0.6f), ClipText = true });
        name.CallDeferred(Control.MethodName.GrabFocus);
        name.CallDeferred(LineEdit.MethodName.SelectAll);
    }

    // =====================================================================================
    //  Load (and rename)
    // =====================================================================================

    public void OpenLoad()
    {
        Open($"Camera paths for {Editor.PlayingDemo().File}");
        List<DemoScriptEntry> scripts = CampathFileDialog.List(Editor.ScriptsDirectory, Editor.PlayingDemo());
        if (scripts.Count == 0)
        {
            _status.Text = "No scripts made for this demo yet (Save As writes one).";
            return;
        }
        DemoScriptEntry? selected = null;
        var actions = new HBoxContainer();
        var rename = new LineEdit { PlaceholderText = "new name", SizeFlagsHorizontal = SizeFlags.ExpandFill };
        var confirm = new HBoxContainer { Visible = false };
        var list = new VBoxContainer();
        foreach (DemoScriptEntry entry in scripts)
        {
            DemoScriptEntry e = entry;
            Button b = Btn(e.Label, () =>
            {
                selected = e;
                rename.Text = e.Name;
                confirm.Visible = false;
                _status.Text = e.Mismatch ? "Warning: " + e.Warnings[0] : e.Path;
            }, e.Path);
            b.Alignment = HorizontalAlignment.Left;
            b.ToggleMode = true;
            list.AddChild(b);
        }
        var group = new ButtonGroup();
        foreach (Node n in list.GetChildren())
            if (n is Button b)
                b.ButtonGroup = group;
        _body.AddChild(list);

        void Load(bool discardConfirmed)
        {
            if (selected is not { } e)
            {
                _status.Text = "Pick a script first.";
                return;
            }
            if (CampathFileDialog.LoadNeedsConfirm(Editor.Session) && !discardConfirmed)
            {
                _status.Text = "The open script has unsaved changes. Discard them? (campath_undo brings them back)";
                confirm.Visible = true;
                return;
            }
            if (CampathFileDialog.LoadCommands(e.Path, Editor.Session.Dirty, discardConfirmed) is not { } lines)
            {
                _status.Text = "That path cannot be loaded from the console (it has a quote in it).";
                return;
            }
            foreach (string line in lines)
                Editor.RunCommand(line);
            Close();
        }
        actions.AddChild(Btn("Load", () => Load(false), "campath_load <file>"));
        actions.AddChild(rename);
        actions.AddChild(Btn("Rename", () =>
        {
            if (selected is not { } e)
            {
                _status.Text = "Pick a script first.";
                return;
            }
            if (CampathFileDialog.RenameCommand(Editor.ScriptsDirectory, e, rename.Text, out string? error) is not { } line)
            {
                _status.Text = error;
                return;
            }
            Editor.RunCommand(line);
            OpenLoad(); // the list again, with the new name
        }, "campath_rename <name> <new name> (never over another file)"));
        _body.AddChild(actions);
        confirm.AddChild(Btn("Discard and load", () => Load(true)));
        confirm.AddChild(Btn("Cancel", () => { confirm.Visible = false; _status.Text = ""; }));
        _body.AddChild(confirm);
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Net.Cinematic;
using VortexArena.Net.Replay;

namespace VortexArena.Game.Hud;

/// <summary>
/// [T75 part 2] The in-replay camera-path editor (cinematic-playback-scripts.md §7a): a side panel (script name with an
/// unsaved marker, key and history buttons, the selected keyframe, the shot list with a cut/blend switch per shot), a
/// keyframe strip over the replay bar's timeline (click selects, drag retimes), and the path drawn in the world while
/// the panel is open.
///
/// <para>It edits nothing itself. Every button, strip drag and editor key runs a campath_* console line, so an edit
/// made with the mouse undoes with <c>campath_undo</c>, shows in the console, and can be bound or scripted the same as
/// one typed. What it draws comes from <see cref="CinematicEditing"/> (Godot-free, tested), and it redraws only when
/// <see cref="CampathSession.Revision"/>, the selection, the size or the shot under the playhead changed.</para>
///
/// <para>Flying and pointing: the replay camera flies with the mouse captured, and the panel needs a cursor. Opening
/// the editor frees the cursor; <c>campath_edit cursor</c> (editor key C by default) swaps between pointing and flying,
/// and the editor's keys work in both.</para>
/// </summary>
public partial class CinematicEditor : Control
{
    public CampathSession Session { get; init; } = null!;
    public ReplayControlBar Bar { get; init; } = null!;
    public Action<string> RunCommand { get; init; } = null!;
    public Func<double> ScreenTime { get; init; } = null!;
    public required Func<int, string> DescribeSubject { get; init; }
    public Func<bool> Previewing { get; init; } = null!;
    /// <summary>The editor key layer (<c>campath_bind</c>); shown as hints on the buttons.</summary>
    public ReplayKeyLayer Keys { get; init; } = null!;
    /// <summary>The in-world path (owned by the host's 3D scene; this panel feeds and shows it).</summary>
    public CinematicPathGizmo? Gizmo { get; init; }

    /// <summary>[T75] The demo's players for the picker (the host's <c>ICampathHost.ListPlayers</c>).</summary>
    public required Func<IReadOnlyList<CampathPlayer>> Players { get; init; }

    /// <summary>[T75] The playing demo, as a script binds to it (the Load dialog lists that demo's scripts).</summary>
    public required Func<CinematicDemoBinding> PlayingDemo { get; init; }

    /// <summary>[T75] Where bare script names are read and written (demos/scripts/).</summary>
    public required string ScriptsDirectory { get; init; }

    private CinematicEditorPopup _popup = null!;
    private Button _keyLookAt = null!;
    private Button _shotLookAt = null!;
    private Button _subject = null!;

    /// <summary>True while the cursor is free for the panel (the host gives the cursor to the UI then).</summary>
    public bool Pointing { get; set; } = true;

    private Label _title = null!;
    private Label _selected = null!;
    private Label _history = null!;
    private Button _preview = null!;
    private VBoxContainer _shots = null!;
    private CampathTimelineStrip _strip = null!;
    private readonly List<Button> _keyedButtons = new();

    private int _shownRevision = -1;
    private (int, int) _shownSelection = (-2, -2);
    private int _shownShotAtPlayhead = -2;
    private bool _shownPreview;

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always; // like the replay bar: editing a paused replay under the Esc menu
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;

        var panel = new PanelContainer
        {
            AnchorLeft = 1f, AnchorRight = 1f, AnchorTop = 0f, AnchorBottom = 1f,
            OffsetLeft = -340, OffsetRight = -12, OffsetTop = 80, OffsetBottom = -96,
            MouseFilter = MouseFilterEnum.Stop,
        };
        var bg = new StyleBoxFlat { BgColor = new Color(0f, 0f, 0f, 0.6f), CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6 };
        bg.SetContentMarginAll(8);
        panel.AddThemeStyleboxOverride("panel", bg);
        AddChild(panel);

        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 6);
        panel.AddChild(col);

        _title = new Label { AutowrapMode = TextServer.AutowrapMode.Off, ClipText = true };
        col.AddChild(_title);

        col.AddChild(Row(
            Btn("+ Key", "campath_key add", "Add a keyframe at the camera, at the playhead"),
            Btn("Set here", "campath_key set sel here", "Move the selected keyframe to the camera"),
            Btn("Delete", "campath_key delete sel", "Delete the selected keyframe")));
        col.AddChild(Row(
            Btn("◀ Key", "campath_select prev", "Select the previous keyframe"),
            Btn("Key ▶", "campath_select next", "Select the next keyframe"),
            Btn("Go to", "campath_goto sel", "Pause and put the camera at the selected keyframe")));
        _preview = Btn("Preview", "campath_play toggle", "Play the script through the camera (again: stop)");
        col.AddChild(Row(
            Btn("Undo", "campath_undo", "Undo the last camera-path edit"),
            Btn("Redo", "campath_redo", "Redo"),
            _preview,
            Btn("Save", "campath_save", "Save the script (.xgcs)")));
        col.AddChild(Row(
            Btn("+ Static", "campath_shot add static", "Add a fixed shot at the camera"),
            Btn("Fly / point", "campath_edit cursor", "Capture the mouse to fly the camera, or free it for this panel"),
            Btn("Close", "campath_edit 0", "Close the editor")));
        // [T75 follow-up] The player picker and the look-at toggles: each pick runs one campath line.
        _subject = UiBtn("Subject…", "Who the shot watches (a follow, action or director shot): pick a player", () => OpenPicker(CampathPickTarget.ShotSubject));
        col.AddChild(Row(
            UiBtn("+ Follow…", "Add a shot following a player from the playhead (chase or first person)", () => OpenPicker(CampathPickTarget.FollowShot)),
            UiBtn("+ Action…", "Add an action-camera shot on a player from the playhead", () => OpenPicker(CampathPickTarget.ActionShot)),
            _subject));
        _keyLookAt = UiBtn("Key look-at…", "Aim the selected keyframe at a player (again: back to its stored angles)", () => ToggleLookAt(CampathPickTarget.KeyLookAt));
        _shotLookAt = UiBtn("Shot look-at…", "Aim every keyframe of the shot at a player (again: back to the stored angles)", () => ToggleLookAt(CampathPickTarget.ShotLookAt));
        col.AddChild(Row(_keyLookAt, _shotLookAt));
        col.AddChild(Row(
            UiBtn("Save As…", "Save the script under a name (asks before overwriting another script)", () => _popup.OpenSaveAs()),
            UiBtn("Load…", "Open a script made for this demo; rename one", () => _popup.OpenLoad())));

        _selected = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        col.AddChild(_selected);
        _history = new Label { Modulate = new Color(1, 1, 1, 0.7f) };
        col.AddChild(_history);

        col.AddChild(new Label { Text = "Shots" });
        var scroll = new ScrollContainer { SizeFlagsVertical = SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _shots = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        scroll.AddChild(_shots);
        col.AddChild(scroll);

        _strip = new CampathTimelineStrip { Name = "CampathTimelineStrip", Editor = this };
        AddChild(_strip);
        _popup = new CinematicEditorPopup { Name = "CinematicEditorPopup", Editor = this };
        AddChild(_popup);
    }

    /// <summary>[T75] A panel button that opens a dialog (no console line of its own).</summary>
    private static Button UiBtn(string text, string tooltip, Action pressed)
    {
        var b = new Button { Text = text, FocusMode = FocusModeEnum.None, ClipText = true, TooltipText = tooltip };
        b.Pressed += pressed;
        return b;
    }

    /// <summary>[T75] The shot the picker's shot targets act on (pinned, the selected key's, or at the playhead).</summary>
    private int TargetShot() => CampathPicker.TargetShot(Session.Script, Session.SelectedShot, Session.SelectedKey, ScreenTime());

    private void OpenPicker(CampathPickTarget target)
    {
        int shot = target is CampathPickTarget.ShotSubject or CampathPickTarget.ShotLookAt ? TargetShot() : -1;
        CinematicScript? s = Session.Script;
        int current = 0;
        switch (target)
        {
            case CampathPickTarget.ShotSubject:
                if (s is null || shot < 0 || !CampathPicker.TakesSubject(s.Shots[shot]))
                {
                    Hint("select a follow, action or director shot first (click it in the list)");
                    return;
                }
                current = s.Shots[shot].SubjectId;
                break;
            case CampathPickTarget.ShotLookAt:
                if (s is null || shot < 0 || !CampathPicker.HasKeys(s.Shots[shot]))
                {
                    Hint("select a cinematic or static shot first");
                    return;
                }
                current = Math.Max(0, CampathPicker.ShotLookAt(s.Shots[shot]));
                break;
            case CampathPickTarget.KeyLookAt:
                current = CampathPicker.SelectedKeyLookAt(s, Session.SelectedKey);
                break;
        }
        _popup.OpenPicker(target, shot, current);
    }

    /// <summary>[T75] A one-line note in the panel (in place of the undo line until the next redraw).</summary>
    private void Hint(string text)
    {
        _history.Text = text;
        _history.Modulate = new Color(1f, 0.8f, 0.5f);
    }

    /// <summary>[T75] The look-at toggles: set → clear it; unset → pick who.</summary>
    private void ToggleLookAt(CampathPickTarget target)
    {
        if (target == CampathPickTarget.KeyLookAt && CampathPicker.SelectedKeyLookAt(Session.Script, Session.SelectedKey) == 0
            && (Session.SelectedKey.Shot < 0 || Session.Script is null))
        {
            Hint("select a keyframe first (click it on the timeline)");
            return;
        }
        if (CampathPicker.ToggleLookAt(Session.Script, target, Session.SelectedKey, TargetShot()) is { } clear)
            RunCommand(clear);
        else
            OpenPicker(target);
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

    private Button Btn(string text, string command, string tooltip)
    {
        var b = new Button { Text = text, FocusMode = FocusModeEnum.None, ClipText = true };
        b.SetMeta("command", command);
        b.SetMeta("tooltip", tooltip);
        b.Pressed += () => RunCommand(command);
        _keyedButtons.Add(b);
        return b;
    }

    public override void _Process(double delta)
    {
        using var _scope = VortexArena.Game.Client.FrameProfiler.Scope("campath.editor"); // house rule: per-frame node → scoped
        int shotAtPlayhead = Session.Script?.ShotIndexAt(ScreenTime()) ?? -1;
        bool preview = Previewing();
        bool changed = Session.Revision != _shownRevision || Session.SelectedKey != _shownSelection;
        if (changed || shotAtPlayhead != _shownShotAtPlayhead || preview != _shownPreview)
        {
            if (changed)
                Gizmo?.Rebuild(Session.Script, Session.SelectedKey);
            Refresh(shotAtPlayhead, preview);
            _strip.Rebuild();
            _shownRevision = Session.Revision;
            _shownSelection = Session.SelectedKey;
            _shownShotAtPlayhead = shotAtPlayhead;
            _shownPreview = preview;
        }
        _strip.Follow(Bar.ScrubGlobalRect);
    }

    /// <summary>Force a full redraw next frame (the host calls it after rebinding editor keys, so the hints update).</summary>
    public void Invalidate() => _shownRevision = -1;

    private void Refresh(int shotAtPlayhead, bool preview)
    {
        CinematicScript? s = Session.Script;
        _title.Text = s is null ? "Camera path: (none — + Key starts one)"
            : $"Camera path: {(s.Name.Length > 0 ? s.Name : "(unnamed)")}{(Session.Dirty ? " *" : "")}";
        _preview.Text = preview ? "Stop" : "Preview";

        (int si, int ki) = Session.SelectedKey;
        if (s is not null && si >= 0 && si < s.Shots.Count && ki >= 0 && ki < s.Shots[si].Keys.Count)
        {
            PoseKey k = s.Shots[si].Keys[ki];
            _selected.Text = string.Create(CultureInfo.InvariantCulture,
                $"Key {si}.{ki} at {ReplayCommandParsing.FormatTime(k.Time)}  ({k.Position.X:0}, {k.Position.Y:0}, {k.Position.Z:0})"
                + $"{(k.Fov > 0 ? $"  fov {k.Fov:0}" : "")}{(k.Ease != KeyEase.Linear ? $"  {k.Ease.ToString().ToLowerInvariant()}" : "")}"
                + $"{(k.LookAtId != 0 ? $"  looks at {DescribeSubject(k.LookAtId)}" : "")}");
        }
        else
            _selected.Text = "No keyframe selected (click one on the timeline)";
        _history.Text = Session.History.NextUndo is { } u ? $"Undo: {u}" : "Nothing to undo";
        _history.Modulate = new Color(1, 1, 1, 0.7f);
        int keyLook = CampathPicker.SelectedKeyLookAt(s, Session.SelectedKey);
        _keyLookAt.Text = keyLook != 0 ? $"Key looks at {keyLook} ×" : "Key look-at…";
        int target = TargetShot();
        int shotLook = s is not null && target >= 0 ? CampathPicker.ShotLookAt(s.Shots[target]) : 0;
        _shotLookAt.Text = shotLook > 0 ? $"Shot looks at {shotLook} ×" : shotLook < 0 ? "Shot look-at (mixed) ×" : "Shot look-at…";
        _subject.Text = s is not null && target >= 0 && s.Shots[target].SubjectId > 0 ? $"Subject {s.Shots[target].SubjectId}…" : "Subject…";

        foreach (Button b in _keyedButtons)
        {
            string command = (string)b.GetMeta("command");
            string? key = KeyFor(command);
            b.TooltipText = $"{(string)b.GetMeta("tooltip")} ({command}{(key is null ? "" : $"; key {key}")})";
        }

        foreach (Node child in _shots.GetChildren())
        {
            _shots.RemoveChild(child);
            child.QueueFree();
        }
        foreach (ShotRow row in CinematicEditing.ShotRows(s, ScreenTime(), DescribeSubject))
        {
            var line = new HBoxContainer();
            int n = row.Index;
            var go = new Button
            {
                Text = row.Label, FocusMode = FocusModeEnum.None, ClipText = true, SizeFlagsHorizontal = SizeFlags.ExpandFill,
                Alignment = HorizontalAlignment.Left, TooltipText = $"Go to the start of shot {n} (campath_goto shot {n})",
                Modulate = n == shotAtPlayhead ? new Color(1f, 0.9f, 0.5f) : Colors.White,
            };
            go.Pressed += () => RunCommand($"campath_goto shot {n}");
            var toggle = new Button
            {
                Text = row.Transition == ShotTransition.Blend ? "Blend" : "Cut", FocusMode = FocusModeEnum.None,
                CustomMinimumSize = new Vector2(52, 0),
                TooltipText = $"How shot {n} starts: a cut, or a blend from the shot before ({CinematicEditing.ToggleTransitionCommand(n)})",
            };
            toggle.Pressed += () => RunCommand(CinematicEditing.ToggleTransitionCommand(n));
            var delete = new Button { Text = "×", FocusMode = FocusModeEnum.None, TooltipText = $"Delete shot {n} (campath_shot delete {n})" };
            delete.Pressed += () => RunCommand($"campath_shot delete {n}");
            line.AddChild(go);
            line.AddChild(toggle);
            line.AddChild(delete);
            _shots.AddChild(line);
        }
    }

    private string? KeyFor(string command)
    {
        foreach (KeyValuePair<string, string> kv in Keys.List())
            if (string.Equals(kv.Value, command, StringComparison.OrdinalIgnoreCase))
                return kv.Key;
        return null;
    }

    internal double Duration => Bar.Timeline?.Duration ?? 0;
}

/// <summary>
/// [T75 part 2] The keyframe strip over the replay bar's scrub slider: a tick per key (the selected one bright), a
/// bracket per shot start (blue for a blend). Click selects a key, drag retimes it (one <c>campath_key move … fit</c>
/// on release, so a drag is one undo step), double-click goes to it. Sits just above the slider and follows it.
/// </summary>
public partial class CampathTimelineStrip : Control
{
    public CinematicEditor Editor { get; init; } = null!;

    private const float Height = 16f;
    private const float HitTolerance = 6f;
    private List<TimelineMarker> _markers = new();
    private KeyMarkerDrag _drag; // the grabbed key and the revision it was grabbed at (an edit mid-drag cancels it)
    private float _dragX;
    private bool _dragMoved;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Stop;
        Size = new Vector2(10, Height);
    }

    public void Rebuild()
    {
        _markers = CinematicEditing.Markers(Editor.Session.Script, Editor.Session.SelectedKey);
        _drag.Revalidate(Editor.Session.Revision);
        if (!_drag.Active)
            _dragMoved = false;
        QueueRedraw();
    }

    /// <summary>Sit on top of the slider's rect (global → the editor's canvas; both on the same CanvasLayer).</summary>
    public void Follow(Rect2 scrub)
    {
        if (scrub.Size.X <= 0)
        {
            Visible = false;
            return;
        }
        Visible = true;
        var pos = new Vector2(scrub.Position.X, scrub.Position.Y - Height - 2);
        var size = new Vector2(scrub.Size.X, Height);
        if (GlobalPosition != pos || Size != size)
        {
            GlobalPosition = pos;
            Size = size;
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        double duration = Editor.Duration;
        float w = Size.X;
        DrawRect(new Rect2(0, 0, w, Height), new Color(0, 0, 0, 0.35f));
        foreach (TimelineMarker m in _markers)
        {
            float x = CinematicEditing.TimeToX(m.Time, duration, w);
            if (m.Kind == TimelineMarkerKind.ShotStart)
            {
                Color c = m.Transition == ShotTransition.Blend ? new Color(0.4f, 0.7f, 1f) : new Color(1f, 1f, 1f, 0.6f);
                DrawLine(new Vector2(x, 0), new Vector2(x, Height), c, 2f);
                if (m.Transition == ShotTransition.Blend)
                {
                    float bx = CinematicEditing.TimeToX(m.Time + m.BlendSeconds, duration, w);
                    DrawRect(new Rect2(x, Height - 4, Math.Max(1, bx - x), 3), c);
                }
                continue;
            }
            Color k = m.Selected ? new Color(1f, 0.85f, 0.2f) : new Color(1f, 0.5f, 0.2f, 0.85f);
            DrawRect(new Rect2(x - 2, 2, 4, Height - 4), k);
        }
        if (_drag.Active && _dragMoved)
            DrawRect(new Rect2(_dragX - 2, 0, 4, Height), new Color(1f, 1f, 1f, 0.9f));
    }

    public override void _GuiInput(InputEvent @event)
    {
        double duration = Editor.Duration;
        float w = Size.X;
        switch (@event)
        {
            case InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } press:
            {
                int hit = CinematicEditing.HitKey(_markers, press.Position.X, duration, w, HitTolerance);
                if (hit < 0)
                    return;
                TimelineMarker m = _markers[hit];
                Editor.RunCommand(press.DoubleClick ? $"campath_goto {m.Shot}.{m.Key}" : $"campath_select {m.Shot}.{m.Key}");
                if (press.DoubleClick)
                    _drag.Cancel();
                else
                    _drag.Begin(m, Editor.Session.Revision);
                _dragX = press.Position.X;
                _dragMoved = false;
                AcceptEvent();
                break;
            }
            case InputEventMouseMotion motion when _drag.Active:
                _dragMoved |= Math.Abs(motion.Position.X - _dragX) > 2;
                _dragX = Math.Clamp(motion.Position.X, 0, w);
                QueueRedraw();
                AcceptEvent();
                break;
            case InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false } when _drag.Active:
            {
                if (_drag.End(Editor.Session.Revision) is { } m && _dragMoved)
                {
                    double t = CinematicEditing.XToTime(_dragX, duration, w);
                    Editor.RunCommand(string.Create(CultureInfo.InvariantCulture, $"campath_key move {m.Shot}.{m.Key} {t:0.###} fit"));
                }
                _dragMoved = false;
                QueueRedraw();
                AcceptEvent();
                break;
            }
        }
    }
}

/// <summary>
/// [T75 part 2] The script's path in the world while the editor is open: the spline each cinematic shot flies
/// (orange), a small cross and a view ray per keyframe (the selected key yellow and larger). Lines in one
/// <see cref="ImmediateMesh"/>, drawn over the world (no depth test) so a key behind a wall can still be found.
/// Rebuilt only when the script changes; never visible in a capture (the editor is not created in a render child).
/// </summary>
public partial class CinematicPathGizmo : MeshInstance3D
{
    private readonly ImmediateMesh _mesh = new();
    private const float CrossSize = 6f;
    private const float RayLength = 24f;

    public override void _Ready()
    {
        Mesh = _mesh;
        CastShadow = ShadowCastingSetting.Off;
        MaterialOverride = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            NoDepthTest = true,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            DisableFog = true,
        };
    }

    public void Rebuild(CinematicScript? script, (int Shot, int Key) selected)
    {
        _mesh.ClearSurfaces();
        (List<PathPolyline> paths, List<KeyGizmo> keys) = CinematicEditing.PathGeometry(script, selected);
        if (paths.Count == 0 && keys.Count == 0)
            return;
        _mesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
        var path = new Color(1f, 0.55f, 0.15f, 0.9f);
        foreach (PathPolyline p in paths)
            for (int i = 1; i < p.Points.Count; i++)
                Line(Coords.ToGodot(p.Points[i - 1]), Coords.ToGodot(p.Points[i]), path);
        foreach (KeyGizmo k in keys)
        {
            Color c = k.Selected ? new Color(1f, 0.9f, 0.2f) : new Color(1f, 1f, 1f, 0.85f);
            float s = k.Selected ? CrossSize * 1.6f : CrossSize;
            Vector3 at = Coords.ToGodot(k.Position);
            Line(at - new Vector3(s, 0, 0), at + new Vector3(s, 0, 0), c);
            Line(at - new Vector3(0, s, 0), at + new Vector3(0, s, 0), c);
            Line(at - new Vector3(0, 0, s), at + new Vector3(0, 0, s), c);
            Line(at, Coords.ToGodot(k.Position + k.Forward * RayLength), new Color(0.3f, 0.9f, 1f, 0.9f));
        }
        _mesh.SurfaceEnd();
    }

    private void Line(Vector3 a, Vector3 b, Color c)
    {
        _mesh.SurfaceSetColor(c);
        _mesh.SurfaceAddVertex(a);
        _mesh.SurfaceSetColor(c);
        _mesh.SurfaceAddVertex(b);
    }
}

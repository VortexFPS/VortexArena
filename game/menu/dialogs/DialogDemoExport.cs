using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Net.Capture;
using VortexArena.Net.Cinematic;

namespace VortexArena.Game.Menu;

/// <summary>
/// [T65 x T75] "Export video" — the Demos tab's per-export settings (owner decision 2026-12-17): resolution, frame
/// rate, format, quality, what part of the demo (the script's span, the whole demo, a range, a bookmark) and which
/// camera (a camera-path script, the action camera, or auto). Seeded from the <c>capturevideo_*</c> cvars; Export
/// hands the job to <see cref="MenuCommand.ExportDemo"/>, so the settings travel in the job and the cvars are never
/// changed. Everything with a decision in it is <see cref="CaptureExportForm"/> (Godot-free, tested); this is the
/// form's controls.
/// </summary>
public partial class DialogDemoExport : MenuScreen, IQcDialog
{
    private readonly CaptureExportForm _form;
    private readonly IReadOnlyList<DemoScriptEntry> _scripts;
    private readonly IReadOnlyList<CaptureMarker> _bookmarks;
    private Label _status = null!;
    private LineEdit _from = null!, _to = null!, _name = null!;
    private OptionButton _bookmark = null!, _span = null!, _camera = null!, _script = null!;

    /// <param name="form">Seeded with the demo, the cvar defaults and the output folder.</param>
    /// <param name="scripts">The demo's camera-path scripts (DemoScriptCatalog), offered as cameras.</param>
    /// <param name="bookmarks">The demo's bookmarks (a .xgd's v3 trailer; none for a .dem).</param>
    public DialogDemoExport(CaptureExportForm form, IReadOnlyList<DemoScriptEntry> scripts, IReadOnlyList<CaptureMarker> bookmarks)
    {
        _form = form;
        _scripts = scripts;
        _bookmarks = bookmarks;
    }

    public string QcTitle => Localization.Tr("Export video");
    public float QcIntendedWidth => 0.62f;
    public float QcRows => 14;

    private static readonly CaptureExportSpan[] Spans = { CaptureExportSpan.Script, CaptureExportSpan.WholeDemo, CaptureExportSpan.Range, CaptureExportSpan.Bookmark };
    private static readonly CaptureExportCamera[] Cameras = { CaptureExportCamera.Script, CaptureExportCamera.Action, CaptureExportCamera.Auto };

    protected override void BuildUi()
    {
        Name = "DialogDemoExport";
        var me = new QcGrid(QcRows, 4);
        me.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(me);

        me.TR();
            me.TD(1, 4, Qc.Label(System.IO.Path.GetFileName(_form.Demo), 0.5f));

        me.TR();
            me.TD(1, 1, Qc.Label("Camera:"));
            _camera = Options(new[] { "Camera-path script", "Action camera", "Auto (first player / the recording's view)" }, Array.IndexOf(Cameras, _form.Camera));
            _camera.ItemSelected += i => { _form.Camera = Cameras[i]; Changed(); };
            me.TD(1, 3, _camera);
        me.TR();
            me.TD(1, 1, Qc.Label("Script:"));
            var names = new List<string> { "(none)" };
            int selectedScript = 0;
            for (int i = 0; i < _scripts.Count; i++)
            {
                names.Add(_scripts[i].Label);
                if (string.Equals(_scripts[i].Path, _form.ScriptPath, StringComparison.Ordinal))
                    selectedScript = i + 1;
            }
            _script = Options(names, selectedScript);
            _script.ItemSelected += i => { _form.ScriptPath = i > 0 ? _scripts[(int)i - 1].Path : ""; Changed(); };
            me.TD(1, 3, _script);

        me.TR();
            me.TD(1, 1, Qc.Label("Part:"));
            _span = Options(new[] { "The script's span", "The whole demo", "From – to", "A bookmark" }, Array.IndexOf(Spans, _form.Span));
            _span.ItemSelected += i => { _form.Span = Spans[i]; Changed(); };
            me.TD(1, 3, _span);
        me.TR();
            me.TD(1, 1, Qc.Label("From / to:"));
            _from = Edit(_form.RangeFrom, "0:00", t => _form.RangeFrom = t);
            _to = Edit(_form.RangeTo, "m:ss", t => _form.RangeTo = t);
            me.TD(1, 1.5f, _from);
            me.TD(1, 1.5f, _to);
        me.TR();
            me.TD(1, 1, Qc.Label("Bookmark:"));
            var marks = new List<string>();
            for (int i = 0; i < _bookmarks.Count; i++)
                marks.Add(string.Create(CultureInfo.InvariantCulture,
                    $"#{i + 1}  {VortexArena.Net.Replay.ReplayCommandParsing.FormatTime(_bookmarks[i].Seconds)}  {CinematicScriptIo.Printable(_bookmarks[i].Label)}"));
            if (marks.Count == 0)
                marks.Add("(this demo has no bookmarks)");
            _bookmark = Options(marks, 0);
            _bookmark.ItemSelected += i => { _form.Bookmark = _bookmarks.Count > 0 ? "#" + (i + 1).ToString(CultureInfo.InvariantCulture) : ""; Changed(); };
            if (_bookmarks.Count > 0 && _form.Bookmark.Length == 0)
                _form.Bookmark = "#1";
            me.TD(1, 3, _bookmark);

        me.TR();
        me.TR();
            me.TD(1, 1, Qc.Label("Resolution:"));
            int sizeIndex = Math.Max(0, IndexOf(CaptureExportForm.SizePresets, _form.Size));
            var sizes = new List<string>(CaptureExportForm.SizePresets);
            if (IndexOf(sizes, _form.Size) < 0)
            {
                sizes.Add(_form.Size); // the cvar's own size, when it is not a preset
                sizeIndex = sizes.Count - 1;
            }
            OptionButton size = Options(sizes, sizeIndex);
            size.ItemSelected += i => { _form.Size = sizes[(int)i]; Changed(); };
            me.TD(1, 1.5f, size);
            var fpsNames = new List<string>();
            int fpsIndex = -1;
            foreach (int fps in CaptureExportForm.FpsPresets)
            {
                fpsNames.Add(fps.ToString(CultureInfo.InvariantCulture) + " fps");
                if (fps == _form.Fps) fpsIndex = fpsNames.Count - 1;
            }
            var fpsValues = new List<int>(CaptureExportForm.FpsPresets);
            if (fpsIndex < 0)
            {
                fpsValues.Add(_form.Fps);
                fpsNames.Add(_form.Fps.ToString(CultureInfo.InvariantCulture) + " fps");
                fpsIndex = fpsNames.Count - 1;
            }
            OptionButton fpsBox = Options(fpsNames, fpsIndex);
            fpsBox.ItemSelected += i => { _form.Fps = fpsValues[(int)i]; Changed(); };
            me.TD(1, 1.5f, fpsBox);
        me.TR();
            me.TD(1, 1, Qc.Label("Format:"));
            var formats = new List<string>();
            foreach (CaptureFormat f in CaptureExportForm.Formats)
                formats.Add(f.ToString().ToLowerInvariant() + (f == CaptureFormat.Avi ? " (no ffmpeg needed)" : " (ffmpeg)"));
            OptionButton format = Options(formats, Math.Max(0, IndexOf(CaptureExportForm.Formats, _form.Format)));
            format.ItemSelected += i => { _form.Format = CaptureExportForm.Formats[(int)i]; Changed(); };
            me.TD(1, 1.5f, format);
            var quality = new HSlider { MinValue = 0, MaxValue = 1, Step = 0.05, Value = _form.Quality, SizeFlagsHorizontal = SizeFlags.ExpandFill, TooltipText = "Quality (0..1)" };
            quality.ValueChanged += v => { _form.Quality = (float)v; Changed(); };
            me.TD(1, 1.5f, quality);
        me.TR();
            me.TD(1, 1, Qc.Label("Output:"));
            _name = Edit(_form.OutputName, "file name", t => _form.OutputName = t);
            me.TD(1, 3, _name);

        me.TR();
        me.TR();
            _status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, HorizontalAlignment = HorizontalAlignment.Center };
            me.TD(2, 4, _status);
        me.TR();
        me.TR();
            me.TD(1, 2, Qc.Button("Export", Export, "Render in a second game window in the background (one at a time)"));
            me.TD(1, 2, Qc.Button("Cancel", GoBack));
        Changed();
    }

    private static int IndexOf<T>(IReadOnlyList<T> list, T value)
    {
        for (int i = 0; i < list.Count; i++)
            if (EqualityComparer<T>.Default.Equals(list[i], value))
                return i;
        return -1;
    }

    private static OptionButton Options(IReadOnlyList<string> items, int selected)
    {
        var o = new OptionButton { FocusMode = FocusModeEnum.None, ClipText = true };
        foreach (string s in items)
            o.AddItem(s);
        if (selected >= 0 && selected < items.Count)
            o.Select(selected);
        return o;
    }

    private LineEdit Edit(string text, string placeholder, Action<string> changed)
    {
        LineEdit e = QcLook.InputBox(new LineEdit { Text = text, PlaceholderText = placeholder });
        e.TextChanged += t => { changed(t); Changed(); };
        return e;
    }

    /// <summary>Show what Export would do, or why it cannot; the controls that do not apply are disabled.</summary>
    private void Changed()
    {
        if (_status is null)
            return;
        _from.Editable = _to.Editable = _form.Span == CaptureExportSpan.Range;
        _bookmark.Disabled = _form.Span != CaptureExportSpan.Bookmark || _bookmarks.Count == 0;
        _script.Disabled = _scripts.Count == 0;
        _status.Text = _form.Build(out string? error) is null ? "Cannot export: " + error : _form.Describe();
    }

    private void Export()
    {
        if (_form.Build(out string? error) is not { } job)
        {
            _status.Text = "Cannot export: " + error;
            return;
        }
        _status.Text = MenuCommand.ExportDemo?.Invoke(job) ?? "export is not available here";
    }
}

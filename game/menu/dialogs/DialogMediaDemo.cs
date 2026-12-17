using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Godot;
using VortexArena.Common.Menu;
using VortexArena.Net.Cinematic;

namespace VortexArena.Game.Menu;

/// <summary>
/// The Demos tab — <c>XonoticDemoBrowserTab_fill</c> (qcsrc/menu/xonotic/dialog_media_demo.qc) on its 17 x 6.5 grid:
/// the filter box and "Auto record demos" (<c>cl_autodemo</c>) + Refresh half a row down, the demo list
/// (<see cref="QcNameList"/>, demolist.qc) from row 2, Timedemo and Play under it.
///
/// The list is demolist.qc getDemos: <c>demos/*/*.dem</c> and <c>demos/*.dem</c> through the game's file system,
/// a subdirectory's demos first with their directory in SKINCOLOR_DEMOLIST_SUBDIR, the lot sorted. Play and Timedemo
/// start playback or benchmarking through the legacy viewer.
///
/// After them come the port's own recordings (T62/T63): the <c>.xgd</c> files under <c>user://demos/</c>, which
/// the <c>record</c> command and <c>cl_autodemo</c> write. Those live in the user data folder, not the game's file
/// system, so they are enumerated separately, shown with their extension, and filtered by the same glob. Play hands
/// either kind to <see cref="MenuCommand.PlayDemo"/>, and the Shell routes by extension: <c>.xgd</c> to the native
/// replay host, <c>.dem</c> to the legacy viewer.
///
/// <para>[T75] Under the demo list, the camera-path scripts (<c>.xgcs</c>) bound to the highlighted demo, native or
/// <c>.dem</c> (<see cref="DemoScriptCatalog"/>: <c>demos/scripts/</c> and its <c>autosave/</c>): "Play with script"
/// plays the demo previewing the script (the native replay or the legacy viewer), "Export video…" opens
/// <see cref="DialogDemoExport"/>, the per-export settings (resolution, fps, format, quality, span or bookmark, camera),
/// seeded from the <c>capturevideo_*</c> cvars and the highlighted script, and renders that one job through the T65
/// capture runner. A <c>.dem</c> is copied out of the game's file system first (the runner opens demos by path).</para>
/// </summary>
public partial class DialogMediaDemo : QcTab
{
    private QcNameList _list = null!;
    private List<(string Name, string Path)> _demos = new();
    private string? _filter;
    private QcNameList _scriptList = null!;
    private List<DemoScriptEntry> _scripts = new();
    private QcLabel _scriptStatus = null!;
    private string? _scriptsFor;

    public DialogMediaDemo() : base(rows: 17f, columns: 6.5f, intendedWidth: 0.96f) { }

    protected override void Fill()
    {
        _list = new QcNameList(skinColor: true);
        _list.ItemActivated += _ => StartDemo();
        _list.ItemSelected += _ => GetScripts();
        _scriptList = new QcNameList(skinColor: false);
        _scriptList.ItemActivated += _ => PlayWithScript();
        _scriptList.ItemSelected += _ => ShowScriptWarning(); // [T75] say why a script is marked "(other recording?)"

        GotoRC(0.5f, 0); SetFirstColumn(CurrentColumn);
            TD(1, 0.6f, Qc.Label("Filter:", 1f));
            var filter = TD(1, 2.9f, QcLook.InputBox(new LineEdit()));
                filter.TextChanged += t => { _filter = Glob(t); GetDemos(); };

        GotoRC(0.5f, 3.7f);
            TD(1, 1.5f, Qc.Check(0, "cl_autodemo", "Auto record demos"));
            TD(1, 1, Qc.Button("Refresh", GetDemos));

        GotoRC(2, 0);
            TD(Rows - 8, Columns, _list);

        // [T75] The highlighted demo's camera-path scripts.
        GotoRC(Rows - 5.5f, 0);
            _scriptStatus = Qc.Label("Camera scripts:", 0f);
            TD(1, Columns, _scriptStatus);
        GotoRC(Rows - 4.5f, 0);
            TD(2.5f, Columns * 0.62f, _scriptList);
            TD(1, Columns * 0.38f, Qc.Button("Play with script", PlayWithScript, "Replay the highlighted demo through the highlighted camera-path script"));
        GotoRC(Rows - 3.5f, Columns * 0.62f);
            TD(1, Columns * 0.38f, Qc.Button("Export video…", ExportVideo,
                "Render the demo to a video: pick the size, frame rate, format, part and camera (the highlighted script by default). "
                + "Starts a second game client in the background to render it"));

        GotoRC(Rows - 1, 0);
            TD(1, Columns / 2, Qc.Button("Timedemo", TimeDemo, "Benchmark how fast your computer can run the highlighted demo"));
            TD(1, Columns / 2, Qc.Button("Play", StartDemo));

        GetDemos();
    }

    /// <summary>DemoList_Filter_Change: a plain word matches anywhere in the name.</summary>
    internal static string? Glob(string text)
        => text.Length == 0 ? null : text.Contains('*') || text.Contains('?') ? text : "*" + text + "*";

    internal static bool Matches(string name, string? glob)
        => glob is null || Regex.IsMatch(name, "^" + Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>XonoticDemoList_getDemos.</summary>
    private void GetDemos()
    {
        _demos = ScanEntries("demos/", new[] { ".dem" }, _filter, "COLOR_DEMOLIST_SUBDIR");
        _demos.AddRange(ScanNativeDemos(_filter));
        _list.SetNames(_demos.Select(demo => demo.Name).ToList());
        _scriptsFor = null;
        GetScripts();
    }

    /// <summary>[T75] The scripts bound to the highlighted demo (rescanned when the highlight moves to another demo).</summary>
    private void GetScripts()
    {
        if (_scriptList is null)
            return;
        string? demo = SelectedDemo();
        if (demo == _scriptsFor)
            return;
        _scriptsFor = demo;
        // [T75] Both kinds: a .dem script binds by file name and kind, as a native one does (its header has no parity).
        _scripts = demo is not null ? DemoScriptCatalog.ForDemo(ScriptsDirectory, demo) : new List<DemoScriptEntry>();
        _scriptList.SetNames(_scripts.Select(e => e.Label).ToList());
        _scriptStatus.Text = demo is null ? "Camera scripts:"
            : _scripts.Count == 0
                ? demo.EndsWith(".xgd", StringComparison.OrdinalIgnoreCase)
                    ? "Camera scripts: none for this demo (make one in the replay: campath_edit)"
                    : "Camera scripts: none for this demo (make one while it plays: campath_new, campath_key add, campath_save)"
            : $"Camera scripts for {System.IO.Path.GetFileName(demo)}:";
    }

    private static string ScriptsDirectory => System.IO.Path.Combine(OS.GetUserDataDir(), "demos", "scripts");

    private DemoScriptEntry? SelectedScript()
    {
        int i = _scriptList.SelectedItem;
        return i >= 0 && i < _scripts.Count ? _scripts[i] : null;
    }

    private void ShowScriptWarning()
    {
        if (SelectedScript() is { Mismatch: true } script)
            _scriptStatus.Text = "Warning: " + script.Warnings[0];
    }

    private void PlayWithScript()
    {
        if (SelectedDemo() is { } demo && SelectedScript() is { } script)
            Confirm(timing: false, () => MenuCommand.PlayDemoWithScript?.Invoke(demo, script.Path));
    }

    // [T65 x T75] A .dem being copied out of the game's file system for an export (ExportVideo); null when none.
    private string? _staging;

    /// <summary>
    /// [T65 x T75] Open the export settings for the highlighted demo (and script, when one is highlighted). A
    /// <c>.dem</c> is staged first (read from the game's file system, perhaps out of a package, hashed and copied),
    /// which takes seconds for a large recording: that runs on a worker thread, the tab says so meanwhile, and the
    /// dialog opens when it is done, if the same demo is still highlighted. The Shell keeps the copy for the process,
    /// so opening the dialog again does not read the recording again.
    /// </summary>
    private void ExportVideo()
    {
        if (_staging is not null || SelectedDemo() is not { } demo || MenuCommand.CaptureDefaults is null
            || MenuCommand.StageDemoForCapture is not { } stage)
            return;
        string? scriptPath = SelectedScript()?.Path;
        string? scriptName = SelectedScript()?.Name;
        _staging = demo;
        string status = _scriptStatus.Text;
        _scriptStatus.Text = "Preparing " + System.IO.Path.GetFileName(demo) + " for export…";
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            (string? path, string? error) result;
            try { result = stage(demo); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                result = (null, ex.Message);
            }
            Callable.From(() =>
            {
                if (!IsInstanceValid(this))
                    return;
                _staging = null;
                // Another demo highlighted meanwhile: its own selection already redrew the status line.
                if (!IsInsideTree() || SelectedDemo() != demo)
                    return;
                _scriptStatus.Text = status;
                OpenExportDialog(demo, result.path, result.error, scriptPath, scriptName);
            }).CallDeferred();
        });
    }

    private void OpenExportDialog(string demo, string? path, string? error, string? scriptPath, string? scriptName)
    {
        if (path is null || MenuCommand.CaptureDefaults is not { } defaults)
        {
            _scriptStatus.Text = "Cannot export: " + (error ?? "the demo could not be prepared");
            return;
        }
        (VortexArena.Net.Capture.CaptureSettings settings, string outputDir) = defaults();
        var form = VortexArena.Net.Capture.CaptureExportForm.FromDefaults(path, settings, outputDir, scriptPath);
        // The output is named after the demo as listed, not the staged copy's content-hashed name.
        form.OutputName = VortexArena.Net.Capture.CaptureExportForm.SafeName(System.IO.Path.GetFileNameWithoutExtension(demo))
                          + (scriptName is { } name ? "-" + VortexArena.Net.Capture.CaptureExportForm.SafeName(name) : "");
        IReadOnlyList<VortexArena.Net.Capture.CaptureMarker> bookmarks = demo.EndsWith(".xgd", StringComparison.OrdinalIgnoreCase)
            ? VortexArena.Net.Capture.DemoTrailerCaptureMarkers.Instance.Load(path)
            : Array.Empty<VortexArena.Net.Capture.CaptureMarker>();
        Menu?.Push(new DialogDemoExport(form, _scripts, bookmarks));
    }

    /// <summary>
    /// getDemos_for_ext / getScreenshots_for_ext for each extension: <c>dir/*/filter.ext</c>, then
    /// <c>dir/filter.ext</c>, the directory and extension cut off and the name decolorized; a subdirectory's file
    /// gets a leading "/" (it sorts first) and its directory drawn in <paramref name="subdirColor"/>. buf_sort.
    /// </summary>
    internal static List<string> Scan(string dir, string[] extensions, string? glob, string subdirColor)
        => ScanEntries(dir, extensions, glob, subdirColor).Select(entry => entry.Name).ToList();

    private static List<(string Name, string Path)> ScanEntries(
        string dir, string[] extensions, string? glob, string subdirColor)
    {
        var entries = new List<(string Name, string Path)>();
        Color sub = MenuSkin.SkinColor(subdirColor, 0.5f, 0.5f, 0.5f);
        string code = Hex(sub);
        foreach (string ext in extensions)
        {
            foreach (string path in MenuDataBridge.Files.Find(dir, ext))
            {
                string s = path[dir.Length..^ext.Length];
                int slash = s.IndexOf('/');
                if (slash != s.LastIndexOf('/')) continue; // one directory level, as dir/*/ matches
                if (!Matches(slash >= 0 ? s[(slash + 1)..] : s, glob)) continue;
                s = MenuTextFormat.Decolorize(s);
                string name = slash >= 0 ? "/" + code + s.Replace("/", "^7/") : s;
                entries.Add((name, path));
            }
        }
        entries.Sort(static (left, right) =>
        {
            int byName = string.CompareOrdinal(left.Name, right.Name);
            return byName != 0 ? byName : string.CompareOrdinal(left.Path, right.Path);
        });
        return entries;
    }

    /// <summary>
    /// The port's native recordings: <c>user://demos/*.xgd</c>, by file name (extension kept, so they read apart
    /// from the <c>.dem</c> rows), filtered by <paramref name="glob"/>, sorted. Paths are absolute OS paths.
    /// </summary>
    private static List<(string Name, string Path)> ScanNativeDemos(string? glob)
    {
        var entries = new List<(string Name, string Path)>();
        string dir = System.IO.Path.Combine(OS.GetUserDataDir(), "demos");
        if (!System.IO.Directory.Exists(dir))
            return entries;
        foreach (string path in System.IO.Directory.GetFiles(dir, "*.xgd"))
        {
            string name = System.IO.Path.GetFileName(path);
            if (Matches(System.IO.Path.GetFileNameWithoutExtension(path), glob))
                entries.Add((name, path));
        }
        entries.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return entries;
    }

    /// <summary>rgb_to_hexcolor.</summary>
    private static string Hex(Color c)
    {
        static char D(float v) => "0123456789ABCDEF"[(int)Math.Floor(Math.Clamp(v, 0f, 1f) * 15f + 0.5f)];
        return $"^x{D(c.R)}{D(c.G)}{D(c.B)}";
    }

    private string? SelectedDemo()
    {
        int i = _list.SelectedItem;
        return i >= 0 && i < _demos.Count ? _demos[i].Path : null;
    }

    // XonoticDemoList_startDemo / timeDemo, behind DemoConfirm_ListClick_Check_Gamestatus: in a match the player
    // confirms first (DialogDemoConfirm).
    private void StartDemo()
    {
        if (SelectedDemo() is { } s)
            Confirm(timing: false, () => MenuCommand.PlayDemo?.Invoke(s, false));
    }

    private void TimeDemo()
    {
        if (SelectedDemo() is { } s)
            Confirm(timing: true, () => MenuCommand.PlayDemo?.Invoke(s, true));
    }

    private void Confirm(bool timing, System.Action start)
    {
        if (MenuCommand.InMatch?.Invoke() ?? false)
            Menu?.Push(new DialogDemoConfirm(timing, start));
        else
            start();
    }
}

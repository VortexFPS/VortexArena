using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Godot;
using VortexArena.Common.Config;
using VortexArena.Common.Diagnostics;
using VortexArena.Formats;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Console front-end for the editable map format: converts a shipped <c>.bsp</c> or an authored <c>.map</c>
/// into a <c>.vmap</c> package, and reports on an existing one.
///
/// <code>
///   vmap_import &lt;name&gt;   maps/&lt;name&gt;.bsp (or .map) -> user://vmaps/&lt;name&gt;.vmap
///   vmap_info   &lt;name&gt;           summarize an imported package
///   vmap_list                     list imported packages
/// </code>
///
/// Client-side (registered on the shared <see cref="ConfigInterpreter"/> like <c>screenshot</c>): importing is
/// a local authoring action with no multiplayer effect, so it never routes to the server.
/// </summary>
public sealed class VmapService
{
    /// <summary>Where imported packages are written. Godot user data, so it survives reinstalls and is writable.</summary>
    public const string VmapUserDir = "user://vmaps";

    private readonly VirtualFileSystem _vfs;
    private readonly AssetSystem? _assets;

    /// <param name="vfs">Search path used to locate the source map.</param>
    /// <param name="assets">
    /// Reuse the loaded shader catalog when available. Otherwise parse the mounted
    /// scripts once per import to resolve Radiant's texel-based texture definitions.
    /// </param>
    public VmapService(VirtualFileSystem vfs, AssetSystem? assets = null)
    {
        _vfs = vfs ?? throw new ArgumentNullException(nameof(vfs));
        _assets = assets;
    }

    /// <summary>Register the vmap commands on the shared interpreter.</summary>
    public void RegisterCommands(ConfigInterpreter interp)
    {
        ArgumentNullException.ThrowIfNull(interp);
        interp.RegisterCommand("vmap_import", OnImport);
        interp.RegisterCommand("vmap_info", OnInfo);
        interp.RegisterCommand("vmap_list", OnList);
    }

    internal bool Browsing { get; private set; }

    // Only a file picker can supply an OS path. Console and config commands can open the
    // picker, but cannot direct the game to read an arbitrary file or replace a save.
    internal void Browse(Node owner, Func<string?> blockReason, Action finished, Action<string> open)
    {
        Browsing = true;
        void Finish()
        {
            Browsing = false;
            finished();
        }

        void ShowError(string message)
        {
            Log.Warn($"editor_import: {message}");
            var error = new AcceptDialog { Title = "Cannot import map", DialogText = message, Exclusive = true };
            owner.AddChild(error);
            error.Confirmed += error.QueueFree;
            error.Canceled += error.QueueFree;
            error.TreeExited += Finish;
            error.PopupCentered();
        }

        if (blockReason() is { } blocked)
        {
            ShowError(blocked);
            return;
        }
        var picker = new FileDialog
        {
            Name = "MapImportPicker",
            FileMode = FileDialog.FileModeEnum.OpenFile,
            Access = FileDialog.AccessEnum.Filesystem,
            Filters = ["*.map ; Radiant map source"],
            Title = "Browse and Import",
            Exclusive = true,
        };
        owner.AddChild(picker);
        picker.CurrentDir = UserPaths.BaseDir;
        picker.Canceled += () => { picker.QueueFree(); Finish(); };
        picker.FileSelected += path =>
        {
            picker.Hide();
            picker.QueueFree();
            try
            {
                var warnings = new List<string>();
                var doc = MapSourceReader.ReadExternal(path,
                    name => FindPackage(name) is not null || _vfs.Exists($"maps/{name}.bsp") || _vfs.Exists($"maps/{name}.vmap"),
                    TextureSizeResolver(warnings), warnings);
                ReportWarnings(warnings);
                string name = doc.Manifest.Name;
                string source = Path.GetFileName(path);
                string summary = $"{source}\n{doc.Brushes.Count} brushes, {doc.Patches.Count} patches, {doc.Entities.Count} entities";
                if (warnings.Count > 0)
                    summary += $"\n\n{warnings.Count} import warning(s)\n" + string.Join("\n", warnings.GetRange(0, Math.Min(3, warnings.Count)));
                summary += $"\n\nOpen a new copy as {name}.vmap?\nThe source and existing saves will stay unchanged.";
                var confirm = new ConfirmationDialog
                {
                    Name = "MapImportPreview", Title = "Import and open map", DialogText = summary,
                    OkButtonText = "Import and Open", Exclusive = true,
                };
                owner.AddChild(confirm);
                confirm.Canceled += () => { confirm.QueueFree(); Finish(); };
                confirm.Confirmed += () =>
                {
                    confirm.Hide();
                    confirm.QueueFree();
                    if (blockReason() is { } reason) { ShowError(reason); return; }
                    try
                    {
                        string dest = OutputPath(name);
                        VmapPackage.Write(doc, dest, overwrite: false);
                        Log.Info($"editor_import: imported {source} as {dest}");
                    }
                    catch (Exception ex)
                    {
                        ShowError(ex.Message);
                        return;
                    }
                    Finish();
                    open(name);
                };
                confirm.PopupCentered();
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
        };
        picker.PopupCenteredRatio(0.75f);
    }

    // =============================================================================================
    //  vmap_import
    // =============================================================================================

    private void OnImport(IReadOnlyList<string> argv)
    {
        if (argv.Count < 2)
        {
            Log.Help("usage: vmap_import <mapname>   (imports maps/<mapname>.bsp or .map)");
            return;
        }

        string name = SanitizeName(argv[1]);
        if (string.IsNullOrEmpty(name))
        {
            Log.Warn("vmap_import: invalid map name");
            return;
        }

        // No layout flag any more: a .vmap is one text file, and the pk3 it ships inside is the container.
        if (argv.Count > 2)
            Log.Info("vmap_import: extra arguments ignored — a .vmap has one form now");

        try
        {
            var sw = Stopwatch.StartNew();
            VmapDocument doc = ImportByName(name, out string sourceVpath);
            sw.Stop();

            string outPath = OutputPath(name);
            VmapPackage.Write(doc, outPath);

            Log.Info($"vmap_import: {sourceVpath} -> {outPath}");
            Log.Info($"  {doc.Brushes.Count} brushes, {doc.Patches.Count} patches, {doc.Entities.Count} entities " +
                     $"({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex) when (ex is AssetParseException or IOException or UnauthorizedAccessException)
        {
            Log.Warn($"vmap_import failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Locate and import <paramref name="name"/>, preferring an authored <c>.map</c> over a compiled
    /// <c>.bsp</c>: the source file carries real texture alignment and func_group/detail structure that
    /// compilation discards, so it is strictly the better input when both exist.
    /// </summary>
    public VmapDocument ImportByName(string name, out string sourceVpath)
    {
        foreach (string candidate in MapCandidates(name, ".map"))
        {
            if (!_vfs.Exists(candidate))
                continue;
            sourceVpath = candidate;
            byte[] bytes = _vfs.ReadBytes(candidate);
            string text = _vfs.ReadText(candidate);
            var warnings = new List<string>();
            VmapDocument doc = MapSourceReader.Read(
                text, name, candidate, VmapPackage.HashBytes(bytes), TextureSizeResolver(warnings), warnings, preserveCompilerSource: true);
            ReportWarnings(warnings);
            return doc;
        }

        foreach (string candidate in MapCandidates(name, ".bsp"))
        {
            if (!_vfs.Exists(candidate))
                continue;
            sourceVpath = candidate;
            byte[] bytes = _vfs.ReadBytes(candidate);
            BspData bsp = BspReader.Read(bytes);
            return BspToVmap.Import(bsp, name, candidate, VmapPackage.HashBytes(bytes));
        }

        throw new AssetParseException($"no maps/{name}.map or maps/{name}.bsp found on the search path");
    }

    /// <summary>
    /// Accepted virtual paths for a map name, mirroring how <c>NetGame</c> resolves a BSP: a bare name, a
    /// name already carrying the extension, and both with the <c>maps/</c> prefix.
    /// </summary>
    private static IEnumerable<string> MapCandidates(string name, string extension)
    {
        bool hasExt = name.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
        string bare = hasExt ? name[..^extension.Length] : name;

        yield return $"maps/{bare}{extension}";
        yield return $"{bare}{extension}";
    }

    private Func<string, (int Width, int Height)> TextureSizeResolver(List<string> warnings)
        => new MapTextureSizes(_vfs, _assets is null ? null : _assets.GetShader, warnings).Resolve;

    private static void ReportWarnings(List<string> warnings)
    {
        const int maxShown = 10;
        for (int i = 0; i < warnings.Count && i < maxShown; i++)
            Log.Warn($"  {warnings[i]}");
        if (warnings.Count > maxShown)
            Log.Warn($"  ... and {warnings.Count - maxShown} more warnings");
    }

    // =============================================================================================
    //  vmap_info / vmap_list
    // =============================================================================================

    private void OnInfo(IReadOnlyList<string> argv)
    {
        if (argv.Count < 2)
        {
            Log.Help("usage: vmap_info <mapname>");
            return;
        }

        string name = SanitizeName(argv[1]);
        string? path = FindPackage(name);
        if (path is null)
        {
            Log.Warn($"vmap_info: no imported package named '{name}' (run vmap_import {name})");
            return;
        }

        try
        {
            VmapDocument doc = VmapPackage.Read(path);
            int faces = 0, detail = 0;
            foreach (VmapBrush b in doc.Brushes)
            {
                faces += b.Faces.Count;
                if (b.IsDetail)
                    detail++;
            }

            Log.Info($"{path}");
            Log.Info($"  format v{doc.FormatVersion}, imported from {doc.Manifest.SourceKind} " +
                     $"'{doc.Manifest.SourcePath}' (hash {doc.Manifest.SourceHash})");
            Log.Info($"  {doc.Brushes.Count} brushes ({detail} detail, {faces} faces), " +
                     $"{doc.Patches.Count} patches, {doc.Entities.Count} entities");
        }
        catch (Exception ex) when (ex is AssetParseException or IOException)
        {
            Log.Warn($"vmap_info failed: {ex.Message}");
        }
    }

    private void OnList(IReadOnlyList<string> argv)
    {
        string dir = ProjectSettings.GlobalizePath(VmapUserDir);
        if (!Directory.Exists(dir))
        {
            Log.Info("no imported vmap packages (use vmap_import <mapname>)");
            return;
        }

        int count = 0;
        foreach (string entry in Directory.EnumerateFileSystemEntries(dir, "*" + VmapPackage.Extension))
        {
            Log.Info($"  {Path.GetFileName(entry)}{(Directory.Exists(entry) ? "/" : "")}");
            count++;
        }
        if (count == 0)
            Log.Info("no imported vmap packages (use vmap_import <mapname>)");
    }

    /// <summary>
    /// Path of an imported map, or null. One name, and it can be either a file (the current form) or a
    /// directory (a save from before the format became one file) — the reader tells them apart by content.
    /// </summary>
    public static string? FindPackage(string name)
    {
        string path = Path.Combine(ProjectSettings.GlobalizePath(VmapUserDir), name + VmapPackage.Extension);
        return File.Exists(path) || Directory.Exists(path) ? path : null;
    }

    /// <summary>
    /// Where the editor writes files it authors (the .vmap package, the mapinfo). The user data directory, not
    /// the mounted asset tree: the source content may be inside a .pk3, and an editor that reaches into shipped
    /// game data to overwrite a file is doing something the mapper did not ask for.
    /// </summary>
    public static string EditorOutputDirectory()
    {
        string dir = ProjectSettings.GlobalizePath(VmapUserDir);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string OutputPath(string name)
    {
        string dir = ProjectSettings.GlobalizePath(VmapUserDir);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name + VmapPackage.Extension);
    }

    /// <summary>
    /// Strip path separators and traversal from a user-supplied name so a console argument cannot write
    /// outside the vmap directory.
    /// </summary>
    private static string SanitizeName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        string name = raw.Trim().Replace('\\', '/');
        int slash = name.LastIndexOf('/');
        if (slash >= 0)
            name = name[(slash + 1)..];
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c.ToString(), string.Empty);
        return name.Trim('.');
    }
}

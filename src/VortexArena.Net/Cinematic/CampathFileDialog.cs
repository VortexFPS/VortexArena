// Camera paths (T75 follow-up, owner decision 2026-12-17) — the Save As / Load dialogs of the in-replay editor,
// Godot-free.
//
// Design note. The dialogs list the scripts made for the playing demo (DemoScriptCatalog, the same list and marks the
// Demos menu shows), check a name before anything is written, and then run campath_* lines: `campath_save "<name>"`,
// `campath_load "<path>"`, `campath_rename "<name>" "<new>"`. So what the dialog does is what the console does — undo,
// the unsaved-changes guard and the save-time validation included. What lives here is what the console does NOT ask:
// "that file exists — overwrite it?" before a Save As onto another script, and "discard unsaved changes?" before a
// Load (the console's guard is "run the same line twice", which the dialog does after the user said yes).
using System;
using System.Collections.Generic;
using System.IO;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] What a Save As of a name would do (see <see cref="CampathFileDialog.PlanSaveAs"/>).</summary>
/// <param name="Path">The file it writes (empty when <see cref="Error"/>).</param>
/// <param name="Command">The console line that does it (empty when <see cref="Error"/>).</param>
/// <param name="Overwrites">The file exists and is not the one the session has open: ask first.</param>
public readonly record struct CampathSavePlan(string Path, string Command, bool Overwrites, string? Error)
{
    public bool Ok => Error is null;
}

/// <summary>[T75] The Save As / Load / Rename dialogs' decisions (see the file note).</summary>
public static class CampathFileDialog
{
    /// <summary>The longest name the dialog accepts (a file name, not a path).</summary>
    public const int MaxNameLength = 64;

    /// <summary>
    /// Whether <paramref name="name"/> may be typed as a script name in the dialog: a plain file name (no folder, no
    /// <c>..</c>), at most <see cref="MaxNameLength"/> characters, and nothing the console would split or expand
    /// (quotes, <c>;</c>, <c>$</c>, control characters). The <c>.xgcs</c> extension is optional.
    /// </summary>
    public static bool IsValidName(string? name, out string? error)
    {
        error = null;
        string n = (name ?? "").Trim();
        if (n.EndsWith(CinematicScriptIo.Extension, StringComparison.OrdinalIgnoreCase))
            n = n[..^CinematicScriptIo.Extension.Length];
        if (n.Length == 0)
            error = "type a name";
        else if (n.Length > MaxNameLength)
            error = $"at most {MaxNameLength} characters";
        else if (n is "." or ".." || n.StartsWith('.'))
            error = "a name may not start with '.'";
        else
        {
            foreach (char c in n)
                if (char.IsControl(c) || c is '"' or ';' or '$' or '/' or '\\' or ':' or '*' or '?' or '<' or '>' or '|')
                {
                    error = $"a name may not contain '{(char.IsControl(c) ? "\\u" + ((int)c).ToString("x4") : c.ToString())}'";
                    break;
                }
        }
        return error is null;
    }

    /// <summary>The name without spaces at its ends or the extension.</summary>
    public static string NormalizeName(string name)
    {
        string n = name.Trim();
        return n.EndsWith(CinematicScriptIo.Extension, StringComparison.OrdinalIgnoreCase) ? n[..^CinematicScriptIo.Extension.Length] : n;
    }

    /// <summary>
    /// A Save As of <paramref name="name"/> into <paramref name="scriptsDirectory"/> while the session has
    /// <paramref name="currentPath"/> open: the file, the line, and whether it would overwrite ANOTHER script (saving
    /// over the open one is an ordinary save, not an overwrite). <paramref name="exists"/> is the file system probe
    /// (tests pass their own).
    /// </summary>
    public static CampathSavePlan PlanSaveAs(string scriptsDirectory, string name, string? currentPath, Func<string, bool>? exists = null)
    {
        if (!IsValidName(name, out string? error))
            return new CampathSavePlan("", "", false, error);
        string n = NormalizeName(name);
        if (!CampathCommands.TryResolvePath(scriptsDirectory, n, out string path, out error))
            return new CampathSavePlan("", "", false, error);
        exists ??= File.Exists;
        bool same = currentPath is not null && string.Equals(Path.GetFullPath(currentPath), path, StringComparison.Ordinal);
        return new CampathSavePlan(path, $"campath_save \"{n}\"", !same && exists(path), null);
    }

    /// <summary>
    /// The line(s) a Load of <paramref name="path"/> runs. Over unsaved edits the console's guard wants the same line
    /// twice; the dialog runs both only when the user confirmed (<paramref name="discardConfirmed"/>), otherwise it
    /// asks (<see cref="LoadNeedsConfirm"/>). Null for a path the console could not take whole (a quote in it).
    /// </summary>
    public static IReadOnlyList<string>? LoadCommands(string path, bool dirty, bool discardConfirmed)
    {
        if (string.IsNullOrEmpty(path) || path.IndexOf('"') >= 0 || path.IndexOf('\n') >= 0)
            return null;
        string line = $"campath_load \"{path}\"";
        return dirty && discardConfirmed ? new[] { line, line } : new[] { line };
    }

    /// <summary>Whether a Load must ask "discard unsaved changes?" first.</summary>
    public static bool LoadNeedsConfirm(CampathSession session) => session.Dirty && session.Script is not null;

    /// <summary>The rename line for script <paramref name="entry"/> (listed in the scripts folder, not autosave/) to
    /// <paramref name="newName"/>, or the reason it cannot be: a bad name, the same name, an autosave (rename it by
    /// loading and saving it under a name), or a name another file already has.</summary>
    public static string? RenameCommand(string scriptsDirectory, DemoScriptEntry entry, string newName, out string? error,
        Func<string, bool>? exists = null)
    {
        error = null;
        if (entry.Autosave)
        {
            error = "an autosave is renamed by loading it and saving it under a name";
            return null;
        }
        // The entry's name comes from a file name on disk (a shared script pack may carry anything a file system
        // allows): it goes into the console line too, so it must pass the same check as a typed name.
        if (!IsValidName(entry.Name, out string? sourceError))
        {
            error = $"this script's file name cannot be renamed here ({sourceError}); rename the file itself";
            return null;
        }
        if (!IsValidName(newName, out error))
            return null;
        string n = NormalizeName(newName);
        if (!CampathCommands.TryResolvePath(scriptsDirectory, n, out string path, out error))
            return null;
        if (string.Equals(path, Path.GetFullPath(entry.Path), StringComparison.Ordinal))
        {
            error = "that is its name already";
            return null;
        }
        // A name differing only in letter case: the same file on a case-insensitive file system, but maybe a
        // different script on a case-sensitive one. The default probe counts only a file stored under exactly that
        // name (as campath_rename does), so neither case is mistaken for the other.
        if ((exists ?? CampathCommands.FileExistsExactCase)(path))
        {
            error = $"'{n}' exists already";
            return null;
        }
        return $"campath_rename \"{entry.Name}\" \"{n}\"";
    }

    /// <summary>The name a Save As dialog offers first: the open script's file name, else its name, else the demo's.</summary>
    public static string SuggestedName(CampathSession session, CinematicDemoBinding playing)
    {
        if (session.Path is { Length: > 0 } p)
            return Path.GetFileNameWithoutExtension(p);
        if (session.Script is { Name.Length: > 0 } s && IsValidName(s.Name, out _))
            return s.Name;
        string demo = Path.GetFileNameWithoutExtension(playing.File);
        return demo.Length > 0 && IsValidName(demo, out _) ? demo : "campath";
    }

    /// <summary>The scripts a Load dialog lists for the playing demo (the Demos menu's list and marks).</summary>
    public static List<DemoScriptEntry> List(string scriptsDirectory, CinematicDemoBinding playing)
        => playing.File.Length == 0 ? new List<DemoScriptEntry>() : DemoScriptCatalog.ForDemo(scriptsDirectory, playing.File, playing);
}

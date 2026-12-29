using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace VortexArena.Common.Input;

/// <summary>
/// User-saved personal keybind profiles stored as readable <c>.cfg</c> files under <c>~/XonData/keybinds/</c>.
/// Pure and Godot-free so both the Vortex settings UI, console commands, and unit tests share one implementation.
/// </summary>
public static class KeybindProfiles
{
    public const string ProfilePrefix = "profile:";
    public const string FileExtension = ".cfg";
    public const int MaxNameLength = 32;
    private const string HeaderPrefix = "// VortexArena keybind profile: ";

    private static readonly HashSet<string> ReservedSlugs = new(StringComparer.OrdinalIgnoreCase)
    {
        KeybindPresets.DefaultId,
        KeybindPresets.ClassicId,
        KeybindPresets.CustomId,
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
    };

    /// <summary>Metadata for one saved profile file on disk.</summary>
    public sealed record SavedProfile(string Slug, string DisplayName, string FilePath, int BindCount);

    public static string ProfileOptionId(string slug) => ProfilePrefix + slug;

    /// <summary>Extract and validate the profile slug from a <c>"profile:&lt;slug&gt;"</c> identifier.</summary>
    public static bool TryExtractSlug(string? presetOrProfileId, out string slug)
    {
        slug = "";
        if (string.IsNullOrWhiteSpace(presetOrProfileId))
            return false;
        string trimmed = presetOrProfileId.Trim();
        if (!trimmed.StartsWith(ProfilePrefix, StringComparison.OrdinalIgnoreCase))
            return false;
        string rawSlug = trimmed[ProfilePrefix.Length..].Trim();
        return TryValidateSlug(rawSlug, out slug);
    }

    /// <summary>
    /// Validate a player-entered profile name and derive a safe filename slug. Rejects empty strings,
    /// path separators/traversal tokens, and reserved built-in preset names (<c>vortex</c>, <c>classic</c>, <c>custom</c>).
    /// </summary>
    public static bool TryValidateName(string? rawName, out string displayName, out string slug, out string error)
    {
        displayName = "";
        slug = "";
        error = "";

        if (string.IsNullOrWhiteSpace(rawName))
        {
            error = "Enter a profile name.";
            return false;
        }

        string trimmed = rawName.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
        {
            error = "Name cannot contain path characters (/, \\, :, *, ?, \", <, >, |, ..).";
            return false;
        }

        var cleanName = new StringBuilder(System.Math.Min(trimmed.Length, MaxNameLength));
        bool lastSpace = false;
        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
                continue;
            if (char.IsWhiteSpace(c))
            {
                if (!lastSpace && cleanName.Length > 0)
                {
                    cleanName.Append(' ');
                    lastSpace = true;
                }
                continue;
            }
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '+' or '.' or '(' or ')')
            {
                cleanName.Append(c);
                lastSpace = false;
                if (cleanName.Length >= MaxNameLength)
                    break;
            }
        }

        displayName = cleanName.ToString().Trim();
        if (displayName.Length == 0)
        {
            error = "Use letters or numbers in the profile name.";
            return false;
        }

        var slugSb = new StringBuilder(displayName.Length);
        bool lastDash = false;
        foreach (char c in displayName)
        {
            if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                slugSb.Append(char.ToLowerInvariant(c));
                lastDash = false;
            }
            else if (c is ' ' or '-' or '_' or '+' or '.')
            {
                if (!lastDash && slugSb.Length > 0)
                {
                    slugSb.Append('-');
                    lastDash = true;
                }
            }
        }

        string candidateSlug = slugSb.ToString().Trim('-');
        if (!TryValidateSlug(candidateSlug, out slug))
        {
            error = ReservedSlugs.Contains(candidateSlug)
                ? $"\"{displayName}\" is a reserved preset name."
                : "Use at least one ASCII letter or digit in the profile name.";
            return false;
        }

        return true;
    }

    private static bool TryValidateSlug(string? rawSlug, out string slug)
    {
        slug = "";
        if (string.IsNullOrWhiteSpace(rawSlug))
            return false;
        string s = rawSlug.Trim().ToLowerInvariant();
        if (s.Length == 0 || s.Length > MaxNameLength || ReservedSlugs.Contains(s))
            return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                return false;
        }
        if (s[0] == '-' || s[^1] == '-')
            return false;
        slug = s;
        return true;
    }

    /// <summary>Serialize a display name and bind table snapshot into a clean <c>.cfg</c> profile.</summary>
    public static string Serialize(string displayName, IEnumerable<KeyValuePair<string, string>> binds)
    {
        var sb = new StringBuilder(2048);
        string safeTitle = string.IsNullOrWhiteSpace(displayName)
            ? "Custom Profile"
            : displayName.Replace('\r', ' ').Replace('\n', ' ').Trim();
        sb.Append(HeaderPrefix).Append(safeTitle).Append('\n');
        sb.Append("unbindall\n");

        foreach (KeyValuePair<string, string> kv in binds
                     .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !IsEmptyCommand(kv.Value))
                     .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append("bind \"")
              .Append(Escape(kv.Key.Trim()))
              .Append("\" \"")
              .Append(Escape(kv.Value.Trim()))
              .Append("\"\n");
        }

        return sb.ToString();
    }

    /// <summary>Parse a saved keybind profile <c>.cfg</c> back into its display name and bind pairs.</summary>
    public static bool Parse(string? content, out string displayName, out List<(string Key, string Command)> binds)
    {
        displayName = "";
        binds = new List<(string Key, string Command)>();
        if (string.IsNullOrWhiteSpace(content))
            return false;

        bool sawHeader = false;
        foreach (string rawLine in content.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith(HeaderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                displayName = line[HeaderPrefix.Length..].Trim();
                sawHeader = true;
                continue;
            }
            if (line.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (TryParseBindLine(line, out string key, out string command))
                binds.Add((key, command));
        }

        return sawHeader || binds.Count > 0;
    }

    /// <summary>List all valid saved keybind profiles in <paramref name="profilesDir"/>, sorted by display name.</summary>
    public static List<SavedProfile> List(string profilesDir)
    {
        var list = new List<SavedProfile>();
        if (string.IsNullOrWhiteSpace(profilesDir) || !Directory.Exists(profilesDir))
            return list;

        string fullRoot = Path.GetFullPath(profilesDir);
        foreach (string file in Directory.EnumerateFiles(fullRoot, "*" + FileExtension, SearchOption.TopDirectoryOnly))
        {
            string rawSlug = Path.GetFileNameWithoutExtension(file);
            if (!TryValidateSlug(rawSlug, out string slug))
                continue;
            try
            {
                string text = File.ReadAllText(file);
                if (!Parse(text, out string name, out List<(string Key, string Command)> binds))
                    continue;
                if (string.IsNullOrWhiteSpace(name))
                    name = slug;
                list.Add(new SavedProfile(slug, name, file, binds.Count));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        return list;
    }

    /// <summary>Save (or overwrite) a named keybind profile atomically into <paramref name="profilesDir"/>.</summary>
    public static bool Save(
        string profilesDir,
        string? rawName,
        IEnumerable<KeyValuePair<string, string>> binds,
        out SavedProfile? saved,
        out string error)
    {
        saved = null;
        if (!TryValidateName(rawName, out string displayName, out string slug, out error))
            return false;

        if (!TryResolvePath(profilesDir, slug, out string path))
        {
            error = "Invalid profile path.";
            return false;
        }

        string serialized = Serialize(displayName, binds);
        int count = 0;
        foreach (KeyValuePair<string, string> kv in binds)
            if (!string.IsNullOrWhiteSpace(kv.Key) && !IsEmptyCommand(kv.Value))
                count++;

        string? pending = null;
        try
        {
            Directory.CreateDirectory(profilesDir);
            string temp = Path.Combine(profilesDir, Path.GetRandomFileName());
            File.WriteAllText(temp, serialized, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            pending = temp;
            File.Move(temp, path, overwrite: true);
            saved = new SavedProfile(slug, displayName, path, count);
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Could not save profile: {ex.Message}";
            if (pending is not null)
            {
                try { File.Delete(pending); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return false;
        }
    }

    /// <summary>Load a saved keybind profile by slug, display name, or <c>"profile:&lt;slug&gt;"</c> id.</summary>
    public static bool TryLoad(
        string profilesDir,
        string? nameOrSlug,
        out string slug,
        out string displayName,
        out List<(string Key, string Command)> binds)
    {
        slug = "";
        displayName = "";
        binds = new List<(string Key, string Command)>();

        if (!ResolveSlug(nameOrSlug, out slug))
            return false;
        if (!TryResolvePath(profilesDir, slug, out string path) || !File.Exists(path))
            return false;

        try
        {
            string text = File.ReadAllText(path);
            if (!Parse(text, out displayName, out binds))
                return false;
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = slug;
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Delete a saved keybind profile by slug, display name, or <c>"profile:&lt;slug&gt;"</c> id.</summary>
    public static bool Delete(string profilesDir, string? nameOrSlug, out string deletedSlug)
    {
        deletedSlug = "";
        if (!ResolveSlug(nameOrSlug, out string slug))
            return false;
        if (!TryResolvePath(profilesDir, slug, out string path) || !File.Exists(path))
            return false;

        try
        {
            File.Delete(path);
            deletedSlug = slug;
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Check whether the live bind table currently matches a saved profile's bind set.</summary>
    public static bool Matches(
        IReadOnlyList<(string Key, string Command)> profileBinds,
        IEnumerable<KeyValuePair<string, string>> liveBinds)
    {
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < profileBinds.Count; i++)
        {
            var (k, cmd) = profileBinds[i];
            if (!string.IsNullOrWhiteSpace(k) && !IsEmptyCommand(cmd))
                expected[k.Trim()] = cmd.Trim();
        }

        var actual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> kv in liveBinds)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !IsEmptyCommand(kv.Value))
                actual[kv.Key.Trim()] = kv.Value.Trim();
        }

        if (expected.Count != actual.Count)
            return false;
        foreach (KeyValuePair<string, string> kv in expected)
        {
            if (!actual.TryGetValue(kv.Key, out string? liveCmd)
                || !string.Equals(liveCmd, kv.Value, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static bool ResolveSlug(string? nameOrSlug, out string slug)
    {
        if (TryExtractSlug(nameOrSlug, out slug))
            return true;
        if (TryValidateSlug(nameOrSlug, out slug))
            return true;
        return TryValidateName(nameOrSlug, out _, out slug, out _);
    }

    private static bool TryResolvePath(string profilesDir, string slug, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(profilesDir) || !TryValidateSlug(slug, out string validSlug))
            return false;

        string dirFull = Path.GetFullPath(profilesDir);
        string candidate = Path.GetFullPath(Path.Combine(dirFull, validSlug + FileExtension));
        string dirPrefix = dirFull.EndsWith(Path.DirectorySeparatorChar) || dirFull.EndsWith(Path.AltDirectorySeparatorChar)
            ? dirFull
            : dirFull + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        fullPath = candidate;
        return true;
    }

    private static bool TryParseBindLine(string line, out string key, out string command)
    {
        key = "";
        command = "";
        if (!line.StartsWith("bind ", StringComparison.OrdinalIgnoreCase)
            && !line.StartsWith("bind\t", StringComparison.OrdinalIgnoreCase))
            return false;

        int i = 4;
        if (!ReadToken(line, ref i, out key) || string.IsNullOrWhiteSpace(key))
            return false;
        if (!ReadToken(line, ref i, out command) || IsEmptyCommand(command))
            return false;
        return true;
    }

    private static bool ReadToken(string s, ref int i, out string token)
    {
        token = "";
        while (i < s.Length && char.IsWhiteSpace(s[i]))
            i++;
        if (i >= s.Length)
            return false;

        var sb = new StringBuilder();
        if (s[i] == '"')
        {
            i++;
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '\\' && i < s.Length)
                {
                    sb.Append(s[i++]);
                    continue;
                }
                if (c == '"')
                    break;
                sb.Append(c);
            }
        }
        else
        {
            while (i < s.Length && !char.IsWhiteSpace(s[i]))
                sb.Append(s[i++]);
        }

        token = sb.ToString();
        return token.Length > 0;
    }

    private static bool IsEmptyCommand(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return true;
        return cmd.Trim().Equals("// not bound", StringComparison.OrdinalIgnoreCase);
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
}

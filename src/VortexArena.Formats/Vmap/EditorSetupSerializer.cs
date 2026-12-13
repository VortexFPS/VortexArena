using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Deterministic JSON export and strictly validated import for a complete map-editor setup:
/// all registered <c>cl_editor_*</c> cvars, the active key layout preset, and every per-workspace
/// keybind layer (backlog S4, overhaul plan §10).
/// </summary>
public static class EditorSetupSerializer
{
    public const string FormatId = "vortex-editor-setup";
    public const int FormatVersion = 1;
    public const int MaxJsonLength = 256 * 1024;
    private const int MaxKeyLength = 64;
    private const int MaxCommandLength = 256;

    /// <summary>
    /// Export the complete editor setup to deterministic, sorted, pretty-printed JSON.
    /// Identical inputs always produce byte-identical output.
    /// </summary>
    public static string Export(
        Func<string, string?> cvarGetter,
        IReadOnlyDictionary<EditorWorkspace, Dictionary<string, string>> workspaceBinds,
        EditorKeyPreset? preset = null)
    {
        ArgumentNullException.ThrowIfNull(cvarGetter);
        ArgumentNullException.ThrowIfNull(workspaceBinds);

        EditorKeyPreset resolvedPreset = preset ?? ResolvePresetFromCvar(cvarGetter(EditorCvarRegistry.CvarKeyPreset));

        // Sort registered cvars deterministically by Ordinal name.
        var sortedSpecs = new List<EditorCvarSpec>(EditorCvarRegistry.All);
        sortedSpecs.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

        // Sort workspaces deterministically by token name.
        var sortedWorkspaces = new List<EditorWorkspace>(EditorWorkspaceInfo.All);
        sortedWorkspaces.Sort((a, b) => string.CompareOrdinal(EditorWorkspaceInfo.Token(a), EditorWorkspaceInfo.Token(b)));

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("format", FormatId);
            writer.WriteNumber("version", FormatVersion);
            writer.WriteString("preset", EditorKeyPresets.Token(resolvedPreset));

            writer.WritePropertyName("cvars");
            writer.WriteStartObject();
            for (int i = 0; i < sortedSpecs.Count; i++)
            {
                EditorCvarSpec spec = sortedSpecs[i];
                string val = cvarGetter(spec.Name) ?? spec.DefaultValue;
                if (string.Equals(spec.Name, EditorCvarRegistry.CvarKeyPreset, StringComparison.OrdinalIgnoreCase))
                    val = EditorKeyPresets.Token(resolvedPreset);
                writer.WriteString(spec.Name, val);
            }
            writer.WriteEndObject();

            writer.WritePropertyName("binds");
            writer.WriteStartObject();
            for (int w = 0; w < sortedWorkspaces.Count; w++)
            {
                EditorWorkspace ws = sortedWorkspaces[w];
                writer.WritePropertyName(EditorWorkspaceInfo.Token(ws));
                writer.WriteStartObject();

                if (workspaceBinds.TryGetValue(ws, out Dictionary<string, string>? layer) && layer is not null)
                {
                    var sortedKeys = new List<string>(layer.Count);
                    foreach (string k in layer.Keys)
                    {
                        string nk = EditorKeyPresets.NormalizeKey(k);
                        if (nk.Length > 0 && !sortedKeys.Contains(nk, StringComparer.Ordinal))
                            sortedKeys.Add(nk);
                    }
                    sortedKeys.Sort(StringComparer.Ordinal);

                    for (int k = 0; k < sortedKeys.Count; k++)
                    {
                        string key = sortedKeys[k];
                        if (TryGetNormalized(layer, key, out string cmd) && cmd.Length > 0)
                            writer.WriteString(key, cmd);
                    }
                }

                writer.WriteEndObject();
            }
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>
    /// Parse and strictly validate an exported editor setup JSON string.
    /// Returns <c>false</c> with a plain-English <paramref name="error"/> if the payload is malformed,
    /// references unknown/non-editor cvars, contains out-of-range values, or carries unsafe command strings.
    /// </summary>
    public static bool Import(
        string? json,
        out Dictionary<string, string> cvarValues,
        out Dictionary<EditorWorkspace, Dictionary<string, string>> workspaceBinds,
        out string? error)
        => Import(json, out cvarValues, out workspaceBinds, out _, out error);

    /// <summary>
    /// Parse and strictly validate an exported editor setup JSON string, also surfacing the imported
    /// <see cref="EditorKeyPreset"/>.
    /// </summary>
    public static bool Import(
        string? json,
        out Dictionary<string, string> cvarValues,
        out Dictionary<EditorWorkspace, Dictionary<string, string>> workspaceBinds,
        out EditorKeyPreset preset,
        out string? error)
    {
        cvarValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        workspaceBinds = new Dictionary<EditorWorkspace, Dictionary<string, string>>();
        preset = EditorKeyPreset.Vortex;

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Setup JSON is empty.";
            return false;
        }

        if (json.Length > MaxJsonLength)
        {
            error = $"Setup JSON exceeds maximum allowed size ({MaxJsonLength} bytes).";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8,
            });
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON syntax: {ex.Message}";
            return false;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Root JSON value must be an object.";
                return false;
            }

            // 1. Format & version header
            if (!root.TryGetProperty("format", out JsonElement formatEl)
                || formatEl.ValueKind != JsonValueKind.String
                || !string.Equals(formatEl.GetString(), FormatId, StringComparison.Ordinal))
            {
                error = $"Missing or unsupported setup format (expected \"{FormatId}\").";
                return false;
            }

            if (!root.TryGetProperty("version", out JsonElement versionEl)
                || versionEl.ValueKind != JsonValueKind.Number
                || !versionEl.TryGetInt32(out int version)
                || version != FormatVersion)
            {
                error = $"Unsupported setup version (expected {FormatVersion}).";
                return false;
            }

            // 2. Optional preset field
            if (root.TryGetProperty("preset", out JsonElement presetEl))
            {
                if (presetEl.ValueKind != JsonValueKind.String
                    || !EditorKeyPresets.TryParse(presetEl.GetString(), out EditorKeyPreset parsedPreset))
                {
                    error = "Invalid key layout preset value.";
                    return false;
                }
                preset = parsedPreset;
            }

            // 3. Cvars object (required)
            if (!root.TryGetProperty("cvars", out JsonElement cvarsEl)
                || cvarsEl.ValueKind != JsonValueKind.Object)
            {
                error = "Missing or invalid \"cvars\" object.";
                return false;
            }

            var parsedCvars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty prop in cvarsEl.EnumerateObject())
            {
                if (!EditorCvarRegistry.TryGet(prop.Name, out EditorCvarSpec spec))
                {
                    error = $"Unknown or disallowed cvar '{prop.Name}'. Only registered cl_editor_* cvars may be imported.";
                    return false;
                }

                if (prop.Value.ValueKind != JsonValueKind.String)
                {
                    error = $"Cvar '{prop.Name}' must have a string value.";
                    return false;
                }

                string val = prop.Value.GetString() ?? string.Empty;
                if (!spec.TryValidateValue(val, out string? valError))
                {
                    error = valError;
                    return false;
                }

                parsedCvars[spec.Name] = val;
            }

            if (parsedCvars.TryGetValue(EditorCvarRegistry.CvarKeyPreset, out string? presetCvar)
                && EditorKeyPresets.TryParse(presetCvar, out EditorKeyPreset cvarPreset))
            {
                if (!root.TryGetProperty("preset", out _))
                    preset = cvarPreset;
            }

            // 4. Binds object (required)
            if (!root.TryGetProperty("binds", out JsonElement bindsEl)
                || bindsEl.ValueKind != JsonValueKind.Object)
            {
                error = "Missing or invalid \"binds\" object.";
                return false;
            }

            var parsedBinds = new Dictionary<EditorWorkspace, Dictionary<string, string>>();
            foreach (JsonProperty wsProp in bindsEl.EnumerateObject())
            {
                if (!EditorWorkspaceInfo.TryParse(wsProp.Name, out EditorWorkspace ws))
                {
                    error = $"Unknown workspace '{wsProp.Name}' in \"binds\".";
                    return false;
                }

                if (wsProp.Value.ValueKind != JsonValueKind.Object)
                {
                    error = $"Workspace bind table for '{wsProp.Name}' must be an object.";
                    return false;
                }

                var table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty bindProp in wsProp.Value.EnumerateObject())
                {
                    if (bindProp.Name.Length > MaxKeyLength)
                    {
                        error = $"Key name '{bindProp.Name}' in '{wsProp.Name}' exceeds maximum length.";
                        return false;
                    }

                    string normKey = EditorKeyPresets.NormalizeKey(bindProp.Name);
                    if (normKey.Length == 0 || !IsSafeToken(normKey))
                    {
                        error = $"Invalid key name '{bindProp.Name}' in '{wsProp.Name}'.";
                        return false;
                    }

                    if (bindProp.Value.ValueKind != JsonValueKind.String)
                    {
                        error = $"Bind command for '{bindProp.Name}' in '{wsProp.Name}' must be a string.";
                        return false;
                    }

                    string cmd = (bindProp.Value.GetString() ?? string.Empty).Trim();
                    if (cmd.Length == 0)
                        continue;

                    if (cmd.Length > MaxCommandLength || !IsSafeCommand(cmd))
                    {
                        error = $"Bind command for '{bindProp.Name}' in '{wsProp.Name}' contains forbidden characters or is not an editor command.";
                        return false;
                    }

                    table[normKey] = cmd;
                }

                parsedBinds[ws] = table;
            }

            cvarValues = parsedCvars;
            workspaceBinds = parsedBinds;
            error = null;
            return true;
        }
    }

    private static EditorKeyPreset ResolvePresetFromCvar(string? raw)
        => EditorKeyPresets.TryParse(raw, out EditorKeyPreset parsed) ? parsed : EditorKeyPreset.Vortex;

    private static bool TryGetNormalized(
        IReadOnlyDictionary<string, string> layer,
        string normalizedKey,
        out string command)
    {
        if (layer.TryGetValue(normalizedKey, out string? direct))
        {
            command = direct?.Trim() ?? string.Empty;
            return true;
        }

        foreach ((string k, string v) in layer)
        {
            if (string.Equals(EditorKeyPresets.NormalizeKey(k), normalizedKey, StringComparison.OrdinalIgnoreCase))
            {
                command = v?.Trim() ?? string.Empty;
                return true;
            }
        }

        command = string.Empty;
        return false;
    }

    private static bool IsSafeToken(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsControl(c) || c == ';' || c == '"' || c == '\'')
                return false;
        }
        return true;
    }

    private static bool IsSafeCommand(string cmd)
    {
        for (int i = 0; i < cmd.Length; i++)
        {
            char c = cmd[i];
            if (char.IsControl(c) || c == ';' || c == '\r' || c == '\n')
                return false;
        }

        // Only allow editor_* or toggle cl_editor_* commands in imported editor bind layers.
        return cmd.StartsWith("editor_", StringComparison.OrdinalIgnoreCase)
            || cmd.StartsWith("toggle cl_editor_", StringComparison.OrdinalIgnoreCase);
    }
}

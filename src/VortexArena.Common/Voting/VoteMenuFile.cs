using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace VortexArena.Common.Voting;

/// <summary>What a <c>vote_menu.json</c> file says: the operator's own sections, which built-in ones to keep, and
/// changes to built-in tiles.</summary>
public sealed class VoteMenuFile
{
    public string Title { get; private set; } = "";

    /// <summary>The built-in sections to show; null = the file does not say, so all of them.</summary>
    public IReadOnlyList<string>? BuiltIn { get; private set; }

    public List<VoteSection> Sections { get; } = new();

    /// <summary>Changes to built-in tiles, by tile id.</summary>
    public Dictionary<string, Func<VoteTile, VoteTile>> Overrides { get; } = new(StringComparer.Ordinal);

    /// <summary>A file name inside the server's own folder: nothing that leads out of it.</summary>
    public static bool IsSafeName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 128 && name[0] is not ('/' or '.')
        && name.IndexOfAny(['\\', ':', '\0', '\n', '\r', '*', '?']) < 0
        && Array.TrueForAll(name.Split('/'), part => part.Length > 0 && part != "." && part != "..");

    /// <summary>
    /// Read the file. Null when it cannot be used at all, and then the built-in menu is. A bad tile or section is left
    /// out and the rest kept; every problem is described in <paramref name="problems"/> for the server's log.
    /// </summary>
    public static VoteMenuFile? Parse(string json, List<string> problems)
    {
        if (Encoding.UTF8.GetByteCount(json) > VoteMenuLimits.MaxBytes)
        {
            problems.Add($"the file is larger than {VoteMenuLimits.MaxBytes / 1024} KB");
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json.TrimStart('\uFEFF'), new JsonDocumentOptions
            {
                AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 16,
            });
        }
        catch (JsonException e)
        {
            problems.Add($"line {(e.LineNumber ?? 0) + 1}: this is not valid JSON");
            return null;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { problems.Add("the file must hold one { ... } object"); return null; }
            if (root.TryGetProperty("version", out JsonElement version)
                && !(version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int v) && v == 1))
            {
                problems.Add("\"version\" must be 1");
                return null;
            }

            var file = new VoteMenuFile { Title = VoteMenuLimits.Plain(Text(root, "title"), VoteMenuLimits.MaxTitle) };
            if (root.TryGetProperty("builtin", out JsonElement builtIn))
            {
                if (builtIn.ValueKind == JsonValueKind.Array) file.BuiltIn = Words(builtIn);
                else problems.Add("\"builtin\" must be a list; every built-in section is kept");
            }
            if (root.TryGetProperty("sections", out JsonElement sections)) file.ReadSections(sections, problems);
            if (root.TryGetProperty("override", out JsonElement overrides)) file.ReadOverrides(overrides, problems);
            return file;
        }
    }

    private void ReadSections(JsonElement sections, List<string> problems)
    {
        if (sections.ValueKind != JsonValueKind.Array) { problems.Add("\"sections\" must be a list"); return; }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var tileIds = new HashSet<string>(StringComparer.Ordinal);
        int index = -1, tileCount = 0;
        foreach (JsonElement element in sections.EnumerateArray())
        {
            string where = $"sections[{++index}]";
            if (element.ValueKind != JsonValueKind.Object) { problems.Add($"{where}: must be an object"); continue; }
            string id = Text(element, "id") ?? "";
            if (!VoteMenuLimits.IsId(id)) { problems.Add($"{where}: \"id\" must be 1 to 32 of a-z 0-9 _"); continue; }
            if (ids.Contains(id)) { problems.Add($"{where}: the id \"{id}\" is used twice"); continue; }
            string label = VoteMenuLimits.Plain(Text(element, "label"), VoteMenuLimits.MaxLabel);
            if (label.Length == 0) { problems.Add($"{where} ({id}): \"label\" is missing"); continue; }
            if (Sections.Count == VoteMenuLimits.MaxSections) { problems.Add($"{where} ({id}): more than {VoteMenuLimits.MaxSections} sections"); break; }
            if (!element.TryGetProperty("tiles", out JsonElement tiles) || tiles.ValueKind != JsonValueKind.Array)
            {
                problems.Add($"{where} ({id}): \"tiles\" must be a list");
                continue;
            }

            int order = 0;
            if (element.TryGetProperty("order", out JsonElement o) && !(o.ValueKind == JsonValueKind.Number && o.TryGetInt32(out order)))
                problems.Add($"{where} ({id}): \"order\" must be a whole number");

            var kept = new List<VoteTile>();
            int t = -1;
            foreach (JsonElement tileElement in tiles.EnumerateArray())
            {
                string at = $"{where}.tiles[{++t}]";
                if (tileCount == VoteMenuLimits.MaxTiles) { problems.Add($"{at}: more than {VoteMenuLimits.MaxTiles} tiles"); break; }
                if (ReadTile(tileElement, at, problems) is not { } tile) continue;
                if (!tileIds.Add(tile.Id)) { problems.Add($"{at}: the id \"{tile.Id}\" is used twice"); continue; }
                kept.Add(tile);
                tileCount++;
            }
            ids.Add(id);
            if (kept.Count > 0) Sections.Add(new VoteSection(id, label, order, kept));
        }
    }

    private static VoteTile? ReadTile(JsonElement e, string at, List<string> problems)
    {
        if (e.ValueKind != JsonValueKind.Object) { problems.Add($"{at}: must be an object"); return null; }
        string id = Text(e, "id") ?? "";
        if (!VoteMenuLimits.IsId(id)) { problems.Add($"{at}: \"id\" must be 1 to 32 of a-z 0-9 _"); return null; }
        at = $"{at} ({id})";
        string label = VoteMenuLimits.Plain(Text(e, "label"), VoteMenuLimits.MaxLabel);
        if (label.Length == 0) { problems.Add($"{at}: \"label\" is missing"); return null; }
        string command = (Text(e, "command") ?? "").Trim();
        if (!IsCommand(command))
        {
            problems.Add($"{at}: \"command\" must be one command, without ; $ or line breaks");
            return null;
        }

        var input = VoteInput.None;
        if (e.TryGetProperty("input", out JsonElement inputElement)
            && !(inputElement.ValueKind == JsonValueKind.String && TryName(inputElement.GetString(), out input)))
        {
            problems.Add($"{at}: \"input\" must be none, map, mode, player, team or number");
            return null;
        }

        var tile = new VoteTile { Id = id, Label = label, Command = command, Input = input };
        if (input == VoteInput.Number)
        {
            if (!Number(e, "min", 0f, out float min) || !Number(e, "max", 100f, out float max) || !Number(e, "step", 1f, out float step)
                || max < min || step <= 0f)
            {
                problems.Add($"{at}: a number needs \"min\" no larger than \"max\", and a \"step\" above 0");
                return null;
            }
            tile = tile with { Min = min, Max = max, Step = step };
        }
        return ReadRules(e, at, problems) is { } rules ? rules(tile) : null;
    }

    private void ReadOverrides(JsonElement overrides, List<string> problems)
    {
        if (overrides.ValueKind != JsonValueKind.Object) { problems.Add("\"override\" must be an object"); return; }
        foreach (JsonProperty entry in overrides.EnumerateObject())
        {
            string at = $"override.{VoteMenuLimits.Plain(entry.Name, VoteMenuLimits.MaxId)}";
            if (Overrides.Count == VoteMenuLimits.MaxTiles) { problems.Add($"{at}: too many"); return; }
            if (!VoteMenuLimits.IsId(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object) { problems.Add($"{at}: must be a tile id and an object"); continue; }
            if (entry.Value.TryGetProperty("command", out _) || entry.Value.TryGetProperty("input", out _))
            {
                problems.Add($"{at}: \"command\" and \"input\" of a built-in tile cannot be changed");
                continue;
            }
            string label = VoteMenuLimits.Plain(Text(entry.Value, "label"), VoteMenuLimits.MaxLabel);
            if (ReadRules(entry.Value, at, problems) is { } rules)
                Overrides[entry.Name] = tile => rules(label.Length > 0 ? tile with { Label = label } : tile);
        }
    }

    /// <summary>The fields a tile and an override share. Null when one is wrong: a rule that was meant to protect a
    /// vote must not quietly be left off it.</summary>
    private static Func<VoteTile, VoteTile>? ReadRules(JsonElement e, string at, List<string> problems)
    {
        string? text = Text(e, "text") is { } t ? VoteMenuLimits.Plain(t, VoteMenuLimits.MaxText) : null;
        string? icon = Text(e, "icon") is { } i ? VoteMenuLimits.Plain(i, VoteMenuLimits.MaxId) : null;
        float? pass = null, wait = null;
        int? minPlayers = null;
        VoteWho? who = null;
        bool? confirm = null, pin = null;
        IReadOnlyList<string>? modes = null;

        if (e.TryGetProperty("pass", out _))
        {
            if (!Number(e, "pass", 0f, out float p)) { problems.Add($"{at}: \"pass\" must be a number from 0.5 to 0.999"); return null; }
            pass = System.Math.Clamp(p, 0.5f, 0.999f);
        }
        if (e.TryGetProperty("wait", out _))
        {
            if (!Number(e, "wait", 0f, out float w) || w is < 0f or > 86400f) { problems.Add($"{at}: \"wait\" must be 0 to 86400 seconds"); return null; }
            wait = w;
        }
        if (e.TryGetProperty("min_players", out JsonElement m))
        {
            if (!(m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out int n) && n is >= 0 and <= 255)) { problems.Add($"{at}: \"min_players\" must be 0 to 255"); return null; }
            minPlayers = n;
        }
        if (e.TryGetProperty("who", out JsonElement whoElement))
        {
            if (!(whoElement.ValueKind == JsonValueKind.String && TryName(whoElement.GetString(), out VoteWho w))) { problems.Add($"{at}: \"who\" must be everyone, players or masters"); return null; }
            who = w;
        }
        if (e.TryGetProperty("modes", out JsonElement modesElement))
        {
            if (modesElement.ValueKind != JsonValueKind.Array) { problems.Add($"{at}: \"modes\" must be a list"); return null; }
            modes = Words(modesElement);
        }
        if (!Flag(e, "confirm", ref confirm) || !Flag(e, "pin", ref pin)) { problems.Add($"{at}: \"confirm\" and \"pin\" must be true or false"); return null; }

        return tile => tile with
        {
            Text = text ?? tile.Text, Icon = icon ?? tile.Icon, Pass = pass ?? tile.Pass, Wait = wait ?? tile.Wait,
            MinPlayers = minPlayers ?? tile.MinPlayers, Who = who ?? tile.Who, Modes = modes ?? tile.Modes,
            Confirm = confirm ?? tile.Confirm, Pin = pin ?? tile.Pin,
        };
    }

    /// <summary>One command and its arguments: nothing that could end it and start another, or read a setting.</summary>
    public static bool IsCommand(string command) =>
        command.Length is > 0 and <= VoteMenuLimits.MaxCommand && command.IndexOfAny([';', '$', '\n', '\r', '\0']) < 0;

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Number(JsonElement e, string name, float fallback, out float value)
    {
        value = fallback;
        return !e.TryGetProperty(name, out JsonElement element)
            || (element.ValueKind == JsonValueKind.Number && element.TryGetSingle(out value) && float.IsFinite(value));
    }

    private static bool Flag(JsonElement e, string name, ref bool? value)
    {
        if (!e.TryGetProperty(name, out JsonElement element)) return true;
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = element.GetBoolean();
        return true;
    }

    private static bool TryName<T>(string? name, out T value) where T : struct, Enum =>
        Enum.TryParse(name, ignoreCase: true, out value) && Enum.IsDefined(value) && !char.IsAsciiDigit(name![0]);

    private static List<string> Words(JsonElement list)
    {
        var words = new List<string>();
        foreach (JsonElement word in list.EnumerateArray())
            if (word.ValueKind == JsonValueKind.String && word.GetString() is { Length: > 0 and <= VoteMenuLimits.MaxId } s && words.Count < VoteMenuLimits.MaxModes)
                words.Add(s.ToLowerInvariant());
        return words;
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace VortexArena.Common.Voting;

/// <summary>A mode that can be voted for. <paramref name="Id"/> may be the operator's own name for a changed mode.</summary>
public readonly record struct VoteModeOption(string Id, string Label, string Text, string Icon);

/// <summary>The settings a vote menu is made from.</summary>
public sealed record VoteMenuSettings
{
    /// <summary><c>sv_vote_commands</c>: only what is in it gets a built-in tile.</summary>
    public IReadOnlyList<string> Commands { get; init; } = [];

    /// <summary><c>sv_vote_master_commands</c>, or empty when the server has no vote masters.</summary>
    public IReadOnlyList<string> MasterCommands { get; init; } = [];

    public IReadOnlyList<VoteModeOption> Modes { get; init; } = [];
    public IReadOnlyList<string> Maps { get; init; } = [];

    /// <summary>The mode being played: tiles for other modes are left out.</summary>
    public string Mode { get; init; } = "";
    public bool Teamplay { get; init; }

    public string Title { get; init; } = "";
    public string ServerName { get; init; } = "";
    public float ExtendMinutes { get; init; } = 5f;
    public float ReduceMinutes { get; init; } = 5f;
    public float TimeLimitMin { get; init; } = 5f;
    public float TimeLimitMax { get; init; } = 60f;

    /// <summary>Whether a command must be given arguments the menu knows no picker for, so that it cannot be a tile.</summary>
    public Func<string, bool> NeedsArguments { get; init; } = static _ => false;

    public VoteMenuFile? File { get; init; }

    /// <summary><c>sv_vote_menu_presets</c>: a tile id and its <c>"Label|icon|command"</c>.</summary>
    public IReadOnlyList<(string Id, string Value)> Presets { get; init; } = [];

    /// <summary><c>sv_vote_menu_hide</c>.</summary>
    public IReadOnlyList<string> Hide { get; init; } = [];
}

/// <summary>
/// Makes the vote menu. With no file and no presets it is a complete menu made from the vote settings the server already
/// has: one tile for each command players may vote for.
/// </summary>
public static class VoteMenuBuilder
{
    public const string ServerSection = "server";

    /// <summary>The section names <c>"builtin"</c> in the file may list, besides <see cref="ServerSection"/>.</summary>
    public static readonly IReadOnlyList<string> BuiltInSections = ["map", "match", "players", "modes"];

    public static VoteMenu Build(VoteMenuSettings s, int revision, List<string> problems)
    {
        var sections = new List<VoteSection>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (s.File is not null)
            foreach (VoteSection section in s.File.Sections)
            {
                sections.Add(section);
                foreach (VoteTile tile in section.Tiles) ids.Add(tile.Id);
            }

        // The order numbers leave room for an operator's section between two built-in ones.
        int order = 10;
        var server = new List<VoteTile>();
        foreach (var (id, label, tiles) in BuiltIn(s))
        {
            // The "server" section holds what players may vote for and nothing else shows, so the file cannot drop it by
            // leaving it out of "builtin"; sv_vote_menu_hide can.
            bool keep = id == ServerSection || s.File?.BuiltIn is not { } listed || listed.Contains(id);
            var shown = new List<VoteTile>();
            if (keep)
                foreach (VoteTile tile in tiles)
                {
                    if (s.Hide.Contains(tile.Id, StringComparer.OrdinalIgnoreCase)) continue;
                    VoteTile final = s.File?.Overrides.TryGetValue(tile.Id, out var change) == true ? change(tile) : tile;
                    // The operator's own tile of that name takes its place.
                    if (ids.Add(final.Id)) shown.Add(final);
                }
            if (id == ServerSection) server.AddRange(shown);
            else if (shown.Count > 0) sections.Add(new VoteSection(FreeId(id, sections), label, order, shown));
            order += 10;
        }

        foreach (var (id, value) in s.Presets)
            if (Preset(id, value, problems) is { } tile)
            {
                if (ids.Add(tile.Id)) server.Insert(server.TakeWhile(t => !t.BuiltIn).Count(), tile);
                else problems.Add($"preset {id}: the id is used already");
            }
        if (server.Count > 0) sections.Add(new VoteSection(FreeId(ServerSection, sections), "Server", 100, server));

        return Fit(new VoteMenu(revision, Title(s), Arrange(sections, s.Mode, problems)) { Maps = s.Maps, Modes = Modes(s) }, problems);
    }

    /// <summary>
    /// The menu of a server that sends none (a stock Xonotic server, or one with <c>sv_vote_menu 0</c>): the votes such
    /// servers usually allow. The client asks for them with <c>vote call</c>, and the server refuses what it does not allow.
    /// </summary>
    public static VoteMenu Fallback(bool teamplay, IReadOnlyList<string> maps, string serverName = "") =>
        Build(new VoteMenuSettings
        {
            Commands = ["gotomap", "nextmap", "restart", "endmatch", "extendmatchtime", "reducematchtime", "allready", "shuffleteams", "kick"],
            Teamplay = teamplay, Maps = maps, ServerName = serverName, ExtendMinutes = 0f, ReduceMinutes = 0f,
        }, 0, new List<string>());

    private static string Title(VoteMenuSettings s)
    {
        foreach (string title in new[] { s.Title, s.File?.Title ?? "", s.ServerName })
            if (VoteMenuLimits.Plain(title, VoteMenuLimits.MaxTitle) is { Length: > 0 } plain) return plain;
        return "";
    }

    private static List<VoteMode> Modes(VoteMenuSettings s) =>
        s.Modes.Select(m => new VoteMode(m.Id, VoteMenuLimits.Plain(m.Label, VoteMenuLimits.MaxLabel))).Take(VoteMenuLimits.MaxModes).ToList();

    private static string FreeId(string id, List<VoteSection> sections)
    {
        while (sections.Exists(x => x.Id == id)) id += "_";
        return id;
    }

    /// <summary>Drop what this mode does not have, put pinned tiles and sections in order, and keep to the limits.</summary>
    private static List<VoteSection> Arrange(List<VoteSection> sections, string mode, List<string> problems)
    {
        var arranged = new List<VoteSection>();
        int tiles = 0;
        foreach (VoteSection section in sections.OrderBy(x => x.Order))   // OrderBy keeps the order of equals
        {
            var kept = section.Tiles
                .Where(t => t.Modes.Count == 0 || t.Modes.Contains(mode, StringComparer.OrdinalIgnoreCase))
                .OrderByDescending(t => t.Pin).ToList();
            if (kept.Count == 0) continue;
            if (arranged.Count == VoteMenuLimits.MaxSections) { problems.Add($"more than {VoteMenuLimits.MaxSections} sections: \"{section.Label}\" is left out"); continue; }
            int room = VoteMenuLimits.MaxTiles - tiles;
            if (kept.Count > room)
            {
                problems.Add($"more than {VoteMenuLimits.MaxTiles} tiles: {kept.Count - room} of \"{section.Label}\" are left out");
                kept.RemoveRange(room, kept.Count - room);
                if (kept.Count == 0) continue;
            }
            tiles += kept.Count;
            arranged.Add(section with { Tiles = kept });
        }
        return arranged;
    }

    /// <summary>Leave out maps from the end until the message is small enough to send. A map left out can still be voted
    /// for by its name in the console.</summary>
    private static VoteMenu Fit(VoteMenu menu, List<string> problems)
    {
        // Every string costs its bytes and at most 5 more, and every tile fewer than 32 besides its strings.
        static int Size(string s) => Encoding.UTF8.GetByteCount(s) + 5;
        int size = 64 + Size(menu.Title);
        foreach (VoteSection section in menu.Sections)
        {
            size += Size(section.Id) + Size(section.Label) + 8;
            foreach (VoteTile tile in section.Tiles) size += Size(tile.Id) + Size(tile.Label) + Size(tile.Text) + Size(tile.Icon) + 32;
        }
        foreach (VoteMode mode in menu.Modes) size += Size(mode.Id) + Size(mode.Label);

        bool usesMaps = menu.AllTiles.Any(t => t.Input == VoteInput.Map);
        var maps = new List<string>();
        if (usesMaps)
            foreach (string map in menu.Maps)
            {
                if (map.Length is 0 or > VoteMenuLimits.MaxValue) continue;
                size += Size(map);
                if (size > VoteMenuLimits.MaxBytes)
                {
                    problems.Add($"the menu lists {maps.Count} of {menu.Maps.Count} maps: more do not fit in {VoteMenuLimits.MaxBytes / 1024} KB");
                    break;
                }
                maps.Add(map);
            }
        return menu with { Maps = maps, Modes = menu.AllTiles.Any(t => t.Input == VoteInput.Mode) ? menu.Modes : [] };
    }

    private static VoteTile? Preset(string id, string value, List<string> problems)
    {
        // "Label|icon|command"; the command may hold a | of its own.
        string[] parts = value.Split('|', 3);
        string label = VoteMenuLimits.Plain(parts[0], VoteMenuLimits.MaxLabel);
        if (!VoteMenuLimits.IsId(id)) problems.Add($"preset {VoteMenuLimits.Plain(id, VoteMenuLimits.MaxId)}: the id must be 1 to 32 of a-z 0-9 _");
        else if (parts.Length < 3 || label.Length == 0 || !VoteMenuFile.IsCommand(parts[2].Trim()))
            problems.Add($"preset {id}: sv_vote_menu_preset_{id} must be \"Label|icon|command\", with one command without ; or $");
        else
            return new VoteTile { Id = id, Label = label, Icon = VoteMenuLimits.Plain(parts[1], VoteMenuLimits.MaxId), Command = parts[2].Trim() };
        return null;
    }

    private static IEnumerable<(string Id, string Label, List<VoteTile> Tiles)> BuiltIn(VoteMenuSettings s)
    {
        var allowed = new List<string>();
        foreach (string command in s.Commands)
        {
            // map and chmap are other names for gotomap.
            string name = command.ToLowerInvariant() is "map" or "chmap" ? "gotomap" : command.ToLowerInvariant();
            if (!allowed.Contains(name)) allowed.Add(name);
        }
        var used = new HashSet<string>(StringComparer.Ordinal) { "votemode" };

        List<VoteTile> Take(params VoteTile[] tiles)
        {
            var kept = new List<VoteTile>();
            foreach (VoteTile tile in tiles)
            {
                used.Add(tile.Command);
                if (allowed.Contains(tile.Command)) kept.Add(tile);
            }
            return kept;
        }

        yield return ("map", "Map", Take(
            Tile("gotomap", "Change the map", "Ends this match", "map", VoteInput.Map),
            Tile("nextmap", "Choose the next map", "Played after this match", "nextmap", VoteInput.Map)));

        yield return ("match", "Match", Take(
            Tile("restart", "Restart the match", "Loads the map again", "restart"),
            Tile("endmatch", "End the match", "Ends it with the score as it is", "endmatch"),
            Tile("extendmatchtime", Minutes("Extend", s.ExtendMinutes, "Extend the match"), "More time on the clock", "extend"),
            Tile("reducematchtime", Minutes("Shorten", s.ReduceMinutes, "Shorten the match"), "Less time on the clock", "reduce"),
            Tile("allready", "Start now", "Ends the warmup", "ready")));

        var players = Take(
            Tile("shuffleteams", "Shuffle teams", "Mixes the teams at random", "shuffle"),
            Tile("kick", "Kick a player", "Removes them from the server", "kick", VoteInput.Player),
            Tile("kickban", "Ban a player", "They cannot come back for a while", "kick", VoteInput.Player),
            Tile("movetoauto", "Even out the teams", "Moves a player to the smaller team", "move", VoteInput.Player),
            Tile("rebalanceplayer", "Rebalance a player", "Moves a player where they fit best", "move", VoteInput.Player));
        if (!s.Teamplay) players.RemoveAll(t => t.Id is "shuffleteams" or "movetoauto" or "rebalanceplayer");
        foreach (string command in s.MasterCommands)
        {
            string name = command.ToLowerInvariant();
            if (!name.StartsWith("moveto", StringComparison.Ordinal) || !used.Add(name)) continue;
            string to = name["moveto".Length..];
            if (to is not ("red" or "blue" or "yellow" or "pink" or "spec") || (!s.Teamplay && to != "spec")) continue;
            players.Add(Tile(name, to == "spec" ? "Move to spectators" : $"Move to {to}", "Vote masters only", "move", VoteInput.Player)
                with { Who = VoteWho.Masters });
        }
        yield return ("players", "Players", players);

        var modes = new List<VoteTile>();
        if (allowed.Contains("votemode"))
            foreach (VoteModeOption mode in s.Modes)
            {
                string id = "mode_" + mode.Id.ToLowerInvariant();
                if (!VoteMenuLimits.IsId(id)) continue;
                modes.Add(new VoteTile
                {
                    Id = id, Label = VoteMenuLimits.Plain(mode.Label, VoteMenuLimits.MaxLabel), Text = VoteMenuLimits.Plain(mode.Text, VoteMenuLimits.MaxText),
                    Icon = mode.Icon, Command = "votemode " + mode.Id, BuiltIn = true,
                });
            }
        yield return ("modes", "Modes", modes);

        // What else may be voted for, so that nothing an administrator allows is out of reach here.
        var others = new List<VoteTile>();
        others.AddRange(Take(
            Tile("resetmatch", "Start the match over", "Scores and time go back to zero", "restart"),
            Tile("fraglimit", "Change the score limit", "Points needed to win; 0 for no limit", "score", VoteInput.Number) with { Max = 1000f, Step = 5f },
            Tile("timelimit", "Change the time limit", "Length of the match in minutes", "extend", VoteInput.Number)
                with { Min = s.TimeLimitMin, Max = System.Math.Max(s.TimeLimitMin, s.TimeLimitMax), Step = 1f },
            Tile("cointoss", "Toss a coin", "Heads or tails, told to everyone", "coin"),
            Tile("bots", "Add bots", "Computer players fill the match", "bots"),
            Tile("nobots", "Remove bots", "Only people play", "nobots")));
        foreach (string command in allowed)
            if (used.Add(command) && VoteMenuLimits.IsId(command) && !s.NeedsArguments(command))
                others.Add(Tile(command, VoteMenuLimits.Plain(command, VoteMenuLimits.MaxLabel), "", ""));
        yield return (ServerSection, "Server", others);
    }

    private static string Minutes(string verb, float minutes, string otherwise) =>
        minutes > 0f && float.IsFinite(minutes)
            ? $"{verb} by {minutes.ToString("0.#", CultureInfo.InvariantCulture)} minute{(minutes == 1f ? "" : "s")}"
            : otherwise;

    private static VoteTile Tile(string command, string label, string text, string icon, VoteInput input = VoteInput.None) =>
        new() { Id = command, Label = label, Text = text, Icon = icon, Command = command, Input = input, BuiltIn = true };
}

using System.Globalization;
using System.Text;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Common.Voting;

namespace VortexArena.Server;

/// <summary>
/// The server's side of "Call a vote": it writes the menu from the server's settings and <c>vote_menu.json</c>, says
/// which of it each player may use, and turns a player's choice into a vote. A client only ever names a tile and what
/// it picked; which command that means is looked up here, and never leaves the server.
/// </summary>
public sealed class VoteMenuController
{
    private const float CheckSeconds = 1f;
    private const string ChangedMessage = "The vote menu changed, try again.";

    // Never the same twice in one run of the server, so a choice made in the menu of the last map is always noticed.
    private static int s_revision;

    private readonly GameWorld _world;
    private readonly Dictionary<string, float> _readyAt = new(StringComparer.Ordinal);
    private string? _settings;
    private string? _fileRead;
    private VoteMenuFile? _file;
    private float _nextCheck;

    internal VoteMenuController(GameWorld world) => _world = world;

    /// <summary>Reads a file of the server's own folder, or returns null when there is none. Null = no files at all.</summary>
    public Func<string, string?>? ReadFile { get; set; }

    /// <summary>The player a client means by an id: the host sets it to the ids the network uses.</summary>
    public Func<int, Player?>? PlayerById { get; set; }

    /// <summary>Where problems with the file are told; the server's log when not set.</summary>
    public Action<string>? Report { get; set; }

    /// <summary>The menu, or null when the server offers none (<c>sv_vote_menu 0</c>).</summary>
    public VoteMenu? Menu { get; private set; }

    /// <summary>Make the menu again when a setting it depends on has changed. Cheap: looks once a second.</summary>
    public void Think()
    {
        float now = _world.Time;
        if (now < _nextCheck && _nextCheck - now <= CheckSeconds) return;
        _nextCheck = now + CheckSeconds;
        Refresh();
    }

    /// <summary>Read the file again and make the menu again (the <c>sv_vote_menu_reload</c> command).</summary>
    public void Reload()
    {
        _fileRead = null;
        _settings = null;
        Refresh();
    }

    public void Refresh()
    {
        string settings = Settings();
        if (settings == _settings) return;
        _settings = settings;
        if (!Cvars.Bool("sv_vote_menu")) { Menu = null; return; }

        ReadMenuFile();
        var problems = new List<string>();
        Menu = VoteMenuBuilder.Build(new VoteMenuSettings
        {
            Commands = Words("sv_vote_commands"),
            MasterCommands = Cvars.Bool("sv_vote_master") ? Words("sv_vote_master_commands") : [],
            Modes = _world.VotableModes(),
            Maps = VotableMaps(),
            Mode = _world.GameType?.NetName ?? "",
            Teamplay = _world.Teamplay.IsTeamGame,
            Title = Cvars.String("sv_vote_menu_title"),
            ServerName = Cvars.String("hostname"),
            ExtendMinutes = Cvars.FloatOr("timelimit_increment", 5f),
            ReduceMinutes = Cvars.FloatOr("timelimit_decrement", 5f),
            TimeLimitMin = Cvars.FloatOr("timelimit_min", 5f),
            TimeLimitMax = Cvars.FloatOr("timelimit_max", 60f),
            NeedsArguments = VoteController.NeedsArguments,
            File = _file,
            Presets = Words("sv_vote_menu_presets").Select(id => (id, Cvars.String("sv_vote_menu_preset_" + id))).ToList(),
            Hide = Words("sv_vote_menu_hide"),
        }, Interlocked.Increment(ref s_revision), problems);
        foreach (string problem in problems) Tell(problem);
    }

    private void ReadMenuFile()
    {
        string name = Cvars.String("sv_vote_menu_file");
        if (_fileRead == name) return;
        _fileRead = name;
        _file = null;
        if (name.Length == 0 || ReadFile is null) return;
        if (!VoteMenuFile.IsSafeName(name))
        {
            Tell($"sv_vote_menu_file \"{VoteMenuLimits.Plain(name, 64)}\" must be a file in the server's own folder; using the built-in menu");
            return;
        }

        string? text;
        try { text = ReadFile(name); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Tell($"{name}: cannot be read ({e.Message}); using the built-in menu");
            return;
        }
        if (text is null) return;   // no such file: the built-in menu, and nothing to complain about

        var problems = new List<string>();
        _file = VoteMenuFile.Parse(text, problems);
        foreach (string problem in problems) Tell($"{name}: {problem}");
        if (_file is null) Tell($"{name}: using the built-in menu");
    }

    private void Tell(string line)
    {
        if (Report is not null) Report(line);
        else VortexArena.Common.Diagnostics.Log.Warn($"[vote menu] {line}");
    }

    private string Settings()
    {
        var key = new StringBuilder();
        foreach (string cvar in (ReadOnlySpan<string>)["sv_vote_menu", "sv_vote_menu_file", "sv_vote_menu_title", "sv_vote_menu_presets",
            "sv_vote_menu_hide", "sv_vote_commands", "sv_vote_master", "sv_vote_master_commands", "sv_vote_gametype_options", "hostname",
            "timelimit_increment", "timelimit_decrement", "timelimit_min", "timelimit_max", "sv_vote_override_mostrecent", "g_maplist_mostrecent"])
            key.Append(Cvars.String(cvar)).Append('\n');
        foreach (string id in Words("sv_vote_menu_presets")) key.Append(Cvars.String("sv_vote_menu_preset_" + id)).Append('\n');
        return key.Append(_world.GameType?.NetName).ToString();
    }

    private static List<string> Words(string cvar) =>
        Cvars.String(cvar).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private List<string> VotableMaps()
    {
        bool recentToo = Cvars.Bool("sv_vote_override_mostrecent");
        return _world.Rotation.AllowedMaps()
            .Where(m => (recentToo || !MapRotation.IsRecent(m)) && _world.Rotation.CanListMap(m))
            .OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>What this player can call now, tile by tile.</summary>
    public VoteMenuState? StateFor(Player player)
    {
        if (Menu is not { } menu) return null;
        VoteController voting = _world.Voting;
        VoteTileState caller = VoteTileState.Ready;
        if (voting.CallRefusal(player) is { } refusal)
            caller = !voting.Active && voting.WaitTimeOf(player) > _world.Time && refusal.Contains("have to wait", StringComparison.Ordinal)
                ? VoteTileState.WaitUntil(voting.WaitTimeOf(player))
                : VoteTileState.Refused(VoteMenuLimits.Plain(refusal, VoteMenuLimits.MaxText));
        return new VoteMenuState(menu.Revision, _world.Time, caller, menu.AllTiles.Select(tile => TileState(player, tile)).ToList());
    }

    private VoteTileState TileState(Player player, VoteTile tile)
    {
        if (tile.MinPlayers > _world.Clients.HumanCount) return VoteTileState.Hidden;
        if (tile.Command.Equals("allready", StringComparison.OrdinalIgnoreCase) && !_world.Warmup.WarmupStage) return VoteTileState.Hidden;
        if (tile.Who == VoteWho.Masters && !_world.Voting.IsMaster(player))
            return tile.BuiltIn ? VoteTileState.Hidden : VoteTileState.Refused("Only vote masters can call this");
        if (tile.Who == VoteWho.Players && !_world.Voting.IsPlayer(player))
            return VoteTileState.Refused("Only players in the match can call this");
        if (_readyAt.TryGetValue(tile.Id, out float ready) && ready > _world.Time) return VoteTileState.WaitUntil(ready);
        return VoteTileState.Ready;
    }

    /// <summary>
    /// A player picked a tile. Returns what to tell them when no vote was called, or null when it was.
    /// </summary>
    /// <param name="menuChanged">They picked from a menu that is no longer the server's: send them the new one.</param>
    public string? Call(Player player, VoteMenuCall call, out bool menuChanged)
    {
        Refresh();
        menuChanged = false;
        if (Menu is not { } menu) return "^1This server has no vote menu.";
        if (call.Revision != menu.Revision || menu.Tile(call.TileId) is not { } tile)
        {
            menuChanged = true;
            return "^1" + ChangedMessage;
        }

        VoteTileState state = TileState(player, tile);
        switch (state.Status)
        {
            case VoteTileStatus.Hidden: return "^1This vote is not available now.";
            case VoteTileStatus.NotAllowed: return $"^1{state.Reason}.";
            case VoteTileStatus.Waiting:
                return $"^1This vote can be called again in ^2{MathF.Ceiling(state.Until - _world.Time).ToString("0", CultureInfo.InvariantCulture)}^1 seconds.";
        }

        if (!Resolve(tile, call.Value, out string argument, out string shown, out string error)) return "^1" + error;

        string command = argument.Length > 0 ? tile.Command + " " + argument : tile.Command;
        string label = shown.Length > 0 ? $"{tile.Label}: ^7{shown}" : tile.Label;
        // A tile the server made itself is only a picture of sv_vote_commands, which may have changed since.
        string? whitelist = !tile.BuiltIn ? null
            : Cvars.String("sv_vote_commands") + (tile.Who == VoteWho.Masters ? " " + Cvars.String("sv_vote_master_commands") : "");
        if (_world.Voting.CallFromMenu(player, command, label, tile.Pass, whitelist) is { } refusal) return refusal;
        if (tile.Wait > 0f) _readyAt[tile.Id] = _world.Time + tile.Wait;
        return null;
    }

    /// <summary>Check what the player picked against what the tile asks for. Only something the server knows gets
    /// through, written the server's own way: never the player's text.</summary>
    private bool Resolve(VoteTile tile, string value, out string argument, out string shown, out string error)
    {
        argument = shown = error = "";
        if (value.Length > VoteMenuLimits.MaxValue) { error = "That choice is not valid."; return false; }
        switch (tile.Input)
        {
            case VoteInput.None:
                if (value.Length == 0) return true;
                error = "This vote takes no choice.";
                return false;

            case VoteInput.Map:
                if (_world.Rotation.AllowedMaps().FirstOrDefault(m => m.Equals(value, StringComparison.OrdinalIgnoreCase)) is not { } known)
                {
                    error = "This map is not available on this server.";
                    return false;
                }
                if (_world.Voting.ValidateMap(known, false, out error) is not { Length: > 0 } map) { error = VoteMenuLimits.Plain(error, 160); return false; }
                argument = shown = map;
                return true;

            case VoteInput.Mode:
                foreach (VoteModeOption mode in _world.VotableModes())
                    if (mode.Id.Equals(value, StringComparison.OrdinalIgnoreCase))
                    {
                        argument = mode.Id;
                        shown = mode.Label;
                        return true;
                    }
                error = "This mode is not available on this server.";
                return false;

            case VoteInput.Player:
                Player? player = null;
                if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int id))
                    player = PlayerById is not null ? PlayerById(id) : _world.Clients.Players.FirstOrDefault(p => p.Index == id);
                if (player is null || !_world.Clients.Players.Contains(player)) { error = "That player is no longer here."; return false; }
                argument = "#" + player.Index.ToString(CultureInfo.InvariantCulture);
                shown = player.NetName;
                return true;

            case VoteInput.Team:
                if (_world.Teamplay.IsTeamGame)
                    foreach (int team in _world.Teamplay.ActiveTeams)
                        if (Teams.Name(team).Equals(value, StringComparison.OrdinalIgnoreCase))
                        {
                            argument = Teams.Name(team).ToLowerInvariant();
                            shown = Teams.Name(team);
                            return true;
                        }
                error = "There is no such team in this match.";
                return false;

            case VoteInput.Number:
                if (!float.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out float number)
                    || !float.IsFinite(number) || number < tile.Min || number > tile.Max || !OnStep(number, tile))
                {
                    error = string.Create(CultureInfo.InvariantCulture, $"Pick a number from {tile.Min:0.###} to {tile.Max:0.###}, in steps of {tile.Step:0.###}.");
                    return false;
                }
                argument = shown = number.ToString("0.###", CultureInfo.InvariantCulture);
                return true;
        }
        error = "That choice is not valid.";
        return false;
    }

    private static bool OnStep(float number, VoteTile tile)
    {
        double steps = ((double)number - tile.Min) / tile.Step;
        return System.Math.Abs(steps - System.Math.Round(steps)) < 0.001;
    }
}

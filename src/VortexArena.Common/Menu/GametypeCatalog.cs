using System;
using System.Collections.Generic;
using VortexArena.Common.Gameplay;

namespace VortexArena.Common.Menu;

/// <summary>Who plays against whom.</summary>
public enum GametypeFormat { FreeForAll, Teams, Duel, CoOp, Solo, HiddenRoles, Tool }

/// <summary>What a pill on the mode card tells, which also decides its colour.</summary>
public enum GametypePillKind { Format, Objective, Goal, Time }

/// <summary>One key rule of a mode, short enough to read at a glance.</summary>
public readonly record struct GametypePill(GametypePillKind Kind, string Text);

/// <summary>What a player wants to know about a mode before starting a match in it.</summary>
/// <param name="NetName">The mode's short name, as in <c>GameType.NetName</c>.</param>
/// <param name="Format">Who plays against whom.</param>
/// <param name="Objective">What to do, in two to four words.</param>
/// <param name="Goal">What ends the match before the time is up, with the game's stock settings; empty when only the clock does.</param>
/// <param name="Minutes">The stock time limit; 0 when there is none. A map or a server config may set another.</param>
/// <param name="Summary">One line, for a tooltip or a list.</param>
/// <param name="Description">Two or three sentences on how the mode plays.</param>
public sealed record GametypeInfo(string NetName, GametypeFormat Format, string Objective, string Goal, int Minutes, string Summary, string Description)
{
    public string FormatText => Format switch
    {
        GametypeFormat.Teams => "Teams",
        GametypeFormat.Duel => "1 vs 1",
        GametypeFormat.CoOp => "Co-op",
        GametypeFormat.Solo => "Solo",
        GametypeFormat.HiddenRoles => "Hidden roles",
        GametypeFormat.Tool => "Not a match",
        _ => "Free for all",
    };

    /// <summary>The key rules, in the order the card shows them.</summary>
    public IReadOnlyList<GametypePill> Pills
    {
        get
        {
            var pills = new List<GametypePill>(4);
            if (Objective.Length > 0) pills.Add(new(GametypePillKind.Objective, Objective));
            pills.Add(new(GametypePillKind.Format, FormatText));
            if (Goal.Length > 0) pills.Add(new(GametypePillKind.Goal, Goal));
            if (Minutes > 0) pills.Add(new(GametypePillKind.Time, $"{Minutes} min"));
            return pills;
        }
    }
}

/// <summary>
/// The descriptions of all game modes, in one place. Modes that the menus hide are here as well: a server can still run
/// them. Every registered mode needs an entry, which a test checks.
/// </summary>
public static class GametypeCatalog
{
    private static readonly Dictionary<string, GametypeInfo> s_byName = Index(
        new("dm", GametypeFormat.FreeForAll, "Frag everyone", "30 frags", 15,
            "Everyone for themselves. Most frags wins.",
            "Every player for themselves. Grab weapons, armor and power-ups, stay on the move and frag anyone you see. The first to reach the frag limit wins."),
        new("tdm", GametypeFormat.Teams, "Outfrag the other team", "50 points", 15,
            "Work with your team to outfrag the other side.",
            "Every enemy you frag scores for your team, and fragging a teammate costs a point. Hold the strong weapons and armor together: a team that controls the items controls the match."),
        new("ctf", GametypeFormat.Teams, "Steal their flag", "10 captures", 20,
            "Take the enemy flag back to your own base.",
            "Break into the enemy base, grab their flag and carry it home. A capture only counts while your own flag is at your base, so someone has to defend it."),
        new("ca", GametypeFormat.Teams, "Wipe out the other team", "10 rounds", 20,
            "One life per round, every weapon in hand.",
            "Short rounds with one life each. Everyone starts with all weapons, full ammo and plenty of armor, and there is nothing to pick up. The last team standing takes the round."),
        new("freezetag", GametypeFormat.Teams, "Freeze them all", "10 rounds", 20,
            "Freeze the enemy team, thaw your own.",
            "Fragged players freeze where they fall. Stand next to a frozen teammate to thaw them, and freeze the whole enemy team to win the round."),
        new("mayhem", GametypeFormat.FreeForAll, "Deal the most damage", "1000 points", 15,
            "All weapons, no pickups, and damage scores.",
            "Everyone has every weapon from the start and there is nothing to collect. Damage counts as well as frags, so every hit moves you up the board."),
        new("tmayhem", GametypeFormat.Teams, "Deal the most damage", "1500 points", 20,
            "Mayhem in teams: all weapons, and damage scores.",
            "Mayhem with teammates. Everyone has every weapon from the start, there is nothing to collect, and all the damage and frags you deal add to your team's score."),
        new("ka", GametypeFormat.FreeForAll, "Carry the ball", "30 points", 20,
            "Hold the ball to score with your frags.",
            "One ball, and everybody wants it. Frags score while you carry the ball, and so does fragging whoever has it. Pick it up and the whole arena comes for you."),
        new("tka", GametypeFormat.Teams, "Keep the ball", "50 points", 15,
            "Your team's frags score while it has the ball.",
            "While someone on your team carries the ball, every frag your team makes scores. Protect your carrier, and hunt theirs."),
        new("kh", GametypeFormat.Teams, "Bring all keys together", "1000 points", 20,
            "Gather all the keys to win the round.",
            "Each team starts a round with one key. Take the keys of the other teams, then bring all the carriers on your team together to score big before anyone breaks you up."),
        new("lms", GametypeFormat.FreeForAll, "Outlive everyone", "5 lives each", 20,
            "Everyone has a few lives. The last one alive wins.",
            "You start with a full set of weapons and a handful of lives, and there is nothing to pick up. Lose them all and you are out. The last player left wins."),
        new("dom", GametypeFormat.Teams, "Hold control points", "200 points", 20,
            "Capture control points and keep them.",
            "Touch a control point to claim it for your team. Points you hold keep scoring until the enemy takes them, so spread out, defend and strike where they are weak."),
        new("duel", GametypeFormat.Duel, "Beat one opponent", "", 10,
            "One against one. Most frags when time runs out wins.",
            "Two players, one arena and no one else to blame. Time the armor and health, control the map and out-think your opponent until the clock runs out."),
        new("as", GametypeFormat.Teams, "Attack or defend", "2 rounds", 20,
            "Fight through the objectives, then swap sides.",
            "Attackers push through a chain of objectives to the last one while defenders hold them off. Then the teams swap sides, and the new attackers have to beat that time."),
        new("ons", GametypeFormat.Teams, "Destroy the generator", "1 round", 20,
            "Link control points and bring down the enemy generator.",
            "Capture control points to build a chain from your base to the enemy's. Once you are linked, their generator loses its shield: destroy it to win."),
        new("nb", GametypeFormat.Teams, "Score goals", "5 goals", 20,
            "Football and basketball, with guns.",
            "Get the ball into the enemy goal. Carry it, pass it or shoot it across the field, and stop the other team by any means you have."),
        new("inv", GametypeFormat.CoOp, "Survive the monsters", "50 points", 20,
            "Fight off waves of monsters.",
            "Monsters attack in waves that get tougher as you go. Players cannot hurt each other, but you still compete: whoever takes down the most monsters leads the board."),
        new("surv", GametypeFormat.HiddenRoles, "Find the hunters", "12 points", 20,
            "Some players are secret hunters. Trust no one.",
            "A few players are secretly hunters, and only they know who. Hunters pick off the survivors, survivors work out who to shoot. Fragging one of your own side costs you."),
        new("cts", GametypeFormat.Solo, "Set the fastest time", "", 20,
            "From start to finish as fast as you can.",
            "You against the clock, from the start line to the finish. Use speed jumps, ramps and rocket jumps to find a faster line, and try again as often as you like."),
        new("rc", GametypeFormat.FreeForAll, "Finish the laps first", "7 laps", 20,
            "Race for the finish, and shoot whoever is ahead.",
            "Laps around a track against other players, who are free to shoot you off your line. A qualifying session sets the starting order, then the first across the finish wins."),
        new("editor", GametypeFormat.Tool, "Build a map", "", 0,
            "Build and change maps from inside the game.",
            "Not a match, but a workshop. Fly around a map, place and change what is in it, and try it out on the spot. There is no score and no clock."));

    public static IReadOnlyCollection<GametypeInfo> All => s_byName.Values;

    /// <summary>The entry of a mode by its short name ("ft" is taken for "freezetag"), or null for a mode this game does not know.</summary>
    public static GametypeInfo? For(string? netName)
    {
        if (string.IsNullOrEmpty(netName)) return null;
        if (netName.Equals("ft", StringComparison.OrdinalIgnoreCase)) netName = "freezetag";
        return s_byName.GetValueOrDefault(netName);
    }

    /// <summary>The entry of a mode, or what the mode says of itself when it is one this list does not have (from a mod).</summary>
    public static GametypeInfo Of(GameType mode) => For(mode.NetName) ?? new(mode.NetName, mode.TeamGame ? GametypeFormat.Teams : GametypeFormat.FreeForAll,
        "", "", 0, mode.MenuSummary ?? "", mode.MenuDescription ?? mode.MenuSummary ?? "");

    private static Dictionary<string, GametypeInfo> Index(params GametypeInfo[] modes)
    {
        var byName = new Dictionary<string, GametypeInfo>(modes.Length, StringComparer.OrdinalIgnoreCase);
        foreach (GametypeInfo m in modes) byName.Add(m.NetName, m);
        return byName;
    }
}

/// <summary>
/// Which mode the card in the menu describes: the one that the pointer or the keyboard went to last, else the chosen
/// one. Pointer and focus leave rows in any order, so a row can only take back its own claim.
/// </summary>
public sealed class GametypeSpotlight
{
    private string _hovered = "", _focused = "";
    private bool _pointerLast;

    public string Chosen { get; private set; } = "";
    public string Shown
    {
        get
        {
            (string first, string second) = _pointerLast ? (_hovered, _focused) : (_focused, _hovered);
            return first.Length > 0 ? first : second.Length > 0 ? second : Chosen;
        }
    }

    /// <summary>A new choice is shown at once, whatever else was pointed at before.</summary>
    public void Choose(string mode) => (Chosen, _hovered, _focused) = (mode, "", "");

    public void Hover(string mode, bool on)
    {
        if (on) (_hovered, _pointerLast) = (mode, true);
        else if (_hovered == mode) _hovered = "";
    }

    public void Focus(string mode, bool on)
    {
        if (on) (_focused, _pointerLast) = (mode, false);
        else if (_focused == mode) _focused = "";
    }
}

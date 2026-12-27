using System;
using System.Collections.Generic;
using System.Linq;

namespace VortexArena.Common.Menu;

public enum TeamChoiceKind { Auto, Team, Spectate, Close }

/// <summary>One thing the player can do on the team selection screen. <see cref="Team"/> is 0 except for a team.</summary>
public readonly record struct TeamChoice(TeamChoiceKind Kind, int Team = 0);

public enum TeamGate
{
    Open,
    /// <summary>The local player is on it.</summary>
    Current,
    /// <summary>It has more players than another. The server decides whether that is allowed, so it can be pressed.</summary>
    Uneven,
    /// <summary>It has more players than another, and the server is known to refuse that.</summary>
    Unbalances,
    /// <summary>Teams are locked, or the server said this team takes nobody.</summary>
    Locked,
    /// <summary>The match has as many players as it takes.</summary>
    Full,
}

/// <summary>What pressing something comes to. A refused choice keeps the screen open and says why.</summary>
public readonly record struct TeamSelectResult(bool Accepted, string Command, string Refusal = "");

/// <summary>A box in the unit of the window it was laid out for.</summary>
public readonly record struct TeamBox(float X, float Y, float W, float H)
{
    public float Right => X + W;
    public float Bottom => Y + H;
    public float CentreX => X + W * 0.5f;
}

/// <summary>Where everything on the screen goes. The lists are in the order of the teams.</summary>
public sealed record TeamSelectLayout(TeamBox Ribbon, TeamBox RibbonCentre, IReadOnlyList<TeamBox> RibbonTeams,
    TeamBox Prompt, TeamBox Auto, IReadOnlyList<TeamBox> Teams, TeamBox Hints)
{
    /// <summary>The share of the window that is covered, 0 to 1.</summary>
    public float Covered(float width, float height) =>
        (Area(Ribbon) + Area(Prompt) + Area(Auto) + Teams.Sum(Area) + Area(Hints)) / (width * height);

    private static float Area(TeamBox b) => b.W * b.H;
}

/// <summary>
/// The rules of the team selection screen: which teams can be joined, which key does what, where things go for two, three
/// or four teams, and the command each choice sends. The server has the last word on every pick; what is refused here is
/// only what it is known to refuse.
/// </summary>
public sealed class TeamSelectModel
{
    private readonly Func<string, string> _tr;
    public MatchSnapshot Match { get; }
    public IReadOnlyList<MatchTeam> Teams => Match.Teams;

    public TeamSelectModel(MatchSnapshot match, Func<string, string>? tr = null)
    {
        Match = match;
        _tr = tr ?? (static s => s);
    }

    // ---------------------------------------------------------------------------------------------- the rules

    /// <summary>A team's players without the local one: the server leaves out whoever is choosing when it compares.</summary>
    public int Others(MatchTeam team) => System.Math.Max(0, team.Players - (team.Id == Match.LocalTeam ? 1 : 0));

    private IEnumerable<MatchTeam> Joinable => Teams.Where(t => t.Joinable);
    private int Fewest => Joinable.Select(Others).DefaultIfEmpty(0).Min();

    // Someone who plays already takes no further place.
    private bool Full => Match.PlayerLimit > 0 && Match.LocalTeam == 0 && Match.Players >= Match.PlayerLimit;

    public TeamGate Gate(int team)
    {
        if (Teams.FirstOrDefault(t => t.Id == team) is not { } at) return TeamGate.Locked;
        if (Match.LocalTeam == team) return TeamGate.Current;
        if (Match.TeamsLocked || !at.Joinable) return TeamGate.Locked;
        if (Full) return TeamGate.Full;
        // In the warmup the teams may be uneven, as on the server.
        if (Match.Warmup || Match.KeepsBalance == false || Others(at) <= Fewest) return TeamGate.Open;
        return Match.KeepsBalance == true ? TeamGate.Unbalances : TeamGate.Uneven;
    }

    public static bool Blocks(TeamGate gate) => gate is TeamGate.Unbalances or TeamGate.Locked or TeamGate.Full;

    /// <summary>Why auto-join cannot be used now; empty when it can.</summary>
    public string AutoRefusal => Match.TeamsLocked ? _tr("Teams are locked") : Full ? _tr("The match is full")
        : Teams.Count > 0 && !Joinable.Any() ? _tr("No team takes players now") : "";

    /// <summary>The team auto-join is sure to pick; 0 when several are equally small and the server chooses by strength.</summary>
    public int AutoTeam
    {
        get
        {
            List<MatchTeam> best = Joinable.Where(t => Others(t) == Fewest).ToList();
            if (best.Any(t => t.Id == Match.LocalTeam)) return Match.LocalTeam;
            return best.Count == 1 ? best[0].Id : 0;
        }
    }

    public TeamSelectResult Choose(TeamChoice choice)
    {
        switch (choice.Kind)
        {
            case TeamChoiceKind.Auto:
                return AutoRefusal is { Length: > 0 } why ? new(false, "", why)
                    // A mode without teams refuses selectteam, and there is nothing to pick.
                    : new(true, Teams.Count == 0 ? "cmd join" : "cmd selectteam auto; cmd join");
            case TeamChoiceKind.Team:
                TeamGate gate = Gate(choice.Team);
                if (Blocks(gate)) return new(false, "", Status(choice.Team));
                return new(true, gate == TeamGate.Current ? "" : $"cmd selectteam {Gameplay.Teams.Name(choice.Team).ToLowerInvariant()}; cmd join");
            case TeamChoiceKind.Spectate:
                return new(true, Match.Spectating ? "" : "cmd spectate");
            default:
                return new(true, "");
        }
    }

    // ----------------------------------------------------------------------------------------------- the keys

    public const char Escape = '\u001b';

    /// <summary>What a key does: Space, Enter or 1 joins, 2 to 5 are the teams from left to right, S watches, Escape closes.</summary>
    public TeamChoice? ForKey(char key) => char.ToLowerInvariant(key) switch
    {
        ' ' or '\r' or '\n' or '1' => new TeamChoice(TeamChoiceKind.Auto),
        's' => new TeamChoice(TeamChoiceKind.Spectate),
        Escape => new TeamChoice(TeamChoiceKind.Close),
        >= '2' and <= '5' and var digit when digit - '2' < Teams.Count => new TeamChoice(TeamChoiceKind.Team, Teams[digit - '2'].Id),
        _ => null,
    };

    /// <summary>The key shown on a team's banner.</summary>
    public string KeyOf(int team)
    {
        for (int i = 0; i < Teams.Count; i++)
            if (Teams[i].Id == team) return (i + 2).ToString();
        return "";
    }

    // ---------------------------------------------------------------------------------------------- the words

    /// <summary>The line under a team's name.</summary>
    public string Status(int team)
    {
        switch (Gate(team))
        {
            case TeamGate.Current: return _tr("Your team");
            case TeamGate.Locked: return _tr(Match.TeamsLocked ? "Teams are locked" : "Locked");
            case TeamGate.Full: return _tr("The match is full");
            case TeamGate.Unbalances:
                return Teams.Count == 2 ? string.Format(_tr("Locked, would make it {0}"), CountsWith(team)) : _tr("Locked, others need players");
            case TeamGate.Uneven:
                return Teams.Count == 2 ? string.Format(_tr("Would make it {0}"), CountsWith(team)) : _tr("Others need players");
        }
        int missing = Joinable.Select(Others).DefaultIfEmpty(0).Max() - Others(Teams.First(t => t.Id == team));
        return missing <= 0 ? _tr("Open") : missing == 1 ? _tr("Needs 1 player") : string.Format(_tr("Needs {0} players"), missing);
    }

    /// <summary>The line under "Auto-join".</summary>
    public string AutoStatus
    {
        get
        {
            if (AutoRefusal is { Length: > 0 } why) return why;
            if (Teams.Count == 0) return _tr("Into the match");
            int team = AutoTeam;
            if (team == 0) return _tr("Picks a team for you");
            string name = _tr(Gameplay.Teams.Name(team));
            if (team == Match.LocalTeam) return string.Format(_tr("Keeps you on {0}"), name);
            return Teams.Count == 2 ? string.Format(_tr("To {0}, makes it {1}"), name, CountsWith(team)) : string.Format(_tr("To {0}"), name);
        }
    }

    /// <summary>The line over the banners: what the player is doing now.</summary>
    public string Prompt => Match.LocalTeam != 0 && Teams.Count > 0
        ? string.Format(_tr("You are on {0}. Pick another team, or go back."), _tr(Gameplay.Teams.Name(Match.LocalTeam)))
        : Match.Watching.Length > 0 ? string.Format(_tr("You are watching {0}. Pick a side when you are ready."), Match.Watching)
        : _tr("Pick a side when you are ready.");

    /// <summary>The caption of the quick action on S.</summary>
    public string SpectateLabel => _tr(Match.Spectating ? "Keep watching" : "Spectate");

    /// <summary>How even the teams are, for the ribbon.</summary>
    public string Balance
    {
        get
        {
            if (Match.TeamsLocked) return _tr("Teams are locked");
            if (Teams.Count == 0) return "";
            int gap = Teams.Max(t => t.Players) - Teams.Min(t => t.Players);
            return _tr(gap == 0 ? "Teams are even" : gap == 1 ? "Nearly even" : "Uneven teams");
        }
    }

    /// <summary>The sizes of the teams in their order once the local player is on <paramref name="team"/>: "5 v 5".</summary>
    private string CountsWith(int team) => string.Join(" v ", Teams.Select(t => Others(t) + (t.Id == team ? 1 : 0)));

    /// <summary>"Toxic, Nyx +2": as many names as asked for, then how many more there are.</summary>
    public static string TopPlayers(MatchTeam team, int names = 2)
    {
        List<string> shown = team.Top.Take(names).ToList();
        int more = team.Players - shown.Count;
        return string.Join(", ", shown) + (shown.Count > 0 && more > 0 ? $" +{more}" : "");
    }

    // ------------------------------------------------------------------------------------------- the geometry

    private const float RibbonWide = 1560f, RibbonHigh = 74f, RibbonTop = 22f, CentreWide = 360f, Side = 24f;
    private const float AutoWide = 400f, AutoHigh = 136f, TeamWide = 370f, TeamHigh = 116f, Gap = 14f;
    private const float RowBottom = 92f, HintsHigh = 40f, HintsBottom = 26f, HintsWide = 760f, PromptHigh = 36f, PromptWide = 860f;

    /// <summary>How many of the teams go left of Auto-join, and left of the clock on the ribbon.</summary>
    public static int OnLeft(int teams) => (teams + 1) / 2;

    /// <summary>
    /// The screen for a window of the given size, with <paramref name="scale"/> window units to one design unit. Auto-join
    /// is always in the middle; with three teams the place of the fourth stays empty. A window too narrow for the row
    /// gets a narrower one.
    /// </summary>
    public static TeamSelectLayout Layout(float width, float height, float scale, int teams)
    {
        teams = System.Math.Clamp(teams, 0, 4);
        int left = OnLeft(teams);
        float room = System.Math.Max(1f, width - 2f * Side * scale), middle = width * 0.5f;

        float ribbon = System.Math.Min(RibbonWide * scale, room), centre = System.Math.Min(CentreWide * scale, ribbon * 0.34f);
        float high = RibbonHigh * scale, top = RibbonTop * scale;
        float part = left == 0 ? 0f : (ribbon - centre) * 0.5f / left;
        var onRibbon = new List<TeamBox>();
        for (int i = 0; i < teams; i++)
            onRibbon.Add(new TeamBox(i < left ? middle - centre * 0.5f - (left - i) * part : middle + centre * 0.5f + (i - left) * part, top, part, high));

        float need = (AutoWide + left * 2f * (TeamWide + Gap)) * scale, squeeze = System.Math.Min(1f, room / need);
        float auto = AutoWide * scale * squeeze, team = TeamWide * scale * squeeze, gap = Gap * scale * squeeze;
        float bottom = height - RowBottom * scale, autoHigh = AutoHigh * scale, teamHigh = TeamHigh * scale;
        float teamTop = bottom - (autoHigh + teamHigh) * 0.5f;
        var banners = new List<TeamBox>();
        for (int i = 0; i < teams; i++)
            banners.Add(new TeamBox(i < left ? middle - auto * 0.5f - (left - i) * (team + gap) : middle + auto * 0.5f + gap + (i - left) * (team + gap), teamTop, team, teamHigh));

        float prompt = System.Math.Min(PromptWide * scale, room), hints = System.Math.Min(HintsWide * scale, room);
        return new TeamSelectLayout(
            new TeamBox(middle - ribbon * 0.5f, top, ribbon, high),
            new TeamBox(middle - centre * 0.5f, top, centre, high), onRibbon,
            new TeamBox(middle - prompt * 0.5f, bottom - autoHigh - (PromptHigh + 14f) * scale, prompt, PromptHigh * scale),
            new TeamBox(middle - auto * 0.5f, bottom - autoHigh, auto, autoHigh), banners,
            new TeamBox(middle - hints * 0.5f, height - (HintsBottom + HintsHigh) * scale, hints, HintsHigh * scale));
    }
}

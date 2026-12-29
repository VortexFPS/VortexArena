using System;
using System.Globalization;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net.Replay;

/// <summary>
/// The words for a match event on the replay bar: the hover line ("0:42 Lion fragged Toxic (Vortex)"), the filter
/// list's kind names, and the HUD icon an event is drawn with. Godot-free so it is tested; the strip supplies player
/// and weapon names.
/// </summary>
public static class ReplayEventText
{
    /// <summary>The filter list's name for a kind.</summary>
    public static string KindName(MatchEventKind kind) => kind switch
    {
        MatchEventKind.Frag => "Frags",
        MatchEventKind.Death => "Deaths (suicide, world)",
        MatchEventKind.CarrierKill => "Carrier kills",
        MatchEventKind.Item => "Megas, powerups, superweapons, buffs",
        MatchEventKind.Revive => "Revives",
        MatchEventKind.Eliminated => "Out of lives",
        MatchEventKind.RaceFinish => "Race finishes",
        MatchEventKind.RaceRecord => "Race records",
        MatchEventKind.ObjectivePickup => "Flag / key / ball taken",
        MatchEventKind.ObjectiveDrop => "Flag / key / ball dropped",
        MatchEventKind.ObjectiveReturn => "Flag / ball returned",
        MatchEventKind.ObjectiveScore => "Captures and goals",
        MatchEventKind.PointCaptured => "Points captured",
        MatchEventKind.PointDestroyed => "Points / objectives destroyed",
        MatchEventKind.Foul => "Fouls (Nexball)",
        MatchEventKind.RoundEnd => "Round ends",
        MatchEventKind.MatchStart => "Match start",
        MatchEventKind.PlayerJoin => "Players joining (and switching teams)",
        MatchEventKind.PlayerLeave => "Players leaving",
        _ => kind.ToString(),
    };

    /// <summary>"Red", "Blue", "Yellow", "Pink", or "" for no team.</summary>
    public static string TeamName(int team) => team switch
    {
        Teams.Red => "Red",
        Teams.Blue => "Blue",
        Teams.Yellow => "Yellow",
        Teams.Pink => "Pink",
        _ => "",
    };

    /// <summary>"red" etc. as the HUD icon file names spell it; "neutral" for no team.</summary>
    public static string TeamIconWord(int team) => team switch
    {
        Teams.Red => "red",
        Teams.Blue => "blue",
        Teams.Yellow => "yellow",
        Teams.Pink => "pink",
        _ => "neutral",
    };

    /// <summary>"Mega Health", "Strength", "Vaporizer", "Speed buff": an item event's detail in words.
    /// <paramref name="weaponName"/> turns a weapon net name into its display name.</summary>
    public static string ItemName(string detail, Func<string, string>? weaponName = null)
    {
        if (detail.StartsWith("superweapon:", StringComparison.Ordinal))
        {
            string w = detail["superweapon:".Length..];
            return weaponName?.Invoke(w) ?? Title(w);
        }
        if (detail.StartsWith("buff:", StringComparison.Ordinal))
            return Title(detail["buff:".Length..]) + " buff";
        return detail switch
        {
            "health_mega" => "Mega Health",
            "armor_mega" => "Mega Armor",
            "strength" => "Strength",
            "shield" => "Shield",
            _ => Title(detail),
        };
    }

    private static string ObjectName(ObjectiveType o, int team)
    {
        string t = TeamName(team);
        string thing = o switch
        {
            ObjectiveType.Flag => "flag",
            ObjectiveType.Key => "key",
            ObjectiveType.Ball => "ball",
            ObjectiveType.Point => "control point",
            ObjectiveType.Generator => "generator",
            ObjectiveType.Target => "objective",
            _ => "objective",
        };
        return t.Length == 0 || o == ObjectiveType.Ball ? "the " + thing : $"the {t} {thing}";
    }

    /// <summary>The player name a join's detail carries, without colour codes.</summary>
    public static string JoinName(string detail) => JoinDetail(detail).Name;

    /// <summary>A join's detail: "name", or "switch name" for a team change.</summary>
    internal static (bool Switched, string Name) JoinDetail(string detail)
        => detail.StartsWith("switch ", StringComparison.Ordinal)
            ? (true, StripColorCodes(detail["switch ".Length..]))
            : (false, StripColorCodes(detail));

    /// <summary>A recorded name without its ^-colour codes (^0-^9, ^xRGB; ^^ is a literal ^). Tolerates a code cut
    /// off by the detail's length limit.</summary>
    public static string StripColorCodes(string s)
    {
        if (s.IndexOf('^') < 0)
            return s;
        var sb = new System.Text.StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '^' || i + 1 >= s.Length)
            {
                if (s[i] != '^') sb.Append(s[i]);
                continue;
            }
            char c = s[i + 1];
            if (c == '^') { sb.Append('^'); i++; }
            else if (char.IsAsciiDigit(c)) i++;
            else if (c == 'x') i = Math.Min(s.Length - 1, i + 4);
            else sb.Append('^');
        }
        return sb.ToString();
    }

    /// <summary>The hover line, without the time (the caller prefixes it).</summary>
    public static string Describe(in ReplayMatchEvent e, Func<int, string> playerName, Func<string, string>? weaponName = null)
    {
        ArgumentNullException.ThrowIfNull(playerName);
        string a = e.Actor > 0 ? playerName(e.Actor) : "";
        string o = e.Other > 0 ? playerName(e.Other) : "";
        string Who(string name) => name.Length > 0 ? name : "Someone";
        switch (e.Kind)
        {
            case MatchEventKind.Frag:
            {
                string victim = o.Length > 0 ? o : "a monster";
                string with = e.Detail.Length > 0 ? $" ({weaponName?.Invoke(e.Detail) ?? Title(e.Detail)})" : "";
                bool team = e.ActorTeam != 0 && e.ActorTeam == e.OtherTeam && e.Other > 0;
                return $"{Who(a)} {(team ? "team-killed" : "fragged")} {victim}{with}";
            }
            case MatchEventKind.Death:
                return e.Detail is "kill" or "" ? $"{Who(a)} died" : $"{Who(a)} died ({e.Detail})";
            case MatchEventKind.CarrierKill:
                return $"{Who(a)} killed the {ObjectWord(e.Object)} carrier {Who(o)}";
            case MatchEventKind.Item:
                return $"{Who(a)} got {ItemName(e.Detail, weaponName)}";
            case MatchEventKind.Revive:
                return o.Length > 0 ? $"{o} revived {Who(a)}" : $"{Who(a)} was revived ({(e.Detail.Length > 0 ? e.Detail : "auto")})";
            case MatchEventKind.Eliminated:
                return $"{Who(a)} is out of lives";
            case MatchEventKind.RaceFinish:
                return $"{Who(a)} finished in {e.Detail}";
            case MatchEventKind.RaceRecord:
            {
                string[] parts = e.Detail.Split(' ');
                string pos = parts.Length > 1 ? $" (#{parts[1]})" : "";
                return $"{Who(a)} set a record: {parts[0]}{pos}";
            }
            case MatchEventKind.ObjectivePickup:
                return $"{Who(a)} took {ObjectName(e.Object, e.ObjectTeam)}";
            case MatchEventKind.ObjectiveDrop:
                return a.Length > 0 ? $"{a} {(e.Detail == "throw" ? "threw" : "dropped")} {ObjectName(e.Object, e.ObjectTeam)}"
                    : $"{Cap(ObjectName(e.Object, e.ObjectTeam))} was dropped";
            case MatchEventKind.ObjectiveReturn:
                return a.Length > 0 ? $"{a} returned {ObjectName(e.Object, e.ObjectTeam)}"
                    : $"{Cap(ObjectName(e.Object, e.ObjectTeam))} returned";
            case MatchEventKind.ObjectiveScore:
                return e.Object switch
                {
                    ObjectiveType.Flag => $"{Who(a)} captured {ObjectName(e.Object, e.ObjectTeam)}",
                    ObjectiveType.Key => $"{TeamOrWho(e.ObjectTeam, a)} captured the keys",
                    ObjectiveType.Ball => $"{Who(a)} scored a goal" + (TeamName(e.ObjectTeam) is { Length: > 0 } t ? $" for {t}" : ""),
                    _ => $"{Who(a)} scored",
                };
            case MatchEventKind.PointCaptured:
                return $"{Who(a)} captured a control point" + (TeamName(e.ObjectTeam) is { Length: > 0 } pt ? $" for {pt}" : "");
            case MatchEventKind.PointDestroyed:
                return a.Length > 0 ? $"{a} destroyed {ObjectName(e.Object, e.ObjectTeam)}"
                    : $"{Cap(ObjectName(e.Object, e.ObjectTeam))} was destroyed";
            case MatchEventKind.Foul:
                return a.Length > 0 ? $"{a}: {e.Detail}" : Cap(e.Detail);
            case MatchEventKind.RoundEnd:
                return TeamName(e.ObjectTeam) is { Length: > 0 } w ? $"{w} wins the round"
                    : e.Detail switch { "tied" => "Round tied", "over" or "" => "Round over", _ => $"{e.Detail} wins the round" };
            case MatchEventKind.MatchStart:
                return "Match start";
            case MatchEventKind.PlayerJoin:
            {
                (bool switched, string who) = JoinDetail(e.Detail);
                if (who.Length == 0) who = Who(a);
                string t = TeamName(e.ObjectTeam);
                return switched ? $"{who} switched to {(t.Length > 0 ? t : "another team")}"
                    : t.Length > 0 ? $"{who} joined {t}" : $"{who} joined the game";
            }
            case MatchEventKind.PlayerLeave:
            {
                string who = StripColorCodes(e.Detail);
                return $"{(who.Length > 0 ? who : Who(a))} left the game";
            }
            default:
                return e.Kind.ToString();
        }
    }

    /// <summary>"0:42 " + <see cref="Describe"/>.</summary>
    public static string HoverLine(in ReplayMatchEvent e, Func<int, string> playerName, Func<string, string>? weaponName = null)
        => ReplayCommandParsing.FormatTime(e.Seconds) + "  " + Describe(e, playerName, weaponName);

    /// <summary>
    /// The HUD icon (a bare name under <c>gfx/hud/&lt;skin&gt;/</c>) an event is drawn with, or "weapon:&lt;net name&gt;"
    /// for a frag by a weapon (the strip resolves weapon icons the way the weapon HUD does). Every name here exists in
    /// the default skin.
    /// </summary>
    public static string IconName(in ReplayMatchEvent e)
    {
        string team = TeamIconWord(e.ObjectTeam != 0 ? e.ObjectTeam : e.ActorTeam);
        switch (e.Kind)
        {
            case MatchEventKind.Frag:
                if (e.ActorTeam != 0 && e.ActorTeam == e.OtherTeam && e.Other > 0)
                    return "notify_teamkill_" + TeamIconWord(e.ActorTeam);
                return e.Detail.Length > 0 ? "weapon:" + e.Detail : "notify_death";
            case MatchEventKind.Death:
                return e.Detail switch
                {
                    "fall" => "notify_fall",
                    "lava" => "notify_lava",
                    "slime" => "notify_slime",
                    "drown" => "notify_water",
                    "void" => "notify_void",
                    "telefrag" => "notify_telefrag",
                    "camp" => "notify_camping",
                    _ => "notify_selfkill",
                };
            case MatchEventKind.CarrierKill:
                return e.Object == ObjectiveType.Flag ? $"flag_{TeamIconWord(e.ObjectTeam)}_lost"
                    : e.Object == ObjectiveType.Key ? "kh_dropped" : "notify_balldropped";
            case MatchEventKind.Item:
                if (e.Detail.StartsWith("superweapon:", StringComparison.Ordinal))
                    return "superweapons";
                if (e.Detail.StartsWith("buff:", StringComparison.Ordinal))
                    return "buff_" + e.Detail["buff:".Length..];
                return e.Detail is "health_mega" or "armor_mega" or "strength" or "shield" ? e.Detail : "superweapons";
            case MatchEventKind.Revive:
                return e.ActorTeam != 0 ? "player_" + TeamIconWord(e.ActorTeam) : "player_red";
            case MatchEventKind.Eliminated:
                return "notify_death";
            case MatchEventKind.RaceFinish:
                return "race_newtime";
            case MatchEventKind.RaceRecord:
                return "race_newrecordserver";
            case MatchEventKind.ObjectivePickup:
                return e.Object switch
                {
                    ObjectiveType.Flag => $"notify_{team}_taken",
                    ObjectiveType.Key => e.ObjectTeam != 0 ? $"kh_{team}_taken" : "kh_dropped",
                    _ => "notify_ballpickedup",
                };
            case MatchEventKind.ObjectiveDrop:
                return e.Object switch
                {
                    ObjectiveType.Flag => $"notify_{team}_lost",
                    ObjectiveType.Key => "kh_dropped",
                    _ => "notify_balldropped",
                };
            case MatchEventKind.ObjectiveReturn:
                return e.Object == ObjectiveType.Flag && team != "neutral" ? $"notify_{team}_returned" : "notify_balldropped";
            case MatchEventKind.ObjectiveScore:
                return e.Object switch
                {
                    ObjectiveType.Flag => $"notify_{team}_captured",
                    ObjectiveType.Key => e.ObjectTeam != 0 ? $"kh_{team}_carrying" : "kh_dropped",
                    _ => "nexball_carrying",
                };
            case MatchEventKind.PointCaptured:
                return $"flag_{team}_taken";
            case MatchEventKind.PointDestroyed:
                return $"flag_{team}_lost";
            case MatchEventKind.Foul:
                return "notify_balldropped";
            case MatchEventKind.RoundEnd:
                return e.ObjectTeam != 0 ? $"player_{team}" : "flag_stalemate";
            case MatchEventKind.MatchStart:
                return "flag_stalemate";
            case MatchEventKind.PlayerJoin:
            case MatchEventKind.PlayerLeave:
                // The strip marks which with a + or − on the corner; FFA (no team) uses the neutral-looking yellow.
                return e.ObjectTeam != 0 ? $"player_{team}" : "player_yellow";
            default:
                return "notify_death";
        }
    }

    private static string ObjectWord(ObjectiveType o) => o switch
    {
        ObjectiveType.Flag => "flag",
        ObjectiveType.Key => "key",
        ObjectiveType.Ball => "ball",
        _ => "objective",
    };

    private static string TeamOrWho(int team, string who)
        => TeamName(team) is { Length: > 0 } t ? t : who.Length > 0 ? who : "A team";

    private static string Title(string s)
        => s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.InvariantCulture) + s[1..].Replace('_', ' ');

    private static string Cap(string s) => Title(s);
}

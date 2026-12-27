using System;
using System.Collections.Generic;

namespace VortexArena.Common.Menu;

/// <summary>What the quick menu needs to know about the match it is opened over.</summary>
/// <param name="Campaign">A level of the campaign (<c>g_campaign</c>).</param>
/// <param name="Spectating">The player only watches: a spectator or a free-flying observer.</param>
/// <param name="Teamplay">The mode has teams.</param>
/// <param name="Warmup">The match has not begun; the players say when they are ready.</param>
/// <param name="Recording">A recording is played back: nobody can join it, vote in it or be ready.</param>
public readonly record struct PauseMenuState(bool Campaign, bool Spectating, bool Teamplay, bool Warmup, bool Recording)
{
    /// <summary>What the badge beside the map's name says.</summary>
    public string Badge => Recording ? "Recording" : Campaign ? "Campaign" : Spectating ? "Spectating" : "Playing";
}

public enum PauseMenuGroup { Match, Menus, Session }

public enum PauseMenuAction
{
    Resume, RestartLevel, Join, Spectate, ChangeTeam, Ready, CallVote,
    Settings, Controls, Profile, Servers, MainMenu,
    Leave, Quit,
}

/// <param name="Command">What to run; empty when the menu does it itself.</param>
/// <param name="Closes">The match goes on once the command has run.</param>
public sealed record PauseMenuItem(PauseMenuAction Action, PauseMenuGroup Group, string Label, string Command = "", bool Closes = false);

/// <summary>Which entries the quick menu (Escape in a match) has. Only what does something now is in it: whoever plays
/// is not asked to join, whoever watches is not asked to spectate, and there is no team to change without teams.</summary>
public static class PauseMenuItems
{
    public static IReadOnlyList<PauseMenuItem> For(PauseMenuState s)
    {
        var l = new List<PauseMenuItem> { new(PauseMenuAction.Resume, PauseMenuGroup.Match, "Resume") };
        void Add(PauseMenuAction action, PauseMenuGroup group, string label, string command = "", bool closes = false) =>
            l.Add(new PauseMenuItem(action, group, label, command, closes));

        if (!s.Recording)
        {
            if (s.Campaign) Add(PauseMenuAction.RestartLevel, PauseMenuGroup.Match, "Restart level", "resetmatch", closes: true);
            if (s.Spectating) Add(PauseMenuAction.Join, PauseMenuGroup.Match, "Join the match", "join", closes: true);
            else Add(PauseMenuAction.Spectate, PauseMenuGroup.Match, "Spectate", "spec", closes: true);
            if (s.Teamplay) Add(PauseMenuAction.ChangeTeam, PauseMenuGroup.Match, "Change team", "menu_cmd directmenu TeamSelect");
            if (s.Warmup && !s.Spectating && !s.Campaign) Add(PauseMenuAction.Ready, PauseMenuGroup.Match, "Ready", "ready", closes: true);
            if (!s.Campaign) Add(PauseMenuAction.CallVote, PauseMenuGroup.Match, "Call a vote");
        }

        Add(PauseMenuAction.Settings, PauseMenuGroup.Menus, "Settings", "menu_cmd directmenu settings");
        Add(PauseMenuAction.Controls, PauseMenuGroup.Menus, "Controls", "menu_cmd directmenu inputsettings");
        Add(PauseMenuAction.Profile, PauseMenuGroup.Menus, "Player profile", "menu_cmd directmenu profile");
        Add(PauseMenuAction.Servers, PauseMenuGroup.Menus, "Servers", "menu_cmd directmenu servers");
        Add(PauseMenuAction.MainMenu, PauseMenuGroup.Menus, "Main menu", "menu_cmd nexposee");

        Add(PauseMenuAction.Leave, PauseMenuGroup.Session, s.Campaign ? "Leave the campaign" : "Leave the match");
        Add(PauseMenuAction.Quit, PauseMenuGroup.Session, "Quit the game");
        return l;
    }

    /// <summary>The votes offered under "Call a vote". <c>Finish</c> ones need a name after them: they are typed out
    /// in the command prompt for the player to complete.</summary>
    public static IReadOnlyList<(string Label, string Command, bool Finish)> Votes(bool teamplay)
    {
        var l = new List<(string, string, bool)>
        {
            ("Restart the map", "vcall restart", false),
            ("End the match", "vcall endmatch", false),
            ("Extend match time", "vcall extendmatchtime", false),
            ("Reduce match time", "vcall reducematchtime", false),
        };
        if (teamplay) l.Add(("Shuffle teams", "vcall shuffleteams", false));
        l.Add(("Change the map...", "vcall gotomap ", true));
        l.Add(("Kick a player...", "vcall kick ", true));
        return l;
    }
}

/// <summary>What Escape opens during a match: the quick menu, or the whole main menu.</summary>
public static class EscapeInMatch
{
    public const string Cvar = "menu_escape_opens_main_menu";
    public const string QuickMenu = "0", MainMenu = "1";

    /// <summary>Anything but a set switch is the quick menu, so a damaged setting still opens something small.</summary>
    public static bool OpensMainMenu(float value) => float.IsFinite(value) && value != 0f;
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace VortexArena.Common.Menu;

/// <summary>What the dot of the match bar says.</summary>
public enum MatchBarTone { Playing, Watching, Recording }

/// <summary>One team on the match bar: its name and its score, or its number of players in brackets without a score.</summary>
public readonly record struct MatchBarTeam(int Id, string Text);

/// <summary>
/// The bar under the tabs of the full main menu while a match runs behind it: what is running, and the way back or out.
/// Without a match there is no bar, and the pages begin where they always do.
/// </summary>
public sealed record MatchBarState(bool Visible, MatchBarTone Tone, string Lead, string Title, string Details, IReadOnlyList<MatchBarTeam> Teams)
{
    /// <summary>The bar's height in the menu's design units.</summary>
    public const float BarHeight = 72f;

    public static readonly MatchBarState Hidden = new(false, MatchBarTone.Playing, "", "", "", []);

    /// <summary>How much lower a page begins because of the bar.</summary>
    /// <param name="barsHidden">The page takes the whole window, without the menu's bars.</param>
    public static float HeightFor(bool inMatch, bool barsHidden) => inMatch && !barsHidden ? BarHeight : 0f;

    public float Height => HeightFor(Visible, barsHidden: false);

    /// <param name="modeName">The mode's short name for players, such as "CTF".</param>
    /// <param name="mapTitle">The map's name for players.</param>
    /// <param name="tr">Translates one English phrase.</param>
    public static MatchBarState For(bool inMatch, bool barsHidden, MatchSnapshot? match, string modeName = "", string mapTitle = "", Func<string, string>? tr = null)
    {
        if (HeightFor(inMatch, barsHidden) == 0f) return Hidden;
        tr ??= static s => s;
        match ??= new MatchSnapshot();
        (MatchBarTone tone, string lead) = match.Recording ? (MatchBarTone.Recording, "Playing demo")
            : match.Spectating ? (MatchBarTone.Watching, "Spectating")
            : (MatchBarTone.Playing, "In match");
        // Before the map is known, the mode is the name of the match.
        string title = mapTitle.Length > 0 ? mapTitle : modeName, mode = mapTitle.Length > 0 ? modeName : "";
        string details = string.Join(" · ", new[]
        {
            mode, match.Warmup ? tr("Warmup") : "", MatchSnapshot.Clock(match.ClockSeconds, padded: true),
            match.Teamplay || match.Players == 0 ? "" : match.Players == 1 ? tr("1 player") : string.Format(tr("{0} players"), match.Players),
            match.Server,
        }.Where(s => s.Length > 0));
        IReadOnlyList<MatchBarTeam> teams = !match.Teamplay ? [] : match.Teams.Select(t =>
            new MatchBarTeam(t.Id, tr(Gameplay.Teams.Name(t.Id)) + (t.Score is { } score ? $" {score}" : $" ({t.Players})"))).ToList();
        return new MatchBarState(true, tone, tr(lead) + (title.Length > 0 ? ":" : ""), title, details, teams);
    }
}

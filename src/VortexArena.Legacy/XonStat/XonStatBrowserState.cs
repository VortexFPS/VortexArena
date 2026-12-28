// Godot-free half of the XonStat browser (game/menu/vortex/XonStatBrowser.cs): which view is open, what it is
// filtered by, which request it is waiting for, and how every number on it is written. The control only draws.
using System.Globalization;
using VortexArena.Legacy.Crypto;

namespace VortexArena.Legacy.XonStat;

/// <summary>The browser's top-level tabs, in the order they are shown.</summary>
public enum XonStatTab { MyStats, Players, Games, Rankings, Servers, Maps }

/// <summary>What a view shows: one of the tabs, or something opened from inside one.</summary>
public enum XonStatViewKind { MyStats, Players, Games, Rankings, Servers, Maps, PlayerDetail, GameDetail, FilteredGames }

public enum XonStatLoad { Idle, Loading, Ready, Failed }

/// <summary>Why "My Stats" has nothing to show although nothing went wrong.</summary>
public enum XonStatAbsence { None, NoIdentity, NotRecorded }

/// <summary>One open view: its filters, and the last answer it got. Going back to it shows that answer again.</summary>
public sealed class XonStatView
{
    // XonStat does not say how many pages there are. Its own pages hold 20 rows or more, so fewer than this is the end.
    private const int ShortPage = 10;
    private int _fullPage;

    internal XonStatView(XonStatViewKind kind, string title)
    {
        Kind = kind;
        Title = title;
    }

    public XonStatViewKind Kind { get; }
    public string Title { get; internal set; }
    public int PlayerId { get; internal init; }
    public int GameId { get; internal init; }
    public int? FilterPlayerId { get; internal init; }
    public int? FilterMapId { get; internal init; }
    public int? FilterServerId { get; internal init; }
    /// <summary>The view was opened for one game type, which is part of its title: the filter is not offered.</summary>
    public bool GametypePinned { get; internal init; }

    public string Gametype { get; internal set; } = XonStatBrowserState.AllGametypes;
    public string Query { get; internal set; } = "";
    public int Page { get; internal set; } = 1;

    public XonStatLoad Load { get; internal set; }
    public object? Data { get; private set; }
    /// <summary>Rows on the page shown.</summary>
    public int Count { get; private set; }
    public string? Error { get; private set; }
    public XonStatAbsence Absence { get; private set; }
    /// <summary>How far down the view was scrolled when it was left. Kept for the control; nothing here reads it.</summary>
    public float ScrollOffset { get; set; }

    public bool IsPaged => Kind is not (XonStatViewKind.MyStats or XonStatViewKind.PlayerDetail or XonStatViewKind.GameDetail);
    public bool HasGametypeFilter => Kind is XonStatViewKind.Games or XonStatViewKind.Rankings || Kind == XonStatViewKind.FilteredGames && !GametypePinned;
    public bool HasPreviousPage => IsPaged && Page > 1;
    public bool HasNextPage => IsPaged && Load == XonStatLoad.Ready && Count >= Math.Max(ShortPage, _fullPage);

    /// <summary>What to add to a ranking's places: a page that came without them is counted from 1 every time.</summary>
    public int RankOffset => Page > 1 && Rows<XonStatPlayerSummary>() is { Count: > 0 } r && r[0].Rank == 1
        ? (int)Math.Min(int.MaxValue / 2, (Page - 1L) * _fullPage) : 0;

    public T? As<T>() where T : class => Data as T;
    public IReadOnlyList<T> Rows<T>() => Data as IReadOnlyList<T> ?? Array.Empty<T>();

    /// <summary>The filters changed: what is shown no longer answers them.</summary>
    internal void Clear(bool newList = true)
    {
        Data = null;
        Count = 0;
        Error = null;
        Absence = XonStatAbsence.None;
        Load = XonStatLoad.Idle;
        ScrollOffset = 0f;
        if (newList) _fullPage = 0;
    }

    internal void Take(XonStatOutcome outcome)
    {
        if (!outcome.IsSuccess)
        {
            // What was there before stays readable under the error.
            Error = outcome.Error;
            Load = XonStatLoad.Failed;
            return;
        }
        Data = outcome.Data;
        Count = outcome.Count;
        Absence = outcome.Absence;
        Error = null;
        Load = XonStatLoad.Ready;
        _fullPage = Math.Max(_fullPage, Count);
        if (Kind == XonStatViewKind.PlayerDetail && Data is XonStatPlayerProfile { StrippedNick.Length: > 0 } p)
            Title = p.StrippedNick;
    }
}

/// <summary>A request as it was when it was sent. <see cref="Generation"/> decides whether its answer is still wanted.</summary>
public sealed record XonStatRequest(int Generation, XonStatView View, int Page, string Gametype, string Query);

/// <summary>What came back for a <see cref="XonStatRequest"/>.</summary>
public sealed record XonStatOutcome(bool IsSuccess, object? Data, int Count, string? Error, XonStatAbsence Absence = XonStatAbsence.None)
{
    internal static XonStatOutcome Fail(string error) => new(false, null, 0, error);
    internal static XonStatOutcome Absent(XonStatAbsence why) => new(true, null, 0, null, why);
}

/// <summary>
/// Navigation, filters and request bookkeeping of the XonStat browser. Everything here belongs to one thread (the
/// UI's) except <see cref="FetchAsync"/>, which touches no state and runs anywhere:
/// <c>BeginRequest</c> on the UI thread, <c>FetchAsync</c> on a worker, <c>Complete</c> back on the UI thread.
/// </summary>
public sealed class XonStatBrowserState
{
    public const string AllGametypes = "all";
    private const int DeepestDrill = 32, LongestQuery = 64;

    /// <summary>The game types a ranking exists for.</summary>
    public static readonly IReadOnlyList<string> RankingGametypes = new[] { "duel", "dm", "ctf", "tdm", "ca", "ft", "cts", "kh", "lms", "dom", "nb", "ons" };
    /// <summary>The filter of a match list: everything, or one game type.</summary>
    public static readonly IReadOnlyList<string> GameFilters = new[] { AllGametypes }.Concat(RankingGametypes).ToArray();

    private readonly XonStatView[] _roots;
    private readonly List<XonStatView> _drill = new();
    private int _generation;

    public XonStatBrowserState()
    {
        _roots = Enum.GetValues<XonStatTab>().Select(t => new XonStatView((XonStatViewKind)(int)t, TabTitle(t))).ToArray();
        _roots[(int)XonStatTab.Rankings].Gametype = RankingGametypes[0];
    }

    public XonStatTab Tab { get; private set; }
    public XonStatView Current => _drill.Count > 0 ? _drill[^1] : _roots[(int)Tab];
    public bool CanGoBack => _drill.Count > 0;
    /// <summary>Titles from the tab down to the open view.</summary>
    public IReadOnlyList<string> Breadcrumbs => _drill.Select(v => v.Title).Prepend(_roots[(int)Tab].Title).ToArray();
    /// <summary>The number of the newest request; an answer to any other is thrown away.</summary>
    public int Generation => _generation;

    public static string TabTitle(XonStatTab tab) => tab == XonStatTab.MyStats ? "My Stats" : tab.ToString();

    // ---- navigation ----------------------------------------------------------------------------------------

    /// <summary>Opens a tab at its own page, closing whatever was opened from the one before. The tab's search,
    /// filter and page are as they were left.</summary>
    public void SwitchTab(XonStatTab tab)
    {
        if (!Enum.IsDefined(tab)) throw new ArgumentOutOfRangeException(nameof(tab));
        CancelRequests();
        _drill.Clear();
        Tab = tab;
    }

    public bool PushPlayer(int playerId, string? label = null) =>
        playerId > 0 && Push(new XonStatView(XonStatViewKind.PlayerDetail, Label(label, $"Player {playerId}")) { PlayerId = playerId });

    public bool PushGame(int gameId, string? label = null) =>
        gameId > 0 && Push(new XonStatView(XonStatViewKind.GameDetail, Label(label, $"Match {gameId}")) { GameId = gameId });

    /// <summary>Opens a match list narrowed to a game type, player, map or server.</summary>
    public bool PushFilteredGames(string? gametype, int? playerId, int? mapId, int? serverId, string title)
    {
        string type = NormalizeGametype(gametype);
        return Push(new XonStatView(XonStatViewKind.FilteredGames, Label(title, "Matches"))
        {
            Gametype = type,
            GametypePinned = type != AllGametypes,
            FilterPlayerId = playerId is > 0 ? playerId : null,
            FilterMapId = mapId is > 0 ? mapId : null,
            FilterServerId = serverId is > 0 ? serverId : null,
        });
    }

    private bool Push(XonStatView view)
    {
        XonStatView at = Current;
        if (at.Kind == view.Kind && at.PlayerId == view.PlayerId && at.GameId == view.GameId && at.FilterPlayerId == view.FilterPlayerId
            && at.FilterMapId == view.FilterMapId && at.FilterServerId == view.FilterServerId && at.GametypePinned == view.GametypePinned && at.Gametype == view.Gametype)
            return false;
        CancelRequests();
        // Player, match, player, match… can go on for ever; the oldest steps are forgotten.
        if (_drill.Count >= DeepestDrill) _drill.RemoveAt(0);
        _drill.Add(view);
        return true;
    }

    /// <summary>Closes the open view. False when a tab's own page is showing.</summary>
    public bool Pop()
    {
        if (_drill.Count == 0) return false;
        CancelRequests();
        _drill.RemoveAt(_drill.Count - 1);
        return true;
    }

    // ---- filters -------------------------------------------------------------------------------------------

    /// <summary>Shows one game type in the open view, from its first page. False when that changes nothing.</summary>
    public bool SetGametype(string? gametype)
    {
        XonStatView v = Current;
        string type = NormalizeGametype(gametype);
        if (!v.HasGametypeFilter || type == v.Gametype || type == AllGametypes && v.Kind == XonStatViewKind.Rankings) return false;
        v.Gametype = type;
        Restart(v);
        return true;
    }

    /// <summary>Searches for players, from the first page. False when it is the search already shown.</summary>
    public bool SetQuery(string? query)
    {
        XonStatView v = Current;
        string q = (query ?? "").Trim();
        if (q.Length > LongestQuery) q = q[..LongestQuery];
        if (v.Kind != XonStatViewKind.Players || q == v.Query) return false;
        v.Query = q;
        Restart(v);
        return true;
    }

    public bool NextPage() => Current.HasNextPage && Current.Page < int.MaxValue && SetPage(Current.Page + 1);
    public bool PreviousPage() => Current.HasPreviousPage && SetPage(Current.Page - 1);

    /// <summary>Turns to a page; anything under 1 is page 1. False when that is the page shown.</summary>
    public bool SetPage(int page)
    {
        XonStatView v = Current;
        page = Math.Max(1, page);
        if (!v.IsPaged || page == v.Page) return false;
        CancelRequests();
        v.Page = page;
        v.Clear(newList: false);
        return true;
    }

    private void Restart(XonStatView v)
    {
        CancelRequests();
        v.Page = 1;
        v.Clear();
    }

    /// <summary>The player's key changed: "My Stats" is about somebody else now.</summary>
    public void ForgetMyStats()
    {
        XonStatView mine = _roots[(int)XonStatTab.MyStats];
        if (Current == mine) CancelRequests();
        mine.Clear();
    }

    /// <summary>A game type code as XonStat writes it, or "all" for what cannot be one.</summary>
    public static string NormalizeGametype(string? gametype)
    {
        string g = (gametype ?? "").Trim().ToLowerInvariant();
        g = g switch { "freezetag" => "ft", "nexball" => "nb", "keyhunt" => "kh", _ => g };
        // A mode the filter has no button for (Keepaway, Race) can still be opened from a profile.
        return g.Length is 0 or > 16 || !g.All(char.IsAsciiLetterOrDigit) ? AllGametypes : g;
    }

    private static string Label(string? label, string fallback)
    {
        string s = XonStatText.StripColors(label).Trim();
        return s.Length > 0 ? s : fallback;
    }

    // ---- requests ------------------------------------------------------------------------------------------

    /// <summary>Marks the open view as loading and numbers the request. Any request before it is now stale.</summary>
    public XonStatRequest BeginRequest()
    {
        XonStatView v = Current;
        v.Load = XonStatLoad.Loading;
        return new XonStatRequest(++_generation, v, v.Page, v.Gametype, v.Query);
    }

    /// <summary>Whatever is on its way is no longer wanted. A view left waiting loads again when it is next opened.</summary>
    public void CancelRequests()
    {
        _generation++;
        XonStatView v = Current;
        if (v.Load == XonStatLoad.Loading) v.Load = v.Data is null && v.Absence == XonStatAbsence.None ? XonStatLoad.Idle : XonStatLoad.Ready;
    }

    /// <summary>Puts an answer into its view. False, changing nothing, when a newer request or a move elsewhere has
    /// made it stale.</summary>
    public bool Complete(XonStatRequest request, XonStatOutcome outcome)
    {
        if (request.Generation != _generation || request.View != Current) return false;
        request.View.Take(outcome);
        return true;
    }

    /// <summary>
    /// Asks XonStat for what a request is about. Touches no browser state. Failures come back as an outcome with a
    /// sentence for the player; only the caller's own cancellation is thrown.
    /// </summary>
    /// <param name="identityFp">The player's public fingerprint, for "My Stats".</param>
    public static async Task<XonStatOutcome> FetchAsync(XonStatClient client, XonStatRequest request, string? identityFp, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        XonStatView v = request.View;
        try
        {
            switch (v.Kind)
            {
                case XonStatViewKind.MyStats:
                    return await FetchMineAsync(client, identityFp, ct).ConfigureAwait(false);
                case XonStatViewKind.PlayerDetail:
                    return One(await client.GetPlayerAsync(v.PlayerId, ct).ConfigureAwait(false));
                case XonStatViewKind.GameDetail:
                    return One(await client.GetGameDetailAsync(v.GameId, ct).ConfigureAwait(false));
                case XonStatViewKind.Players:
                    return Many(await client.SearchPlayersAsync(request.Query, request.Page, ct).ConfigureAwait(false));
                case XonStatViewKind.Rankings:
                    return Many(await client.GetLeaderboardAsync(request.Gametype, request.Page, ct).ConfigureAwait(false));
                case XonStatViewKind.Servers:
                    return Many(await client.GetServersAsync(request.Page, ct).ConfigureAwait(false));
                case XonStatViewKind.Maps:
                    return Many(await client.GetMapsAsync(request.Page, ct).ConfigureAwait(false));
                default:
                    return Many(await client.GetGamesAsync(request.Gametype == AllGametypes ? null : request.Gametype,
                        v.FilterPlayerId, v.FilterMapId, v.FilterServerId, request.Page, ct).ConfigureAwait(false));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            // Nothing may leave the view waiting for ever: an answer the parser trips over is a failed request.
            return XonStatOutcome.Fail($"XonStat's answer could not be used: {e.Message}");
        }
    }

    private static async Task<XonStatOutcome> FetchMineAsync(XonStatClient client, string? identityFp, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(identityFp)) return XonStatOutcome.Absent(XonStatAbsence.NoIdentity);
        // The client answers "404, no such player" both for a stranger and when every lookup failed on the network.
        // Asking for the skill first tells the two apart, and finds a dead connection after one timeout, not four.
        // The client keeps a good answer, so its own lookup does not ask again.
        var probe = await client.GetPlayerSkillAsync("overall", identityFp, ct).ConfigureAwait(false);
        if (!probe.IsSuccess && probe.HttpStatusCode is null)
            return XonStatOutcome.Fail(FriendlyError(null, probe.ErrorMessage));

        var mine = await client.GetMyProfileAsync(identityFp, ct).ConfigureAwait(false);
        if (mine is { IsSuccess: true, Value: { } p })
            return p.PlayerId <= 0 && p.Overall.Games == 0 && p.Gametypes.Count == 0
                ? XonStatOutcome.Absent(XonStatAbsence.NotRecorded)
                : new XonStatOutcome(true, p, 1, null);
        if (mine.HttpStatusCode == 404 && (probe.IsSuccess || probe.HttpStatusCode == 404))
            return XonStatOutcome.Absent(XonStatAbsence.NotRecorded);
        return mine.HttpStatusCode == 404
            ? XonStatOutcome.Fail(FriendlyError(probe.HttpStatusCode, probe.ErrorMessage))
            : XonStatOutcome.Fail(FriendlyError(mine.HttpStatusCode, mine.ErrorMessage));
    }

    private static XonStatOutcome One<T>(XonStatResult<T> r) where T : class =>
        r is { IsSuccess: true, Value: { } value } ? new XonStatOutcome(true, value, 1, null) : XonStatOutcome.Fail(FriendlyError(r.HttpStatusCode, r.ErrorMessage));

    private static XonStatOutcome Many<T>(XonStatResult<IReadOnlyList<T>> r) =>
        r is { IsSuccess: true, Value: { } rows } ? new XonStatOutcome(true, rows, rows.Count, null) : XonStatOutcome.Fail(FriendlyError(r.HttpStatusCode, r.ErrorMessage));

    /// <summary>What went wrong in a sentence, with the technical reason after it when there was no usable answer.</summary>
    public static string FriendlyError(int? status, string? detail) => status switch
    {
        null when detail?.Contains("timed out", StringComparison.OrdinalIgnoreCase) == true => "XonStat took too long to answer.",
        null => string.IsNullOrWhiteSpace(detail) ? "XonStat could not be reached." : $"XonStat could not be reached. {detail}",
        404 => "XonStat has nothing recorded here.",
        429 => "XonStat is getting too many requests. Try again in a minute.",
        >= 500 => $"XonStat is having trouble right now (HTTP {status}).",
        _ => string.IsNullOrWhiteSpace(detail) ? $"XonStat refused the request (HTTP {status})." : detail,
    };
}

/// <summary>One tile of a player's headline numbers.</summary>
public readonly record struct XonStatTile(string Label, string Value, string Detail);

/// <summary>How the browser writes numbers, dates and results. Culture-independent, so columns line up everywhere.</summary>
public static class XonStatFormat
{
    /// <summary>What stands where there is no number.</summary>
    public const string Nothing = "—";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Count(long n) => n.ToString("N0", Inv);

    /// <summary><c>45s</c>, <c>12m 34s</c>, <c>4h 12m</c>, <c>5d 3h</c>.</summary>
    public static string Duration(long seconds) => seconds switch
    {
        <= 0 => Nothing,
        < 60 => string.Create(Inv, $"{seconds}s"),
        < 3600 => string.Create(Inv, $"{seconds / 60}m {seconds % 60:00}s"),
        < 86400 => string.Create(Inv, $"{seconds / 3600}h {seconds % 3600 / 60:00}m"),
        _ => string.Create(Inv, $"{seconds / 86400}d {seconds % 86400 / 3600}h"),
    };

    /// <summary>Kills per death: ∞ without a death, a dash without either. XonStat's own ratio is used when it sent
    /// one but not the two counts.</summary>
    public static string KdRatio(int kills, int deaths, double reported = 0)
    {
        if (deaths > 0) return ((double)kills / deaths).ToString("0.00", Inv);
        if (kills > 0) return "∞";
        return reported > 0 && double.IsFinite(reported) ? reported.ToString("0.00", Inv) : Nothing;
    }

    public static string WinPct(double pct, int games) => games <= 0 || !double.IsFinite(pct) ? Nothing : Math.Clamp(pct, 0, 100).ToString("0.0", Inv) + "%";

    public static string Rating(double? rating) => rating is { } r && double.IsFinite(r) ? r.ToString("0", Inv) : Nothing;

    /// <summary>A signed rating change: <c>+14.2</c>, <c>-8.5</c>, <c>0.0</c>.</summary>
    public static string EloDelta(double? delta) => delta is { } d && double.IsFinite(d) ? Tenths(d).ToString("+0.0;-0.0;0.0", Inv) : Nothing;

    /// <summary>1 up, -1 down, 0 when it reads as no change.</summary>
    public static int EloDeltaSign(double? delta) => delta is { } d && double.IsFinite(d) ? Math.Sign(Tenths(d)) : 0;

    private static double Tenths(double d) => Math.Round(d, 1, MidpointRounding.AwayFromZero);

    public static string Accuracy(double? pct) => pct is { } p && double.IsFinite(p) ? Math.Clamp(p, 0, 100).ToString("0.0", Inv) + "%" : Nothing;

    /// <summary>How much of an accuracy bar is filled, 0 to 1.</summary>
    public static float AccuracyFill(double? pct) => pct is { } p && double.IsFinite(p) ? (float)(Math.Clamp(p, 0, 100) / 100) : 0f;

    public static string Rank(int? rank, int? of = null) => rank is not > 0 ? Nothing : of is > 0 ? $"#{Count(rank.Value)} / {Count(of.Value)}" : $"#{Count(rank.Value)}";

    /// <summary>A date in the player's time zone.</summary>
    public static string Date(DateTimeOffset? when) => when is { } w ? w.ToLocalTime().ToString("yyyy-MM-dd", Inv) : Nothing;
    public static string DateAndTime(DateTimeOffset? when) => when is { } w ? w.ToLocalTime().ToString("yyyy-MM-dd HH:mm", Inv) : Nothing;

    /// <summary>"5m ago" for the last week, the date before that.</summary>
    public static string Ago(DateTimeOffset? when, DateTimeOffset now)
    {
        if (when is not { } w) return Nothing;
        TimeSpan t = now - w;
        // A server's clock may run a little ahead of this one.
        if (t < TimeSpan.FromMinutes(1)) return t > TimeSpan.FromMinutes(-10) ? "just now" : Date(w);
        if (t < TimeSpan.FromHours(1)) return string.Create(Inv, $"{(int)t.TotalMinutes}m ago");
        if (t < TimeSpan.FromDays(1)) return string.Create(Inv, $"{(int)t.TotalHours}h ago");
        return t < TimeSpan.FromDays(7) ? string.Create(Inv, $"{(int)t.TotalDays}d ago") : Date(w);
    }

    /// <summary>
    /// The start and end of a public fingerprint: <c>AbCd12…XyZ9</c>. Anything not shaped like one (longer than a
    /// hash, or not base64) is not shown at all, so a key passed here by mistake never reaches the screen.
    /// </summary>
    public static string Fingerprint(string? fp)
    {
        string s = (fp ?? "").Trim();
        if (s.Length is 0 or > 64 || !s.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=')) return Nothing;
        s = s.TrimEnd('=');
        return s.Length <= 12 ? s : $"{s[..6]}…{s[^4..]}";
    }

    public static string KeyStatus(D0KeyStatus status) => status switch { D0KeyStatus.Signed => "Signed key", D0KeyStatus.Unsigned => "Unsigned key", _ => "No key" };

    /// <summary>A path as people paste it: without the quotes Windows puts around it, and with ~ for the home folder.</summary>
    public static string CleanPath(string? path)
    {
        string s = (path ?? "").Trim().Trim('"', '\'').Trim();
        return s.StartsWith("~/", StringComparison.Ordinal) || s.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), s[2..]) : s;
    }

    // ---- weapons ------------------------------------------------------------------------------------------

    public static string WeaponName(XonStatWeaponStats w) => w.WeaponCode.Length > 0 ? XonStatText.WeaponDisplayName(w.WeaponCode) : w.WeaponName.Length > 0 ? w.WeaponName : "Unknown";

    /// <summary>The weapons that were used, the deadliest first; equal frags go by how much they were fired.</summary>
    public static IReadOnlyList<XonStatWeaponStats> SortWeapons(IEnumerable<XonStatWeaponStats>? weapons) => (weapons ?? Array.Empty<XonStatWeaponStats>())
        .Where(w => w.Frags > 0 || w.Fired > 0 || w.Max > 0 || w.AccuracyPct > 0)
        .OrderByDescending(w => w.Frags).ThenByDescending(w => Math.Max(w.Fired, w.Max)).ThenByDescending(w => w.AccuracyPct)
        .ThenBy(WeaponName, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>A scoreboard row's accuracy: XonStat's own, or worked out over the weapons it lists.</summary>
    public static double? Accuracy(XonStatGamePlayerRow row)
    {
        if (row.AccuracyPct is { } known) return known;
        long hit = row.Weapons.Sum(w => w.Hit), fired = row.Weapons.Sum(w => w.Fired);
        if (fired > 0) return 100.0 * hit / fired;
        long actual = row.Weapons.Sum(w => w.Actual), max = row.Weapons.Sum(w => w.Max);
        return max > 0 ? 100.0 * actual / max : null;
    }

    // ---- players and matches -------------------------------------------------------------------------------

    /// <summary>A player's headline numbers.</summary>
    public static IReadOnlyList<XonStatTile> Tiles(XonStatPlayerProfile p)
    {
        XonStatOverallStats o = p.Overall;
        XonStatGametypeStats? best = p.Gametypes
            .Where(g => (g.Elo ?? g.Glicko ?? g.SkillMu) is not null)
            .MaxBy(g => g.Elo ?? g.Glicko ?? g.SkillMu);
        return new XonStatTile[]
        {
            new("Games played", Count(o.Games), o.Games > 0 ? $"{Count(o.Wins)} won, {Count(o.Losses)} lost" : ""),
            new("Win rate", WinPct(o.WinPct, o.Games), ""),
            new("Kills per death", KdRatio(o.Kills, o.Deaths, o.Kdr), ""),
            new("Kills", Count(o.Kills), $"{Count(o.Deaths)} deaths"),
            new("Play time", Duration(o.AliveTimeSeconds), string.IsNullOrEmpty(o.FavoriteMap) ? "" : $"Mostly {o.FavoriteMap}"),
            new("Best rating", Rating(best?.Elo ?? best?.Glicko ?? best?.SkillMu), best is null ? "" : XonStatText.GametypeDisplayName(best.Gametype)),
        };
    }

    /// <summary>How a match ended, seen by <paramref name="playerNick"/> when there is one: "Won", or who did.
    /// XonStat's lists do not say which team a player was on, so a team win names the team.</summary>
    public static (string Text, bool Won) Result(XonStatGameSummary g, string? playerNick = null)
    {
        string winner = XonStatText.StripColors(g.Winner).Trim(), me = XonStatText.StripColors(playerNick).Trim();
        if (winner.Length > 0) return me.Length > 0 && string.Equals(winner, me, StringComparison.OrdinalIgnoreCase) ? ("Won", true) : ($"{winner} won", false);
        return g.WinnerTeam is > 0 ? ($"{XonStatText.TeamDisplayName(g.WinnerTeam.Value)} won", false) : (Nothing, false);
    }

    public static bool IsTeamGame(XonStatGameDetail g) => g.TeamScores.Count > 1 || g.Players.Where(p => p.Team > 0).Select(p => p.Team).Distinct().Skip(1).Any();

    /// <summary>A scoreboard in reading order: team by team, the best team first, and inside it by XonStat's rank, or
    /// by score where it gave none.</summary>
    public static IReadOnlyList<XonStatGamePlayerRow> Scoreboard(XonStatGameDetail g)
    {
        IEnumerable<XonStatGamePlayerRow> rows = g.Players;
        IOrderedEnumerable<XonStatGamePlayerRow> order = rows.OrderBy(_ => 0);
        if (IsTeamGame(g))
        {
            var score = g.TeamScores.GroupBy(t => t.Team).ToDictionary(t => t.Key, t => t.Max(x => x.Score));
            order = rows.OrderByDescending(p => p.Team > 0).ThenByDescending(p => score.GetValueOrDefault(p.Team, int.MinValue)).ThenBy(p => p.Team);
        }
        return order.ThenBy(p => p.Rank is > 0 ? p.Rank.Value : int.MaxValue).ThenByDescending(p => p.Score).ToArray();
    }
}

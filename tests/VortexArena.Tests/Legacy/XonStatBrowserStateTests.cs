using System.Collections.Concurrent;
using System.Net;
using System.Text;
using VortexArena.Legacy.Crypto;
using VortexArena.Legacy.XonStat;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>The XonStat browser without its window: navigation, filters, stale answers, how numbers are written, and
/// loading every view through a real <see cref="XonStatClient"/> over a pretend network.</summary>
public sealed class XonStatBrowserStateTests
{
    // ------------------------------------------------------------------------------------------- navigation

    [Fact]
    public void StartsOnMyStats_IdleWithNothingToGoBackTo()
    {
        var s = new XonStatBrowserState();
        Assert.Equal(XonStatTab.MyStats, s.Tab);
        Assert.Equal(XonStatViewKind.MyStats, s.Current.Kind);
        Assert.Equal(XonStatLoad.Idle, s.Current.Load);
        Assert.False(s.CanGoBack);
        Assert.False(s.Pop());
        Assert.Equal(new[] { "My Stats" }, s.Breadcrumbs);
    }

    [Theory]
    [InlineData(XonStatTab.MyStats, XonStatViewKind.MyStats)]
    [InlineData(XonStatTab.Players, XonStatViewKind.Players)]
    [InlineData(XonStatTab.Games, XonStatViewKind.Games)]
    [InlineData(XonStatTab.Rankings, XonStatViewKind.Rankings)]
    [InlineData(XonStatTab.Servers, XonStatViewKind.Servers)]
    [InlineData(XonStatTab.Maps, XonStatViewKind.Maps)]
    public void SwitchTab_ShowsThatTabsOwnView(XonStatTab tab, XonStatViewKind kind)
    {
        var s = new XonStatBrowserState();
        s.SwitchTab(tab);
        Assert.Equal(kind, s.Current.Kind);
        Assert.Equal(new[] { XonStatBrowserState.TabTitle(tab) }, s.Breadcrumbs);
    }

    [Fact]
    public void SwitchTab_RefusesATabThatDoesNotExist() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new XonStatBrowserState().SwitchTab((XonStatTab)99));

    [Fact]
    public void DrillingDown_BuildsBreadcrumbs_AndPopUnwindsThem()
    {
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Players);
        Assert.True(s.PushPlayer(10, "^3Alice"));
        Assert.True(s.PushFilteredGames("duel", 10, null, null, "Alice: Duel"));
        Assert.True(s.PushGame(500));
        Assert.Equal(new[] { "Players", "Alice", "Alice: Duel", "Match 500" }, s.Breadcrumbs);
        Assert.Equal(500, s.Current.GameId);

        Assert.True(s.Pop());
        Assert.Equal(XonStatViewKind.FilteredGames, s.Current.Kind);
        Assert.Equal(10, s.Current.FilterPlayerId);
        Assert.Equal("duel", s.Current.Gametype);
        Assert.False(s.Current.HasGametypeFilter);
        Assert.True(s.Pop());
        Assert.Equal(10, s.Current.PlayerId);
        Assert.True(s.Pop());
        Assert.False(s.CanGoBack);
        Assert.False(s.Pop());
    }

    [Fact]
    public void SwitchTab_ClosesWhatWasOpened_EvenOnTheSameTab()
    {
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Players);
        s.PushPlayer(10);
        s.PushGame(5);
        s.SwitchTab(XonStatTab.Players);
        Assert.False(s.CanGoBack);
        Assert.Equal(XonStatViewKind.Players, s.Current.Kind);
        s.PushPlayer(10);
        s.SwitchTab(XonStatTab.Maps);
        Assert.Equal(new[] { "Maps" }, s.Breadcrumbs);
    }

    [Fact]
    public void Push_RefusesBadIdsAndTheViewAlreadyOpen()
    {
        var s = new XonStatBrowserState();
        Assert.False(s.PushPlayer(0));
        Assert.False(s.PushPlayer(-3));
        Assert.False(s.PushGame(0));
        Assert.True(s.PushPlayer(7));
        Assert.False(s.PushPlayer(7, "Again"));
        Assert.True(s.PushPlayer(8));
        Assert.True(s.PushFilteredGames(null, null, 3, null, "Map"));
        Assert.False(s.PushFilteredGames("all", null, 3, null, "Map"));
        Assert.True(s.PushFilteredGames(null, null, null, 3, "Server"));
        Assert.Equal(5, s.Breadcrumbs.Count);
    }

    [Fact]
    public void Push_ForgetsTheOldestStepsOfAnEndlessWalk()
    {
        var s = new XonStatBrowserState();
        for (int i = 1; i <= 200; i++) Assert.True(s.PushPlayer(i));
        Assert.Equal(200, s.Current.PlayerId);
        int back = 0;
        while (s.Pop()) back++;
        Assert.Equal(32, back);
    }

    [Fact]
    public void AMatchListForAMapOrServer_CanStillBeFilteredByMode()
    {
        var s = new XonStatBrowserState();
        s.PushFilteredGames(null, null, 9, null, "implosion");
        Assert.True(s.Current.HasGametypeFilter);
        Assert.True(s.SetGametype("ctf"));
        Assert.Equal("ctf", s.Current.Gametype);
        Assert.Equal(9, s.Current.FilterMapId);
    }

    // ------------------------------------------------------------------------------------------ stale answers

    private static XonStatOutcome Rows(int n) => new(true, Enumerable.Range(1, n).Select(i => new XonStatPlayerSummary { PlayerId = i, Rank = i }).ToArray(), n, null);
    private static XonStatOutcome Failed(string why = "no") => new(false, null, 0, why);

    [Fact]
    public void Complete_TakesOnlyTheNewestRequestsAnswer()
    {
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Players);
        XonStatRequest first = s.BeginRequest(), second = s.BeginRequest();
        Assert.False(s.Complete(first, Rows(3)));
        Assert.Equal(XonStatLoad.Loading, s.Current.Load);
        Assert.Null(s.Current.Data);
        Assert.True(s.Complete(second, Rows(5)));
        Assert.Equal(5, s.Current.Count);
        Assert.False(s.Complete(first, Failed()));
        Assert.Equal(XonStatLoad.Ready, s.Current.Load);
    }

    public static TheoryData<string> Moves => new() { "tab", "push", "query", "page", "cancel" };

    [Theory]
    [MemberData(nameof(Moves))]
    public void AnyMove_MakesTheAnswerOnItsWayStale(string move)
    {
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Players);
        XonStatView asked = s.Current;
        XonStatRequest r = s.BeginRequest();
        switch (move)
        {
            case "tab": s.SwitchTab(XonStatTab.Games); break;
            case "push": s.PushPlayer(4); break;
            case "query": s.SetQuery("bob"); break;
            case "page": s.SetPage(2); break;
            default: s.CancelRequests(); break;
        }
        Assert.False(s.Complete(r, Rows(3)));
        Assert.Null(asked.Data);
        // Not left waiting for an answer nobody will take: it loads when it is next opened.
        Assert.Equal(XonStatLoad.Idle, asked.Load);
    }

    [Fact]
    public void Pop_MakesTheAnswerStale_AndTheViewBelowKeepsItsOwn()
    {
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Players);
        s.Complete(s.BeginRequest(), Rows(12));
        s.PushPlayer(4);
        XonStatRequest r = s.BeginRequest();
        s.Pop();
        Assert.False(s.Complete(r, Failed()));
        Assert.Equal(XonStatLoad.Ready, s.Current.Load);
        Assert.Equal(12, s.Current.Count);
        Assert.Null(s.Current.Error);
    }

    [Fact]
    public void AFailedRefresh_KeepsWhatWasShown_AndARetryClearsTheError()
    {
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Players);
        s.Complete(s.BeginRequest(), Rows(3));
        s.Complete(s.BeginRequest(), Failed("offline"));
        Assert.Equal(XonStatLoad.Failed, s.Current.Load);
        Assert.Equal("offline", s.Current.Error);
        Assert.Equal(3, s.Current.Rows<XonStatPlayerSummary>().Count);
        s.Complete(s.BeginRequest(), Rows(4));
        Assert.Null(s.Current.Error);
        Assert.Equal(4, s.Current.Count);
    }

    // ---------------------------------------------------------------------------------------- pages, filters

    [Fact]
    public void Pages_StayInBounds()
    {
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Games);
        Assert.False(s.PreviousPage());
        Assert.False(s.NextPage()); // nothing loaded yet
        s.Complete(s.BeginRequest(), Rows(20));
        Assert.True(s.Current.HasNextPage);
        Assert.True(s.NextPage());
        Assert.Equal((2, XonStatLoad.Idle), (s.Current.Page, s.Current.Load));
        Assert.Null(s.Current.Data);
        Assert.False(s.NextPage()); // not before page 2 is there

        s.Complete(s.BeginRequest(), Rows(15)); // shorter than a full page: the last
        Assert.False(s.Current.HasNextPage);
        Assert.False(s.NextPage());
        Assert.True(s.PreviousPage());
        Assert.Equal(1, s.Current.Page);
        Assert.False(s.PreviousPage());
        Assert.False(s.SetPage(-5));
        Assert.Equal(1, s.Current.Page);
    }

    [Fact]
    public void ShortOrFailedPages_AndSingleRecords_HaveNoNext()
    {
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Maps);
        s.Complete(s.BeginRequest(), Rows(9));
        Assert.False(s.Current.HasNextPage);
        s.Complete(s.BeginRequest(), Rows(20));
        Assert.True(s.Current.HasNextPage);
        s.Complete(s.BeginRequest(), Failed());
        Assert.False(s.Current.HasNextPage);
        s.PushPlayer(3);
        s.Complete(s.BeginRequest(), new XonStatOutcome(true, new XonStatPlayerProfile(), 50, null));
        Assert.False(s.Current.IsPaged);
        Assert.False(s.NextPage());
        Assert.False(s.SetPage(2));
    }

    [Fact]
    public void RankOffset_ContinuesACountThatRestartsOnEveryPage()
    {
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Rankings);
        s.Complete(s.BeginRequest(), Rows(20));
        Assert.Equal(0, s.Current.RankOffset);
        s.NextPage();
        s.Complete(s.BeginRequest(), Rows(5));
        Assert.Equal(20, s.Current.RankOffset);
        s.Complete(s.BeginRequest(), new XonStatOutcome(true, new[] { new XonStatPlayerSummary { Rank = 21 } }, 1, null));
        Assert.Equal(0, s.Current.RankOffset); // XonStat gave the real place
    }

    [Fact]
    public void ChangingAFilter_GoesToTheFirstPage()
    {
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Games);
        s.Complete(s.BeginRequest(), Rows(20));
        s.NextPage();
        s.Current.ScrollOffset = 300f;
        Assert.True(s.SetGametype("ctf"));
        Assert.Equal((1, "ctf", XonStatLoad.Idle, 0f), (s.Current.Page, s.Current.Gametype, s.Current.Load, s.Current.ScrollOffset));
        Assert.False(s.SetGametype("CTF")); // already so

        s.SwitchTab(XonStatTab.Players);
        s.Complete(s.BeginRequest(), Rows(20));
        s.NextPage();
        Assert.True(s.SetQuery("  bob "));
        Assert.Equal((1, "bob"), (s.Current.Page, s.Current.Query));
        Assert.False(s.SetQuery("bob"));
        Assert.True(s.SetQuery(new string('x', 500)));
        Assert.Equal(64, s.Current.Query.Length);
    }

    [Fact]
    public void Filters_ApplyOnlyWhereTheyAreOffered_AndSurviveATabSwitch()
    {
        var s = new XonStatBrowserState();
        Assert.False(s.SetGametype("ctf"));
        Assert.False(s.SetQuery("bob"));
        s.SwitchTab(XonStatTab.Rankings);
        Assert.Equal("duel", s.Current.Gametype);
        Assert.False(s.SetGametype("all")); // there is no ranking of everything
        Assert.True(s.SetGametype("tdm"));
        s.SwitchTab(XonStatTab.Games);
        Assert.Equal("all", s.Current.Gametype);
        s.SwitchTab(XonStatTab.Rankings);
        Assert.Equal("tdm", s.Current.Gametype);
    }

    [Theory]
    [InlineData(null, "all")]
    [InlineData("", "all")]
    [InlineData(" CTF ", "ctf")]
    [InlineData("freezetag", "ft")]
    [InlineData("ka", "ka")]
    [InlineData("../ranks", "all")]
    [InlineData("a?b=c", "all")]
    [InlineData("averyverylonggametype", "all")]
    public void NormalizeGametype_LetsOnlyACodeThrough(string? given, string code) => Assert.Equal(code, XonStatBrowserState.NormalizeGametype(given));

    [Fact]
    public void ForgetMyStats_DropsTheOldKeysRecord()
    {
        var s = new XonStatBrowserState();
        s.Complete(s.BeginRequest(), new XonStatOutcome(true, new XonStatPlayerProfile { PlayerId = 1 }, 1, null));
        XonStatRequest r = s.BeginRequest();
        s.ForgetMyStats();
        Assert.False(s.Complete(r, new XonStatOutcome(true, new XonStatPlayerProfile { PlayerId = 1 }, 1, null)));
        Assert.Null(s.Current.Data);
        Assert.Equal(XonStatLoad.Idle, s.Current.Load);
    }

    // --------------------------------------------------------------------------------------------- formatting

    [Theory]
    [InlineData(10, 4, 0, "2.50")]
    [InlineData(0, 4, 0, "0.00")]
    [InlineData(7, 0, 0, "∞")]
    [InlineData(0, 0, 0, "—")]
    [InlineData(0, 0, 1.5, "1.50")]
    [InlineData(0, 0, double.NaN, "—")]
    public void KdRatio_SurvivesNoDeaths(int kills, int deaths, double reported, string text) => Assert.Equal(text, XonStatFormat.KdRatio(kills, deaths, reported));

    [Theory]
    [InlineData(14.25, "+14.3", 1)]
    [InlineData(-8.5, "-8.5", -1)]
    [InlineData(0.0, "0.0", 0)]
    [InlineData(-0.04, "0.0", 0)]
    [InlineData(null, "—", 0)]
    [InlineData(double.PositiveInfinity, "—", 0)]
    public void EloDelta_SaysItsSign_AndTheColourAgrees(double? delta, string text, int sign)
    {
        Assert.Equal(text, XonStatFormat.EloDelta(delta));
        Assert.Equal(sign, XonStatFormat.EloDeltaSign(delta));
    }

    [Theory]
    [InlineData(-5, "—")]
    [InlineData(0, "—")]
    [InlineData(45, "45s")]
    [InlineData(60, "1m 00s")]
    [InlineData(754, "12m 34s")]
    [InlineData(15120, "4h 12m")]
    [InlineData(86399, "23h 59m")]
    [InlineData(442800, "5d 3h")]
    public void Duration_UsesTheTwoLargestUnits(long seconds, string text) => Assert.Equal(text, XonStatFormat.Duration(seconds));

    [Fact]
    public void Numbers_DoNotDependOnTheComputersLanguage()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // Made by hand: the repository builds without the data of real languages.
            var commas = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
            (commas.NumberFormat.NumberDecimalSeparator, commas.NumberFormat.NumberGroupSeparator) = (",", ".");
            System.Globalization.CultureInfo.CurrentCulture = commas;
            Assert.Equal("1,5", 1.5.ToString("0.0"));
            Assert.Equal("12,345", XonStatFormat.Count(12345));
            Assert.Equal("62.5%", XonStatFormat.WinPct(62.5, 8));
            Assert.Equal("1.50", XonStatFormat.KdRatio(3, 2));
            Assert.Equal("+1.5", XonStatFormat.EloDelta(1.5));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void PercentagesRatingsAndRanks_StayInRange()
    {
        Assert.Equal("—", XonStatFormat.WinPct(50, 0));
        Assert.Equal("100.0%", XonStatFormat.WinPct(180, 4));
        Assert.Equal("—", XonStatFormat.Accuracy((double?)null));
        Assert.Equal("33.3%", XonStatFormat.Accuracy(33.33));
        Assert.Equal(1f, XonStatFormat.AccuracyFill(250));
        Assert.Equal(0f, XonStatFormat.AccuracyFill(-3));
        Assert.Equal(0f, XonStatFormat.AccuracyFill(double.NaN));
        Assert.Equal(0.5f, XonStatFormat.AccuracyFill(50));
        Assert.Equal("1651", XonStatFormat.Rating(1650.6));
        Assert.Equal("—", XonStatFormat.Rating(null));
        Assert.Equal("#12 / 5,000", XonStatFormat.Rank(12, 5000));
        Assert.Equal("#12", XonStatFormat.Rank(12));
        Assert.Equal("—", XonStatFormat.Rank(0, 5000));
    }

    [Fact]
    public void Ago_CountsUpToAWeek_ThenGivesTheDate()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("—", XonStatFormat.Ago(null, now));
        Assert.Equal("just now", XonStatFormat.Ago(now.AddSeconds(-20), now));
        Assert.Equal("just now", XonStatFormat.Ago(now.AddMinutes(3), now));
        Assert.Equal("5m ago", XonStatFormat.Ago(now.AddMinutes(-5), now));
        Assert.Equal("23h ago", XonStatFormat.Ago(now.AddHours(-23.5), now));
        Assert.Equal("6d ago", XonStatFormat.Ago(now.AddDays(-6.5), now));
        Assert.Equal(XonStatFormat.Date(now.AddDays(-30)), XonStatFormat.Ago(now.AddDays(-30), now));
    }

    [Fact]
    public void SortWeapons_DeadliestFirst_WithoutTheUnused()
    {
        var sorted = XonStatFormat.SortWeapons(new[]
        {
            new XonStatWeaponStats { WeaponCode = "arc" },
            new XonStatWeaponStats { WeaponCode = "shotgun", Frags = 5, Fired = 10 },
            new XonStatWeaponStats { WeaponCode = "vortex", Frags = 30, Fired = 90, AccuracyPct = 50 },
            new XonStatWeaponStats { WeaponCode = "mortar", Frags = 5, Fired = 80 },
            new XonStatWeaponStats { WeaponCode = "hook", Fired = 4 },
        });
        Assert.Equal(new[] { "vortex", "mortar", "shotgun", "hook" }, sorted.Select(w => w.WeaponCode));
        Assert.Empty(XonStatFormat.SortWeapons(null));
    }

    [Fact]
    public void RowAccuracy_IsWorkedOutWhenXonStatGivesNone()
    {
        Assert.Null(XonStatFormat.Accuracy(new XonStatGamePlayerRow()));
        Assert.Equal(12.5, XonStatFormat.Accuracy(new XonStatGamePlayerRow { AccuracyPct = 12.5 }));
        Assert.Equal(25.0, XonStatFormat.Accuracy(new XonStatGamePlayerRow
        {
            Weapons = new[] { new XonStatWeaponStats { Hit = 10, Fired = 20 }, new XonStatWeaponStats { Hit = 10, Fired = 60 } },
        }));
    }

    [Fact]
    public void Fingerprint_IsShortened_AndNothingElseIsEverShown()
    {
        const string fp = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789+/AbXYZ=";
        Assert.Equal("AbCdEf…bXYZ", XonStatFormat.Fingerprint(fp));
        Assert.Equal("—", XonStatFormat.Fingerprint(null));
        Assert.Equal("—", XonStatFormat.Fingerprint("  "));
        // A key put here by mistake: longer than a hash, or not base64.
        Assert.Equal("—", XonStatFormat.Fingerprint(Convert.ToBase64String(new byte[200])));
        Assert.Equal("—", XonStatFormat.Fingerprint("d0si\u0001\u0002secret"));
    }

    [Fact]
    public void ARealIdentity_ShowsItsStatusAndFingerprintOnly()
    {
        var store = new LegacyIdentityStore();
        Assert.Equal("No key", XonStatFormat.KeyStatus(store.PrimaryStatus));
        D0Identity id = store.GenerateIdentity();
        Assert.Equal("Unsigned key", XonStatFormat.KeyStatus(store.PrimaryStatus));
        Assert.Equal("Signed key", XonStatFormat.KeyStatus(D0KeyStatus.Signed));
        string shown = XonStatFormat.Fingerprint(store.PrimaryIdFp);
        Assert.Equal(11, shown.Length);
        Assert.StartsWith(shown[..6], id.Fingerprint);
    }

    [Fact]
    public void CleanPath_TakesPathsAsPeoplePasteThem()
    {
        Assert.Equal(@"C:\keys\key_0.d0sk", XonStatFormat.CleanPath(" \"C:\\keys\\key_0.d0sk\" "));
        Assert.Equal("", XonStatFormat.CleanPath(null));
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".xonotic/key_0.d0sk"), XonStatFormat.CleanPath("~/.xonotic/key_0.d0sk"));
    }

    [Fact]
    public void Result_SaysWonOnlyForThePlayerWhoWon()
    {
        var duel = new XonStatGameSummary { Winner = "^1Ali^7ce" };
        Assert.Equal(("Won", true), XonStatFormat.Result(duel, "^3alice"));
        Assert.Equal(("Alice won", false), XonStatFormat.Result(duel, "Bob"));
        Assert.Equal(("Alice won", false), XonStatFormat.Result(duel));
        Assert.Equal(("Red won", false), XonStatFormat.Result(new XonStatGameSummary { WinnerTeam = 5 }, "Bob"));
        Assert.Equal(("—", false), XonStatFormat.Result(new XonStatGameSummary(), ""));
    }

    [Fact]
    public void Scoreboard_GoesTeamByTeam_BestFirst()
    {
        static XonStatGamePlayerRow P(string n, int team, int score, int? rank = null) => new() { Nick = n, Team = team, Score = score, Rank = rank };
        var ctf = new XonStatGameDetail
        {
            TeamScores = new[] { new XonStatGameTeamScore { Team = 5, Score = 3 }, new XonStatGameTeamScore { Team = 14, Score = 7 } },
            Players = new[] { P("r1", 5, 90), P("watcher", 0, 0), P("b2", 14, 10), P("b1", 14, 40) },
        };
        Assert.True(XonStatFormat.IsTeamGame(ctf));
        Assert.Equal(new[] { "b1", "b2", "r1", "watcher" }, XonStatFormat.Scoreboard(ctf).Select(p => p.Nick));

        var dm = new XonStatGameDetail { Players = new[] { P("third", 0, 5), P("second", 0, 9, 2), P("first", 0, 8, 1) } };
        Assert.False(XonStatFormat.IsTeamGame(dm));
        Assert.Equal(new[] { "first", "second", "third" }, XonStatFormat.Scoreboard(dm).Select(p => p.Nick));
    }

    [Theory]
    [InlineData(null, "The request timed out.", "too long")]
    [InlineData(null, "", "could not be reached")]
    [InlineData(404, "x", "nothing recorded")]
    [InlineData(429, "x", "too many requests")]
    [InlineData(503, "x", "HTTP 503")]
    [InlineData(400, "", "HTTP 400")]
    public void FriendlyError_IsASentence(int? status, string detail, string part) => Assert.Contains(part, XonStatBrowserState.FriendlyError(status, detail));

    // ------------------------------------------------------------------------------- loading, start to finish

    private const string Idfp = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    private sealed class Net(Func<Uri, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public ConcurrentQueue<string> Asked { get; } = new();
        public Func<Uri, HttpResponseMessage> Answer { get; set; } = answer;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Asked.Enqueue(request.RequestUri!.PathAndQuery);
            return Task.FromResult(Answer(request.RequestUri));
        }
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Status(HttpStatusCode code) => new(code);

    private const string Hero = """
        { "player": { "player_id": 4242, "nick": "^1Vortex^7Hero", "stripped_nick": "VortexHero", "active_ind": true },
          "overall_stats": { "overall": { "games": 120, "wins": 75, "losses": 45, "total_kills": 1800, "total_deaths": 900, "alivetime": 36000, "favorite_map": "stormkeep" },
                             "dm": { "games": 80, "wins": 50, "total_kills": 1200, "total_deaths": 600 } },
          "elos": { "dm": { "elo": 1650.5, "games": 80 } },
          "weapons": { "devastator": { "actual": 30000, "max": 75000, "frags": 220 }, "vortex": { "actual": 45000, "max": 90000, "frags": 310 } },
          "recent_games": [ { "game_id": 99001, "game_type_cd": "dm", "map_name": "stormkeep", "winner": "VortexHero" } ] }
        """;

    private static HttpResponseMessage XonStat(Uri uri) => uri.AbsolutePath switch
    {
        "/skill" => Json("""[{ "game_type_cd": "overall", "player_id": 4242, "mu": 28.4, "sigma": 2.1 }]"""),
        "/player/4242.json" => Json(Hero),
        "/players.json" => Json("""{ "players": [ { "player_id": 10, "nick": "^3Alice", "elo": 1820.5, "games": 50, "wins": 35 } ] }"""),
        "/games.json" or "/player/10/games.json" => Json("""{ "games": [ { "game_id": 500, "game_type_cd": "ctf", "map_name": "implosion", "map_id": 9, "server_name": "US CTF", "server_id": 4, "duration": 720, "player_count": 8 } ] }"""),
        "/game/500.json" => Json("""
            { "game": { "game_id": 500, "game_type_cd": "ctf", "map_name": "implosion", "duration": 720 },
              "tstats": [ { "team": 5, "score": 10, "caps": 5 }, { "team": 14, "score": 6, "caps": 3 } ],
              "pgstats": [ { "player_id": 11, "nick": "Bob", "team": 14, "score": 200, "kills": 5, "deaths": 0 },
                           { "player_id": 10, "nick": "^3Alice", "team": 5, "score": 120, "kills": 24, "deaths": 8, "elo_before": 1810, "elo_delta": -10.5 } ] }
            """),
        "/ranks/duel.json" => Json("""{ "ranks": [ { "rank": 1, "player_id": 10, "nick": "^3Alice", "elo": 2100, "games": 200, "wins": 170 } ] }"""),
        "/servers.json" => Json("""{ "servers": [ { "server_id": 4, "name": "^4US CTF", "games": 1400, "players": 16 } ] }"""),
        "/maps.json" => Json("""{ "maps": [ { "map_id": 9, "name": "implosion", "games": 850, "game_type_cd": "ctf" } ] }"""),
        _ => Status(HttpStatusCode.NotFound),
    };

    /// <summary>What the control does for one view: begin, fetch, complete.</summary>
    private static async Task<XonStatView> Load(XonStatBrowserState s, XonStatClient client, string? fp = Idfp)
    {
        XonStatRequest r = s.BeginRequest();
        Assert.Equal(XonStatLoad.Loading, s.Current.Load);
        Assert.True(s.Complete(r, await XonStatBrowserState.FetchAsync(client, r, fp)));
        return s.Current;
    }

    [Fact]
    public async Task Loads_MyStats()
    {
        var net = new Net(XonStat);
        using var client = new XonStatClient(handler: net);
        XonStatView v = await Load(new XonStatBrowserState(), client);
        Assert.Equal((XonStatLoad.Ready, XonStatAbsence.None), (v.Load, v.Absence));
        XonStatPlayerProfile p = v.As<XonStatPlayerProfile>()!;
        Assert.Equal(4242, p.PlayerId);
        Assert.Equal(new[] { "vortex", "devastator" }, XonStatFormat.SortWeapons(p.Weapons).Select(w => w.WeaponCode));
        Assert.Equal(("Won", true), XonStatFormat.Result(Assert.Single(p.RecentGames), p.Nick));

        var tiles = XonStatFormat.Tiles(p).ToDictionary(t => t.Label);
        Assert.Equal(6, tiles.Count);
        Assert.Equal("120", tiles["Games played"].Value);
        Assert.Equal("62.5%", tiles["Win rate"].Value);
        Assert.Equal("2.00", tiles["Kills per death"].Value);
        Assert.Equal("10h 00m", tiles["Play time"].Value);
        Assert.Equal("Deathmatch", tiles["Best rating"].Detail);
    }

    [Fact]
    public async Task MyStats_WithoutAKey_AsksNobody()
    {
        var net = new Net(XonStat);
        using var client = new XonStatClient(handler: net);
        XonStatView v = await Load(new XonStatBrowserState(), client, "");
        Assert.Equal((XonStatLoad.Ready, XonStatAbsence.NoIdentity), (v.Load, v.Absence));
        Assert.Empty(net.Asked);
    }

    [Fact]
    public async Task MyStats_TellsAnUnknownKeyFromADeadConnection()
    {
        var net = new Net(_ => Status(HttpStatusCode.NotFound));
        using var client = new XonStatClient(handler: net);
        var s = new XonStatBrowserState();
        XonStatView v = await Load(s, client);
        Assert.Equal((XonStatLoad.Ready, XonStatAbsence.NotRecorded), (v.Load, v.Absence));

        net.Answer = _ => throw new HttpRequestException("no route");
        v = await Load(s, client);
        Assert.Equal(XonStatLoad.Failed, v.Load);
        Assert.Contains("could not be reached", v.Error);

        net.Answer = _ => Status(HttpStatusCode.BadGateway);
        v = await Load(s, client);
        Assert.Equal(XonStatLoad.Failed, v.Load);
        Assert.Contains("502", v.Error);
    }

    [Fact]
    public async Task Loads_SearchThenProfileThenThatPlayersMatches()
    {
        var net = new Net(XonStat);
        using var client = new XonStatClient(handler: net);
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Players);
        s.SetQuery("Ali ce&x");
        XonStatPlayerSummary found = Assert.Single((await Load(s, client)).Rows<XonStatPlayerSummary>());
        Assert.Equal("Alice", found.StrippedNick);
        Assert.StartsWith("/players?", net.Asked.First());
        Assert.StartsWith("/players.json?", net.Asked.Last());
        Assert.All(net.Asked, asked => Assert.DoesNotContain("&x", asked)); // the query is escaped

        s.PushPlayer(4242);
        Assert.Equal("Player 4242", s.Current.Title);
        await Load(s, client);
        Assert.Equal(new[] { "Players", "VortexHero" }, s.Breadcrumbs);

        s.PushFilteredGames("ctf", 10, null, null, "CTF");
        Assert.Equal(500, Assert.Single((await Load(s, client)).Rows<XonStatGameSummary>()).GameId);
        Assert.StartsWith("/player/10/games.json", net.Asked.Last());
    }

    [Fact]
    public async Task Loads_GamesWithTheirFilters_ThenTheScoreboard()
    {
        var net = new Net(XonStat);
        using var client = new XonStatClient(handler: net);
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Games);
        Assert.Equal(500, Assert.Single((await Load(s, client)).Rows<XonStatGameSummary>()).GameId);
        Assert.DoesNotContain("type=", net.Asked.Last());
        s.SetGametype("ctf");
        await Load(s, client);
        Assert.Contains("type=ctf", net.Asked.Last());
        s.PushFilteredGames(null, null, 9, null, "implosion");
        await Load(s, client);
        Assert.Contains("map_id=9", net.Asked.Last());
        s.PushFilteredGames(null, null, null, 4, "US CTF");
        await Load(s, client);
        Assert.Contains("server_id=4", net.Asked.Last());

        s.PushGame(500);
        XonStatGameDetail g = (await Load(s, client)).As<XonStatGameDetail>()!;
        Assert.True(XonStatFormat.IsTeamGame(g));
        var board = XonStatFormat.Scoreboard(g);
        Assert.Equal(new[] { "Alice", "Bob" }, board.Select(p => p.StrippedNick)); // the winning team first
        Assert.Equal("-10.5", XonStatFormat.EloDelta(board[0].EloDelta));
        Assert.Equal("∞", XonStatFormat.KdRatio(board[1].Kills, board[1].Deaths));
    }

    [Fact]
    public async Task Loads_RankingsServersAndMaps()
    {
        var net = new Net(XonStat);
        using var client = new XonStatClient(handler: net);
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Rankings);
        Assert.Equal((1, 10), Assert.Single((await Load(s, client)).Rows<XonStatPlayerSummary>().Select(p => (p.Rank, p.PlayerId))));
        s.SwitchTab(XonStatTab.Servers);
        Assert.Equal((4, "US CTF", 1400), Assert.Single((await Load(s, client)).Rows<XonStatServerSummary>().Select(x => (x.ServerId, x.StrippedName, x.GameCount))));
        s.SwitchTab(XonStatTab.Maps);
        Assert.Equal((9, "implosion", "ctf"), Assert.Single((await Load(s, client)).Rows<XonStatMapSummary>().Select(x => (x.MapId, x.Name, x.TopGametype))));
        // Back on a tab, its rows are still there.
        s.SwitchTab(XonStatTab.Rankings);
        Assert.Equal((XonStatLoad.Ready, 1), (s.Current.Load, s.Current.Count));
    }

    [Theory]
    [InlineData(XonStatTab.Players)]
    [InlineData(XonStatTab.Games)]
    [InlineData(XonStatTab.Rankings)]
    [InlineData(XonStatTab.Servers)]
    [InlineData(XonStatTab.Maps)]
    public async Task AfterAnError_ARetryLoads(XonStatTab tab)
    {
        var net = new Net(_ => Status(HttpStatusCode.InternalServerError));
        using var client = new XonStatClient(handler: net);
        var s = new XonStatBrowserState();
        s.SwitchTab(tab);
        XonStatView v = await Load(s, client);
        Assert.Equal(XonStatLoad.Failed, v.Load);
        Assert.Contains("500", v.Error);
        net.Answer = _ => Json("not json {");
        Assert.Equal(XonStatLoad.Failed, (await Load(s, client)).Load);
        net.Answer = XonStat;
        v = await Load(s, client);
        Assert.Equal((XonStatLoad.Ready, 1), (v.Load, v.Count));
        Assert.Null(v.Error);
    }

    [Fact]
    public async Task Fetch_ThrowsOnlyForTheCallersOwnCancellation()
    {
        using var client = new XonStatClient(handler: new Net(XonStat));
        var s = new XonStatBrowserState();
        s.SwitchTab(XonStatTab.Games);
        XonStatRequest r = s.BeginRequest();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => XonStatBrowserState.FetchAsync(client, r, Idfp, cts.Token));

        client.Dispose();
        XonStatOutcome o = await XonStatBrowserState.FetchAsync(client, r, Idfp);
        Assert.False(o.IsSuccess);
        Assert.NotNull(o.Error);
    }
}

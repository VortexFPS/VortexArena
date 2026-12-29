using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Parity tests for HUD Notify panel (<c>NotifyPanel</c>, panel #4) and the <c>MSG_INFO</c> notification
/// pipeline against Xonotic's <c>qcsrc/client/hud/panel/notify.qc</c>, <c>common/notifications/all.{qc,qh,inc}</c>,
/// <c>client/draw.qh</c>, and <c>server/damage.qc</c>.
/// </summary>
[Collection("GlobalState")]
public class HudNotifyMsgInfoParityTests : IDisposable
{
    private readonly IEngineServices _prevServices;
    private readonly INotificationSink _prevSink;
    private readonly bool _prevGentle;
    private readonly bool _prevWarmup;
    private readonly NotificationSystem.RecordingSink _rec = new();
    private readonly List<Scores> _subscribed = new();
    private readonly EngineServices _services;

    public HudNotifyMsgInfoParityTests()
    {
        Notifications.RegisterAll();
        Minigames.RegisterAll();
        StatusEffectsCatalog.RegisterAll();
        DeathMessages.ResetChoiceArgCounts();
        DeathMessages.EnsureChoiceArgCounts();

        _prevServices = Api.Services;
        _services = new EngineServices(new CollisionWorld());
        Api.Services = _services;

        _prevSink = NotificationSystem.Sink;
        _prevGentle = NotificationSystem.GentleMode;
        _prevWarmup = NotificationSystem.WarmupStage;
        NotificationSystem.Sink = _rec;
        NotificationSystem.GentleMode = false;
        NotificationSystem.WarmupStage = false;
        NotificationSystem.DefaultChoiceValue = 1;
        NotificationSystem.ChoiceValues.Clear();
    }

    public void Dispose()
    {
        foreach (var s in _subscribed) s.UnsubscribeFromDeaths();
        NotificationSystem.Sink = _prevSink;
        NotificationSystem.GentleMode = _prevGentle;
        NotificationSystem.WarmupStage = _prevWarmup;
        Api.Services = _prevServices;
    }

    private static Func<string, string?> CvarsOf(params (string Key, string Value)[] entries)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in entries) map[k] = v;
        return name => map.TryGetValue(name, out string? v) ? v : "";
    }

    // ============================================================================================
    //  Part 1: HudArgs / IconArgs, HUD Notify push resolution, and Console / ChatPanel routing
    // ============================================================================================

    [Fact]
    public void DeathSelfVoidEnt_PlacesOnlyVictimInRightSlot_NotMapperMessageInAttackerSlot()
    {
        var notif = Notifications.ByName(MsgType.Info, "DEATH_SELF_VOID_ENT");
        Assert.NotNull(notif);
        Assert.Equal("s1", notif!.HudArgs);
        Assert.Equal("notify_void", notif.Icon);
        Assert.Equal(InfoNotifDefault.Console, notif.InfoDefault);

        InfoRouteResult route = NotificationRouting.RouteInfo(
            notif,
            "^BGVictim^K1 was in the wrong place",
            new[] { "Victim", "was in the wrong place", "Lava Pit" },
            new[] { 0f });

        Assert.True(route.PrintConsole);
        Assert.False(route.PrintChat);
        Assert.True(route.PushHudNotify);
        Assert.Equal("notify_void", route.HudIcon);
        Assert.Equal("", route.HudAttacker);
        Assert.Equal("Victim", route.HudVictim);
    }

    [Fact]
    public void TriggerHurt_DefaultWrongPlaceMessage_EndToEndObituaryRoutesOnlyVictimToNotifyPanel()
    {
        var scores = new Scores();
        scores.SubscribeToDeaths(teamGame: false, ownsScore: false);
        _subscribed.Add(scores);

        var victim = new Player { NetName = "Victim", Flags = EntFlags.Client };
        scores.Register(victim);
        var hurt = new Entity { ClassName = "trigger_hurt", Message = "was in the wrong place" };

        var ev = new DeathEvent { Victim = victim, Attacker = null, Inflictor = hurt, DeathType = DeathTypes.Void };
        Combat.Death.Call(ref ev);

        var info = _rec.Log.First(d => d.Notification.RegistryName == "INFO_DEATH_SELF_VOID_ENT");
        Assert.Equal("^BGVictim^K1 was in the wrong place", info.Text);

        InfoRouteResult route = NotificationRouting.RouteInfo(
            info.Notification, info.Text, info.StringArgs, info.FloatArgs);
        Assert.True(route.PrintConsole);
        Assert.False(route.PrintChat);
        Assert.True(route.PushHudNotify);
        Assert.Equal("notify_void", route.HudIcon);
        Assert.Equal("", route.HudAttacker);
        Assert.Equal("Victim", route.HudVictim);
    }

    [Fact]
    public void DeathSelfCustom_PlacesOnlyVictimInRightSlot()
    {
        var notif = Notifications.ByName(MsgType.Info, "DEATH_SELF_CUSTOM");
        Assert.NotNull(notif);
        Assert.Equal("s1", notif!.HudArgs);
        Assert.Equal("notify_void", notif.Icon);

        InfoRouteResult route = NotificationRouting.RouteInfo(
            notif,
            "^BGVictim^K1 melted in acid",
            new[] { "Victim", "melted in acid", "Acid Vat" },
            new[] { 0f });

        Assert.True(route.PushHudNotify);
        Assert.Equal("notify_void", route.HudIcon);
        Assert.Equal("", route.HudAttacker);
        Assert.Equal("Victim", route.HudVictim);
    }

    [Theory]
    [InlineData("DEATH_SELF_FALL", "notify_fall")]
    [InlineData("DEATH_SELF_LAVA", "notify_lava")]
    [InlineData("DEATH_SELF_DROWN", "notify_water")]
    [InlineData("WEAPON_DEVASTATOR_SUICIDE", "weaponrocketlauncher")]
    [InlineData("WEAPON_THINKING_WITH_PORTALS", "notify_selfkill")]
    public void SelfDeaths_WithNonEmptyLocationInS2_NeverLeakLocationIntoAttackerSlot(string bareName, string expectedIcon)
    {
        var notif = Notifications.ByName(MsgType.Info, bareName);
        Assert.NotNull(notif);
        Assert.Equal("s1", notif!.HudArgs);

        InfoRouteResult route = NotificationRouting.RouteInfo(
            notif,
            "^BGVictim^K1 died (near Mid Bridge)",
            new[] { "Victim", "Mid Bridge" },
            new[] { 0f });

        Assert.True(route.PushHudNotify);
        Assert.Equal(expectedIcon, route.HudIcon);
        Assert.Equal("", route.HudAttacker);
        Assert.Equal("Victim", route.HudVictim);
    }

    [Theory]
    [InlineData("WEAPON_VORTEX_MURDER", "weaponnex")]
    [InlineData("WEAPON_SHOTGUN_MURDER_SLAP", "notify_melee_shotgun")]
    [InlineData("DEATH_MURDER_VOID_ENT", "notify_void")]
    [InlineData("DEATH_TEAMKILL_RED", "notify_teamkill_red")]
    public void MurdersAndTeamkills_MapS2ToAttackerAndS1ToVictim(string bareName, string expectedIcon)
    {
        var notif = Notifications.ByName(MsgType.Info, bareName);
        Assert.NotNull(notif);
        Assert.Equal("s2 s1", notif!.HudArgs);

        InfoRouteResult route = NotificationRouting.RouteInfo(
            notif,
            "obituary text",
            new[] { "Victim", "Attacker", "custom msg", "Bridge" },
            new[] { 0f, 0f });

        Assert.True(route.PushHudNotify);
        Assert.Equal(expectedIcon, route.HudIcon);
        Assert.Equal("Attacker", route.HudAttacker);
        Assert.Equal("Victim", route.HudVictim);
    }

    [Theory]
    [InlineData("CTF_CAPTURE_BROKEN_RED", "notify_red_captured")]
    [InlineData("CTF_CAPTURE_UNBROKEN_BLUE", "notify_blue_captured")]
    [InlineData("CTF_CAPTURE_TIME_YELLOW", "notify_yellow_captured")]
    [InlineData("CTF_PICKUP_PINK", "notify_pink_taken")]
    [InlineData("CTF_RETURN_RED", "notify_red_returned")]
    public void CtfRecordCaptures_DoNotPutPreviousRecordHolderInAttackerSlot(string bareName, string expectedIcon)
    {
        var notif = Notifications.ByName(MsgType.Info, bareName);
        Assert.NotNull(notif);
        Assert.Equal("s1", notif!.HudArgs);

        InfoRouteResult route = NotificationRouting.RouteInfo(
            notif,
            "ctf text",
            new[] { "Runner", "PreviousHolder" },
            new[] { 1234f, 1500f });

        Assert.True(route.PushHudNotify);
        Assert.Equal(expectedIcon, route.HudIcon);
        Assert.Equal("", route.HudAttacker);
        Assert.Equal("Runner", route.HudVictim);
    }

    [Theory]
    [InlineData("RACE_NEW_SET", "s1 f2race_time", "race_newrecordserver", new[] { 1f, 1234f }, "12.34")]
    [InlineData("RACE_NEW_IMPROVED", "s1 f2race_time", "race_newtime", new[] { 1f, 6543f, 7000f }, "1:05.43")]
    [InlineData("RACE_NEW_BROKEN", "s1 f2race_time", "race_newrankyellow", new[] { 1f, 1234f, 1500f }, "12.34")]
    [InlineData("RACE_FAIL_RANKED", "s1 f3race_time", "race_newfail", new[] { 1f, 1500f, 1234f }, "12.34")]
    [InlineData("RACE_FAIL_UNRANKED", "s1 f3race_time", "race_newfail", new[] { 1f, 1500f, 1234f }, "12.34")]
    [InlineData("RACE_NEW_MISSING_UID", "s1 f1race_time", "race_newfail", new[] { 987f }, "9.87")]
    [InlineData("RACE_NEW_MISSING_NAME", "s1 f1race_time", "race_newfail", new[] { 987f }, "9.87")]
    public void RaceNotifications_ResolveHudArgsWithFormattedRaceTime(
        string bareName, string expectedHudArgs, string expectedIcon, float[] flts, string expectedTime)
    {
        var notif = Notifications.ByName(MsgType.Info, bareName);
        Assert.NotNull(notif);
        Assert.Equal(expectedHudArgs, notif!.HudArgs);

        InfoRouteResult route = NotificationRouting.RouteInfo(
            notif,
            "race text",
            new[] { "Speedster", "OldHolder" },
            flts);

        Assert.True(route.PushHudNotify);
        Assert.Equal(expectedIcon, route.HudIcon);
        Assert.Equal("Speedster", route.HudAttacker);
        Assert.Equal(expectedTime, route.HudVictim);
    }

    [Fact]
    public void MinigameInvite_FormatsIconFromIconArgsWithoutMutatingDescriptor_AndRejectsTraversal()
    {
        var notif = Notifications.ByName(MsgType.Info, "MINIGAME_INVITE");
        Assert.NotNull(notif);
        Assert.Equal("s2", notif!.HudArgs);
        Assert.Equal("minigame1_d", notif.IconArgs);
        Assert.Equal("minigames/%s/icon_notif", notif.Icon);

        // Server-side formatting expands minigame1_name ("Tic Tac Toe")
        Assert.True(NotificationSystem.Info("MINIGAME_INVITE", "ttt_3", "Alice"));
        Assert.Contains("Tic Tac Toe", _rec.Last.Text);
        Assert.Contains("Alice", _rec.Last.Text);

        // Client-side routing resolves minigames/ttt/icon_notif and places inviter in right slot
        InfoRouteResult ttt = NotificationRouting.RouteInfo(
            notif, _rec.Last.Text, new[] { "ttt_3", "Alice" }, Array.Empty<float>());
        Assert.True(ttt.PushHudNotify);
        Assert.Equal("minigames/ttt/icon_notif", ttt.HudIcon);
        Assert.Equal("", ttt.HudAttacker);
        Assert.Equal("Alice", ttt.HudVictim);

        // Must NOT have mutated notif.Icon (unlike Xonotic's strzone bug); a second invite resolves pong
        Assert.Equal("minigames/%s/icon_notif", notif.Icon);
        InfoRouteResult pong = NotificationRouting.RouteInfo(
            notif, "invite", new[] { "pong_7", "Bob" }, Array.Empty<float>());
        Assert.True(pong.PushHudNotify);
        Assert.Equal("minigames/pong/icon_notif", pong.HudIcon);
        Assert.Equal("", pong.HudAttacker);
        Assert.Equal("Bob", pong.HudVictim);

        // Path-traversal session netname safely refuses to push a broken/malicious icon
        InfoRouteResult bad = NotificationRouting.RouteInfo(
            notif, "invite", new[] { "../../secret_1", "Eve" }, Array.Empty<float>());
        Assert.False(bad.PushHudNotify);
    }

    [Fact]
    public void AllRegisteredMsgInfo_SatisfyIconHudArgsParityInvariant_AndExcludeIconlessFromNotifyPanel()
    {
        var infos = Notifications.All.Where(n => n.Type == MsgType.Info).ToList();
        Assert.True(infos.Count >= 366, $"Expected at least 366 MSG_INFO entries, got {infos.Count}");

        int iconlessCount = 0;
        foreach (var n in infos)
        {
            bool hasIcon = !string.IsNullOrEmpty(n.Icon);
            bool hasHudArgs = !string.IsNullOrEmpty(n.HudArgs);
            Assert.True(hasIcon == hasHudArgs,
                $"{n.RegistryName}: Icon='{n.Icon}' and HudArgs='{n.HudArgs}' must both be set or both empty");
            Assert.NotEqual("weaponshockwave", n.Icon);

            if (!hasIcon)
            {
                iconlessCount++;
                InfoRouteResult route = NotificationRouting.RouteInfo(
                    n, "some info text", new[] { "A", "B" }, new[] { 1f, 2f },
                    CvarsOf((n.CvarName, "1")));
                Assert.False(route.PushHudNotify,
                    $"Iconless {n.RegistryName} must never push to NotifyPanel");
            }
        }
        Assert.True(iconlessCount >= 169);
    }

    [Fact]
    public void ConsoleVsChatPanelRouting_HonorsInfoDefault_AllowChatboxPrint_AndPerNotifCvar()
    {
        var consoleOnly = Notifications.ByName(MsgType.Info, "DEATH_SELF_VOID_ENT")!;
        var chatCon = Notifications.ByName(MsgType.Info, "JOIN_CONNECT")!;
        var chatAlias = Notifications.ByName(MsgType.Info, "CHAT_CONNECT")!;
        var disabled = Notifications.ByName(MsgType.Info, "ITEM_WEAPON_GOT")!;
        var teamedCtf = Notifications.ByName(MsgType.Info, "CTF_CAPTURE_RED")!;

        Assert.Equal(InfoNotifDefault.Console, consoleOnly.InfoDefault);
        Assert.Equal(InfoNotifDefault.ChatConsole, chatCon.InfoDefault);
        Assert.Equal(InfoNotifDefault.ChatConsole, chatAlias.InfoDefault);
        Assert.Equal(InfoNotifDefault.Disable, disabled.InfoDefault);
        Assert.False(disabled.Enabled);
        Assert.Equal("notification_INFO_CTF_CAPTURE", teamedCtf.CvarName);

        // N_CONSOLE under allow_chatboxprint = 0, 1, 2
        var rCon0 = NotificationRouting.RouteInfo(consoleOnly, "line", new[] { "V", "msg", "" }, new[] { 0f },
            CvarsOf(("notification_allow_chatboxprint", "0")));
        Assert.True(rCon0.PrintConsole);
        Assert.False(rCon0.PrintChat);

        var rCon1 = NotificationRouting.RouteInfo(consoleOnly, "line", new[] { "V", "msg", "" }, new[] { 0f },
            CvarsOf(("notification_allow_chatboxprint", "1")));
        Assert.True(rCon1.PrintConsole);
        Assert.False(rCon1.PrintChat);

        var rCon2 = NotificationRouting.RouteInfo(consoleOnly, "line", new[] { "V", "msg", "" }, new[] { 0f },
            CvarsOf(("notification_allow_chatboxprint", "2")));
        Assert.True(rCon2.PrintConsole);
        Assert.True(rCon2.PrintChat);

        // N_CHATCON under allow_chatboxprint = 0 vs 1 vs 2 (never pushes to NotifyPanel)
        var rChat0 = NotificationRouting.RouteInfo(chatCon, "Alice connected", new[] { "Alice" }, Array.Empty<float>(),
            CvarsOf(("notification_allow_chatboxprint", "0")));
        Assert.True(rChat0.PrintConsole);
        Assert.False(rChat0.PrintChat);
        Assert.False(rChat0.PushHudNotify);

        var rChat1 = NotificationRouting.RouteInfo(chatCon, "Alice connected", new[] { "Alice" }, Array.Empty<float>(),
            CvarsOf(("notification_allow_chatboxprint", "1")));
        Assert.True(rChat1.PrintConsole);
        Assert.True(rChat1.PrintChat);
        Assert.False(rChat1.PushHudNotify);

        var rAlias1 = NotificationRouting.RouteInfo(chatAlias, "Alice connected", new[] { "Alice" }, Array.Empty<float>(),
            CvarsOf(("notification_allow_chatboxprint", "1")));
        Assert.True(rAlias1.PrintConsole);
        Assert.True(rAlias1.PrintChat);
        Assert.False(rAlias1.PushHudNotify);

        // N_DISABLE: off by default, enabled when user sets notification_INFO_ITEM_WEAPON_GOT = 1 or 2
        var rOff = NotificationRouting.RouteInfo(disabled, "You got the Vortex", Array.Empty<string>(), new[] { 0f });
        Assert.False(rOff.PrintConsole);
        Assert.False(rOff.PrintChat);
        Assert.False(rOff.PushHudNotify);

        var rOn = NotificationRouting.RouteInfo(disabled, "You got the Vortex", Array.Empty<string>(), new[] { 0f },
            CvarsOf(("notification_INFO_ITEM_WEAPON_GOT", "1"), ("notification_allow_chatboxprint", "1")));
        Assert.True(rOn.PrintConsole);
        Assert.False(rOn.PrintChat);

        var rOnChat = NotificationRouting.RouteInfo(disabled, "You got the Vortex", Array.Empty<string>(), new[] { 0f },
            CvarsOf(("notification_INFO_ITEM_WEAPON_GOT", "2"), ("notification_allow_chatboxprint", "1")));
        Assert.True(rOnChat.PrintConsole);
        Assert.True(rOnChat.PrintChat);

        // Teamed family cvar override disables all team variants via shared cvar name
        var rTeamOff = NotificationRouting.RouteInfo(teamedCtf, "Alice captured the RED flag", new[] { "Alice" }, Array.Empty<float>(),
            CvarsOf(("notification_INFO_CTF_CAPTURE", "0")));
        Assert.False(rTeamOff.PrintConsole);
        Assert.False(rTeamOff.PrintChat);
        Assert.False(rTeamOff.PushHudNotify);
    }

    // ============================================================================================
    //  Part 2: Text, argument-order, token-expansion, bystander broadcast, and missing entries
    // ============================================================================================

    [Fact]
    public void WeaponShotgunMurderSlap_PutsAttackerFirstAndVictimSecondInMessageText()
    {
        // s1 = victim ("Bob"), s2 = attacker ("Alice"), s3 = "", f1 = 0, f2 = 0
        Assert.True(NotificationSystem.Info("WEAPON_SHOTGUN_MURDER_SLAP", "Bob", "Alice", "", 0, 0));
        Assert.Equal("^BGAlice^K1 slapped ^BGBob^K1 around a bit with a large Shotgun", _rec.Last.Text);
    }

    [Fact]
    public void SpreeInf_FormatsMilestonePhrases_GentleVariants_AndResetsColorToBg()
    {
        // Milestone 3 (TRIPLE FRAG!) with newline on (default)
        Assert.True(NotificationSystem.Info("WEAPON_VORTEX_MURDER", "Bob", "Alice", "", 0, 3));
        Assert.Equal(
            "^BGAlice^K1 made a TRIPLE FRAG! \n^BGBob^K1 has been vaporized by ^BGAlice^K1's Vortex",
            _rec.Last.Text);

        // Milestone 5 (RAGE!) with newline off
        _services.Cvars.Set("notification_show_sprees_info_newline", "0");
        Assert.True(NotificationSystem.Info("WEAPON_VORTEX_MURDER", "Bob", "Alice", "", 0, 5));
        Assert.Equal(
            "^BGAlice^K1 unlocked RAGE! ^BGBob^K1 has been vaporized by ^BGAlice^K1's Vortex",
            _rec.Last.Text);

        // Gentle mode milestone 3 (TRIPLE SCORE!)
        NotificationSystem.GentleMode = true;
        Assert.True(NotificationSystem.Info("WEAPON_VORTEX_MURDER", "Bob", "Alice", "", 0, 3));
        Assert.Equal(
            "^BGAlice^K1 made a TRIPLE SCORE! ^BGBob^K1 has been vaporized by ^BGAlice^K1's Vortex",
            _rec.Last.Text);

        // Non-milestone streak with specialonly = 0 and first blood (spree == -1) both reset to ^BG
        NotificationSystem.GentleMode = false;
        _services.Cvars.Set("notification_show_sprees_info_specialonly", "0");
        Assert.True(NotificationSystem.Info("WEAPON_VORTEX_MURDER", "Bob", "Alice", "", 0, 4));
        Assert.StartsWith("^BGAlice^K1 has 4 frags in a row! ^BGBob", _rec.Last.Text);

        Assert.True(NotificationSystem.Info("WEAPON_VORTEX_MURDER", "Bob", "Alice", "", 0, -1));
        Assert.StartsWith("^BGAlice^K1 drew first blood! ^BGBob", _rec.Last.Text);
    }

    [Fact]
    public void DeathMurderVoidEnt_HashReplace_HandlesBothAppendAndInlineHashReplacement()
    {
        // Without '#': appends " ^BG<attacker><last_color>" instead of gluing with no space
        Assert.True(NotificationSystem.Info("DEATH_MURDER_VOID_ENT",
            "Player1", "Player2", "was thrown into a world of hurt by", "", 0, 0));
        Assert.Equal(
            "^BGPlayer1^K1 was thrown into a world of hurt by ^BGPlayer2^K1",
            _rec.Last.Text);

        // With '#': replaces '#' inline and restores ^K1 color afterwards
        Assert.True(NotificationSystem.Info("DEATH_MURDER_VOID_ENT",
            "Player1", "Player2", "was tossed by # into the chasm", "", 0, 0));
        Assert.Equal(
            "^BGPlayer1^K1 was tossed by ^BGPlayer2^K1 into the chasm",
            _rec.Last.Text);

        // With location enabled: location follows cleanly after restored color
        _services.Cvars.Set("notification_show_location", "1");
        Assert.True(NotificationSystem.Info("DEATH_MURDER_VOID_ENT",
            "Player1", "Player2", "was thrown into a world of hurt by", "Bottomless Pit", 0, 0));
        Assert.Equal(
            "^BGPlayer1^K1 was thrown into a world of hurt by ^BGPlayer2^K1 (near Bottomless Pit)",
            _rec.Last.Text);
    }

    [Fact]
    public void DeathSelfCustom_Obituary_EmitsMultiToVictimAndInfoDeathSelfGenericToBystanders()
    {
        var scores = new Scores();
        scores.SubscribeToDeaths(teamGame: false, ownsScore: false);
        _subscribed.Add(scores);

        var victim = new Player { NetName = "Victim", Flags = EntFlags.Client };
        scores.Register(victim);
        var inflictor = new Entity { Message = "dissolved in acid" };

        var ev = new DeathEvent { Victim = victim, Attacker = victim, Inflictor = inflictor, DeathType = DeathTypes.Custom };
        Combat.Death.Call(ref ev);

        // Victim received both CENTER_DEATH_SELF_CUSTOM and INFO_DEATH_SELF_GENERIC via MULTI_DEATH_SELF_CUSTOM
        Assert.Contains(_rec.Log, d =>
            d.Notification.RegistryName == "CENTER_DEATH_SELF_CUSTOM"
            && d.Broadcast == NotifBroadcast.One
            && ReferenceEquals(d.Target, victim));
        Assert.Contains(_rec.Log, d =>
            d.Notification.RegistryName == "INFO_DEATH_SELF_GENERIC"
            && d.Broadcast == NotifBroadcast.One
            && ReferenceEquals(d.Target, victim));

        // Bystanders receive INFO_DEATH_SELF_GENERIC (matching Xonotic damage.qc:159 & all.inc:901)
        Assert.Contains(_rec.Log, d =>
            d.Notification.RegistryName == "INFO_DEATH_SELF_GENERIC"
            && d.Broadcast == NotifBroadcast.AllExcept
            && ReferenceEquals(d.Target, victim));
        Assert.DoesNotContain(_rec.Log, d => d.Notification.RegistryName == "INFO_DEATH_SELF_CUSTOM");
    }

    [Fact]
    public void CorrectedWeaponAndItemStrings_AndMissingNineEntries_MatchXonoticAllInc()
    {
        Assert.Equal("^BG%s%s^K1 was pummeled by ^BG%s^K1's Seeker rockets%s%s",
            Notifications.ByName(MsgType.Info, "WEAPON_SEEKER_MURDER_SPRAY")!.Normal);
        Assert.Equal("^BG%s%s^K1 was tagged by ^BG%s^K1's Seeker%s%s",
            Notifications.ByName(MsgType.Info, "WEAPON_SEEKER_MURDER_TAG")!.Normal);
        Assert.Equal("^BG%s%s^K1 was gunned down by ^BG%s^K1's Shotgun%s%s",
            Notifications.ByName(MsgType.Info, "WEAPON_SHOTGUN_MURDER")!.Normal);
        Assert.Equal("^BG%s%s^K1 failed to hide from ^BG%s^K1's Rifle%s%s",
            Notifications.ByName(MsgType.Info, "WEAPON_RIFLE_MURDER_PIERCING")!.Normal);
        Assert.Equal("^BG%s%s^K1 has been sublimated by ^BG%s^K1's Vaporizer%s%s",
            Notifications.ByName(MsgType.Info, "WEAPON_VAPORIZER_MURDER")!.Normal);
        Assert.Equal("^F1%s %s^BG is unable to fire, but its ^F1%s^BG can",
            Notifications.ByName(MsgType.Info, "ITEM_WEAPON_PRIMORSEC")!.Normal);

        var buffGot = Notifications.ByName(MsgType.Info, "ITEM_BUFF_GOT")!;
        Assert.Equal(0, buffGot.StringCount);
        Assert.Equal(1, buffGot.FloatCount);
        Assert.Equal("item_buffname", buffGot.Args);
        Assert.Equal("^BGYou got the %s^BG buff!", buffGot.Normal);

        // The 9 newly added Xonotic MSG_INFO entries
        var forcedSpec = Notifications.ByName(MsgType.Info, "JOIN_PREVENT_FORCEDSPEC");
        Assert.NotNull(forcedSpec);
        Assert.Equal("^K1You may only spectate or observe at this time.", forcedSpec!.Normal);

        foreach (string suf in new[] { "RED", "BLUE", "YELLOW", "PINK" })
        {
            var ab = Notifications.ByName(MsgType.Info, "TEAMCHANGE_ALREADYBEST_" + suf);
            var ft = Notifications.ByName(MsgType.Info, "TEAMCHANGE_FORCEDTEAM_" + suf);
            Assert.NotNull(ab);
            Assert.NotNull(ft);
            Assert.Equal("notification_INFO_TEAMCHANGE_ALREADYBEST", ab!.CvarName);
            Assert.Equal("notification_INFO_TEAMCHANGE_FORCEDTEAM", ft!.CvarName);
        }
    }

    // ============================================================================================
    //  Part 3: NotifyPanel visual rendering math (aspect fit, inset, scoreboard dim, intermission, configure)
    // ============================================================================================

    [Fact]
    public void FitAspect_PreservesImageAspectAndCentersInsideBox()
    {
        // Wide 2:1 weapon icon inside a 40x40 square box -> 40x20 centered vertically at y + 10
        var wide = NotifyPanelLayout.FitAspect(100f, 20f, 40f, 40f, 256f, 128f);
        Assert.Equal(100f, wide.X, 3);
        Assert.Equal(30f, wide.Y, 3);
        Assert.Equal(40f, wide.W, 3);
        Assert.Equal(20f, wide.H, 3);

        // Square 1:1 death icon inside a 80x40 wide box (icon_aspect=2) -> 40x40 centered horizontally at x + 20
        var sq = NotifyPanelLayout.FitAspect(100f, 20f, 80f, 40f, 128f, 128f);
        Assert.Equal(120f, sq.X, 3);
        Assert.Equal(20f, sq.Y, 3);
        Assert.Equal(40f, sq.W, 3);
        Assert.Equal(40f, sq.H, 3);

        // Tall 1:2 icon inside a 40x40 square box -> 20x40 centered horizontally at x + 10
        var tall = NotifyPanelLayout.FitAspect(10f, 5f, 40f, 40f, 64f, 128f);
        Assert.Equal(20f, tall.X, 3);
        Assert.Equal(5f, tall.Y, 3);
        Assert.Equal(20f, tall.W, 3);
        Assert.Equal(40f, tall.H, 3);
    }

    [Fact]
    public void ComputeInsetRect_AppliesPaddingOnAllFourSides()
    {
        var r = NotifyPanelLayout.ComputeInsetRect(200f, 100f, 6f);
        Assert.Equal(6f, r.X, 3);
        Assert.Equal(6f, r.Y, 3);
        Assert.Equal(188f, r.W, 3);
        Assert.Equal(88f, r.H, 3);
    }

    [Fact]
    public void ScoreboardDimming_HidesWhenEmpty_DimsToHalfWhenOverlapping_StaysOpaqueWhenClear()
    {
        var panel = new NotifyPanelLayout.RectF(730f, 800f, 265f, 200f);
        var overlappingSb = new NotifyPanelLayout.RectF(150f, 150f, 700f, 700f); // overlaps [730..850, 800..850]
        var clearSb = new NotifyPanelLayout.RectF(150f, 100f, 500f, 500f);       // ends at x=650, y=600

        // No scoreboard up -> 1.0
        Assert.Equal(1f, NotifyPanelLayout.ComputeScoreboardAlphaScale(0f, false, false, panel, overlappingSb), 3);

        // Empty under scoreboard -> minalpha = 0 -> blends as (1 - scoreboard_fade_alpha)
        Assert.Equal(0f, NotifyPanelLayout.ComputeScoreboardAlphaScale(1f, false, false, panel, overlappingSb), 3);
        Assert.Equal(0.4f, NotifyPanelLayout.ComputeScoreboardAlphaScale(0.6f, false, false, panel, overlappingSb), 3);

        // Non-empty + overlapping scoreboard -> minalpha = 0.5 -> max(0.5, 1 - sbFade)
        Assert.Equal(0.5f, NotifyPanelLayout.ComputeScoreboardAlphaScale(1f, true, false, panel, overlappingSb), 3);
        Assert.Equal(0.7f, NotifyPanelLayout.ComputeScoreboardAlphaScale(0.3f, true, false, panel, overlappingSb), 3);

        // Non-empty + clear of scoreboard -> minalpha = 1.0
        Assert.Equal(1f, NotifyPanelLayout.ComputeScoreboardAlphaScale(1f, true, false, panel, clearSb), 3);

        // Configure mode -> never dimmed
        Assert.Equal(1f, NotifyPanelLayout.ComputeScoreboardAlphaScale(1f, false, true, panel, overlappingSb), 3);
    }

    [Fact]
    public void Intermission_DoublesFadeRateMatchingNotifyQc()
    {
        // Normal play: hold=10, fade=3
        Assert.Equal(1f, NotifyPanelLayout.ComputeEntryAlpha(age: 9.5f, holdTime: 10f, fadeTime: 3f, false, 0f), 3);
        Assert.Equal(0.5f, NotifyPanelLayout.ComputeEntryAlpha(age: 11.5f, holdTime: 10f, fadeTime: 3f, false, 0f), 3);
        Assert.Equal(0f, NotifyPanelLayout.ComputeEntryAlpha(age: 13f, holdTime: 10f, fadeTime: 3f, false, 0f), 3);

        // Entry pushed when intermission begins: effective fade_start = 10 - elapsed, so hold ends at t=5 and fade ends at t=6.5
        Assert.Equal(1f, NotifyPanelLayout.ComputeEntryAlpha(age: 4.5f, holdTime: 10f, fadeTime: 3f, true, 4.5f), 3);
        Assert.Equal(1f, NotifyPanelLayout.ComputeEntryAlpha(age: 5.0f, holdTime: 10f, fadeTime: 3f, true, 5.0f), 3);
        Assert.Equal(0.5f, NotifyPanelLayout.ComputeEntryAlpha(age: 5.75f, holdTime: 10f, fadeTime: 3f, true, 5.75f), 3);
        Assert.Equal(0f, NotifyPanelLayout.ComputeEntryAlpha(age: 6.5f, holdTime: 10f, fadeTime: 3f, true, 6.5f), 3);

        // Entry pushed at t=0, intermission starts at t=2: at t=6 (age=6, elapsed=4) hold ends; at t=7.5 (elapsed=5.5) alpha=0
        Assert.Equal(1f, NotifyPanelLayout.ComputeEntryAlpha(age: 6f, holdTime: 10f, fadeTime: 3f, true, 4f), 3);
        Assert.Equal(0f, NotifyPanelLayout.ComputeEntryAlpha(age: 7.5f, holdTime: 10f, fadeTime: 3f, true, 5.5f), 3);
    }

    [Fact]
    public void ConfigureAlpha_DecaysAcrossSampleRowsUsingFloatDivision()
    {
        // entry_count = 5: 1.2 - 0/5 = 1.0, 1.2 - 1/5 = 1.0, 1.2 - 2/5 = 0.8, 1.2 - 3/5 = 0.6, 1.2 - 4/5 = 0.4
        Assert.Equal(1.0f, NotifyPanelLayout.ComputeConfigureAlpha(0, 5), 3);
        Assert.Equal(1.0f, NotifyPanelLayout.ComputeConfigureAlpha(1, 5), 3);
        Assert.Equal(0.8f, NotifyPanelLayout.ComputeConfigureAlpha(2, 5), 3);
        Assert.Equal(0.6f, NotifyPanelLayout.ComputeConfigureAlpha(3, 5), 3);
        Assert.Equal(0.4f, NotifyPanelLayout.ComputeConfigureAlpha(4, 5), 3);
    }

    // ============================================================================================
    //  MSG_CENTER parity audit (S1-A) against Xonotic all.inc
    // ============================================================================================

    [Fact]
    public void AllRegisteredInfoAndCenter_HaveMatchingFormatPlaceholderAndArgTokenCounts()
    {
        var specRe = new System.Text.RegularExpressions.Regex(@"%(?:\.\d+)?[sdf]");
        var targets = Notifications.All.Where(n => n.Type is MsgType.Info or MsgType.Center).ToList();
        Assert.True(targets.Count >= 366 + 292);

        foreach (var n in targets)
        {
            int argCount = string.IsNullOrWhiteSpace(n.Args)
                ? 0
                : n.Args.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

            int normalSpecs = specRe.Matches(n.Normal.Replace("%%", "")).Count;
            Assert.True(normalSpecs == argCount,
                $"{n.RegistryName}.Normal has {normalSpecs} format specifiers for {argCount} args ({n.Args}): {n.Normal}");

            if (!string.IsNullOrEmpty(n.Gentle))
            {
                int gentleSpecs = specRe.Matches(n.Gentle.Replace("%%", "")).Count;
                // Upstream Xonotic all.inc:292 intentionally ships INFO_DEATH_MURDER_NADE_NAPALM.Gentle with 4 %s for 5 args.
                bool allowedUpstreamShort = n.RegistryName == "INFO_DEATH_MURDER_NADE_NAPALM" && gentleSpecs == 4;
                Assert.True(gentleSpecs == argCount || allowedUpstreamShort,
                    $"{n.RegistryName}.Gentle has {gentleSpecs} format specifiers for {argCount} args ({n.Args}): {n.Gentle}");
            }
        }
    }

    [Fact]
    public void MsgCenterAudit_FixedWeaponCtfOvertimeGentleAndMissingEntriesMatchXonoticAllInc()
    {
        // Fixed placeholder-count mismatches
        var noAmmo = Notifications.ByName(MsgType.Center, "ITEM_WEAPON_NOAMMO")!;
        Assert.Equal("^BGYou don't have enough ammo for the ^F1%s", noAmmo.Normal);
        Assert.Equal("item_centime 0", noAmmo.Durcnt);

        var primOrSec = Notifications.ByName(MsgType.Center, "ITEM_WEAPON_PRIMORSEC")!;
        Assert.Equal("^F1%s %s^BG is unable to fire, but its ^F1%s^BG can", primOrSec.Normal);
        Assert.Equal("item_centime 0", primOrSec.Durcnt);

        var passReq = Notifications.ByName(MsgType.Center, "CTF_PASS_REQUESTING")!;
        Assert.True(passReq.Enabled);
        Assert.Equal("^BGRequesting %s^BG to pass you the flag", passReq.Normal);
        Assert.True(NotificationSystem.Center(new Player(), "CTF_PASS_REQUESTING", "Alice"));
        Assert.Equal("^BGRequesting Alice^BG to pass you the flag", _rec.Last.Text);

        // Fixed CTF color resets, Enabled flag, and teamed cvar name
        var ctfCapRed = Notifications.ByName(MsgType.Center, "CTF_CAPTURE_RED")!;
        Assert.True(ctfCapRed.Enabled);
        Assert.Equal("^BGYou captured the ^1RED^BG flag!", ctfCapRed.Normal);
        Assert.Equal("notification_CENTER_CTF_CAPTURE", ctfCapRed.CvarName);

        var ctfPickBlue = Notifications.ByName(MsgType.Center, "CTF_PICKUP_BLUE")!;
        Assert.True(ctfPickBlue.Enabled);
        Assert.Equal("^BOLD^BGYou got the ^4BLUE^BG flag!", ctfPickBlue.Normal);
        Assert.Equal("notification_CENTER_CTF_PICKUP", ctfPickBlue.CvarName);

        // Fixed text & gentle variants
        Assert.Equal("^BGYou dropped the %s^BG buff!", Notifications.ByName(MsgType.Center, "ITEM_BUFF_DROP")!.Normal);
        Assert.Equal("^BOLD^K1You were fragged by a turret!", Notifications.ByName(MsgType.Center, "DEATH_SELF_TURRET")!.Normal);
        Assert.Equal("^BOLD^K1You had an unfortunate run in with a turret!", Notifications.ByName(MsgType.Center, "DEATH_SELF_TURRET")!.Gentle);
        Assert.Equal("^F2Now playing ^F4OVERTIME^F2!\nKeep fragging until we have a winner!", Notifications.ByName(MsgType.Center, "OVERTIME_FRAG")!.Normal);
        Assert.Equal("^F2Now playing ^F4OVERTIME^F2!\nKeep scoring until we have a winner!", Notifications.ByName(MsgType.Center, "OVERTIME_FRAG")!.Gentle);
        Assert.Equal("^F2Now playing ^F4OVERTIME^F2!\n^BGAdded ^F4%s^BG to the game!", Notifications.ByName(MsgType.Center, "OVERTIME_TIME")!.Normal);
        Assert.Equal("^BOLD^K1%sYou scored against ^BG%s^K1 while they were typing^BG%s",
            Notifications.ByName(MsgType.Center, "DEATH_MURDER_TYPEFRAG_VERBOSE")!.Gentle);
        Assert.Equal("^BOLD^K1%sYou were scored against by ^BG%s^K1 while typing^BG%s",
            Notifications.ByName(MsgType.Center, "DEATH_MURDER_TYPEFRAGGED_VERBOSE")!.Gentle);
        Assert.True(Notifications.ByName(MsgType.Center, "DEATH_SELF_TEAMCHANGE")!.Enabled);
        Assert.True(Notifications.ByName(MsgType.Center, "DEATH_SELF_AUTOTEAMCHANGE")!.Enabled);

        // 10 newly added Xonotic MSG_CENTER entries
        Assert.NotNull(Notifications.ByName(MsgType.Center, "JOIN_PREVENT_FORCEDSPEC"));
        Assert.NotNull(Notifications.ByName(MsgType.Center, "JOIN_PREVENT_MAXPLAYERS"));
        foreach (string suf in new[] { "RED", "BLUE", "YELLOW", "PINK" })
        {
            var ab = Notifications.ByName(MsgType.Center, "TEAMCHANGE_ALREADYBEST_" + suf);
            var ft = Notifications.ByName(MsgType.Center, "TEAMCHANGE_FORCEDTEAM_" + suf);
            Assert.NotNull(ab);
            Assert.NotNull(ft);
            Assert.Equal("notification_CENTER_TEAMCHANGE_ALREADYBEST", ab!.CvarName);
            Assert.Equal("notification_CENTER_TEAMCHANGE_FORCEDTEAM", ft!.CvarName);
        }
    }

    // ============================================================================================
    //  MSG_ANNCE, MSG_MULTI, and MSG_CHOICE parity audit (S2-A) against Xonotic all.inc
    // ============================================================================================

    [Fact]
    public void MsgAnnceAudit_QueuetimeAndGentleDefaultsAndRoutingMatchXonoticAllInc()
    {
        var annces = Notifications.All.Where(n => n.Type == MsgType.Annce).ToList();
        Assert.Equal(80, annces.Count);

        // Countdown ticks, BEGIN, and TIMEOUT must all use ANNCE_INSTANT (-1f) so they bypass the queue
        var begin = Notifications.ByName(MsgType.Annce, "BEGIN")!;
        var timeout = Notifications.ByName(MsgType.Annce, "TIMEOUT")!;
        var num1 = Notifications.ByName(MsgType.Annce, "NUM_1")!;
        var gs5 = Notifications.ByName(MsgType.Annce, "NUM_GAMESTART_5")!;
        var gs6 = Notifications.ByName(MsgType.Annce, "NUM_GAMESTART_6")!;
        Assert.Equal(-1f, begin.Queuetime);
        Assert.Equal(-1f, timeout.Queuetime);
        Assert.Equal(-1f, num1.Queuetime);
        Assert.Equal(-1f, gs5.Queuetime);
        Assert.Equal(-1f, gs6.Queuetime);
        Assert.Equal(AnnceNotifDefault.Always, gs5.AnnceDefault);
        Assert.Equal(AnnceNotifDefault.Never, gs6.AnnceDefault);

        // Achievements, killstreaks, headshot, prepare, remaining, vote use ANNCE_DEFTIME (2f)
        var airshot = Notifications.ByName(MsgType.Annce, "ACHIEVEMENT_AIRSHOT")!;
        var electro = Notifications.ByName(MsgType.Annce, "ACHIEVEMENT_ELECTROBITCH")!;
        var ks03 = Notifications.ByName(MsgType.Annce, "KILLSTREAK_03")!;
        var headshot = Notifications.ByName(MsgType.Annce, "HEADSHOT")!;
        var multifrag = Notifications.ByName(MsgType.Annce, "MULTIFRAG")!;
        Assert.Equal(2f, airshot.Queuetime);
        Assert.Equal(2f, electro.Queuetime);
        Assert.Equal(2f, ks03.Queuetime);
        Assert.Equal(2f, headshot.Queuetime);
        Assert.Equal(2f, multifrag.Queuetime);
        Assert.Equal(AnnceNotifDefault.GentleOff, airshot.AnnceDefault);
        Assert.Equal(AnnceNotifDefault.Always, electro.AnnceDefault);
        Assert.Equal(AnnceNotifDefault.GentleOff, ks03.AnnceDefault);
        Assert.Equal(AnnceNotifDefault.Always, headshot.AnnceDefault);
        Assert.Equal(AnnceNotifDefault.Never, multifrag.AnnceDefault);

        // No announcer should be left at default 0f queuetime
        Assert.All(annces, n => Assert.True(n.Queuetime == -1f || n.Queuetime == 2f,
            $"{n.RegistryName} has unexpected Queuetime={n.Queuetime}"));

        // ShouldPlayAnnouncer: N___NEVER off unless cvar enables; N_GNTLOFF suppressed by cl_gentle or cl_gentle_messages; N__ALWAYS unaffected
        Assert.False(NotificationRouting.ShouldPlayAnnouncer(multifrag));
        Assert.True(NotificationRouting.ShouldPlayAnnouncer(multifrag, CvarsOf(("notification_ANNCE_MULTIFRAG", "2"))));
        Assert.True(NotificationRouting.ShouldPlayAnnouncer(ks03));
        Assert.False(NotificationRouting.ShouldPlayAnnouncer(ks03, CvarsOf(("cl_gentle", "1"))));
        Assert.False(NotificationRouting.ShouldPlayAnnouncer(ks03, CvarsOf(("cl_gentle_messages", "1"))));
        Assert.True(NotificationRouting.ShouldPlayAnnouncer(ks03, CvarsOf(("notification_ANNCE_KILLSTREAK_03", "2"), ("cl_gentle", "1"))));
        Assert.True(NotificationRouting.ShouldPlayAnnouncer(begin, CvarsOf(("cl_gentle", "1"))));
        Assert.False(NotificationRouting.ShouldPlayAnnouncer(begin, CvarsOf(("notification_ANNCE_BEGIN", "0"))));
    }

    [Fact]
    public void MsgMultiAudit_AllSubNotificationsResolve_AndDeathMurderMonsterIncludesCenter()
    {
        var multis = Notifications.All.Where(n => n.Type == MsgType.Multi).ToList();
        Assert.True(multis.Count >= 162);

        foreach (var m in multis)
        {
            if (!string.IsNullOrEmpty(m.MultiAnnce))
                Assert.NotNull(Notifications.ByName(MsgType.Annce, m.MultiAnnce));
            if (!string.IsNullOrEmpty(m.MultiInfo))
                Assert.NotNull(Notifications.ByName(MsgType.Info, m.MultiInfo));
            if (!string.IsNullOrEmpty(m.MultiCenter))
                Assert.NotNull(Notifications.ByName(MsgType.Center, m.MultiCenter));
        }

        // Regression: RegisterMulti used to shadow RegisterGeneratedMulti and drop CENTER_DEATH_SELF_MONSTER
        var monsterMurder = Notifications.ByName(MsgType.Multi, "DEATH_MURDER_MONSTER")!;
        Assert.Equal("DEATH_MURDER_MONSTER", monsterMurder.MultiInfo);
        Assert.Equal("DEATH_SELF_MONSTER", monsterMurder.MultiCenter);

        var victim = new Player { NetName = "Victim", Flags = EntFlags.Client };
        Assert.True(NotificationSystem.Send(NotifBroadcast.One, victim, MsgType.Multi, "DEATH_MURDER_MONSTER",
            "Victim", "MonsterOwner", "", 0, 0));
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "INFO_DEATH_MURDER_MONSTER");
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "CENTER_DEATH_SELF_MONSTER");
    }

    [Fact]
    public void MsgChoiceAudit_AllOptionsResolveAndDiffer_AndNeutralEnemyVerboseAndCtfDefaultsMatchAllInc()
    {
        var choices = Notifications.All.Where(n => n.Type == MsgType.Choice).ToList();
        Assert.Equal(33, choices.Count);

        foreach (var c in choices)
        {
            Assert.False(string.IsNullOrEmpty(c.ChoiceOptionA), $"{c.RegistryName} missing OptionA");
            Assert.False(string.IsNullOrEmpty(c.ChoiceOptionB), $"{c.RegistryName} missing OptionB");
            Assert.NotEqual(c.ChoiceOptionA, c.ChoiceOptionB);
            Assert.NotNull(Notifications.ByName(c.ChoiceType, c.ChoiceOptionA!));
            Assert.NotNull(Notifications.ByName(c.ChoiceType, c.ChoiceOptionB!));
        }

        // Regression: CHOICE_CTF_PICKUP_ENEMY_NEUTRAL previously pointed OptionB to the non-verbose entry
        var neutralEnemy = Notifications.ByName(MsgType.Choice, "CTF_PICKUP_ENEMY_NEUTRAL")!;
        Assert.Equal("CTF_PICKUP_ENEMY_NEUTRAL", neutralEnemy.ChoiceOptionA);
        Assert.Equal("CTF_PICKUP_ENEMY_NEUTRAL_VERBOSE", neutralEnemy.ChoiceOptionB);

        // Xonotic all.inc:1053-1055: the 12 CTF capture-time choices default to N_VERBOSE (2), others to N__NORMAL (1)
        foreach (string fam in new[] { "CTF_CAPTURE_BROKEN_", "CTF_CAPTURE_TIME_", "CTF_CAPTURE_UNBROKEN_" })
        {
            foreach (string suf in new[] { "RED", "BLUE", "YELLOW", "PINK" })
                Assert.Equal(NotificationChoiceState.OptionB, Notifications.ByName(MsgType.Choice, fam + suf)!.ChoiceDefault);
        }
        Assert.Equal(NotificationChoiceState.OptionA, Notifications.ByName(MsgType.Choice, "FRAG")!.ChoiceDefault);
    }

    [Fact]
    public void NotificationChoiceState_FillDefaultsFromCatalog_AndReplicateFromCvars_HonorPerChoiceDefaults()
    {
        var frag = Notifications.ByName(MsgType.Choice, "FRAG")!;
        var typefrag = Notifications.ByName(MsgType.Choice, "TYPEFRAG")!;
        var ctfTimeRed = Notifications.ByName(MsgType.Choice, "CTF_CAPTURE_TIME_RED")!;
        var ctfBrokenBlue = Notifications.ByName(MsgType.Choice, "CTF_CAPTURE_BROKEN_BLUE")!;
        var ctfUnbrokenYellow = Notifications.ByName(MsgType.Choice, "CTF_CAPTURE_UNBROKEN_YELLOW")!;

        var seeded = new NotificationChoiceState();
        seeded.FillDefaultsFromCatalog();
        Assert.Equal(NotificationChoiceState.OptionA, seeded.Get(frag.ChoiceIdx));
        Assert.Equal(NotificationChoiceState.OptionA, seeded.Get(typefrag.ChoiceIdx));
        foreach (string fam in new[] { "CTF_CAPTURE_BROKEN_", "CTF_CAPTURE_TIME_", "CTF_CAPTURE_UNBROKEN_" })
            foreach (string suf in new[] { "RED", "BLUE", "YELLOW", "PINK" })
                Assert.Equal(NotificationChoiceState.OptionB, seeded.Get(Notifications.ByName(MsgType.Choice, fam + suf)!.ChoiceIdx));

        // ReplicateFromCvars without an explicit uniform defaultValue falls back to each choice's ChoiceDefault
        var overrides = new Dictionary<string, int>
        {
            ["notification_CHOICE_FRAG"] = NotificationChoiceState.OptionB,
            ["notification_CHOICE_CTF_CAPTURE_TIME"] = NotificationChoiceState.Suppress,
        };
        var replicated = new NotificationChoiceState();
        replicated.ReplicateFromCvars(name => overrides.TryGetValue(name, out int v) ? v : (int?)null);
        Assert.Equal(NotificationChoiceState.OptionB, replicated.Get(frag.ChoiceIdx));
        Assert.Equal(NotificationChoiceState.OptionA, replicated.Get(typefrag.ChoiceIdx));
        // MULTITEAM_CHOICE: notification_CHOICE_CTF_CAPTURE_TIME applies to all 4 team variants
        foreach (string suf in new[] { "RED", "BLUE", "YELLOW", "PINK" })
            Assert.Equal(NotificationChoiceState.Suppress, replicated.Get(Notifications.ByName(MsgType.Choice, "CTF_CAPTURE_TIME_" + suf)!.ChoiceIdx));
        Assert.Equal(NotificationChoiceState.OptionB, replicated.Get(ctfBrokenBlue.ChoiceIdx));
        Assert.Equal(NotificationChoiceState.OptionB, replicated.Get(ctfUnbrokenYellow.ChoiceIdx));

        // Explicit defaultValue override continues to apply uniformly to unset cvars
        var uniform = new NotificationChoiceState();
        uniform.ReplicateFromCvars(_ => null, defaultValue: NotificationChoiceState.OptionA);
        Assert.Equal(NotificationChoiceState.OptionA, uniform.Get(ctfBrokenBlue.ChoiceIdx));
    }

    [Fact]
    public void ServerChoiceState_SentcvarAndBroadcastDispatch_UseCatalogChoiceDefault_AndDoNotLeakChoiceValues()
    {
        var world = new GameWorld(new CollisionWorld()) { MapName = "boil" };
        world.Boot("dm");
        NotificationSystem.Sink = _rec;
        _rec.Clear();

        var frag = Notifications.ByName(MsgType.Choice, "FRAG")!;
        var typefrag = Notifications.ByName(MsgType.Choice, "TYPEFRAG")!;
        var ctfTimeRed = Notifications.ByName(MsgType.Choice, "CTF_CAPTURE_TIME_RED")!;
        var ctfTimeBlue = Notifications.ByName(MsgType.Choice, "CTF_CAPTURE_TIME_BLUE")!;
        var ctfBrokenBlue = Notifications.ByName(MsgType.Choice, "CTF_CAPTURE_BROKEN_BLUE")!;

        var player = new Player { NetName = "Client1", Flags = EntFlags.Client, PlayerId = 1 };
        world.Commands.Execute($"sentcvar {frag.CvarName} 2",
            isServerConsole: false, caller: player);

        var st = world.Commands.GetChoiceState(player);
        Assert.NotNull(st);
        Assert.Equal(NotificationChoiceState.OptionB, st!.Get(frag.ChoiceIdx));
        Assert.Equal(NotificationChoiceState.OptionA, st.Get(typefrag.ChoiceIdx));
        Assert.Equal(NotificationChoiceState.OptionB, st.Get(ctfTimeRed.ChoiceIdx));
        Assert.Equal(NotificationChoiceState.OptionB, st.Get(ctfBrokenBlue.ChoiceIdx));

        // Multiteam choice sentcvar (notification_CHOICE_CTF_CAPTURE_TIME) updates all 4 team variants together
        Assert.Equal("notification_CHOICE_CTF_CAPTURE_TIME", ctfTimeRed.CvarName);
        Assert.Equal(ctfTimeRed.CvarName, ctfTimeBlue.CvarName);
        Assert.Equal(ctfTimeRed.ChoiceIdx, ctfTimeBlue.ChoiceIdx);
        world.Commands.Execute("sentcvar notification_CHOICE_CTF_CAPTURE_TIME 1",
            isServerConsole: false, caller: player);
        Assert.Equal(NotificationChoiceState.OptionA, st.Get(ctfTimeRed.ChoiceIdx));
        Assert.Equal(NotificationChoiceState.OptionA, st.Get(ctfTimeBlue.ChoiceIdx));

        // Unparsable choice cvar falls back to that choice's ChoiceDefault (OptionB for CTF capture time)
        world.Commands.Execute($"sentcvar {ctfTimeRed.CvarName} bogus",
            isServerConsole: false, caller: player);
        Assert.Equal(NotificationChoiceState.OptionB, st.Get(ctfTimeRed.ChoiceIdx));

        // Broadcast CHOICE with empty ChoiceValues respects ChoiceDefault (OptionB = timed capture)
        NotificationSystem.ChoiceValues.Clear();
        _rec.Clear();
        Assert.True(NotificationSystem.Send(NotifBroadcast.All, null, MsgType.Choice, "CTF_CAPTURE_TIME_RED", "Runner", 1234f));
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "INFO_CTF_CAPTURE_TIME_RED");
        Assert.DoesNotContain(_rec.Log, d => d.Notification.RegistryName == "INFO_CTF_CAPTURE_RED");

        // Explicit per-choice override to OptionA selects the timeless variant
        _rec.Clear();
        NotificationSystem.ChoiceValues["CHOICE_CTF_CAPTURE_TIME_RED"] = NotificationChoiceState.OptionA;
        Assert.True(NotificationSystem.Send(NotifBroadcast.All, null, MsgType.Choice, "CTF_CAPTURE_TIME_RED", "Runner", 1234f));
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "INFO_CTF_CAPTURE_RED");
        NotificationSystem.ChoiceValues.Clear();

        // Scores.SendChoiceToOne clears ChoiceValues after sending so one player's preferences never leak
        var victim = new Player { NetName = "Victim", Flags = EntFlags.Client, PlayerId = 2 };
        world.Scores.Register(player);
        world.Scores.Register(victim);
        world.Scores.Obituary(attacker: player, victim: victim, deathType: DeathTypes.FromWeapon("vortex"), teamGame: false);
        Assert.Empty(NotificationSystem.ChoiceValues);
    }

    [Fact]
    public void MultiteamChoice_CvarNamesAndIndices_MatchDialogSettingsGameAndXonoticAllQh()
    {
        Assert.Equal(18, NotificationChoiceIndexer.AssignChoiceIndices());

        var registeredCvars = Notifications.All
            .Where(n => n.Type == MsgType.Choice)
            .Select(n => n.CvarName)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(18, registeredCvars.Count);

        // Every notification_CHOICE_* cvar bound by DialogSettingsGame.cs:730-746 must be in the replicated set
        string[] uiChoiceCvars =
        {
            "notification_CHOICE_FRAG", "notification_CHOICE_FRAGGED",
            "notification_CHOICE_TYPEFRAG", "notification_CHOICE_TYPEFRAGGED",
            "notification_CHOICE_FRAG_FIRE", "notification_CHOICE_FRAGGED_FIRE",
            "notification_CHOICE_FRAG_FREEZE", "notification_CHOICE_FRAGGED_FREEZE",
            "notification_CHOICE_CTF_CAPTURE_TIME", "notification_CHOICE_CTF_CAPTURE_BROKEN",
            "notification_CHOICE_CTF_CAPTURE_UNBROKEN",
            "notification_CHOICE_CTF_PICKUP_ENEMY", "notification_CHOICE_CTF_PICKUP_ENEMY_TEAM",
            "notification_CHOICE_CTF_PICKUP_ENEMY_NEUTRAL",
        };
        foreach (string cvar in uiChoiceCvars)
            Assert.Contains(cvar, registeredCvars);

        // All 5 MULTITEAM_CHOICE families collapse RED/BLUE/YELLOW/PINK onto one shared ChoiceIdx + CvarName
        foreach (string prefix in new[] { "CTF_CAPTURE_BROKEN", "CTF_CAPTURE_TIME", "CTF_CAPTURE_UNBROKEN", "CTF_PICKUP_TEAM", "CTF_PICKUP_ENEMY_OTHER" })
        {
            var red = Notifications.ByName(MsgType.Choice, $"{prefix}_RED")!;
            Assert.Equal($"notification_CHOICE_{prefix}", red.CvarName);
            foreach (string suf in new[] { "BLUE", "YELLOW", "PINK" })
            {
                var other = Notifications.ByName(MsgType.Choice, $"{prefix}_{suf}")!;
                Assert.Equal(red.CvarName, other.CvarName);
                Assert.Equal(red.ChoiceIdx, other.ChoiceIdx);
            }
        }
    }

    [Fact]
    public void CtfChoiceDispatch_HonorsPerRecipientPreferences_OnPickupAndCapture()
    {
        var world = new GameWorld(new CollisionWorld()) { MapName = "boil" };
        world.Boot("ctf");
        var ctf = Assert.IsType<Ctf>(world.GameType);
        Assert.NotNull(ctf.ChoiceStateProvider);

        ctf.SpawnFlag(Teams.Red, new System.Numerics.Vector3(0, 0, 0), System.Numerics.Vector3.Zero);
        ctf.SpawnFlag(Teams.Blue, new System.Numerics.Vector3(500, 0, 0), System.Numerics.Vector3.Zero);
        ctf.DelayedInit();

        Player runner = world.Clients.ClientConnect(netName: "Runner").Player;
        runner.IsObserver = false;
        runner.Team = Teams.Red;

        Player defTerse = world.Clients.ClientConnect(netName: "DefTerse").Player;
        defTerse.IsObserver = false;
        defTerse.Team = Teams.Blue;

        Player defVerbose = world.Clients.ClientConnect(netName: "DefVerbose").Player;
        defVerbose.IsObserver = false;
        defVerbose.Team = Teams.Blue;

        Player defSuppress = world.Clients.ClientConnect(netName: "DefSuppress").Player;
        defSuppress.IsObserver = false;
        defSuppress.Team = Teams.Blue;

        Player spectator = world.Clients.ClientConnect(netName: "Spec").Player;
        spectator.IsObserver = true;
        spectator.Spectatee = runner;

        // Replicate distinct per-client preferences using the exact Game Settings UI cvar names
        world.Commands.Execute("sentcvar notification_CHOICE_CTF_PICKUP_ENEMY 1", isServerConsole: false, caller: defTerse);
        world.Commands.Execute("sentcvar notification_CHOICE_CTF_PICKUP_ENEMY 2", isServerConsole: false, caller: defVerbose);
        world.Commands.Execute("sentcvar notification_CHOICE_CTF_PICKUP_ENEMY 0", isServerConsole: false, caller: defSuppress);

        world.Commands.Execute("sentcvar notification_CHOICE_CTF_CAPTURE_TIME 1", isServerConsole: false, caller: defTerse);
        world.Commands.Execute("sentcvar notification_CHOICE_CTF_CAPTURE_TIME 2", isServerConsole: false, caller: defVerbose);
        world.Commands.Execute("sentcvar notification_CHOICE_CTF_CAPTURE_TIME 0", isServerConsole: false, caller: defSuppress);
        // runner and spectator never sent notification_CHOICE_CTF_CAPTURE_TIME -> catalog default OptionB (timed)

        ctf.Tick(world.Clients.Players); // populates _lastRoster

        // 1) Pickup: Red runner picks up Blue flag -> Blue defenders get their own CHOICE_CTF_PICKUP_ENEMY option
        NotificationSystem.Sink = _rec;
        _rec.Clear();
        Assert.True(ctf.Pickup(runner, ctf.Flags[Teams.Blue]));
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "CENTER_CTF_PICKUP_ENEMY" && ReferenceEquals(d.Target, defTerse));
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "CENTER_CTF_PICKUP_ENEMY_VERBOSE" && ReferenceEquals(d.Target, defVerbose));
        Assert.DoesNotContain(_rec.Log, d => d.Notification.RegistryName.StartsWith("CENTER_CTF_PICKUP_ENEMY", StringComparison.Ordinal) && ReferenceEquals(d.Target, defSuppress));
        Assert.Empty(NotificationSystem.ChoiceValues);

        // 2) Capture: runner captures Blue flag at Red base -> each non-bot client (including spectator) gets ONE personalized NotifBroadcast.OneOnly line
        _rec.Clear();
        Assert.Equal(Teams.Blue, ctf.Capture(runner));
        Assert.Single(_rec.Log, d => d.Notification.RegistryName == "INFO_CTF_CAPTURE_BLUE" && d.Broadcast == NotifBroadcast.OneOnly && ReferenceEquals(d.Target, defTerse));
        Assert.Single(_rec.Log, d => d.Notification.RegistryName == "INFO_CTF_CAPTURE_TIME_BLUE" && d.Broadcast == NotifBroadcast.OneOnly && ReferenceEquals(d.Target, defVerbose));
        Assert.Single(_rec.Log, d => d.Notification.RegistryName == "INFO_CTF_CAPTURE_TIME_BLUE" && d.Broadcast == NotifBroadcast.OneOnly && ReferenceEquals(d.Target, runner));
        Assert.Single(_rec.Log, d => d.Notification.RegistryName == "INFO_CTF_CAPTURE_TIME_BLUE" && d.Broadcast == NotifBroadcast.OneOnly && ReferenceEquals(d.Target, spectator));
        Assert.DoesNotContain(_rec.Log, d => d.Notification.RegistryName.StartsWith("INFO_CTF_CAPTURE", StringComparison.Ordinal) && ReferenceEquals(d.Target, defSuppress));
        Assert.Empty(NotificationSystem.ChoiceValues);
    }

    [Fact]
    public void ServerLifecycleAndTeamChange_EmitExactXonoticEntries_NotLegacyAliases()
    {
        var world = new GameWorld(new CollisionWorld()) { MapName = "boil" };
        world.Boot("tdm");
        NotificationSystem.Sink = _rec;
        _rec.Clear();

        // Connect and disconnect emit INFO_JOIN_CONNECT / INFO_QUIT_DISCONNECT (not legacy CHAT_CONNECT / CHAT_DISCONNECT)
        Player alice = world.Clients.ClientConnect(netName: "Alice").Player;
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "INFO_JOIN_CONNECT" && d.StringArgs.Length == 1 && d.StringArgs[0] == "Alice");
        Assert.DoesNotContain(_rec.Log, d => d.Notification.RegistryName == "INFO_CHAT_CONNECT");

        // Countdown tick 0 emits COUNTDOWN_BEGIN -> ANNCE_BEGIN + CENTER_COUNTDOWN_BEGIN
        _rec.Clear();
        world.Warmup.OnCountdownTick?.Invoke(0);
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "ANNCE_BEGIN");
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "CENTER_COUNTDOWN_BEGIN");

        // selectteam auto when already on best team emits both INFO + CENTER TEAMCHANGE_ALREADYBEST_<TEAM>
        alice.IsObserver = false;
        alice.Team = Teams.Red;
        Player bob = world.Clients.ClientConnect(netName: "Bob").Player;
        bob.IsObserver = false;
        bob.Team = Teams.Blue;
        Player carol = world.Clients.ClientConnect(netName: "Carol").Player;
        carol.IsObserver = false;
        carol.Team = Teams.Blue;

        _rec.Clear();
        world.Commands.Execute("selectteam auto", isServerConsole: false, caller: alice);
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "INFO_TEAMCHANGE_ALREADYBEST_RED" && ReferenceEquals(d.Target, alice));
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "CENTER_TEAMCHANGE_ALREADYBEST_RED" && ReferenceEquals(d.Target, alice));
        Assert.DoesNotContain(_rec.Log, d => d.Notification.RegistryName == "CENTER_TEAMCHANGE_ALREADYBEST");

        // Disconnect emits INFO_QUIT_DISCONNECT
        _rec.Clear();
        world.Clients.ClientDisconnect(alice);
        Assert.Contains(_rec.Log, d => d.Notification.RegistryName == "INFO_QUIT_DISCONNECT" && d.StringArgs.Length == 1 && d.StringArgs[0] == "Alice");
        Assert.DoesNotContain(_rec.Log, d => d.Notification.RegistryName == "INFO_CHAT_DISCONNECT");
    }

    [Fact]
    public void CtfCaptureTime_DecodesCentisecondsToSeconds()
    {
        Notification timeRed = Notifications.ByName(MsgType.Info, "CTF_CAPTURE_TIME_RED")!;
        string[] resolvedTime = NotifTokens.Resolve(timeRed.Args, ["Runner"], [1234f], timeRed.Normal);
        Assert.Equal(["Runner", "12.34"], resolvedTime);

        Notification unbroken = Notifications.ByName(MsgType.Info, "CTF_CAPTURE_UNBROKEN_RED")!;
        string[] resolvedUnbroken = NotifTokens.Resolve(unbroken.Args, ["Runner", "Ares"], [3284f, 1155f], unbroken.Normal);
        Assert.Equal(["Runner", "32.84", "Ares", "11.55"], resolvedUnbroken);

        Notification broken = Notifications.ByName(MsgType.Info, "CTF_CAPTURE_BROKEN_BLUE")!;
        string[] resolvedBroken = NotifTokens.Resolve(broken.Args, ["Ares", "Runner"], [985f, 1155f], broken.Normal);
        Assert.Equal(["Ares", "9.85", "Runner", "11.55"], resolvedBroken);
    }
}

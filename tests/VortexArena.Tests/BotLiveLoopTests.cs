using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using VortexArena.Server.Bot;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// T39 — the HavocBot LIVE-LOOP wiring (QC bot_serverframe / bot_fixcount / sys_phys_ai): the gap these pin
/// is that BotBrain was complete but had ZERO live callers, so <c>--bots N</c> spawned inert
/// standing bots. Covered here:
///   - the pure bot_fixcount target math (bot_number / minplayers fill, bot_vs_human, caps, empty-server);
///   - the GameWorld integration: bot_number fills one bot per frame after the 2.5s sentinel, the bots spawn
///     with a model, MOVE, acquire each other as enemies and fire through the human weapon path, and a
///     bot_number drop trims them again;
///   - a dead bot presses jump while DEAD_DEAD (QC bot_think:144-147) and respawns through the DEAD_* machine;
///   - the waypoint load-once path through GameWorld.ConfigReader (.waypoints + .cache, no AutoLink);
///   - BotDanger.CheckDanger classification (clear / lava / trigger_hurt).
/// </summary>
[Collection("GlobalState")]
public class BotLiveLoopTests
{
    public BotLiveLoopTests()
    {
        // reset ambient global state per test (the suite runs single-threaded; see TestParallelization).
        Api.Services = new EngineServices(new CollisionWorld());
        Cvars.RegisterDefaults();
    }

    // =============================================================================================
    // harness
    // =============================================================================================

    /// <summary>A big flat floor (Quake Z-up, top at Z=0) like the VehicleRuntimeTests harness.</summary>
    private static CollisionWorld FlatFloor()
    {
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new Vector3(-4096f, -4096f, -64f), new Vector3(4096f, 4096f, 0f), SuperContents.Solid));
        world.BuildGrid();
        return world;
    }

    private static List<EntityDict> SpawnDicts(params Vector3[] spots)
    {
        var dicts = new List<EntityDict> { new("worldspawn") };
        foreach (Vector3 s in spots)
            dicts.Add(new EntityDict("info_player_deathmatch", s));
        return dicts;
    }

    /// <summary>Advance the world tick-by-tick until its sim time reaches <paramref name="until"/>.</summary>
    private static void RunTo(GameWorld world, float until, Action? perFrame = null)
    {
        while (world.Time < until)
        {
            world.Frame(SimulationLoop.TicRate);
            perFrame?.Invoke();
        }
    }

    // Keep the real world and bot loop. Observe the parameters at the engine
    // boundary, where accidentally moving the endpoint to mins is expensive
    // but often invisible in gameplay (NoMonsters skips player bodies).
    private sealed class CombatTrace(GameWorld world) : IEngineServices, ITraceService
    {
        private IEngineServices Inner => world.ServerServices;
        public ITraceService Trace => this;
        public IEntityService Entities => Inner.Entities;
        public ICvarService Cvars => Inner.Cvars;
        public IGameClock Clock => Inner.Clock;
        public IModelService Models => Inner.Models;
        public ISoundService Sound => Inner.Sound;
        public ISurfaceService Surfaces => Inner.Surfaces;
        public bool CheckPvs(Vector3 from, Vector3 to) => Inner.Trace.CheckPvs(from, to);
        public int PointContents(Vector3 point) => Inner.Trace.PointContents(point);
        public bool BoxTouchesBrushModel(Entity model, Entity toucher, Vector3 mins, Vector3 maxs, bool compat)
            => Inner.Trace.BoxTouchesBrushModel(model, toucher, mins, maxs, compat);
        public int EnemyRays { get; private set; }

        TraceResult ITraceService.Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end,
            MoveFilter filter, Entity? ignore)
        {
            if (filter == MoveFilter.NoMonsters && ignore is null)
                foreach (var brain in world.Bots.Brains)
                    if (start == brain.Bot.Origin && brain.Enemy is { } enemy)
                    {
                        var center = (enemy.AbsMin + enemy.AbsMax) * .5f;
                        if (end != center && mins != center) continue;
                        Assert.Equal(Vector3.Zero, mins);
                        Assert.Equal(Vector3.Zero, maxs);
                        Assert.Equal(center, end);
                        EnemyRays++;
                    }
            return Inner.Trace.Trace(start, mins, maxs, end, filter, ignore);
        }
    }

    [Fact]
    public void CombatDodgeUsesAPointTraceToTheEnemyCenterFarFromWorldZero()
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(
            new(-1940, -1120, 32), new(-1350, -1120, 32), new(-1680, -900, 32)));
        SpawnSystem.Reseed(0x5EED);
        world.Boot("dm", applyStartupOverrides: cv =>
        {
            cv.Set("bot_neural", "0");
            cv.Set("bot_neural_bake", "0");
        });
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("bot_number", "2");
        Cvars.Set("bot_nofire", "0");
        Cvars.Set("_independent_players", "0");
        var observer = new CombatTrace(world);
        Api.Services = observer;
        try
        {
            RunTo(world, 6f);
            Assert.True(observer.EnemyRays > 0);
        }
        finally { Api.Services = world.ServerServices; }
    }

    [Fact]
    public void BotScript_LoadRoutesNamesAndRunsTimedSynchronizedInput()
    {
        const string script = """
            sv_cmd bot_cmd reset
            sv_cmd bot_cmd "First Bot" wait 0.3
            sv_cmd bot_cmd all barrier
            sv_cmd bot_cmd all barrier
            sv_cmd bot_cmd all wait_until 0.2
            sv_cmd bot_cmd all if health>0
            sv_cmd bot_cmd all presskey forward
            sv_cmd bot_cmd all else
            sv_cmd bot_cmd all presskey backward
            sv_cmd bot_cmd all fi
            sv_cmd bot_cmd all presskey hook
            sv_cmd bot_cmd all wait 0.4
            sv_cmd bot_cmd all releasekey all
            sv_cmd bot_cmd all pause
            """;
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0, 0, 32), new Vector3(500, 0, 32)))
        {
            ConfigReader = path => path == "tests/sync.bot" ? script + "\n" : null,
        };
        world.Boot("dm");
        Cvars.Set("bot_join_empty", 1);
        BotBrain first = Assert.IsType<BotBrain>(world.Bots.AddBot("First Bot"));
        BotBrain second = Assert.IsType<BotBrain>(world.Bots.AddBot("Second Bot"));
        Assert.Contains("Unknown command", world.Commands.Execute("sv_cmd bot_cmd load tests/sync.bot",
            isServerConsole: false, caller: first.Bot).Output);
        Assert.Contains("14 commands read", world.Commands.Execute("sv_cmd bot_cmd load tests/sync.bot").Output);

        RunTo(world, 0.2f);
        Assert.Equal(Vector3.Zero, first.LastInput.MoveValues);
        Assert.Equal(Vector3.Zero, second.LastInput.MoveValues);
        RunTo(world, 0.46f);
        Assert.Equal(Vector3.Zero, first.LastInput.MoveValues);
        Assert.Equal(Vector3.Zero, second.LastInput.MoveValues);
        RunTo(world, 0.68f);
        Assert.True(first.LastInput.MoveValues.X > 0f);
        Assert.True(second.LastInput.MoveValues.X > 0f);
        Assert.True(world.Bots.InputFor(first.Bot, 0.01f).ButtonHook);
        RunTo(world, 1.1f);
        Assert.Equal(Vector3.Zero, first.LastInput.MoveValues);
        Assert.Equal(Vector3.Zero, second.LastInput.MoveValues);
        Assert.False(first.LastInput.ButtonHook);
    }

    [Fact]
    public void BotScript_PrecachesSampleOnEnqueueAndPlaysAfterWait()
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0, 0, 32)))
        {
            ConfigReader = path => path == "tests/cue.bot"
                ? "sv_cmd bot_cmd Actor wait 0.5\nsv_cmd bot_cmd Actor sound 4 0.5 2 misc/hit.wav\n"
                : null,
        };
        world.Boot("dm");
        Cvars.Set("bot_join_empty", 1);
        BotBrain bot = Assert.IsType<BotBrain>(world.Bots.AddBot("Actor"));
        var precached = new List<string>();
        var played = new List<string>();
        world.Services.SoundImpl.SamplePrecached += precached.Add;
        world.Services.SoundImpl.Broadcast += sound =>
        {
            if (sound.Source == bot.Bot && sound.Sample == "misc/hit.wav")
                played.Add(sound.Sample);
        };

        Assert.Contains("Unknown command", world.Commands.Execute("bot_cmd Actor sound misc/talk.wav",
            isServerConsole: false, caller: bot.Bot).Output);
        Assert.Empty(precached);
        Assert.Contains("2 commands read", world.Commands.Execute("sv_cmd bot_cmd load tests/cue.bot").Output);
        world.Commands.Execute("bot_cmd Actor sound misc/hit.wav");
        Assert.Equal(new[] { "misc/hit.wav" }, precached);
        Assert.Equal(precached, world.Services.SoundImpl.PrecachedSamples);
        RunTo(world, 0.3f);
        Assert.Empty(played);
        RunTo(world, 0.7f);
        Assert.Equal(new[] { "misc/hit.wav", "misc/hit.wav" }, played);
        Assert.Single(precached);
    }

    [Fact]
    public void BotScript_SoundUsesPinnedMixDefaultsAndOptionalParameters()
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0, 0, 32)));
        world.Boot("dm");
        Cvars.Set("bot_join_empty", 1);
        BotBrain bot = Assert.IsType<BotBrain>(world.Bots.AddBot("Actor"));
        var heard = new List<SoundEvent>();
        world.Services.SoundImpl.Broadcast += sound =>
        {
            if (sound.Source == bot.Bot && sound.Sample == "misc/talk.wav")
                heard.Add(sound);
        };
        world.Commands.Execute("bot_cmd Actor sound misc/talk.wav");
        world.Commands.Execute("bot_cmd Actor sound 3 misc/talk.wav");
        world.Commands.Execute("bot_cmd Actor sound 4 0.5 2 misc/talk.wav");
        RunTo(world, 0.1f);

        Assert.Equal(3, heard.Count);
        Assert.Equal((SoundChannel.WeaponAuto, 0.7f, 0.015625f), (heard[0].Channel, heard[0].Volume, heard[0].Attenuation));
        Assert.Equal(((SoundChannel)3, 0.7f, 0.015625f), (heard[1].Channel, heard[1].Volume, heard[1].Attenuation));
        Assert.Equal(((SoundChannel)4, 0.5f, 2f), (heard[2].Channel, heard[2].Volume, heard[2].Attenuation));
    }

    [Theory]
    [InlineData(WeaponFireState.Raise, 2, true, 1, 0, 8, 8)]
    [InlineData(WeaponFireState.Ready, 2, true, 1, 8, 0, 8)]
    [InlineData(WeaponFireState.Ready, 0, true, 1, 8, 0, 0)]
    [InlineData(WeaponFireState.Ready, 0, false, 0, 8, 8, 0)]
    [InlineData(WeaponFireState.Ready, 0, false, 1, 0, 0, 0)]
    public void BotScript_CanFireDiagnosticDistinguishesInhibitors(WeaponFireState phase, float cooldown,
        bool note, int expectedFire, float red, float green, float blue)
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0, 0, 32)));
        world.Boot("dm");
        Cvars.Set("bot_join_empty", 1);
        BotBrain bot = Assert.IsType<BotBrain>(world.Bots.AddBot("Actor"));
        WeaponSlotState slot = bot.Bot.WeaponState(new WeaponSlot(0));
        slot.State = phase;
        slot.AttackFinished = world.Time + cooldown;
        slot.TubaNote = note ? new Entity() : null;
        world.Commands.Execute($"bot_cmd Actor debug_assert_canfire {expectedFire}");
        world.Bots.InputFor(bot.Bot, world.Simulation.TickSeconds);
        Assert.Equal(new Vector3(red, green, blue), bot.Bot.ColorModKey);
    }

    [Fact]
    public void BotScript_IdleBotConsumesPreviousBarrierReleaseWhileAnotherBotWaits()
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0, 0, 32), new Vector3(500, 0, 32)));
        world.Boot("dm");
        Cvars.Set("bot_join_empty", 1);
        Assert.IsType<BotBrain>(world.Bots.AddBot("Active"));
        Assert.IsType<BotBrain>(world.Bots.AddBot("Idle"));

        world.Commands.Execute("bot_cmd Active barrier");
        world.Commands.Execute("bot_cmd Active console set active_crossed_barrier 1");
        world.Commands.Execute("bot_cmd Active wait 1");
        RunTo(world, 0.15f);
        Assert.Equal(1f, Cvars.Float("active_crossed_barrier"));

        world.Commands.Execute("bot_cmd Idle barrier");
        world.Commands.Execute("bot_cmd Idle console set idle_crossed_barrier 1");
        world.Commands.Execute("bot_cmd Idle barrier");
        world.Commands.Execute("bot_cmd Idle console set idle_crossed_next_barrier 1");
        RunTo(world, 0.3f);
        Assert.Equal(1f, Cvars.Float("idle_crossed_barrier"));
        Assert.Equal(0f, Cvars.Float("idle_crossed_next_barrier"));

        RunTo(world, 1.2f);
        Assert.Equal(1f, Cvars.Float("idle_crossed_next_barrier"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BotScript_ConsoleRunsConfigAliasesAndWrappedServerCommands(bool loadConfig)
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0, 0, 32)));
        if (loadConfig)
        {
            world.ConfigReader = path => path == "xonotic-server.cfg"
                ? "alias boot_mark \"set bot_console_boot 29\""
                : null;
        }
        world.Boot("dm");
        Cvars.Set("bot_join_empty", 1);
        BotBrain bot = Assert.IsType<BotBrain>(world.Bots.AddBot("Script"));
        Assert.Contains("Unknown command", world.Commands.Execute("bot_cmd Script console set bot_console_untrusted 1",
            isServerConsole: false, caller: bot.Bot).Output);

        world.Commands.Execute("""
            bot_cmd Script console alias script_mark "set bot_console_alias 17; sv_cmd set bot_console_wrapped 23"
            """);
        world.Commands.Execute("bot_cmd Script console script_mark");
        if (loadConfig)
            world.Commands.Execute("bot_cmd Script console boot_mark");
        Assert.Equal(0f, Cvars.Float("bot_console_alias"));
        RunTo(world, 0.2f);
        Assert.Equal(17f, Cvars.Float("bot_console_alias"));
        Assert.Equal(23f, Cvars.Float("bot_console_wrapped"));
        Assert.Equal(loadConfig ? 29f : 0f, Cvars.Float("bot_console_boot"));
        Assert.Equal(0f, Cvars.Float("bot_console_untrusted"));
    }

    [Fact]
    public void BotScript_AddressingPauseAndAim_ResumeThroughTheLiveBotThink()
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0, 0, 32)));
        world.Boot("dm");
        Cvars.Set("bot_join_empty", 1);
        BotBrain bot = Assert.IsType<BotBrain>(world.Bots.AddBot("Script"));
        Assert.Contains("Unknown command", world.Commands.Execute("bot_cmd 1 pause", false, bot.Bot).Output);
        Assert.Contains("sent to bot Script", world.Commands.Execute("bot_cmd 1 pause").Output);
        world.Commands.Execute("bot_cmd 1 aim \"90 0 0.2\"");
        RunTo(world, 0.15f);
        Assert.Equal(Vector3.Zero, bot.LastInput.MoveValues);
        Assert.Equal(0f, bot.LastInput.ViewAngles.Y);

        world.Commands.Execute("bot_cmd Script continue");
        world.Commands.Execute("bot_cmd Script resetaim");
        world.Commands.Execute("bot_cmd Script aim \"90 0 0.2\"");
        world.Commands.Execute("bot_cmd Script console set script_completed 1");
        world.Commands.Execute("bot_cmd Script wait 0.3");
        RunTo(world, 0.3f);
        Assert.InRange(bot.LastInput.ViewAngles.Y, 1f, 89f);
        RunTo(world, 0.55f);
        Assert.Equal(90f, bot.LastInput.ViewAngles.Y);
        Assert.Equal(1f, Cvars.Float("script_completed"));
    }

    // =============================================================================================
    // bot_fixcount target math (QC bot.qc:623-664)
    // =============================================================================================

    private static int Target(float botNumber = 0, float minPlayers = 0, float minPerTeam = 0, int activeHumans = 0,
        int humans = 0, bool teamplay = false, int teams = 0, float botVsHuman = 0, int playerLimit = 0,
        int maxClients = 16, int currentBots = 0, float time = 10f, bool joinEmpty = false)
        => BotPopulation.TargetBotCount(botVsHuman, teams, activeHumans, humans, teamplay,
            minPlayers, minPerTeam, botNumber, playerLimit, maxClients, currentBots, time, joinEmpty, out _);

    /// <summary>QC <c>bots_would_leave</c> (bot.qc:639,659) for the same inputs — the deductible-bot count that
    /// backs the advertised free slots.</summary>
    private static int WouldLeave(float botNumber = 0, float minPlayers = 0, float minPerTeam = 0,
        int activeHumans = 0, int humans = 0, bool teamplay = false, int teams = 0, float botVsHuman = 0,
        int playerLimit = 0, int maxClients = 16, int currentBots = 0, float time = 10f, bool joinEmpty = false)
    {
        BotPopulation.TargetBotCount(botVsHuman, teams, activeHumans, humans, teamplay,
            minPlayers, minPerTeam, botNumber, playerLimit, maxClients, currentBots, time, joinEmpty,
            out int botsWouldLeave);
        return botsWouldLeave;
    }

    [Fact]
    public void FixCount_BotNumber_FillsWithHumansPresent()
        => Assert.Equal(3, Target(botNumber: 3, activeHumans: 1, humans: 1));

    [Fact]
    public void FixCount_MinPlayers_FillsToMinusActiveHumans()
        => Assert.Equal(3, Target(minPlayers: 4, activeHumans: 1, humans: 1));

    [Fact]
    public void FixCount_BotNumberWins_WhenLargerThanMinplayersFill()
        => Assert.Equal(5, Target(botNumber: 5, minPlayers: 4, activeHumans: 2, humans: 2));

    [Fact]
    public void FixCount_TeamplayMinPerTeam_ScalesByTeams()
        => Assert.Equal(3, Target(minPerTeam: 2, teamplay: true, teams: 2, activeHumans: 1, humans: 1));

    [Fact]
    public void FixCount_NoHumans_NoJoinEmpty_TearsDown()
        => Assert.Equal(0, Target(botNumber: 4, currentBots: 4, time: 10f));

    [Fact]
    public void FixCount_NoHumans_LevelChangeGrace_KeepsBotsBefore5s()
        => Assert.Equal(4, Target(botNumber: 4, currentBots: 4, time: 4f));

    [Fact]
    public void FixCount_JoinEmpty_KeepsBotsWithNoHumans()
        => Assert.Equal(4, Target(botNumber: 4, joinEmpty: true));

    [Fact]
    public void FixCount_MaxClients_CapsTheFill()
        => Assert.Equal(6, Target(botNumber: 9, activeHumans: 2, humans: 2, maxClients: 8));

    [Fact]
    public void FixCount_PlayerLimit_CapsTheFill()
        => Assert.Equal(4, Target(botNumber: 9, activeHumans: 2, humans: 2, playerLimit: 6));

    [Fact]
    public void FixCount_BotVsHuman_RatioOfActiveHumans()
        => Assert.Equal(2, Target(botVsHuman: 1f, teams: 2, activeHumans: 2, humans: 2, teamplay: true));

    // ---- bots_would_leave (QC bot.qc:639,659) — what nJoinAllowed adds back to the advertised free slots ----

    [Fact]
    public void BotsWouldLeave_MinplayersFill_IsAllDeductible()
        // minplayers 8 with one human = 7 fill bots, none of them asked for by bot_number: every one of them
        // steps aside for an arriving human, so the server still advertises as joinable.
        => Assert.Equal(7, WouldLeave(minPlayers: 8, activeHumans: 1, humans: 1));

    [Fact]
    public void BotsWouldLeave_BotNumberBots_AreNotDeductible()
        // The operator asked for 7 bots; they are the point of the server, not placeholders.
        => Assert.Equal(0, WouldLeave(botNumber: 7, activeHumans: 1, humans: 1));

    [Fact]
    public void BotsWouldLeave_CountsOnlyTheOvershootAboveBotNumber()
        => Assert.Equal(4, WouldLeave(botNumber: 3, minPlayers: 8, activeHumans: 1, humans: 1));

    [Fact]
    public void BotsWouldLeave_IsMeasuredAfterTheCaps_NotBeforeThem()
        // QC computes it from the CLAMPED count (bot.qc:655 then :659): maxClients 4 with 1 human leaves room
        // for 3 bots, not the 7 minplayers wanted, so only 3 can be deducted.
        => Assert.Equal(3, WouldLeave(minPlayers: 8, activeHumans: 1, humans: 1, maxClients: 4));

    [Fact]
    public void BotsWouldLeave_BotVsHumanRoster_DeductsNothing()
        // QC only sets it in the minplayers/bot_number arm; the bot_vs_human branch leaves the 0 from :639.
        => Assert.Equal(0, WouldLeave(botVsHuman: 1f, teams: 2, activeHumans: 2, humans: 2, teamplay: true));

    [Fact]
    public void BotsWouldLeave_EmptyServer_DeductsNothing()
        => Assert.Equal(0, WouldLeave(botNumber: 4, currentBots: 4, time: 10f));

    // =============================================================================================
    // the slot count is what caps the fill (QC maxclients — the engine global bot_fixcount clamps against)
    // =============================================================================================

    /// <summary>Fill a solo-host roster with <paramref name="slots"/> server slots and return the bot count it
    /// settles on. One human, as a listen server always has.</summary>
    private static int BotsFilledWith(int slots, int botNumber)
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0f, 0f, 32f), new Vector3(128f, 0f, 32f)));
        world.Boot("dm");
        world.Bots.MaxClients = slots;
        Cvars.Set("bot_number", botNumber.ToString(System.Globalization.CultureInfo.InvariantCulture));
        world.Clients.ClientConnect(isBot: false, netName: "host"); // the listen server's own player
        RunTo(world, 12f);                                          // one add per frame from t=2.5
        return world.Clients.BotCount;
    }

    [Fact]
    public void SlotCount_16_LeavesRoomFor15Bots_TheOldHardcodedCeiling()
        // The reported symptom, exactly: the host used to pin maxclients at 16, so a solo player asking for
        // more than 15 bots silently got 15 — one slot is theirs.
        => Assert.Equal(15, BotsFilledWith(slots: 16, botNumber: 24));

    [Fact]
    public void SlotCount_RaisedByMaxplayers_LiftsTheBotCeilingWithIt()
        // ...and with `maxplayers 32` the same request is honoured in full.
        => Assert.Equal(24, BotsFilledWith(slots: 32, botNumber: 24));

    [Fact]
    public void SlotCount_LoweredByMaxplayers_TightensTheBotCeiling()
        => Assert.Equal(7, BotsFilledWith(slots: 8, botNumber: 24));

    // =============================================================================================
    // GameWorld integration: fill → spawn → move → fight → trim (the live loop)
    // =============================================================================================

    [Fact]
    public void LiveLoop_BotsFill_Move_Fight_AndTrim()
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(
            new Vector3(-256f, 0f, 32f), new Vector3(256f, 0f, 32f), new Vector3(0f, 320f, 32f)));
        // Pin classic HavocBot steering and deterministic RNG here (same as CombatMoveMagnitudes): this test
        // covers the T39 HavocBot live-loop wiring, not the neural locomotor (which defaults on via
        // bot_neural=1), so neither earlier tests' SpawnSystem RNG draws nor an async navfield bake can race it.
        SpawnSystem.Reseed(0x5EED);
        world.Boot("dm", applyStartupOverrides: cv =>
        {
            cv.Set("bot_neural", "0");
            cv.Set("bot_neural_bake", "0");
        });
        world.Bots.SetBotSeed(1);
        // QC: with zero real clients bots only stay when bot_join_empty is set (bot.qc:644).
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("bot_number", "2");
        Cvars.Set("skill", "8");
        // Stated rather than inherited. Cvars is global and this assembly runs with
        // DisableTestParallelization, so an earlier test's leftovers are this test's starting state — and
        // xunit does not promise an order. A leaked `bot_wander_enable 0` (BotUnstuckTests, since fixed to
        // restore it) disabled the unstuck mechanism here and wedged a bot that found no goal, which read as
        // a flaky "bot N did not move". Pinning every combat/navigation cvar this scenario DEPENDS on is what
        // makes it order-proof; the other test's restore is the fix, this is the belt.
        Cvars.Set("bot_wander_enable", "1");
        Cvars.Set("bot_nofire", "0");
        Cvars.Set("_independent_players", "0");
        Cvars.Set("bot_ai_aimskill_firetolerance", "1");
        Cvars.Set("g_spawnshieldtime", "1");

        // (c) the time<2.5 sentinel: nothing fills early (QC bot.qc:712-716).
        RunTo(world, 2.0f);
        Assert.Equal(0, world.Clients.BotCount);

        // fill: one bot per frame from time 2.5 (QC bot_fixcount one-add-per-frame).
        RunTo(world, 4.0f);
        Assert.Equal(2, world.Clients.BotCount);
        Assert.Equal(2, world.Bots.Brains.Count);
        var spawnOrigins = new Vector3[2];
        for (int i = 0; i < 2; i++)
        {
            Player bot = world.Bots.Brains[i].Bot;
            Assert.False(bot.IsObserver);                       // auto-joined + spawned
            Assert.False(string.IsNullOrEmpty(bot.Model));      // has a player model
            Assert.False(string.IsNullOrEmpty(bot.NetName));
            spawnOrigins[i] = bot.Origin;
        }
        // the waypoint graph loaded once bots appeared (entity auto-generation on this bare floor).
        Assert.NotNull(world.Bots.Network);

        // run the match: the bots must move under their own input and at least one must pull the trigger
        // (ButtonAttack1 through the human WeaponFireDriver path — enemies have clear LOS on a flat floor).
        bool anyAttack = false, anyEnemy = false;
        // FURTHEST displacement reached during the match, not the displacement at the final frame. The
        // property under test is "the bots move under their own input"; final position does not measure that,
        // because a bot that runs out and fights its way back is indistinguishable from one that never left.
        // That is not hypothetical — it is what made this test flaky: an observed failure had bot 1 at
        // (-297.5, -22.6, 62.1) from a spawn at (-256, 0, 32), i.e. displacement 56 against a threshold of
        // 64, and a z of 62 vs 32 means it was mid-air at the time. A wedged bot still fails this: it never
        // leaves its spawn, so its MAXIMUM stays at zero too.
        var maxDisp = new float[2];
        RunTo(world, 12f, () =>
        {
            foreach (BotBrain b in world.Bots.Brains)
            {
                anyAttack |= b.LastInput.ButtonAttack1 || b.LastInput.ButtonAttack2;
                anyEnemy |= b.Enemy is not null;
            }
            for (int i = 0; i < world.Bots.Brains.Count && i < 2; i++)
            {
                float d = (world.Bots.Brains[i].Bot.Origin - spawnOrigins[i]).Length();
                if (d > maxDisp[i]) maxDisp[i] = d;
            }
        });
        for (int i = 0; i < world.Bots.Brains.Count && i < 2; i++)
        {
            Player bot = world.Bots.Brains[i].Bot;
            if (bot.IsDead) continue; // a mid-fight corpse is parked; the living must have moved
            Assert.True(maxDisp[i] > 64f,
                $"bot {i} never moved (furthest {maxDisp[i]:F0}u from spawn {spawnOrigins[i]}, now at {bot.Origin})");
        }
        Assert.True(anyEnemy, "no bot ever acquired an enemy");
        Assert.True(anyAttack, "no bot ever pressed attack");

        // trim: dropping bot_number removes the excess (QC bot_removenewest while currentbots > target).
        Cvars.Set("bot_number", "0");
        Cvars.Set("bot_join_empty", "0");
        RunTo(world, world.Time + 1f);
        Assert.Equal(0, world.Clients.BotCount);
        Assert.Empty(world.Bots.Brains);
    }

    [Fact]
    public void PriorityWeaponCache_RefreshesAfterRegistryReset()
    {
        static Weapon? RunOnceAndCaptureChosenWeapon()
        {
            var world = new GameWorld(FlatFloor(), SpawnDicts(
                new Vector3(-192f, 0f, 32f), new Vector3(192f, 0f, 32f)));
            SpawnSystem.Reseed(0x5EED);
            world.Boot("dm", applyStartupOverrides: cv =>
            {
                cv.Set("bot_neural", "0");
                cv.Set("bot_neural_bake", "0");
            });
            Cvars.Set("bot_join_empty", "1");
            Cvars.Set("bot_number", "2");
            Cvars.Set("skill", "8");
            Cvars.Set("bot_nofire", "0");
            Cvars.Set("_independent_players", "0");
            RunTo(world, 6.0f);
            return world.Bots.Brains.Count > 0 ? world.Bots.Brains[0].ChosenWeapon : null;
        }

        Weapon? beforeReset = RunOnceAndCaptureChosenWeapon();
        Assert.NotNull(beforeReset);
        Assert.Same(Weapons.ByName(beforeReset!.NetName), beforeReset);

        GameRegistries.Reset();

        Weapon? afterReset = RunOnceAndCaptureChosenWeapon();
        Assert.NotNull(afterReset);
        // Must resolve against the post-reset weapon registry, never a stale cached Weapon instance.
        Assert.Same(Weapons.ByName(afterReset!.NetName), afterReset);
        Assert.NotSame(beforeReset, afterReset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveLoop_AirborneDeath_PreservesMomentumAndLandsUnlessNoclip(bool noclip)
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0, 0, 32)));
        world.Boot("dm");
        Cvars.Set("bot_join_empty", 1);
        Player bot = Assert.IsType<BotBrain>(world.Bots.AddBot("Falling")).Bot;
        bot.SpawnShieldExpire = 0f;
        Api.Entities.SetOrigin(bot, new Vector3(0, 0, 160));
        bot.Velocity = new Vector3(100, 0, -50);
        if (noclip) bot.MoveType = MoveType.Noclip;
        Combat.Damage(bot, null, null, bot.Health + bot.ArmorValue + 1f, DeathTypes.Generic, bot.Origin, Vector3.Zero);
        Assert.True(bot.IsCorpse);
        Assert.Equal(noclip ? MoveType.Noclip : MoveType.Toss, bot.MoveType);

        RunTo(world, world.Time + 0.1f);
        if (noclip)
        {
            Assert.Equal(new Vector3(0, 0, 160), bot.Origin);
            Assert.Equal(Vector3.Zero, bot.Velocity);
            return;
        }
        Assert.InRange(bot.Origin.X, 9f, 12f);
        Assert.True(bot.Origin.Z < 155f);
        Assert.True(bot.Velocity.Z < -50f);
        RunTo(world, world.Time + 0.65f);
        Assert.True(bot.IsDead);
        Assert.True(bot.OnGround);
        Assert.InRange(bot.Origin.Z + bot.Mins.Z, -0.1f, 0.1f);
        Assert.Equal(Vector3.Zero, bot.Velocity);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LiveLoop_Respawn_PreservesDeathClipUntilBodyFades(bool ghosts)
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0, 0, 32)));
        world.Boot("dm");
        Cvars.Set("bot_join_empty", 1);
        Cvars.Set("g_respawn_ghosts", ghosts ? 1 : 0);
        Cvars.Set("g_respawn_ghosts_time", "0.25");
        Cvars.Set("g_respawn_ghosts_fadetime", "0.25");
        Player bot = Assert.IsType<BotBrain>(world.Bots.AddBot("Respawning")).Bot;
        RunTo(world, 0.1f);
        bot.SpawnShieldExpire = 0f;
        Api.Entities.SetOrigin(bot, new Vector3(300, 0, 160));
        Combat.Damage(bot, null, null, bot.Health + bot.ArmorValue + 1f, DeathTypes.Generic, bot.Origin, Vector3.Zero);
        var action = bot.AnimUpperAction;
        float start = bot.AnimActionStart;
        Assert.True(bot.IsCorpse);
        Assert.True(world.Clients.Spawn(bot));
        Assert.False(bot.IsDead);
        Entity body = Assert.Single(world.Services.Entities.FindByClass(PlayerBody.ClassName));
        Assert.Equal(DeadFlag.Dead, body.DeadState);
        Assert.Equal(action, body.AnimUpperAction);
        Assert.Equal(start, body.AnimActionStart);
        Assert.Equal(ghosts ? MoveType.Fly : MoveType.Toss, body.MoveType);
        RunTo(world, 0.25f);
        Assert.True(ghosts ? body.Origin.Z > 160f : body.Origin.Z < 160f);
        RunTo(world, 1.3f);
        Assert.True(body.IsFreed);
    }

    [Fact]
    public void LiveLoop_DelayedRespawn_FadesCorpseWithoutRecreatingIt()
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0, 0, 32)));
        world.Boot("dm");
        Cvars.Set("sv_spectate", 0);
        Cvars.Set("g_forced_respawn", 0);
        var player = world.Clients.ClientConnect(netName: "Falling").Player;
        world.Clients.Join(player);
        RunTo(world, 0.1f);
        player.SpawnShieldExpire = 0f;
        Api.Entities.SetOrigin(player, new Vector3(0, 0, 160));
        Combat.Damage(player, null, null, player.Health + player.ArmorValue + 1f, DeathTypes.Generic, player.Origin, Vector3.Zero);
        Assert.True(player.IsCorpse);
        Assert.InRange(player.CorpseFadeStart - world.Time, 5.9f, 7f);
        RunTo(world, player.CorpseFadeStart + 0.5f);
        Assert.True(player.OnGround);
        Assert.InRange(player.Alpha, 0.45f, 0.55f);
        RunTo(world, player.CorpseFadeStart + 1.1f);
        Assert.True(player.Alpha < 0f);
        Assert.True(world.Clients.Spawn(player));
        Assert.Empty(world.Services.Entities.FindByClass(PlayerBody.ClassName));
        Assert.Equal(1f, player.Alpha);
    }

    [Fact]
    public void LiveLoop_DeadBot_PressesJumpWhenDeadDead_AndRespawns()
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(
            new Vector3(-128f, 0f, 32f), new Vector3(128f, 0f, 32f)));
        world.Boot("dm");
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("bot_number", "1");
        RunTo(world, 3.5f);
        Assert.Equal(1, world.Clients.BotCount);
        BotBrain brain = world.Bots.Brains[0];
        Player bot = brain.Bot;

        // kill it (the death edge: DeadPlayerThink computes the respawn timing on its own).
        bot.DeadState = DeadFlag.Dying;
        bot.SetResourceExplicit(ResourceType.Health, 0f);

        // QC bot_think:144-147: the bot RELEASES jump in DEAD_DYING (so the keydown EDGE registers) then PRESSES
        // it in DEAD_DEAD to ask for respawn. That jump press is exactly what advances the button-gated DEAD_*
        // machine DEAD→RESPAWNABLE — so the brain produces it WHILE it sees DEAD_DEAD, and the SAME tick's
        // DeadPlayerThink consumes it and moves the state on to RESPAWNABLE (atomic, like QC's bot_think +
        // PlayerThink in one frame). So observe the jump the brain produced for the dead state at PRODUCTION time
        // (prevState was DEAD_DEAD), not the post-frame state which has already advanced.
        bool jumpWhileDeadDead = false, jumpWhileDying = false;
        DeadFlag prevState = bot.DeadState;
        RunTo(world, world.Time + 6f, () =>
        {
            // the brain pressed jump and the state advanced DEAD_DEAD -> RESPAWNABLE this frame: that jump WAS the
            // dead-dead respawn press (the brain only presses jump while .deadflag==DEAD_DEAD).
            if (prevState == DeadFlag.Dead && bot.DeadState == DeadFlag.Respawnable)
                jumpWhileDeadDead |= brain.LastInput.ButtonJump;
            // a frame that stays in DEAD_DEAD: the brain is holding jump (or between throttled thinks).
            if (prevState == DeadFlag.Dead && bot.DeadState == DeadFlag.Dead)
                jumpWhileDeadDead |= brain.LastInput.ButtonJump;
            // DEAD_DYING must never show a pressed jump (the released-frame keydown-edge rule).
            if (prevState == DeadFlag.Dying && bot.DeadState == DeadFlag.Dying)
                jumpWhileDying |= brain.LastInput.ButtonJump;
            prevState = bot.DeadState;
        });

        Assert.True(jumpWhileDeadDead, "bot never pressed jump while DEAD_DEAD (QC bot_think:147)");
        Assert.False(jumpWhileDying, "jump must stay RELEASED during DEAD_DYING so the keydown edge registers");
        Assert.False(bot.IsDead); // respawned through the DEAD_* machine
    }

    [Fact]
    public void LiveLoop_StrategyToken_KeepsRotating_WhenAHolderDies()
    {
        // QC havocbot_ai:103 sets bot_strategytoken_taken = true UNCONDITIONALLY before the dead/frozen return
        // at :113, so a dead token-holder STILL releases the token and bot_serverframe (:786-813) passes it on.
        // The port's regression was: ThinkProduce returned early for a dead bot BEFORE consuming the token, so
        // RotateStrategyToken (gated on _tokenTaken) froze it on the corpse and the WHOLE population stopped
        // re-rating goals until that bot respawned. This pins the fix: with a holder kept dead, the token must
        // still leave it and keep cycling among the living bots.
        var world = new GameWorld(FlatFloor(), SpawnDicts(
            new Vector3(-256f, 0f, 32f), new Vector3(256f, 0f, 32f), new Vector3(0f, 320f, 32f)));
        world.Boot("dm");
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("bot_number", "3");
        Cvars.Set("skill", "5");
        RunTo(world, 4.0f);
        Assert.Equal(3, world.Clients.BotCount);

        // settle a couple of frames so exactly one brain holds the token, then pick that holder as the victim.
        RunTo(world, world.Time + 0.2f);
        int Holder()
        {
            for (int i = 0; i < world.Bots.Brains.Count; i++)
                if (world.Bots.Brains[i].StrategyTokenHeld) return i;
            return -1;
        }
        int victimIdx = Holder();
        Assert.InRange(victimIdx, 0, 2);                  // some bot holds the token
        Player victim = world.Bots.Brains[victimIdx].Bot;

        // keep the victim permanently dead (re-stamp each frame so it never respawns through the DEAD_* machine).
        // Observe: the token must move OFF the dead holder, and a LIVING bot must hold it on multiple frames
        // (proving rotation never froze on the corpse).
        bool tokenLeftCorpse = false;
        var livingHolders = new HashSet<int>();
        int framesWhereCorpseHeld = 0, frames = 0;
        RunTo(world, world.Time + 3f, () =>
        {
            victim.DeadState = DeadFlag.Dying;
            victim.SetResourceExplicit(ResourceType.Health, 0f);

            frames++;
            int h = Holder();
            if (h < 0) return;
            if (world.Bots.Brains[h].Bot == victim) framesWhereCorpseHeld++;
            else { tokenLeftCorpse = true; livingHolders.Add(h); }
        });

        Assert.True(tokenLeftCorpse, "token never left the dead holder (deadlock)");
        Assert.True(livingHolders.Count >= 1, "no living bot ever held the token while a holder was dead");
        // the corpse may legitimately hold it for the one handoff frame, but must not monopolize it.
        Assert.True(framesWhereCorpseHeld < frames,
            $"token stuck on the corpse for all {frames} frames (deadlock)");
    }

    // =============================================================================================
    // waypoint load-once via the ConfigReader (QC waypoint_loadall + waypoint_load_links)
    // =============================================================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Waypoints_LoadOnce_FromConfigReader_WithCache(bool preload)
    {
        // two waypoints + a precompiled 2-link cache (the vtos single-quote vector form the real files use).
        const string wpText = "'-64 0 32'\n'-64 0 32'\n0\n'192 0 32'\n'192 0 32'\n0\n";
        const string cacheText = "'-64 0 32'*'192 0 32'\n'192 0 32'*'-64 0 32'\n";
        var reads = new List<string>();
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0f, 0f, 32f))) { MapName = "testmap" };
        world.ConfigReader = path =>
        {
            reads.Add(path);
            return path switch
            {
                "maps/testmap.waypoints" => wpText,
                "maps/testmap.waypoints.cache" => cacheText,
                _ => null,
            };
        };
        world.Boot("dm");
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("bot_number", "1");
        var early = preload ? world.Bots.EnsureWaypointNetwork() : null;
        RunTo(world, 2.4f);
        Assert.Equal(0, world.Clients.BotCount);
        Assert.Equal(preload, reads.Contains("maps/testmap.waypoints"));
        RunTo(world, 3.5f);
        var brain = Assert.Single(world.Bots.Brains);
        Assert.Same(world.Bots.Network, brain.Network);
        if (preload) Assert.Same(early, brain.Network);

        Assert.NotNull(world.Bots.Network);
        Assert.Equal(2, world.Bots.Network!.Count);                       // the file's nodes, not an auto-graph
        Assert.Contains("maps/testmap.waypoints", reads);
        Assert.Contains("maps/testmap.waypoints.cache", reads);
        Assert.Equal(1, reads.FindAll(r => r == "maps/testmap.waypoints").Count); // loaded ONCE
    }

    [Fact]
    public void DangerScanSkipsInactiveEntitiesAndClearsOnlyTheRequestedNodes()
    {
        var net = new WaypointNetwork();
        var a = net.Add(Vector3.Zero);
        var b = net.Add(Vector3.UnitX);
        var rocket = new Entity { BotDodge = true, BotDodgeRating = 100 };
        var entities = new[] { new Entity(), rocket };
        net.UpdateDangerousObjects(entities, 2);
        Assert.True(a.Danger > 0 && b.Danger > 0);
        rocket.BotDodge = false;
        net.UpdateDangerousObjects(entities, 1);
        Assert.Equal(0, a.Danger);
        Assert.True(b.Danger > 0);
    }

    [Fact]
    public void Waypoints_NoFile_AutoGeneratesFromEntities()
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(
            new Vector3(-128f, 0f, 32f), new Vector3(128f, 0f, 32f)));
        world.Boot("dm");
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("bot_number", "1");
        RunTo(world, 3.5f);
        Assert.NotNull(world.Bots.Network);
        Assert.True(world.Bots.Network!.Count > 0, "entity auto-graph is empty");
    }

    [Fact]
    public void CandidateModelPaths_ReturnsDistinctRosterModels_FromBotConfig()
    {
        // bots.txt is tab-separated (name, model, …); the client precaches exactly this distinct model set
        // under the loading screen (NetGame perf §9.4) so the bots are texture-cache-hot at first render.
        // Duplicate models collapse to one entry, empty-model rows are skipped, comments are ignored, and the
        // bare model name becomes models/player/<model>.iqm (matching PickNameAndModel's .iqm append).
        const string botsTxt =
            "// roster\n" +
            "Hellfire\tnyx\t0\n" +
            "Toxic\tgakmasked\t0\n" +
            "Scorcher\tnyx\t0\n" +   // duplicate model -> single entry
            "Nameless\t\t0\n";       // empty model -> skipped
        var world = new GameWorld(FlatFloor(), SpawnDicts(new Vector3(0f, 0f, 32f))) { MapName = "testmap" };
        world.ConfigReader = path => path == "bots.txt" ? botsTxt : null;
        world.Boot("dm");

        Assert.Equal(
            new[] { "models/player/nyx.iqm", "models/player/gakmasked.iqm" },
            world.Bots.CandidateModelPaths());
    }

    // =============================================================================================
    // BotDanger (QC havocbot_checkdanger)
    // =============================================================================================

    /// <summary>An approach floor for x&lt;0 (top Z=0) and a pit for x&gt;=0 whose hazard the test chooses.</summary>
    private static CollisionWorld PitWorld(Action<CollisionWorld> addHazard)
    {
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new Vector3(-1024f, -1024f, -64f), new Vector3(0f, 1024f, 0f), SuperContents.Solid));
        addHazard(world);
        world.BuildGrid();
        return world;
    }

    private static Player StandingBot(Vector3 origin)
        => new()
        {
            Origin = origin,
            Mins = new Vector3(-16f, -16f, -24f),
            Maxs = new Vector3(16f, 16f, 45f),
            ViewOfs = new Vector3(0f, 0f, 35f),
        };

    [Fact]
    public void Danger_ClearFloorAhead_IsSafe()
    {
        Api.Services = new EngineServices(PitWorld(w =>
            w.AddBrush(Brush.FromBox(new Vector3(0f, -1024f, -64f), new Vector3(1024f, 1024f, 0f), SuperContents.Solid))));
        Player bot = StandingBot(new Vector3(-32f, 0f, 24f));
        Vector3 eye = bot.Origin + bot.ViewOfs;
        int r = BotDanger.CheckDanger(bot, eye, eye + new Vector3(64f, 0f, 0f), goalZ: 0f,
            bot.Mins, bot.Maxs, onGround: true, jumpHeld: false, moving: true, committed: false);
        Assert.Equal(0, r);
    }

    [Fact]
    public void Danger_LavaPitAhead_Returns3()
    {
        // pit: solid bottom under a lava pool (the down-trace passes THROUGH the non-solid lava and stops on
        // the bottom; pointcontents 1qu above the endpoint reads LAVA — exactly QC's branch order).
        Api.Services = new EngineServices(PitWorld(w =>
        {
            w.AddBrush(Brush.FromBox(new Vector3(0f, -1024f, -120f), new Vector3(1024f, 1024f, -90f), SuperContents.Solid));
            w.AddBrush(Brush.FromBox(new Vector3(0f, -1024f, -90f), new Vector3(1024f, 1024f, -20f), SuperContents.Lava));
        }));
        Player bot = StandingBot(new Vector3(-32f, 0f, 24f));
        Vector3 eye = bot.Origin + bot.ViewOfs;
        int r = BotDanger.CheckDanger(bot, eye, eye + new Vector3(64f, 0f, 0f), goalZ: 0f,
            bot.Mins, bot.Maxs, onGround: true, jumpHeld: false, moving: true, committed: false);
        Assert.Equal(3, r);
    }

    [Fact]
    public void Danger_TriggerHurtInPit_Returns4()
    {
        // shallow solid pit (only ~66qu below the feet, so neither the cliff nor the lava branch trips) with a
        // trigger_hurt volume hanging in the fall column.
        Api.Services = new EngineServices(PitWorld(w =>
            w.AddBrush(Brush.FromBox(new Vector3(0f, -1024f, -90f), new Vector3(1024f, 1024f, -66f), SuperContents.Solid))));
        Entity hurt = Api.Entities.Spawn();
        hurt.ClassName = "trigger_hurt";
        hurt.AbsMin = new Vector3(0f, -64f, -66f);
        hurt.AbsMax = new Vector3(512f, 64f, -30f);

        Player bot = StandingBot(new Vector3(-32f, 0f, 24f));
        Vector3 eye = bot.Origin + bot.ViewOfs;
        int r = BotDanger.CheckDanger(bot, eye, eye + new Vector3(64f, 0f, 0f), goalZ: 0f,
            bot.Mins, bot.Maxs, onGround: true, jumpHeld: false, moving: true, committed: false);
        Assert.Equal(4, r);
    }

    [Fact]
    public void Danger_DeepCliffAhead_Returns2()
    {
        Api.Services = new EngineServices(PitWorld(w =>
            w.AddBrush(Brush.FromBox(new Vector3(0f, -1024f, -400f), new Vector3(1024f, 1024f, -360f), SuperContents.Solid))));
        Player bot = StandingBot(new Vector3(-32f, 0f, 24f));
        Vector3 eye = bot.Origin + bot.ViewOfs;
        int r = BotDanger.CheckDanger(bot, eye, eye + new Vector3(64f, 0f, 0f), goalZ: 0f,
            bot.Mins, bot.Maxs, onGround: true, jumpHeld: false, moving: true, committed: false);
        Assert.Equal(2, r);
    }

    // =============================================================================================
    // SUPERBOT combat jitter (QC havocbot_movetogoal:1280-1306)
    // =============================================================================================

    /// <summary>
    /// Run two bots at <paramref name="skill"/> on a flat floor and collect the HORIZONTAL magnitude of the
    /// wish-move on every frame a bot has a live enemy AND a goal to walk to. Steering emits a NORMALISED
    /// direction scaled to run speed, so its magnitude is pinned at MaxSpeed; the SUPERBOT jitter overrides
    /// X/Y with raw crandom()*maxspeed values, so its magnitude varies. That difference is the discriminator.
    ///
    /// <para>The "and a goal" filter is load-bearing. QC <c>havocbot_movetogoal</c> opens with
    /// <c>CS(this).movement = '0 0 0'</c> (havocbot.qc:457), so a bot with no current goal emits NO movement
    /// even mid-fight — Base has no combat strafe below SUPERBOT. This harness used to measure the port's
    /// invented CombatMovement, which filled those frames with a run-speed strafe; with that removed (parity
    /// report D7) the goal-less frames correctly read zero and would swamp the signal.</para>
    ///
    /// <para>Airborne frames are excluded for the same kind of reason: QC's <c>do_break</c> is
    /// <c>normalize(velocity) * -1</c> in FULL 3D (havocbot.qc:1172), so a falling bot's brake carries a large
    /// +Z that the <c>normalize(dir + ...)</c> fold turns into a vertical wish component, shrinking the
    /// horizontal part. That is faithful and inert — <c>move.Z</c> is read only by SwimMove/LadderMove/FlyBranch,
    /// never WalkMove — but it makes the horizontal magnitude a meaningless metric mid-fall.</para>
    /// </summary>
    private static List<float> CombatMoveMagnitudes(float skill)
    {
        var world = new GameWorld(FlatFloor(), SpawnDicts(
            new Vector3(-192f, 0f, 32f), new Vector3(192f, 0f, 32f), new Vector3(0f, 256f, 32f)));
        // This measures the classic havocbot_movetogoal jitter, which neural steering bypasses.
        world.Boot("dm", applyStartupOverrides: cv => cv.Set("bot_neural", "0"));
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("bot_number", "2");
        Cvars.Set("skill", skill.ToString(System.Globalization.CultureInfo.InvariantCulture));

        RunTo(world, 4.0f);
        Assert.Equal(2, world.Bots.Brains.Count);

        var mags = new List<float>();
        RunTo(world, 16f, () =>
        {
            foreach (BotBrain b in world.Bots.Brains)
            {
                if (b.Enemy is null || b.Bot.IsDead || !b.Nav.HasGoal || !b.Bot.OnGround) continue;
                Vector3 m = b.LastInput.MoveValues;
                mags.Add(new Vector2(m.X, m.Y).Length());
            }
        });
        return mags;
    }

    [Fact]
    public void SuperbotCombatJitter_VariesTheHorizontalWishMove()
    {
        List<float> mags = CombatMoveMagnitudes(101f);
        Assert.True(mags.Count > 50, $"not enough in-combat frames to judge ({mags.Count})");

        // The jitter rolls each horizontal axis independently in [-maxspeed, maxspeed], so a large share of
        // the samples land well below the pinned run-speed magnitude the generic combat move would produce.
        int belowRunSpeed = mags.FindAll(m => m < 320f * 0.8f).Count;
        Assert.True(belowRunSpeed > 0,
            $"no sub-run-speed wish-move seen in {mags.Count} in-combat frames — the SUPERBOT jitter never fired");
    }

    [Fact]
    public void NonSuperbot_CombatMoveStaysPinnedToRunSpeed()
    {
        // The control: below the SUPERBOT threshold the jitter must not engage, so every in-combat wish-move
        // keeps the normalised run-speed magnitude the steering fold produces. This is what guards the jitter
        // from leaking into ordinary play.
        List<float> mags = CombatMoveMagnitudes(10f);
        Assert.True(mags.Count > 50, $"not enough in-combat frames to judge ({mags.Count})");

        int belowRunSpeed = mags.FindAll(m => m < 320f * 0.8f).Count;
        Assert.True(belowRunSpeed == 0,
            $"{belowRunSpeed}/{mags.Count} skill-10 in-combat frames had a sub-run-speed wish-move — the jitter leaked below the SUPERBOT gate");
    }
}

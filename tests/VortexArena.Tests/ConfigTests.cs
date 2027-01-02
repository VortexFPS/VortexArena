using System.Collections.Generic;
using System.IO;
using VortexArena.Common.Config;
using VortexArena.Common.Framework;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for the Darkplaces-faithful <see cref="ConfigInterpreter"/> — the cfg/alias/exec grammar in
/// isolation (no real data, a standalone cvar store). Covers tokenizing, comments, <c>set</c>/<c>seta</c>,
/// bare assignment + the command denylist, <c>exec</c> recursion/cycles, alias define/invoke, and
/// <c>$cvar</c>/<c>$arg</c>/<c>$$</c> expansion.
/// </summary>
public class ConfigInterpreterTests
{
    private static ConfigInterpreter New(CvarService cvars, IDictionary<string, string>? files = null)
        => new(cvars, path => files != null && files.TryGetValue(path, out string? t) ? t : null);

    [Fact]
    public void Set_And_Seta_Assign_With_Optional_Description()
    {
        var cvars = new CvarService();
        var interp = New(cvars);
        interp.ExecuteScript("set sv_gravity 800 \"world gravity\"\nseta hostname \"My Server\"");

        Assert.Equal(800f, cvars.GetFloat("sv_gravity"));
        Assert.Equal("My Server", cvars.GetString("hostname")); // quoted value kept whole, description dropped
        Assert.Equal(2, interp.CvarsAssigned);
    }

    [Theory]
    [InlineData("reset")]
    [InlineData("cvar_reset")]
    public void Reset_RestoresLockedConfigDefault_AndUnsetStillClears(string verb)
    {
        var cvars = new CvarService();
        cvars.Register("sv_gravity", "800");
        cvars.Set("sv_gravity", "730");
        cvars.LockDefaults();
        var interp = New(cvars);
        interp.ExecuteLine($"sv_gravity 650; {verb} sv_gravity; {verb} absent");
        Assert.Equal("730", cvars.GetString("sv_gravity"));
        Assert.False(cvars.Has("absent"));
        interp.ExecuteLine("unset sv_gravity");
        Assert.Equal("", cvars.GetString("sv_gravity"));
    }

    [Fact]
    public void PreloadedServerReset_MatchesDirectConfigLoad()
    {
        const string name = "sv_player_softcollision_pushspeed";
        string? Read(string path) => path == ConfigLoader.ServerEntry
            ? $"{name} 0; cvar_reset {name}; set extra first; set extra second; reset extra" : null;
        var direct = new CvarService();
        VortexArena.Server.Cvars.RegisterDefaultsInto(direct);
        ConfigLoader.LoadServerConfig(direct, Read);
        var replay = new CvarService();
        ConfigLoader.ServerConfigSnapshot.Build(Read, VortexArena.Server.Cvars.RegisterDefaultsInto).ApplyTo(replay, Read);
        Assert.Equal("250", direct.GetString(name));
        Assert.Equal("first", direct.GetString("extra"));
        Assert.Equal(direct.GetString(name), replay.GetString(name));
        Assert.Equal(direct.GetString("extra"), replay.GetString("extra"));
    }

    [Fact]
    public void LineComments_BlockComments_And_TrailingComments_Are_Stripped()
    {
        var cvars = new CvarService();
        New(cvars).ExecuteScript(
            "// a leading comment line\n" +
            "set a 1 // trailing comment\n" +
            "/* block\n comment */ set b 2\n" +
            "set c 3");

        Assert.Equal(1f, cvars.GetFloat("a"));
        Assert.Equal(2f, cvars.GetFloat("b"));
        Assert.Equal(3f, cvars.GetFloat("c"));
    }

    [Fact]
    public void Semicolons_Separate_Commands_But_Not_Inside_Quotes()
    {
        var cvars = new CvarService();
        New(cvars).ExecuteScript("set a 1; set b 2; set msg \"one; two; three\"");

        Assert.Equal(1f, cvars.GetFloat("a"));
        Assert.Equal(2f, cvars.GetFloat("b"));
        Assert.Equal("one; two; three", cvars.GetString("msg")); // the ; inside quotes is data, not a separator
    }

    [Fact]
    public void Unquoted_DoubleSlash_MidToken_IsNot_A_Comment()
    {
        // DP Cbuf_ParseText (cmd.c:232) only starts a // comment at command start or after whitespace,
        // so unquoted URLs like https://example.com are preserved.
        var cvars = new CvarService();
        New(cvars).ExecuteScript("set url https://example.com/path // trailing comment");

        Assert.Equal("https://example.com/path", cvars.GetString("url"));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    public void Unterminated_Vote_Description_Does_Not_Swallow_Following_Aliases(string newline)
    {
        var interp = New(new CvarService());
        // Xonotic 0.8.6 commands.cfg leaves the sv_vote_debug description open before the vote aliases.
        interp.ExecuteScript(string.Join(newline, "set sv_vote_debug 0 \"description without closing quote",
            "// comment", "alias vyes \"cl_cmd handlevote yes\"", "alias vno \"cl_cmd handlevote no\""));
        Assert.Equal("cl_cmd handlevote yes", interp.Aliases["vyes"]);
        Assert.Equal("cl_cmd handlevote no", interp.Aliases["vno"]);
    }

    [Fact]
    public void EscapedQuotes_In_Description_Do_Not_Break_Tokenizing()
    {
        var cvars = new CvarService();
        // The real configs are full of descriptions like: ... "\"1\" = qu/s, \"2\" = m/s"
        New(cvars).ExecuteScript("seta hud_speed_unit \"1\" \"speed unit; \\\"1\\\" = qu/s, \\\"2\\\" = m/s\"");
        Assert.Equal("1", cvars.GetString("hud_speed_unit"));
    }

    [Fact]
    public void BareAssignment_Sets_Cvars_But_Skips_Known_Commands()
    {
        var cvars = new CvarService();
        var interp = New(cvars);
        // physicsX.cfg sets sv_* with bare assignment; binds are commands, not cvars.
        interp.ExecuteScript("sv_gravity 800\nsv_maxspeed 360\nbind w +forward\nunbindall");

        Assert.Equal(800f, cvars.GetFloat("sv_gravity"));
        Assert.Equal(360f, cvars.GetFloat("sv_maxspeed"));
        Assert.Equal("", cvars.GetString("bind"));   // 'bind' must NOT become a cvar
        Assert.Equal("", cvars.GetString("w"));
    }

    [Fact]
    public void Exec_Includes_Recurse_And_Cycles_Are_Guarded()
    {
        var cvars = new CvarService();
        var files = new Dictionary<string, string>
        {
            ["root.cfg"] = "set fromroot 1\nexec child.cfg",
            ["child.cfg"] = "set fromchild 2\nexec root.cfg", // cycle back — must be guarded, not stack-overflow
        };
        var interp = New(cvars, files);
        interp.ExecuteFile("root.cfg");

        Assert.Equal(1f, cvars.GetFloat("fromroot"));
        Assert.Equal(2f, cvars.GetFloat("fromchild"));
        Assert.Equal(2, interp.FilesExecuted);              // root + child, each once
        Assert.Equal(0, interp.FilesMissing);
    }

    [Fact]
    public void Local_Exec_Does_Not_Forward_Unknown_Commands_In_Includes()
    {
        var cvars = new CvarService();
        var interp = New(cvars, new Dictionary<string, string>
        {
            ["root.cfg"] = "exec child.cfg",
            ["child.cfg"] = "set local_setting 1; unknown_from_file",
        });
        var forwarded = new List<string>();
        interp.UnknownCommandHandler = (name, _) => forwarded.Add(name);

        Assert.True(interp.ExecuteFile("root.cfg", forwardUnknownCommands: false));
        Assert.Equal("1", cvars.GetString("local_setting"));
        Assert.Empty(forwarded);

        interp.ExecuteLine("unknown_from_console");
        Assert.Equal(new[] { "unknown_from_console" }, forwarded);
    }

    [Theory]
    [InlineData("bind", "$menu_tooltips")]
    [InlineData("in_bind", "$menu_tooltips")]
    [InlineData("BIND", "2")]
    [InlineData("\"bind\"", "2")]
    public void BindDefinitionsFollowTheDarkPlacesCommandPrefix(string verb, string expected)
    {
        var cvars = new CvarService();
        var interpreter = New(cvars);
        cvars.Set("menu_tooltips", "2");
        string? stored = null;
        interpreter.RegisterCommand(verb.Trim('"'), argv => stored = argv[^1]);
        interpreter.ExecuteLine($"{verb} F8 \"$menu_tooltips\"");
        Assert.Equal(expected, stored);
    }

    [Fact]
    public void Exec_Missing_File_Is_Recorded_Not_Fatal()
    {
        var cvars = new CvarService();
        var interp = New(cvars, new Dictionary<string, string>());
        Assert.False(interp.ExecuteFile("nope.cfg"));
        Assert.Equal(1, interp.FilesMissing);
    }

    [Fact]
    public void CvarReference_Expands_With_Braces_And_Bareword()
    {
        var cvars = new CvarService();
        var interp = New(cvars);
        interp.ExecuteScript("set base 5\nset a $base\nset b ${base}");

        Assert.Equal("5", cvars.GetString("a"));
        Assert.Equal("5", cvars.GetString("b"));
    }

    [Fact]
    public void Alias_Body_Is_Stored_Raw_And_DollarDollar_Defers()
    {
        var cvars = new CvarService();
        var interp = New(cvars);
        // $$* must NOT expand at definition; cvar refs are deferred until the alias runs.
        interp.ExecuteScript("set x 9\nalias show \"set captured $$*\"");
        Assert.Equal("set captured $*", interp.Aliases["show"]); // $$ -> $, body kept otherwise raw
    }

    [Fact]
    public void Alias_Invocation_Substitutes_Positional_And_Star_Args()
    {
        var cvars = new CvarService();
        var interp = New(cvars);
        // The range value is quoted so the two spliced words stay one cvar value (unquoted, `set` would take
        // only the first token as the value and the rest as the description — faithful DP behavior).
        interp.ExecuteScript("alias setboth \"set first $1; set rest \\\"${2-}\\\"\"");
        interp.ExecuteLine("setboth alpha beta gamma");

        Assert.Equal("alpha", cvars.GetString("first"));
        Assert.Equal("beta gamma", cvars.GetString("rest"));
    }

    [Fact]
    public void Passthrough_Alias_Runs_Its_Arguments_AsIs()
    {
        var cvars = new CvarService();
        var interp = New(cvars);
        // The if_client/if_dedicated mechanism: alias body "${* asis}" splices and runs the call's arguments.
        interp.DefineAlias("if_dedicated", "${* asis}");
        interp.ExecuteLine("if_dedicated set onlyonserver 1");
        Assert.Equal(1f, cvars.GetFloat("onlyonserver"));
    }

    [Fact]
    public void Later_Set_Overrides_Earlier_The_Way_Balance_Variants_Do()
    {
        var cvars = new CvarService();
        New(cvars).ExecuteScript("set g_balance_blaster_primary_damage 20\nset g_balance_blaster_primary_damage 25");
        Assert.Equal(25f, cvars.GetFloat("g_balance_blaster_primary_damage")); // overkill-style override wins
    }

    [Fact]
    public void EmptyQuoted_Value_Is_A_Real_Empty_Assignment()
    {
        var cvars = new CvarService();
        New(cvars).ExecuteScript("set g_random_start_weapons \"\"");
        Assert.Equal("", cvars.GetString("g_random_start_weapons"));
    }

    [Fact]
    public void Config_Overrides_PreRegistered_Defaults_The_Way_GameWorld_Boots()
    {
        // GameWorld.Boot does Cvars.RegisterDefaults() (idempotent Register) THEN loads the real cfg tree
        // (Set). A pre-registered baseline must lose to the config — e.g. a host/mod pre-registers a stale
        // sv_maxairspeed=30, but stock Xonotic (physicsX.cfg) is 360, so the load corrects it. (The shipped
        // Cvars.Defaults no longer pre-registers the movement tunables — they had drifted wrong — so their
        // single source of truth is MovementParameters.FromCvars; this test simulates the stale baseline.)
        var cvars = new CvarService();
        cvars.Register("sv_maxairspeed", "30", CvarFlags.Notify); // a stale hand-curated baseline (simulated)
        New(cvars).ExecuteScript("sv_maxairspeed 360");           // the real config (bare assignment)
        Assert.Equal(360f, cvars.GetFloat("sv_maxairspeed"));
    }
}

/// <summary>
/// Integration tests that load the <strong>real</strong> Xonotic <c>.cfg</c> tree from the reference checkout
/// and assert authentic balance/physics/gametype values land in the cvar store. CI-portable: silently no-op
/// when the checkout isn't present (mirrors <see cref="AssetParserTests"/>).
/// </summary>
public class ConfigRealDataTests
{
    private static readonly string Pk3Dir = TestPaths.CorePk3Dir;

    /// <summary>A file-reader that resolves a config path relative to the pk3dir root (DP gamedir search).</summary>
    private static Func<string, string?> DiskReader => path =>
    {
        string full = Path.Combine(Pk3Dir, path);
        return File.Exists(full) ? File.ReadAllText(full) : null;
    };

    private static bool HaveData => File.Exists(Path.Combine(Pk3Dir, "balance-xonotic.cfg"));

    [Fact]
    public void Balance_Config_Loads_Authentic_Weapon_And_Starting_Values()
    {
        if (!HaveData) return;
        var cvars = new CvarService();
        // balance-xonotic.cfg execs bal-wep-xonotic.cfg, so one entry pulls the whole default balance.
        var interp = ConfigLoader.Load(cvars, DiskReader, "balance-xonotic.cfg");

        // weapon balance (from bal-wep-xonotic.cfg, reached via the nested exec)
        Assert.Equal(20f, cvars.GetFloat("g_balance_blaster_primary_damage"));
        Assert.Equal(80f, cvars.GetFloat("g_balance_vortex_primary_damage"));
        Assert.Equal(55f, cvars.GetFloat("g_balance_mortar_primary_damage"));
        Assert.Equal(80f, cvars.GetFloat("g_balance_devastator_damage"));
        Assert.Equal(10f, cvars.GetFloat("g_balance_machinegun_sustained_damage"));

        // starting gear (from balance-xonotic.cfg itself)
        Assert.Equal(100f, cvars.GetFloat("g_balance_health_start"));
        Assert.Equal(15f, cvars.GetFloat("g_start_ammo_shells"));
        Assert.Equal("0", cvars.GetString("g_balance_armor_start")); // a genuine "0", distinct from unset

        Assert.True(interp.CvarsAssigned > 800, $"expected the full balance table, got {interp.CvarsAssigned}");
        Assert.True(interp.FilesExecuted >= 2, "balance-xonotic.cfg should have exec'd bal-wep-xonotic.cfg");
    }

    [Fact]
    public void PhysicsX_Config_Loads_Authentic_Movement_Cvars()
    {
        if (!HaveData) return;
        var cvars = new CvarService();
        // physicsX.cfg uses bare assignment exclusively (sv_gravity 800, ...).
        ConfigLoader.Load(cvars, DiskReader, "physicsX.cfg");

        Assert.Equal(800f, cvars.GetFloat("sv_gravity"));
        Assert.Equal(360f, cvars.GetFloat("sv_maxspeed"));
        Assert.Equal(260f, cvars.GetFloat("sv_jumpvelocity"));
        Assert.Equal(2f, cvars.GetFloat("sv_airaccelerate"));
        Assert.Equal("Xonotic", cvars.GetString("g_mod_physics"));
    }

    [Fact]
    public void Full_Server_Config_Chain_Executes_Every_Subsystem()
    {
        if (!HaveData) return;
        var cvars = new CvarService();
        var interp = ConfigLoader.LoadServerConfig(cvars, DiskReader);

        // one cvar from each deep config proves the whole exec chain ran
        Assert.Equal(1f, cvars.GetFloat("g_turrets"));                              // turrets.cfg
        Assert.Equal(1f, cvars.GetFloat("g_vehicles"));                            // vehicles.cfg
        Assert.Equal(60f, cvars.GetFloat("g_monster_zombie_attack_leap_damage")); // monsters.cfg
        Assert.Equal("dm", cvars.GetString("gamecfg"));                            // gametypes-server.cfg
        Assert.Equal(1f, cvars.GetFloat("sv_minigames"));                         // minigames.cfg
        Assert.Equal(730f, cvars.GetFloat("sv_gravity"));                          // vortex-physics.cfg over physicsX.cfg
        Assert.Equal(248f, cvars.GetFloat("sv_jumpvelocity"));                     // vortex-physics.cfg over physicsX.cfg
        Assert.Equal(20f, cvars.GetFloat("g_balance_blaster_primary_damage"));     // balance chain

        Assert.True(interp.CvarsAssigned > 3000, $"expected thousands of cvars, got {interp.CvarsAssigned}");
        Assert.True(interp.FilesExecuted >= 10, $"expected the full include chain, got {interp.FilesExecuted} files");
    }

    [Fact]
    public void Loaded_Movement_Cvars_Flow_Through_MovementParameters()
    {
        if (!HaveData) return;
        var facade = new EngineServices(new CollisionWorld());
        Api.Services = facade;

        var interp = ConfigLoader.Load(facade.Cvars, DiskReader, "physicsX.cfg");
        MovementParameters mp = MovementParameters.FromCvars();
        Assert.Equal(800f, mp.Gravity);
        Assert.Equal(360f, mp.MaxSpeed);
        Assert.Equal(260f, mp.JumpVelocity);

        // Prove FromCvars reads the live cvar (not just its matching default): override and re-read.
        interp.ExecuteLine("set sv_maxspeed 999");
        Assert.Equal(999f, MovementParameters.FromCvars().MaxSpeed);
    }

    [Fact]
    public void PrivateServer_And_Snapshot_Match_Menu_VotemodeRestriction()
    {
        if (!HaveData) return;

        var menuCvars = new CvarService();
        VortexArena.Server.Cvars.RegisterDefaultsInto(menuCvars);
        ConfigLoader.Load(menuCvars, DiskReader,
            "commands.cfg", "xonotic-client.cfg", "xonotic-server.cfg", "notifications.cfg",
            ConfigLoader.VortexCommonEntry);

        var serverCvars = new CvarService();
        VortexArena.Server.Cvars.RegisterDefaultsInto(serverCvars);
        ConfigLoader.LoadServerConfig(serverCvars, DiskReader);

        var snapshotCvars = new CvarService();
        VortexArena.Server.Cvars.RegisterDefaultsInto(snapshotCvars);
        var snap = ConfigLoader.ServerConfigSnapshot.Build(DiskReader, VortexArena.Server.Cvars.RegisterDefaultsInto);
        snap.ApplyTo(snapshotCvars, DiskReader);

        var bareCvars = new CvarService();
        VortexArena.Server.Cvars.RegisterDefaultsInto(bareCvars);

        string expected = menuCvars.GetString("sv_vote_command_restriction_votemode");
        Assert.Equal(181, expected.Length);
        Assert.Equal(expected, serverCvars.GetString("sv_vote_command_restriction_votemode"));
        Assert.Equal(expected, snapshotCvars.GetString("sv_vote_command_restriction_votemode"));
        Assert.Equal(expected, bareCvars.GetString("sv_vote_command_restriction_votemode"));
    }

    [Fact]
    public void MovementCvars_And_InactiveCompatibilityHelp_SurviveFullConfigAndEngineHelpPass()
    {
        if (!HaveData) return;

        var cvars = new CvarService();
        VortexArena.Server.Cvars.RegisterDefaultsInto(cvars);
        ConfigLoader.Load(cvars, DiskReader,
            archiveHook: name => cvars.MarkArchived(name),
            descriptionHook: (name, desc) => cvars.SetDescription(name, desc, overwrite: true),
            "commands.cfg", "xonotic-client.cfg", "xonotic-server.cfg", "notifications.cfg",
            ConfigLoader.VortexCommonEntry);
        VortexArena.Engine.Console.CvarHelpTable.Load(cvars, DiskReader);

        // All five previously-absent movement cvars are present with their exact fallback values.
        Assert.True(cvars.Has("sv_gameplayfix_nudgeoutofsolid"));
        Assert.Equal(1f, cvars.GetFloat("sv_gameplayfix_nudgeoutofsolid"));
        Assert.True(cvars.Has("sv_warsowbunny_airforwardaccel"));
        Assert.Equal(1.00001f, cvars.GetFloat("sv_warsowbunny_airforwardaccel"), 5);
        Assert.True(cvars.Has("sv_wallfriction"));
        Assert.Equal(1f, cvars.GetFloat("sv_wallfriction"));
        Assert.True(cvars.Has("sv_wallclip"));
        Assert.Equal(0f, cvars.GetFloat("sv_wallclip"));
        Assert.True(cvars.Has("sv_nostep"));
        Assert.Equal(0f, cvars.GetFloat("sv_nostep"));

        // Inactive controls and sv_slick_applygravity keep explicit no-effect labels even after xonotic-server.cfg + engine-cvar-help.txt.
        foreach (string inactive in new[] { "sv_wallfriction", "sv_wallclip", "sv_nostep", "sv_slick_applygravity" })
            Assert.Contains("no effect", cvars.GetDescription(inactive), System.StringComparison.OrdinalIgnoreCase);

        // MoveVarsBlock capture + FromValues stays identical to MovementParameters.FromCvars.
        var svc = new EngineServices(new CollisionWorld(), cvars);
        Api.Services = svc;
        MovementParameters fromCvars = MovementParameters.FromCvars();
        float[] wire = VortexArena.Net.MoveVarsBlock.Capture(cvars);
        MovementParameters fromWire = MovementParameters.FromValues(wire);
        Assert.Equal(fromCvars.NudgeOutOfSolid, fromWire.NudgeOutOfSolid);
        Assert.Equal(fromCvars.WarsowBunnyAirForwardAccel, fromWire.WarsowBunnyAirForwardAccel, 5);
        Assert.Equal(fromCvars.WallFriction, fromWire.WallFriction);
        Assert.Equal(fromCvars.WallClip, fromWire.WallClip);
        Assert.Equal(fromCvars.NoStep, fromWire.NoStep);
        Assert.Equal(fromCvars.SlickApplyGravity, fromWire.SlickApplyGravity);
    }

    [Fact]
    public void Registered_GameRules_And_AdminCvars_PreserveEmptyLimitInheritance()
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        VortexArena.Server.Cvars.RegisterDefaults();

        // Empty g_dmlimit / g_duellimit inherit fraglimit; explicit 0 means unlimited.
        Assert.True(svc.CvarsImpl.Has("g_dmlimit"));
        Assert.True(svc.CvarsImpl.Has("g_duellimit"));
        Assert.Equal("", svc.CvarsImpl.GetString("g_dmlimit"));
        Assert.Equal("", svc.CvarsImpl.GetString("g_duellimit"));

        svc.CvarsImpl.Set("fraglimit", "25");
        var dm = new VortexArena.Common.Gameplay.Deathmatch();
        var duel = new VortexArena.Common.Gameplay.Duel();
        Assert.Equal(25f, dm.FragLimit);
        Assert.Equal(25f, duel.FragLimit);

        svc.CvarsImpl.Set("g_dmlimit", "0");
        svc.CvarsImpl.Set("g_duellimit", "0");
        Assert.Equal(0f, dm.FragLimit);
        Assert.Equal(0f, duel.FragLimit);

        // Key game-rule and admin cvars are registered and carry searchable help.
        string[] expectedNames =
        {
            "sv_adminnick", "g_playerstats_gametype", "sv_warpzone_trace",
            "g_invasion_rounds", "g_race_respawn_delay",
            "g_kick_teamkiller_severity", "g_kick_teamkiller_bantime",
            "g_start_items", "g_balance_blaster_primary_ammo", "g_debug_items_start_unavailable",
            "g_weapon_overkill_rpc_weaponstart", "g_weapon_overkill_hmg_weaponstart",
            "g_mapinfo_q3compat", "sv_mapformat_is_quake3",
        };
        foreach (string name in expectedNames)
        {
            Assert.True(svc.CvarsImpl.Has(name), $"expected {name} to be registered");
            Assert.False(string.IsNullOrWhiteSpace(svc.CvarsImpl.GetDescription(name)),
                $"expected {name} to have help text");
        }
    }
}

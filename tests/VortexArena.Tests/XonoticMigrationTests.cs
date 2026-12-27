using System.Text.Json;
using VortexArena.Common.Services;
using VortexArena.Engine.Migration;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

public sealed class XonoticMigrationTests : IDisposable
{
    private const string KeyText = "d0-PRIVATE-KEY-BYTES-never-shown";
    private readonly string _dir = Directory.CreateTempSubdirectory("xonotic-migration-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string At(params string[] rest) => Path.Combine([_dir, .. rest]);

    private string Put(string text, params string[] rest)
    {
        string path = At(rest);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static XonoticEnvironment Env(XonoticPlatform platform, string home, params (string Name, string Value)[] variables) =>
        new(platform, home, name => variables.FirstOrDefault(v => v.Name == name).Value);

    private static CvarService Store()
    {
        var c = new CvarService();
        foreach ((string name, string value) in new[]
        {
            ("_cl_name", ""), ("_cl_color", "102"), ("cl_allow_uidtracking", "1"), ("_cl_playermodel", "models/player/erebus.iqm"), ("_cl_playerskin", "0"),
            ("_cl_legacy_playermodel", ""), ("_cl_legacy_playerskin", ""),
            ("sensitivity", "3"), ("m_pitch", "0.022"), ("fov", "100"), ("cl_weaponpriority", "vortex"), ("userbind1_press", ""),
            ("mastervolume", "0.7"), ("snd_channel3volume", "1"), ("snd_speed", "48000"), ("con_chatsound", "1"),
            ("crosshair", "16"), ("hud_skin", "luma"), ("hud_configure_grid", "1"), ("con_chat", "5"), ("showfps", "0"), ("g_waypointsprite_alpha", "1"),
            ("cl_maxfps", "256"), ("vid_vsync", "0"), ("vid_width", "1024"), ("vid_samples", "4"), ("gl_texturecompression", "0"), ("sys_priority_boost", "1"),
            ("r_shadow_realtime_world", "0"), ("cl_casings", "1"), ("sv_gravity", "800"), ("net_slist_favorites", ""),
        })
            c.Register(name, value, CvarFlags.Save);
        c.Register("rcon_password", "", CvarFlags.Private);
        c.LockDefaults();
        return c;
    }

    private XonoticMigrationPlan Plan(string config, CvarService? store = null, MigrationContext? context = null, string? autoexec = null)
    {
        Put(config, "data", "config.cfg");
        if (autoexec is not null) Put(autoexec, "data", "autoexec.cfg");
        return XonoticConfigAnalyzer.Analyze(XonoticDiscovery.InspectDirectory(_dir)!, store ?? Store(), context);
    }

    private static CvarMigrationEntry Entry(XonoticMigrationPlan plan, string name) => Assert.Single(plan.Cvars, c => c.SourceName == name);
    private static BindMigrationEntry Bind(XonoticMigrationPlan plan, string key) => Assert.Single(plan.Binds, b => b.Key == key);

    // ---- discovery ------------------------------------------------------------------------------------------

    [Fact]
    public void Windows_candidates_cover_every_place_and_the_folder_above_data()
    {
        IReadOnlyList<string> dirs = XonoticDiscovery.DiscoverCandidateDirs(Env(XonoticPlatform.Windows, At("ignored"),
            ("USERPROFILE", At("me")), ("APPDATA", At("roaming")), ("LOCALAPPDATA", At("local"))));
        string[] roots = { At("me", "Saved Games", "xonotic"), At("roaming", "xonotic"), At("me", "Documents", "My Games", "xonotic"), At("local", "xonotic") };
        Assert.Equal(roots.SelectMany(r => new[] { Path.Combine(r, "data"), r }), dirs);
    }

    [Fact]
    public void Linux_candidates_follow_the_xdg_variables_and_their_defaults()
    {
        IReadOnlyList<string> set = XonoticDiscovery.DiscoverCandidateDirs(Env(XonoticPlatform.Linux, At("me"), ("XDG_DATA_HOME", At("share")), ("XDG_CONFIG_HOME", At("conf"))));
        Assert.Equal(new[]
        {
            At("share", "xonotic", "data"), At("me", ".xonotic", "data"), At("conf", "xonotic", "data"),
            At("me", ".var", "app", "org.xonotic.Xonotic", "data", "xonotic", "data"),
        }, set.Where((_, i) => i % 2 == 0));

        IReadOnlyList<string> unset = XonoticDiscovery.DiscoverCandidateDirs(Env(XonoticPlatform.Linux, At("me")));
        Assert.Contains(At("me", ".local", "share", "xonotic", "data"), unset);
        Assert.Contains(At("me", ".config", "xonotic", "data"), unset);
    }

    [Fact]
    public void Mac_candidates_are_in_application_support() =>
        Assert.Equal(At("me", "Library", "Application Support", "xonotic", "data"), XonoticDiscovery.DiscoverCandidateDirs(Env(XonoticPlatform.MacOS, At("me")))[0]);

    [Fact]
    public void An_installation_is_found_once_with_everything_in_it()
    {
        Put("seta _cl_name \"^1Red^7Fox\"\nseta net_slist_favorites \"a.example b.example:26001\"\nbind w +forward\n", ".xonotic", "data", "config.cfg");
        Put("fov 110\n", ".xonotic", "data", "autoexec.cfg");
        Put("x", ".xonotic", "data", "mymap.pk3");
        Put("x", ".xonotic", "data", "dlcache", "other.pk3");
        Put("x", ".xonotic", "data", "demos", "2026", "duel.dem");
        string key = Put(KeyText, ".xonotic", "key_0.d0si");   // where DarkPlaces really puts it
        string open = Put("public", ".xonotic", "key_0.d0pk");

        DetectedXonoticInstall install = Assert.Single(XonoticDiscovery.DiscoverInstalls(Env(XonoticPlatform.Linux, _dir)));
        Assert.Equal(At(".xonotic", "data"), install.RootPath);
        Assert.Equal("^1Red^7Fox", install.PlayerName);
        Assert.True(install is { HasConfig: true, HasAutoexec: true, HasFavoritesFile: false, HasSecretKey: true, HasPublicKey: true });
        Assert.Equal((key, open), (install.SecretKeyPath, install.PublicKeyPath));
        Assert.Equal((3, 1, 2, 2, 1), (install.CvarCount, install.BindCount, install.FavoriteCount, install.PackageCount, install.DemoCount));
        Assert.NotNull(install.LastModifiedUtc);
    }

    [Fact]
    public void Settings_right_in_the_folder_above_are_found_too()
    {
        Put("fov 110\n", ".xonotic", "config.cfg");
        Assert.Equal(At(".xonotic"), Assert.Single(XonoticDiscovery.DiscoverInstalls(Env(XonoticPlatform.Linux, _dir))).RootPath);
    }

    [Fact]
    public void An_empty_leftover_folder_is_not_worth_asking_about_but_can_be_named()
    {
        Put("", ".xonotic", "data", "config.cfg");
        Assert.Empty(XonoticDiscovery.DiscoverInstalls(Env(XonoticPlatform.Linux, _dir)));
        DetectedXonoticInstall named = XonoticDiscovery.InspectDirectory(At(".xonotic"))!;
        Assert.False(named.HasAnythingToImport);
        Assert.Equal("", named.PlayerName);
    }

    [Fact]
    public void A_named_folder_can_be_data_or_above_or_a_file_in_it()
    {
        string file = Put("fov 110\n", "x", "data", "config.cfg");
        foreach (string path in new[] { At("x"), At("x", "data"), file, $"\"{At("x")}\"", At("x") + Path.DirectorySeparatorChar })
            Assert.Equal(At("x", "data"), XonoticDiscovery.InspectDirectory(path)?.RootPath);
        Directory.CreateDirectory(At("nothing"));
        Assert.Null(XonoticDiscovery.InspectDirectory(At("nothing")));
        Assert.Null(XonoticDiscovery.InspectDirectory(At("missing")));
        Assert.Null(XonoticDiscovery.InspectDirectory(""));
        Assert.Null(XonoticDiscovery.InspectDirectory("\0"));
    }

    // ---- parsing --------------------------------------------------------------------------------------------

    [Fact]
    public void Settings_are_read_in_all_their_forms()
    {
        var c = new XonoticConfig();
        c.Parse("""
            // seta commented "1"
            seta _cl_name "a \"quoted\" // name; here" // tail
            set fov 105 "what it is"
            sensitivity 4.5; volume "0.5"
            /* seta hidden 1
            seta hidden2 1 */ seta shown 1
            seta broken "no end
            seta after 1
            say hello
            alias zap "seta zapped 1"
            zap now
            exec other.cfg
            unset volume
            """.ReplaceLineEndings("\r\n"), "config.cfg");
        Assert.Equal("a \"quoted\" // name; here", c.Value("_cl_name"));
        Assert.Equal(("105", "4.5", "1", "1"), (c.Value("fov"), c.Value("sensitivity"), c.Value("shown"), c.Value("after")));
        Assert.Equal(new[] { "_cl_name", "after", "broken", "fov", "sensitivity", "shown" }, c.Cvars.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("other.cfg", Assert.Single(c.ExecutedFiles));
        Assert.Contains("zap", c.Aliases);
    }

    [Fact]
    public void Autoexec_wins_over_config()
    {
        XonoticMigrationPlan plan = Plan("seta fov 110\nbind q weapon_last\nbind e +hook\n", autoexec: "fov 120\nbind q \"weapon_best\"\nunbind e\n");
        Assert.Equal("120", Entry(plan, "fov").SourceValue);
        Assert.Equal("weapon_best", Bind(plan, "q").Command);
        Assert.DoesNotContain(plan.Binds, b => b.Key == "e");
    }

    [Fact]
    public void Doubled_dollars_are_one_and_references_are_left_alone()
    {
        XonoticMigrationPlan plan = Plan("seta _cl_name \"Ca$$h\"\nseta fov \"$other\"\n");
        Assert.Equal("Ca$h", Entry(plan, "_cl_name").SourceValue);
        Assert.Equal(MigrationDisposition.Skip, Entry(plan, "fov").Disposition);
    }

    // ---- classification -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("_cl_name", "Fox", MigrationCategory.Identity)]
    [InlineData("cl_allow_uidtracking", "0", MigrationCategory.Identity)]
    [InlineData("sensitivity", "5", MigrationCategory.Controls)]
    [InlineData("cl_weaponpriority", "arc vortex", MigrationCategory.Controls)]
    [InlineData("userbind1_press", "say_team hi", MigrationCategory.Controls)]
    [InlineData("mastervolume", "0.2", MigrationCategory.Audio)]
    [InlineData("snd_channel3volume", "0.2", MigrationCategory.Audio)]
    [InlineData("con_chatsound", "0", MigrationCategory.Audio)]
    [InlineData("crosshair", "3", MigrationCategory.HudCrosshair)]
    [InlineData("hud_skin", "luminos", MigrationCategory.HudCrosshair)]
    [InlineData("con_chat", "8", MigrationCategory.HudCrosshair)]
    [InlineData("g_waypointsprite_alpha", "0.5", MigrationCategory.HudCrosshair)]
    [InlineData("cl_maxfps", "144", MigrationCategory.Video)]
    [InlineData("vid_vsync", "1", MigrationCategory.Video)]
    public void Portable_settings_are_taken_over(string name, string value, MigrationCategory category)
    {
        CvarMigrationEntry e = Entry(Plan($"seta {name} \"{value}\"\n"), name);
        Assert.Equal((category, MigrationDisposition.Apply, name, value), (e.Category, e.Disposition, e.TargetName, e.SourceValue));
        Assert.Equal(Store().GetString(name), e.CurrentValue);
        Assert.NotEmpty(e.Reason);
    }

    [Theory]
    [InlineData("gl_texturecompression")]
    [InlineData("vid_width")]
    [InlineData("vid_height")]
    [InlineData("vid_samples")]
    [InlineData("vid_gl20")]
    [InlineData("r_glsl_deluxemapping")]
    [InlineData("r_shadow_realtime_world")]
    [InlineData("r_ambient")]
    [InlineData("sys_priority_boost")]
    [InlineData("fs_empty_files_in_pack_mark_deletions")]
    [InlineData("prvm_language")]
    [InlineData("net_address")]
    [InlineData("sv_curl_defaulturl")]
    [InlineData("sv_gravity")]
    [InlineData("snd_speed")]
    [InlineData("hud_configure_grid")]
    [InlineData("cl_casings")]
    [InlineData("no_such_setting")]
    public void Everything_else_is_skipped_with_a_reason(string name)
    {
        CvarMigrationEntry e = Entry(Plan($"seta {name} \"7\"\n"), name);
        Assert.Equal(MigrationDisposition.Skip, e.Disposition);
        Assert.EndsWith(".", e.Reason);
    }

    [Theory]
    [InlineData("rcon_password")]
    [InlineData("crypto_aeslevel")]
    [InlineData("some_password")]
    public void Secrets_are_skipped_and_their_values_never_shown(string name)
    {
        XonoticMigrationPlan plan = Plan($"seta {name} \"hunter2\"\nbind x \"rcon_password hunter2; rcon status\"\nbind y \"set some_password hunter2\"\n");
        Assert.Equal((MigrationDisposition.Skip, XonoticConfigAnalyzer.Hidden), (Entry(plan, name).Disposition, Entry(plan, name).SourceValue));
        Assert.All(plan.Binds, b => Assert.Equal(MigrationDisposition.Skip, b.Disposition));
        Assert.DoesNotContain("hunter2", JsonSerializer.Serialize(plan));
    }

    [Fact]
    public void The_player_model_moves_to_the_legacy_setting()
    {
        CvarService store = Store();
        XonoticMigrationPlan plan = Plan("seta _cl_playermodel \"models/player/nyx.iqm\"\nseta _cl_playerskin 1\n", store);
        CvarMigrationEntry e = Entry(plan, "_cl_playermodel");
        Assert.Equal((MigrationDisposition.Remap, "_cl_legacy_playermodel", XonoticConfigAnalyzer.LegacyModelReason), (e.Disposition, e.TargetName, e.Reason));
        MigrationResult done = XonoticMigrator.Apply(plan, MigrationSelection.Everything, store);
        Assert.Equal((0, 2), (done.AppliedCvars, done.RemappedCvars));
        Assert.Equal("models/player/erebus.iqm", store.GetString("_cl_playermodel"));
        Assert.Equal("models/player/nyx.iqm", store.GetString("_cl_legacy_playermodel"));
        Assert.Equal("1", store.GetString("_cl_legacy_playerskin"));
    }

    [Fact]
    public void Equal_values_count_as_the_same_however_they_are_written()
    {
        XonoticMigrationPlan plan = Plan("seta sensitivity \"3.000\"\nseta hud_skin luma\nseta fov 90\n");
        Assert.Equal(MigrationDisposition.AlreadySame, Entry(plan, "sensitivity").Disposition);
        Assert.Equal(MigrationDisposition.AlreadySame, Entry(plan, "hud_skin").Disposition);
        Assert.Equal(new MigrationCounts(2, 1, 0, 1, 0), plan.Counts(MigrationCategory.Controls));
    }

    [Fact]
    public void Binds_are_checked_for_key_command_and_content()
    {
        XonoticMigrationPlan plan = Plan("""
            alias myjump "+jump; wait"
            bind w "+forward"
            bind q "weapon_last"
            bind SEMICOLON "messagemode"
            bind MOUSE1 "+fire"
            bind JOY3 "weapnext"
            bind NOKEY "weapnext"
            bind z ""
            bind h "// not bound"
            bind u
            bind j "myjump"
            bind l "frobnicate 3"
            bind n "special_command 3"
            bind p "say_team hi; impulse 9"
            """, context: new MigrationContext { CurrentBind = k => k == "W" ? "+forward" : k == "Q" ? "+weapon_wheel" : "", IsKnownCommand = c => c == "special_command" });
        Assert.Equal(MigrationDisposition.AlreadySame, Bind(plan, "w").Disposition);
        Assert.Equal((MigrationDisposition.Apply, "+weapon_wheel"), (Bind(plan, "q").Disposition, Bind(plan, "q").CurrentCommand));
        Assert.Equal((MigrationDisposition.Apply, ";"), (Bind(plan, "SEMICOLON").Disposition, Bind(plan, "SEMICOLON").TargetKey));
        foreach (string key in new[] { "MOUSE1", "n", "p" }) Assert.Equal(MigrationDisposition.Apply, Bind(plan, key).Disposition);
        foreach (string key in new[] { "JOY3", "NOKEY", "z", "h", "u", "j", "l" }) Assert.Equal(MigrationDisposition.Skip, Bind(plan, key).Disposition);
        Assert.Contains("frobnicate", Bind(plan, "l").Reason);
        Assert.Contains("alias", Bind(plan, "j").Reason);
        Assert.Equal(new MigrationCounts(13, 5, 0, 1, 7), plan.BindCounts);
    }

    [Fact]
    public void Every_bind_Xonotic_ships_is_understood_or_an_unnamed_gamepad_button()
    {
        string stock = Path.Combine(TestPaths.Data, "core.pk3dir", "binds-xonotic.cfg");
        XonoticMigrationPlan plan = Plan(File.ReadAllText(stock));
        Assert.True(plan.Binds.Count > 60);
        Assert.Empty(plan.Binds.Where(b => b.Disposition == MigrationDisposition.Skip && !b.Key.StartsWith("JOY", StringComparison.Ordinal)).Select(b => $"{b.Key}: {b.Reason}"));
    }

    // ---- favorites ------------------------------------------------------------------------------------------

    [Fact]
    public void Favorites_from_every_source_are_merged_without_repeats()
    {
        const string key = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789+/AbCdE=";
        CvarService store = Store();
        store.Set("net_slist_favorites", "mine.example:26000 1.2.3.4:26000");
        Put($"[favorites]\naddresses=PackedStringArray(\"new.example:26005\", \"NEW.example:26005\")\nplain.example\naddfav 1.2.3.4\n", "data", "favorites.cfg");
        XonoticMigrationPlan plan = Plan($"seta net_slist_favorites \"1.2.3.4 {key} [2001:db8::1]:26000 bad;quit $evil\"\n", store);
        Assert.Equal(5, plan.Favorites.Count);
        Assert.Equal(MigrationDisposition.AlreadySame, Assert.Single(plan.Favorites, f => f.Address == "1.2.3.4").Disposition);

        MigrationResult done = XonoticMigrator.Apply(plan, MigrationSelection.Everything, store);
        Assert.Equal(4, done.FavoritesAdded);
        Assert.Equal($"mine.example:26000 1.2.3.4:26000 {key} [2001:db8::1]:26000 new.example:26005 plain.example:26000", store.GetString("net_slist_favorites"));
        Assert.Equal(0, XonoticMigrator.Apply(plan, MigrationSelection.Everything, store).FavoritesAdded);
    }

    // ---- identity keys --------------------------------------------------------------------------------------

    private static MigrationSelection KeysOnly(bool overwrite = false) => new() { Categories = { MigrationCategory.IdentityKeys }, OverwriteIdentityKeys = overwrite };

    [Theory]
    [InlineData("key_0.d0si")]
    [InlineData("key_0.d0sk")]
    public void Keys_are_copied_whole_and_private_and_never_spoken_of(string name)
    {
        string source = Put(KeyText, name), legacy = At("target", "legacy");
        Put("public", "key_0.d0pk");
        XonoticMigrationPlan plan = Plan("fov 110\n", context: new MigrationContext { KeyDirectory = legacy });
        Assert.Equal(MigrationDisposition.Apply, plan.IdentityKeys.Disposition);

        MigrationResult done = XonoticMigrator.Apply(plan, KeysOnly(), Store(), keyDirectory: legacy);
        Assert.Equal(new[] { name, "key_0.d0pk" }, done.KeysCopied);
        Assert.Empty(done.Warnings);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(Path.Combine(legacy, name)));
        Assert.Equal(2, Directory.GetFiles(legacy).Length);   // no temporary file left
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(legacy, name)));
        else
            Assert.True(new FileInfo(Path.Combine(legacy, name)).GetAccessControl().AreAccessRulesProtected);

        string spoken = JsonSerializer.Serialize(plan) + plan.IdentityKeys + plan.Install + JsonSerializer.Serialize(done) + done;
        Assert.DoesNotContain(KeyText, spoken);
        Assert.DoesNotContain(Convert.ToBase64String(File.ReadAllBytes(source)), spoken);

        XonoticMigrationPlan again = Plan("fov 110\n", context: new MigrationContext { KeyDirectory = legacy });
        Assert.Equal(MigrationDisposition.AlreadySame, again.IdentityKeys.Disposition);
        Assert.Empty(XonoticMigrator.Apply(again, KeysOnly(overwrite: true), Store(), keyDirectory: legacy).KeysCopied);
    }

    [Fact]
    public void A_key_that_is_here_stays_unless_replacing_it_was_asked_for()
    {
        Put(KeyText, "key_0.d0si");
        string mine = Put("my own key", "target", "legacy", "key_0.d0sk"), legacy = At("target", "legacy");
        XonoticMigrationPlan plan = Plan("", context: new MigrationContext { KeyDirectory = legacy });
        Assert.True(plan.IdentityKeys.NeedsOverwrite);

        MigrationResult kept = XonoticMigrator.Apply(plan, KeysOnly(), Store(), keyDirectory: legacy);
        Assert.Empty(kept.KeysCopied);
        Assert.Single(kept.Warnings);
        Assert.Equal("my own key", File.ReadAllText(mine));
        Assert.Single(Directory.GetFiles(legacy));

        MigrationResult replaced = XonoticMigrator.Apply(plan, KeysOnly(overwrite: true), Store(), keyDirectory: legacy);
        Assert.Equal("key_0.d0si", Assert.Single(replaced.KeysCopied));
        Assert.Equal(KeyText, File.ReadAllText(Path.Combine(legacy, "key_0.d0si")));
        Assert.False(File.Exists(mine));   // it would be loaded before the new one
        Assert.Equal("my own key", File.ReadAllText(Assert.Single(Directory.GetFiles(legacy, "key_0.d0sk.before-import-*"))));
    }

    [Fact]
    public void A_copy_that_fails_leaves_the_old_key_in_place()
    {
        string source = Put(KeyText, "key_0.d0si"), mine = Put("my own key", "target", "legacy", "key_0.d0si");
        XonoticMigrationPlan plan = Plan("", context: new MigrationContext { KeyDirectory = At("target", "legacy") });
        File.Delete(source);
        MigrationResult done = XonoticMigrator.Apply(plan, KeysOnly(overwrite: true), Store(), keyDirectory: At("target", "legacy"));
        Assert.Empty(done.KeysCopied);
        Assert.Single(done.Warnings);
        Assert.Equal("my own key", File.ReadAllText(mine));
        Assert.Single(Directory.GetFiles(At("target", "legacy")));
    }

    // ---- all of it ------------------------------------------------------------------------------------------

    [Fact]
    public void Only_the_chosen_categories_change_anything()
    {
        Put(KeyText, "key_0.d0si");
        CvarService store = Store();
        string legacy = At("target", "legacy");
        XonoticMigrationPlan plan = Plan("""
            seta _cl_name "Fox"
            seta sensitivity 5
            seta mastervolume 0.1
            seta crosshair 3
            seta cl_maxfps 144
            seta vid_width 640
            seta net_slist_favorites "a.example"
            bind q weapon_best
            """, store, new MigrationContext { KeyDirectory = legacy });
        var bound = new Dictionary<string, string>();

        MigrationResult nothing = XonoticMigrator.Apply(plan, new MigrationSelection(), store, bound.Add, legacy);
        Assert.Equal((0, 0, 0, 0, 0), (nothing.AppliedCvars, nothing.BindsApplied, nothing.FavoritesAdded, nothing.KeysCopied.Count, nothing.Skipped));
        Assert.Equal("", store.GetString("_cl_name"));

        var some = new MigrationSelection { Categories = { MigrationCategory.Identity, MigrationCategory.Controls, MigrationCategory.Video } };
        MigrationResult done = XonoticMigrator.Apply(plan, some, store, bound.Add, legacy);
        Assert.Equal((3, 1, 0, 1), (done.AppliedCvars, done.BindsApplied, done.FavoritesAdded, done.Skipped));
        Assert.Equal(("Fox", "5", "144"), (store.GetString("_cl_name"), store.GetString("sensitivity"), store.GetString("cl_maxfps")));
        Assert.Equal(("0.7", "16", "1024", ""), (store.GetString("mastervolume"), store.GetString("crosshair"), store.GetString("vid_width"), store.GetString("net_slist_favorites")));
        Assert.Equal("weapon_best", Assert.Single(bound).Value);
        Assert.False(Directory.Exists(legacy));
        Assert.True(store.IsArchived("sensitivity"));
    }

    [Fact]
    public void Planning_changes_no_setting()
    {
        CvarService store = Store();
        int before = store.ChangeVersion, names = store.Names.Count;
        Plan("seta _cl_name Fox\nseta never_heard_of 1\nexec more.cfg\nalias a b\n", store);
        Assert.Equal((before, names), (store.ChangeVersion, store.Names.Count));
        Assert.DoesNotContain("never_heard_of", store.UnregisteredReadNames);
    }
}

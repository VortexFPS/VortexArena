using Godot;
using VortexArena.Common.Input;
using VortexArena.Engine.Console;
using VortexArena.Common.Services;
using VortexArena.Engine.Particles;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vfs;

namespace VortexArena.Game.Menu;

/// <summary>
/// Pushes the relevant cvars from the shared <see cref="MenuState.Cvars"/> store into the live Godot engine —
/// the C# successor to the engine reacting to <c>vid_restart</c> / <c>snd_restart</c> and honoring the
/// <c>bind</c> table. Xonotic's menu writes cvars (<c>vid_fullscreen</c>, <c>vid_width</c>, <c>mastervolume</c>,
/// …) and an "Apply immediately" command button issues the restart that makes them take effect; here those
/// command buttons route through <see cref="MenuCommand"/> to <see cref="ApplyVideo"/> / <see cref="ApplyAudio"/>.
///
/// <see cref="ApplyAll"/> runs once at boot (from <see cref="Shell"/>) so the saved preferences are live before
/// the menu is even shown. The cvar names match the ones the settings dialogs bind to, so a value set in the
/// menu and a value applied here are always the same cvar.
/// </summary>
public static class ClientSettings
{
    /// <summary>Apply every settings group to the live engine (video mode, audio buses).</summary>
    public static void ApplyAll()
    {
        ApplyVideo();
        ApplyAudio();

        // Register the client-effect cvar defaults (the vignette's cl_vignette_* set) into the shared menu/console
        // store at boot, so they're visible/bindable in the menu and console before a match's overlay registers
        // them. Idempotent — keeps any value the user's config already set.
        Client.VignetteOverlay.RegisterDefaults(MenuState.Cvars);
        MenuState.Cvars.Register("v_flipped", "0", CvarFlags.None, "mirror the world, which puts the gun in the left hand; turning, strafing and sound are mirrored with it");
        Client.PostProcessOverlay.RegisterDefaults(MenuState.Cvars); // hud_postprocessing*, hud_powerup, r_drawviewmodel, cl_viewmodel_scale
        Hud.DamageIndicatorPanel.RegisterDefaults(MenuState.Cvars);  // hud_damage_indicator, hud_damage_indicator_alpha
        VortexArena.Engine.Rendering.DamageEdgeSettings.RegisterDefaults(MenuState.Cvars); // hud_damage_edge_*
        Client.ReticleOverlay.RegisterDefaults(MenuState.Cvars); // zoom scope reticle (cl_reticle*)
        Client.FrameProfiler.RegisterDefaults(MenuState.Cvars);
        VortexArena.Net.NetLagCvars.RegisterDefaults(MenuState.Cvars);
        Net.DemoFiles.RegisterDefaults(MenuState.Cvars);            // cl_autodemo, cl_autodemo_keep
        Client.ScreenshotService.RegisterDefaults(MenuState.Cvars); // scr_screenshot_*, screenshotcomments
        WireNetLagAliasSync(MenuState.Cvars);

        // HUD skin + per-panel layout/behaviour cvar defaults (luma), so the menu HUD dialogs and the console
        // can see/drive them and panels read the luma defaults until a config overrides them.
        Hud.HudConfig.RegisterDefaults(MenuState.Cvars);

        RegisterTintDefaults(MenuState.Cvars);
        RegisterStairSmoothDefaults(MenuState.Cvars);
        RegisterEngineClientDefaults(MenuState.Cvars);
        MenuState.Cvars.Register("cl_spawn_near_teammate", "1", CvarFlags.Save,
            "Toggle relocation near teammates when the server uses per-client spawn preferences.");
        RegisterParticleDefaults(MenuState.Cvars);
        RegisterGamepadDefaults(MenuState.Cvars);
        RegisterChaseCameraDefaults(MenuState.Cvars);
        RegisterKillCamDefaults(MenuState.Cvars);
        RegisterLobbyCamDefaults(MenuState.Cvars);
        MenuState.Cvars.Register(VortexArena.Legacy.Presentation.LegacyPostProcess.DamageBlurCvar, "0", CvarFlags.Save,
            "blur the screen when hurt, on stock Xonotic servers only: the radius in pixels of a full hit (0 = off; also needs hud_postprocessing_maxbluralpha above 0)");
        KeybindPresets.RegisterDefaults(MenuState.Cvars);
        WeaponWheelCvars.RegisterDefaults(MenuState.Cvars);
        Client.AdaptiveQuality.RegisterDefaults(MenuState.Cvars);
        ApplyTextureCompression();
    }

    /// <summary>The third-person camera (read by <see cref="Client.ChaseCamera"/> and the crosshair) and one's own shadow.</summary>
    private static void RegisterChaseCameraDefaults(CvarService c)
    {
        const CvarFlags save = CvarFlags.Save;
        c.Register("chase_active", "0", save, "third-person view: 0 looks through your character's eyes, 1 shows your character from behind");
        c.Register(VortexArena.Legacy.LegacyPlayerCvars.LegacyChaseActive, "0", save, "third-person view on legacy Xonotic servers: 0 looks through your character's eyes, 1 shows your character from behind");
        c.Register("chase_back", "48", save, "how far behind you the third-person camera is, in game units (20 to 160 is useful)");
        c.Register("chase_up", "24", save, "how far above your eyes the third-person camera is, in game units (-10 to 80 is useful)");
        c.Register("chase_right", "18", save, "how far to the side of you the third-person camera is, in game units; 0 is straight behind, as in Xonotic");
        c.Register("chase_shoulder", "1", save, "the shoulder the third-person camera looks over: 1 is the right one, -1 the left one (see chase_shoulder_swap)");
        c.Register("chase_transition_speed", "10", save, "how fast the camera glides between first and third person; higher is faster, 0 switches at once as in Xonotic");
        c.Register("chase_smooth", "1", save, "the third-person camera eases back out after a wall has pushed it in, and follows steps and jumps gently; turning is never delayed");
        c.Register("chase_dynamic_fov", "1", save, "the third-person camera falls back and widens a little at high speed");
        c.Register("chase_zoom_pullin", "1", save, "zooming moves the third-person camera closer over the shoulder");
        c.Register("chase_zoom_firstperson", "0", save, "zooming switches from third to first person for as long as it lasts");
        c.Register("chase_aim_converge", "1", save, "in third person, shots go to the point under the crosshair in the middle of the screen; 0 moves the crosshair to where the shot goes instead, as in Xonotic");
        c.Register("chase_muzzle_indicator", "1", save, "in third person, move the crosshair to where a wall you can see past would stop your shot (needs chase_aim_converge)");
        c.Register("chase_smart_fade", "1", save, "in third person, fade your character to crosshair_chase_playeralpha when a wall pushes the camera against it");
        c.Register("chase_overhead", "0", save, "third-person overhead camera mode (0 = off, 1 = look down from above)");
        c.Register("chase_pitchangle", "55", save, "camera pitch angle in degrees when chase_overhead is enabled");
        c.Register("r_drawexteriormodel", "0", save, "your own body in first person: 0 is not there, 1 throws a shadow, 2 is drawn in full (it will cover part of the view)");
    }

    /// <summary>The camera of a player who was just killed (read by <c>NetGame.KillerCam</c>).</summary>
    internal static void RegisterKillCamDefaults(ICvarService c)
    {
        c.Register("cl_killcam", "1", CvarFlags.Save, "after another player kills you, turn the view to them, light their outline through walls and show their name");
        c.Register("cl_killcam_highlight", "4", CvarFlags.Save, "how many seconds the outline of the player who killed you can be seen at most; 0 is no outline");
    }

    /// <summary>The scenic view of a player who has not joined (read by <c>NetGame.LobbyCam</c>).</summary>
    internal static void RegisterLobbyCamDefaults(ICvarService c) =>
        c.Register("cl_lobby_cam_interval", "14", CvarFlags.Save, "while you have not joined and watch nobody, seconds until the view changes to another of the map's cameras; 0 stays on one");

    /// <summary>The gamepad (read by <see cref="GamepadSettings"/>) and which key hints to show.</summary>
    private static void RegisterGamepadDefaults(CvarService c)
    {
        void Add(string name, string value, string help) => c.Register(name, value, CvarFlags.Save, help);
        Add(GamepadSettings.EnableCvar, "1", "use a gamepad, in the menu and in matches");
        Add(GamepadSettings.LookHCvar, "250", "how fast the look stick turns left and right when fully pushed, in degrees per second (0 to 1080)");
        Add(GamepadSettings.LookVCvar, "150", "how fast the look stick looks up and down when fully pushed, in degrees per second (0 to 1080)");
        Add(GamepadSettings.MoveZoneCvar, "0.15", "how far the movement stick can be from its middle before it counts, as a part of its whole way (0 to 0.9)");
        Add(GamepadSettings.LookZoneCvar, "0.12", "how far the look stick can be from its middle before it counts, as a part of its whole way (0 to 0.9)");
        Add(GamepadSettings.CurveCvar, "2", "response of the look stick: 1 turns in step with the stick, more is slower near the middle for finer aim (1 to 4)");
        Add(GamepadSettings.InvertCvar, "0", "push the look stick up to look down");
        Add(GamepadSettings.SwapCvar, "0", "move with the right stick and look with the left one");
        Add(GamepadSettings.VibrationCvar, "0.5", "how strongly the gamepad shakes when you are hurt (0 is off, 1 is full)");
        Add(BindHints.ModeCvar, "auto", "which key hints to show: auto (for the device used last), keyboard, gamepad or none");
    }

    /// <summary>
    /// Mirror <c>gl_texturecompression</c> and its eleven per-category gates into
    /// <see cref="Loaders.AssetSystem"/> and keep them in step. The texture path reads those plain fields
    /// rather than the cvar store because it runs on the asset-streamer's worker threads, where a concurrent
    /// console write to the store would be a data race.
    ///
    /// <para>The <c>Changed</c> hook matches on the <c>gl_texturecompression</c> PREFIX, so the master and all
    /// eleven categories are covered by one subscription and a category added to
    /// <see cref="TextureCompressionCategories"/> is wired up automatically.</para>
    ///
    /// <para>Changing any of them mid-session only affects textures loaded AFTER the change — everything
    /// already uploaded stays as it was, since the caches never re-upload. That is the same "applies on next
    /// load" behaviour DP has, and why the Effects dialog groups it with the other restart-ish video settings.
    /// Worth knowing that this bites harder here than in DP: with <c>cl_persist_asset_cache 1</c> the menu warm
    /// has already loaded most of the stock asset set by the time a player reaches the Effects dialog, so
    /// flipping the slider leaves that set at its original compression for the whole process lifetime.</para>
    /// </summary>
    private static void ApplyTextureCompression()
    {
        CvarService c = MenuState.Cvars;
        PushTextureCompression(c);
        c.Changed += name =>
        {
            if (name.StartsWith("gl_texturecompression", StringComparison.OrdinalIgnoreCase)
                || name.Equals("gl_picmip", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("r_texture_dds_", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("r_texturecompression_", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("r_streamer_", StringComparison.OrdinalIgnoreCase))
                PushTextureCompression(c);
        };
    }

    /// <summary>
    /// DarkPlaces' per-category compression gates (<c>gl_textures.c:38-48</c>): cvar name, the bucket it
    /// drives, and DP's REGISTERED default. Xonotic's own overrides are not duplicated here — they arrive the
    /// normal way, from <c>xonotic-client.cfg:789-794</c> executing over these defaults, exactly as upstream
    /// does it (that cfg turns <c>_sky</c> on and <c>_lightcubemaps</c> off, among others).
    ///
    /// <para>This table is the single place a category is declared: adding one means one row here plus one
    /// <see cref="TexCategory"/> member, and registration, the mirror and the change hook
    /// all follow. The previous shape — a hand-written static field plus its own <c>Changed</c> arm per
    /// setting — is what let the Effects dialog's compression slider sit bound to a cvar that nothing read.</para>
    /// </summary>
    private static readonly (string Cvar, TexCategory Category, string DpDefault)[]
        TextureCompressionCategories =
    [
        ("gl_texturecompression_color",           TexCategory.Color,           "1"),
        ("gl_texturecompression_normal",          TexCategory.Normal,          "0"),
        ("gl_texturecompression_gloss",           TexCategory.Gloss,           "1"),
        ("gl_texturecompression_glow",            TexCategory.Glow,            "1"),
        ("gl_texturecompression_2d",              TexCategory.TwoD,            "0"),
        ("gl_texturecompression_q3bsplightmaps",  TexCategory.Q3BspLightmaps,  "0"),
        ("gl_texturecompression_q3bspdeluxemaps", TexCategory.Q3BspDeluxemaps, "0"),
        ("gl_texturecompression_sky",             TexCategory.Sky,             "0"),
        ("gl_texturecompression_lightcubemaps",   TexCategory.LightCubemaps,   "1"),
        ("gl_texturecompression_reflectmask",     TexCategory.ReflectMask,     "1"),
        ("gl_texturecompression_sprites",         TexCategory.Sprites,         "1"),
    ];

    /// <summary>Register the eleven per-category gates with DP's defaults (idempotent, keeps any cfg value).</summary>
    private static void RegisterTextureCompressionCategories(CvarService c)
    {
        foreach ((string cvar, _, string def) in TextureCompressionCategories)
            c.Register(cvar, def, CvarFlags.Save);   // DP registers all twelve CF_ARCHIVE
    }

    /// <summary>
    /// Mirror the master plus the eleven category gates into <see cref="Loaders.AssetSystem"/>'s plain static
    /// fields. Recomputes the whole mask on any change rather than patching one bit, so the field a worker
    /// reads is always a complete, self-consistent set.
    /// </summary>
    /// <summary>A 0/1 cvar where UNSET means ON (the DP "engine cvar the cfg tree never sets" pattern).</summary>
    private static bool CvarOn(CvarService c, string name)
    {
        string s = c.GetString(name);
        return string.IsNullOrWhiteSpace(s) || c.GetFloat(name) != 0f;
    }

    private static void PushTextureCompression(CvarService c)
    {
        Loaders.AssetSystem.TextureCompression = (int)c.GetFloat("gl_texturecompression");
        // (F9 wiring) gl_picmip rides the same push: clamp the menu's joke/offset values (1337 = Xonotic's
        // "Lowest"; negatives meant upscale offsets in Base) into an honest 0..4 halving count.
        Loaders.AssetSystem.Picmip = Math.Clamp((int)c.GetFloat("gl_picmip"), 0, 4);
        // (C1) The DDS cache, DarkPlaces' own answer to encode cost. r_texture_dds_load prefers a
        // pre-compressed dds/<name>.dds over the original (Xonotic SHIPS 3,207 of them); r_texture_dds_save
        // banks anything we did have to encode so the next launch reads blocks instead. DP defaults both to
        // 0 because its GL driver compressed for free during upload - Vulkan removed that path, so here the
        // cache is the difference between a 15 s and a 118 s load and both default ON.
        Formats.Vfs.VirtualFileSystem.PreferDds = CvarOn(c, "r_texture_dds_load");
        // (P7) Our own cache lives in a directory named for the mode that produced it, so switching
        // gl_texturecompression actually changes what gets loaded instead of silently reusing the other
        // mode's blocks. Empty when compression is off - there is nothing of ours to prefer, and the game's
        // shipped dds/ tree is still used either way.
        int texMode = Loaders.AssetSystem.TextureCompression;
        Formats.Vfs.VirtualFileSystem.DdsCacheDir = texMode > 0 ? $"dds{texMode}" : string.Empty;
        Loaders.AssetSystem.DdsSave = CvarOn(c, "r_texture_dds_save");
        Loaders.AssetSystem.DdsDebug = c.GetFloat("r_texture_dds_debug") != 0f;
        // (C2) How much of the machine encoding may take. Same 0..1 contract as the editor bake's CPU
        // budget; unset keeps 0.75. Caps the S3TC path (a CPU codec on our own streamer threads); BC7 is
        // serialised inside Godot's Betsy compressor and is beyond this knob either way.
        string budget = c.GetString("r_texturecompression_cpubudget");
        Loaders.AssetSystem.CompressCpuBudget = string.IsNullOrWhiteSpace(budget)
            ? 0.75f : c.GetFloat("r_texturecompression_cpubudget");
        // Where the encode RUNS. 0 keeps it on the frame thread inside LoadTexture (where it has always been
        // for a map load, which is why the CPU budget above could never bite - one thread cannot be capped);
        // 1 moves it into the streamer's worker phase, where r_streamer_workers decides how wide it goes.
        Loaders.AssetSystem.CompressOffThread = CvarOn(c, "r_texturecompression_offthread");
        // The lane those workers live on. 0 = auto (a quarter of the machine, 2..4).
        Client.BackgroundAssetStreamer.SetWorkerCount((int)c.GetFloat("r_streamer_workers"));
        // ...and whether the load feeds that lane at all. 0 = no pre-pass (the synchronous main-thread precache
        // loops, as before); N = pre-pass on, holding at most N decoded images in the handoff.
        Loaders.AssetSystem.PredecodeParkCap = Math.Max(0, (int)c.GetFloat("r_streamer_prepass"));
        int mask = 0;
        foreach ((string cvar, TexCategory category, _) in TextureCompressionCategories)
            if (c.GetFloat(cvar) != 0f)
                mask |= 1 << (int)category;
        Loaders.AssetSystem.TextureCompressionCategories = mask;
    }

    /// <summary>
    /// The dual particle system cvars (planning/particles-dual-system.md §overview): the renderer-mode control
    /// (<c>cl_particles_modern</c> 0/1/2, <c>cl_particles_sdf_*</c>) plus the stock Darkplaces particle/decal
    /// mirrors the faithful backend reads (<c>cl_particles</c>, <c>cl_particles_quality</c>, the per-type gates,
    /// <c>cl_decals_*</c>, <c>r_drawparticles_*</c>). Names + defaults are centralised in <see cref="ParticleCvars"/>;
    /// registering here makes them visible/bindable (the Effects dialog binds the renderer dropdown + SDF
    /// checkbox) and live before the first spawn. Idempotent — keeps any value a cfg already set.
    /// </summary>
    private static void RegisterParticleDefaults(CvarService c)
    {
        foreach ((string name, string def, bool archived) in ParticleCvars.Defaults)
            c.Register(name, def, archived ? CvarFlags.Save : CvarFlags.None);
    }

    /// <summary>
    /// The stock Darkplaces CLIENT engine-cvar defaults that no .cfg line assigns and no other subsystem
    /// registers — the same class as <see cref="RegisterEngineVideoDefaults"/> / <see cref="RegisterEngineAudioDefaults"/>.
    /// These are read across the client (HUD panels, input, net, console) but, being engine cvars registered in
    /// Darkplaces C (not the .cfg tree Xonotic ships), they never entered the cvar store — so they were invisible
    /// to <c>cvarlist</c>/<c>search</c>/Tab-completion and read as a silent 0/"" default. Every default below is
    /// stock-faithful AND preserves the port's current effective behaviour (so registering changes nothing but
    /// visibility): the two read with the <c>!= "0"</c> idiom (absent → ON) are registered "1" to match.
    /// </summary>
    private static void RegisterEngineClientDefaults(CvarService c)
    {
        const CvarFlags save = CvarFlags.Save;
        // FPS / ping HUD readouts — the showfps/showping checkboxes sit right under vid_vsync on the video dialog
        // and were invisible for the identical reason. cl_show* are the DP-native fallbacks FpsPanel/PingPanel read.
        c.Register("showfps", "0", save);
        c.Register("showping", "0", save);
        c.Register("showposition", "0", save);
        // An engine cvar in DarkPlaces, so the shipped config only assigns it, which does not create one here.
        c.Register("_cl_playermodel", VortexArena.Common.Gameplay.ForgeModels.Default, save);
        c.Register(VortexArena.Legacy.LegacyPlayerCvars.LegacyModel, "models/player/erebus.iqm", save,
            "player model on servers running the original Xonotic, used there while your own model is a Player Forge character");
        c.Register(VortexArena.Legacy.LegacyPlayerCvars.LegacySkin, "0", save,
            "skin of _cl_legacy_playermodel");
        c.Register(VortexArena.Common.Gameplay.PlayerCosmetics.HatCvar, VortexArena.Common.Gameplay.PlayerCosmetics.None, save,
            "hat worn over your player model, by name; \"none\" = bare head");
        c.Register(VortexArena.Common.Gameplay.PlayerCosmetics.CapeCvar, VortexArena.Common.Gameplay.PlayerCosmetics.None, save,
            "cape worn over your player model, by name; \"none\" = no cape");
        c.Register(VortexArena.Common.Gameplay.PlayerCosmetics.ShowCvar, "1", save,
            "draw the hats and capes players wear; 0 = hide everybody's, yours included");
        // Other players. Unset, these leave the older cl_forceplayermodels, cl_forceplayercolors and
        // cl_forceuniqueplayercolors in charge.
        c.Register("cl_forceenemy_model", "", save,
            "model all enemies are drawn with; \"\" = their own, \"highvis\" = the high-visibility character, \"mine\" = your model, or a path such as \"models/player/forge/vesper.iqm\"");
        c.Register("cl_forceteam_model", "", save,
            "model all teammates are drawn with; the same values as cl_forceenemy_model");
        c.Register("cl_forceenemy_color_mode", "0", save,
            "colors of enemies; \"0\" = their team's or their own, \"1\" = always their team's, \"2\" = cl_forceenemy_color, also in team games, \"3\" = a different one for each enemy");
        c.Register("cl_forceenemy_color", "#39ff14", save,
            "color of enemies while cl_forceenemy_color_mode is 2, as #rrggbb");
        c.Register("cl_forceteam_color_mode", "0", save,
            "colors of teammates; \"0\" = the team's, \"1\" = those of each player's character, \"2\" = cl_forceteam_color");
        c.Register("cl_forceteam_color", "#39bcff", save,
            "color of teammates while cl_forceteam_color_mode is 2, as #rrggbb");
        c.Register("cl_forceenemy_glow", "0", save,
            "makes enemies glow and gives them a bright outline, from 0 (as they are) to 1");
        c.Register("cl_showfps", "0", save);
        c.Register("cl_showping", "0", save);
        c.Register("cl_showposition", "0", save);
        c.Register("showtime", "0", save, "shows the time of day during a match (useful on screenshots)");
        c.Register("showdate", "0", save, "shows the date during a match (useful on screenshots)");
        c.Register("cl_showtime", "0", save, "shows the time of day during a match; the menus set showtime");
        c.Register("cl_showdate", "0", save, "shows the date during a match; the menus set showdate");
        c.Register("r_drawviewmodel", "1", save, "draw your first-person weapon model");

        // ---- the drop-down console's look (DP cl_screen.c + console.c) ------------------------------------
        // Xonotic's xonotic-client.cfg assigns most of these, but bare (`scr_conalpha 1`), so with no content
        // tree mounted — CI, a bare run — the console would render at every-cvar-is-zero: invisible text on an
        // invisible background. These are DP's own registered defaults, so the console looks right either way,
        // and the values the cfg tree sets still win (Register keeps an existing value). CvarFlags.Save on the
        // ones DP declares CF_ARCHIVE.
        c.Register("scr_conheight", "0.5", save,
            "fraction of screen height occupied by console");
        c.Register("scr_conalpha", "1", save,
            "opacity of console background gfx/conback (when console isn't forced fullscreen)");
        c.Register("scr_conalphafactor", "1", save,
            "opacity of console background gfx/conback relative to scr_conalpha; when 0, gfx/conback is not drawn");
        c.Register("scr_conalpha2factor", "0", save,
            "opacity of console background gfx/conback2 relative to scr_conalpha; when 0, gfx/conback2 is not drawn");
        c.Register("scr_conalpha3factor", "0", save,
            "opacity of console background gfx/conback3 relative to scr_conalpha; when 0, gfx/conback3 is not drawn");
        c.Register("scr_conbrightness", "1", save,
            "brightness of console background (0 = black, 1 = image)");
        c.Register("scr_conlogo_alpha", "0.12", save,
            "opacity of the Vortex Arena emblem behind the console text, relative to scr_conalpha; when 0, it is not drawn");
        c.Register("scr_conscroll_x", "0", save, "scroll speed of gfx/conback in x direction");
        c.Register("scr_conscroll_y", "0", save, "scroll speed of gfx/conback in y direction");
        c.Register("scr_conscroll2_x", "0", save, "scroll speed of gfx/conback2 in x direction");
        c.Register("scr_conscroll2_y", "0", save, "scroll speed of gfx/conback2 in y direction");
        c.Register("scr_conscroll3_x", "0", save, "scroll speed of gfx/conback3 in x direction");
        c.Register("scr_conscroll3_y", "0", save, "scroll speed of gfx/conback3 in y direction");
        c.Register("con_textsize", "8", save, "console text size in virtual 2D pixels");
        c.Register("con_autocomplete_drawer", "1", save,
            "show a list of matching cvars and commands above the console input while typing; when 0, Tab prints " +
            "the matches into the console instead");
        c.Register("con_timestamps", "0", save,
            "show when each console line arrived, in local time: 0 = off, 1 = seconds, 2 = milliseconds");
        c.Register("con_inspector", "0", save,
            "show live frame, network and cvar panels on the right side of the console");
        c.Register("con_watchbar", "1", save,
            "show the strip of pinned values and macro buttons above the console input; it takes no room while " +
            "nothing is pinned");
        c.Register(VortexArena.Engine.Console.ConsolePins.WatchesCvar, "", save,
            "what the console's strip watches, separated by spaces (use the `pin` and `unpin` commands)");
        c.Register(VortexArena.Engine.Console.ConsolePins.MacrosCvar, "", save,
            "the macro buttons on the console's strip (use the `macro` and `unmacro` commands)");
        c.Register("con_closeontoggleconsole", "1", save,
            "allows toggleconsole binds to close the console as well; when set to 2, this even works when not " +
            "at the start of the line in console input");
        c.Register("condump_stripcolors", "0", save, "strip color codes from console dumps");
        c.Register("rcon_password", "", CvarFlags.Private, "password sent by the client `rcon` command (never saved or printed)");
        c.Register("rcon_address", "", CvarFlags.None, "explicit host[:port] target for `rcon` (empty = currently connected server)");
        c.Register("rcon_secure", "1", CvarFlags.None, "rcon authentication mode: 0 = plaintext (localhost), 1 = time HMAC-MD4, 2 = challenge HMAC-MD4");
        // The virtual 2D canvas DP measures con_textsize against (Xonotic ships 800x600). The console scales its
        // font by viewportHeight / vid_conheight, so a 10px con_textsize reads the same at every resolution.
        c.Register("vid_conwidth", "800", save, "virtual width of 2D graphics system");
        c.Register("vid_conheight", "600", save, "virtual height of 2D graphics system");
        // PVS-cull escape hatch. WorldPvsCuller registers this in _Ready — which only runs inside a match — so a
        // menu-only session would leave it "allocated, default unknown"; register it eagerly at boot (idempotent
        // with WorldPvsCuller's own Register) so it's a declared cvar with a known default. The whole r_*/cl_*
        // debug/A-B family below is deliberately NOT CvarFlags.Save: Base has no counterpart for these, and a
        // perf-session pin (`--cvar`/console `set`) must never persist into config.cfg. A user who wants one
        // sticky can still `seta` it in the console (DP's allocated-cvar escape keeps it).
        c.Register("r_pvs_cull", "1");
        c.Register("r_bsp_pvs_index", "1", CvarFlags.None,
            "consolidate opaque world surfaces per material/megabatch and stream per-leaf PVS + frustum-culled front-to-back index buffers (0 = legacy 1024-unit cell grid; takes effect at next map load)");
        c.Register("r_world_megabatch", "1", CvarFlags.None,
            "combine compatible atlas-lightmapped world materials into Texture2DArray mega-batches (0 = off, 1 = on; takes effect at next map load)");
        c.Register("r_pvs_frustum_cull", "", CvarFlags.None,
            "per-frame CPU frustum culling on PVS world index buffers (empty = automatic: on for software GPUs, off for hardware GPUs; 0 = off, 1 = on)");
        c.Register("r_dlight_tier_split", "", CvarFlags.None,
            "split zero-dlight and packed-dlight world shaders at runtime (empty = automatic: on for software GPUs, off for hardware GPUs; 0 = off, 1 = on)");
        c.Register("r_shadow_dlight_unshaded", "1", CvarFlags.None,
            "allow the unshaded packed-light fast path for world and model dynamic lights (0 = force standard lit path, 1 = allow fast path)");
        c.Register("r_hud_cache", "-1", CvarFlags.None,
            "cache unchanged 2D HUD panels/layers in a dirty-driven transparent SubViewport (-1 = auto: software GPUs only, 0 = off, 1 = force on)");
        // (§12.8 A/B) Godot-native occlusion culling — orthogonal to r_pvs_cull, OFF by default (PVS is the
        // shipping path). Eager idempotent register (matches WorldOcclusion's own) so it's a declared cvar.
        c.Register("r_occlusion_cull", "0");
        // (§12.8) DP-faithful entity render culling: hide remote entities outside the camera's PVS — DP draws an
        // entity only when its cluster is in the view's PVS. ON by default (pairs with sv_cullentities_pvs so the
        // client also skips drawing anything that slips through); margin = the half-extent of the bounds box.
        c.Register("r_pvs_cull_entities", "1");
        c.Register("r_pvs_cull_entities_margin", "64");
        // (draws 2026-08-02) PVS-gate the map's ambient GpuParticles emitters and dynlights: previously every
        // func_pointparticles/sparks emitter ran its GPU dispatch + draw every frame regardless of room, and a
        // 2000qu dynlight two rooms away still entered the light cluster. ON by default (same contract as the
        // world-cell cull these ride on); 0 restores always-on for A/B.
        c.Register("r_pvs_cull_emitters", "1");
        c.Register("r_pvs_cull_dynlights", "1");
        // (draws 2026-08-02) The sun's shadow pass — output provably unconsumed by both world and model
        // shaders, so OFF by default; kept as a cvar for A/B or a future shader that reads it.
        c.Register("r_sun_shadow", "0");
        // DarkPlaces' view far plane (gl_rmain.c): farclip = r_farclip_base + world radius * r_farclip_world * 2.
        // Read when the camera is made and when a map binds (NetGame.ApplyFarClip). Not archived, as in DP.
        c.Register("r_farclip_base", "65536");
        c.Register("r_farclip_world", "2");
        // (draws 2026-08-02) Portal render tuning: render every Nth frame (1 = every frame, DP-parity),
        // inherit the main viewport's MSAA (1 = parity; 0 = portals render MSAA-off — cheaper, and removes
        // an MSAA-keyed PSO family the warm pass would otherwise have to cover), and skip portals whose
        // projected size is under N px (0 = off).
        c.Register("cl_portal_render", "1");
        c.Register("cl_portal_resolution", "1");
        c.Register("cl_portal_update_interval", "1");
        c.Register("cl_portal_msaa", "1");
        c.Register("cl_portal_min_px", "0");
        c.Register("cl_warpzone_fade", "1", CvarFlags.None,
            "honor authored warpzone_fadestart/warpzone_fadeend distances on warpzone portals, fading distant windows out and skipping their SubViewport render pass once beyond fadeend (0 = always render at full opacity)");
        // (§12.5) Adaptive world-mesh cell size — scales the spatial split to map size to bound draw calls.
        // adaptive 0 = fixed r_world_cell_size (1024 = today). div ~= cells along the longest axis; min/max clamp.
        c.Register("r_world_cell_adaptive", "0");
        c.Register("r_world_cell_size", "1024");
        // (perf 2026-11-19) MapLoader.CoalesceSmallSurfaces. Applied at the next map load.
        c.Register("r_world_cell_merge", "256", CvarFlags.None,
            "a world surface with fewer triangles than this inside one world cell is drawn as part of a larger cell instead, saving its draw call; 0 gives every material a surface in every cell it touches (takes effect at the next map load)");
        c.Register("r_world_cell_div", "8");
        c.Register("r_world_cell_min", "256");
        c.Register("r_world_cell_max", "4096");
        // Mouse pitch/yaw scale (DP cl_input.c defaults, 0.022 deg/count). m_pitch is SIGNED — negative inverts
        // the Y axis (the input dialog's "Invert aiming" writes ±|value|). Pre-DP-formula builds registered
        // m_pitch "1" and used only its sign — archived ±1 values are normalized at read (NetGame.MPitch) and
        // by the invert checkbox, so old configs don't get 45× pitch.
        c.Register("m_pitch", "0.022", save);
        c.Register("m_yaw", "0.022", save);
        // DP mouse filter + acceleration family (cl_input.c:401-412, all CF_ARCHIVE) — applied per render
        // frame by NetGame.FlushMouseLook (Common.Input.MouseAccel); the input dialog's "Smooth aiming"
        // checkbox and acceleration sliders bind m_filter / m_accelerate / minspeed / maxspeed. Stock values
        // make every branch a no-op (DP parity).
        c.Register("m_filter", "0", save);
        // (2026-07-26 wobble hunt) m_smoothdt: rescale the frame's mouse deltas onto the conditioned
        // display-interval timeline (the one cl_smoothdt gives translation), carry-ledgered so swipe
        // totals stay exactly 1:1. Kills the yaw channel's raw frame-time variance — the felt
        // "stutter when moving the mouse". 0 = legacy raw application (A/B).
        c.Register("m_smoothdt", "1", save);
        c.Register("m_accelerate", "1", save);
        c.Register("m_accelerate_minspeed", "5000", save);
        c.Register("m_accelerate_maxspeed", "10000", save);
        c.Register("m_accelerate_filter", "0", save);
        c.Register("m_accelerate_power_offset", "0", save);
        c.Register("m_accelerate_power", "2", save);
        c.Register("m_accelerate_power_senscap", "0", save);
        c.Register("m_accelerate_power_strength", "0", save);
        c.Register("m_accelerate_natural_strength", "0", save);
        c.Register("m_accelerate_natural_accelsenscap", "0", save);
        c.Register("m_accelerate_natural_offset", "0", save);
        // DP pitch clamp (CF_CLIENT, NOT archived): how far you can aim up/down (quake used -70/80).
        c.Register("in_pitch_min", "-90");
        c.Register("in_pitch_max", "90");
        // Server-browser auto-refresh pause toggle (DP default 0).
        c.Register("net_slist_pause", "0");
        c.Register("cl_master_url", Conductor.Protocol.AnnounceProtocol.DefaultMasterUrl, save,
            "base URL of the Conductor master server the server browser fetches from (empty = classic dpmaster UDP fallback)");
        c.Register("cl_curl_enabled", "1", save,
            "automatically download missing map .pk3 packages over HTTPS when joining a server (0 = disabled)");
        c.Register("cl_curl_maxspeed", "0", save,
            "maximum map download speed in KB/s (0 = unlimited)");
        // View bobbing, strafe roll, and crosshair trueaim rate (DarkPlaces engine defaults + Vortex trueaim throttle).
        c.Register("cl_bob2smooth", "0.05", save,
            "how fast view bobbing settles back after leaving the ground");
        c.Register("cl_bob_limit", "7", save,
            "maximum view bobbing distance from view offset in game units");
        c.Register("cl_bob_velocity_limit", "400", save,
            "maximum horizontal speed used to drive view bobbing");
        c.Register("cl_bobup", "0.5", save,
            "fraction of the bob cycle spent rising versus falling");
        c.Register("cl_rollspeed", "200", save,
            "horizontal strafe speed at which view roll reaches cl_rollangle");
        c.Register("cl_crosshair_trueaim_rate", "30", CvarFlags.None,
            "trueaim crosshair trace refresh rate in Hz (default 30; 0 = trace every frame)");
        c.Register("cl_idle_warmup", "1", CvarFlags.None,
            "warm remaining sounds and player models on a background thread during a match (0 = disabled)");
        // The bookmarked servers, as a space-separated list of addresses / public-key fingerprints. A cvar in
        // Base too (commands.cfg's addfav/delfav aliases append to and remove from exactly this one), which is
        // why the browser keeps its favourites here rather than in a file of its own. Archived, so a bookmark
        // survives a restart the same way every other menu preference does.
        c.Register("net_slist_favorites", "", save);
        c.Register(VortexArena.Game.Menu.Vortex.MigrationWizardPage.CheckedCvar, "0", save, "1 once the import from Xonotic has been offered at the first start, or there was no Xonotic to offer it for");
        // Listbox scroll easing (menu/item/listbox.qc AUTOCVARs — declared in QC, not in any shipped .cfg,
        // so they have to be registered here for the port's SmoothScroll/MenuListBox to read them).
        c.Register("menu_scroll_averaging_time", "0.16", save);
        c.Register("menu_scroll_averaging_time_pressed", "0.06", save);
        c.Register(VortexArena.Common.Menu.EscapeInMatch.Cvar, VortexArena.Common.Menu.EscapeInMatch.QuickMenu, save,
            "what Escape opens during a match: 0 = the quick menu over the match, 1 = the full main menu");
        // Local-player movement-prediction model (read live by NetGame). DEFAULT 1 = PATH A, the Base-faithful path:
        // predict the local player ONCE per RENDER frame at the real (clamped) frame dt — Xonotic Base's
        // Movetype_Physics_NoMatchTicrate — so the predicted origin lands at the exact render time and moves smoothly
        // at any fps (no fixed-tick→fps aliasing "lurch"). The physics is frametime-independent (half-step gravity →
        // dt-invariant apex; fps-independent strafe speed — see MovementTimingTests), so variable dt is safe; the
        // server stays a fixed 1/72 s authoritative tick. `set cl_movement_perframe 0` = the LEGACY fixed-tick path
        // (drain input in 1/72 s quanta + snap-to-latest render) — kept as an A/B fallback. See
        // [[camera-drift-render-smoothing]] / docs/NET-DEBUGGING.md.
        c.Register("cl_movement_perframe", "1");
        // Sub-tic eye extrapolation (DP partial-final-frame approximation, NetGame.UpdateCamera). Default ON. This
        // LINEAR extrapolation by the leftover input accumulator beats with any fps that isn't a multiple of 72,
        // shoving the eye a few units per hop — a candidate for "inconsistent bunnyhop timing". `set
        // cl_movement_subtic_extrapolate 0` renders the eye at the last simulated tic (no extrapolation) for A/B
        // isolation; the gravity-correct partial-tic sub-step fix supersedes it. NOT gated by cl_movement_smoothing_*.
        c.Register("cl_movement_subtic_extrapolate", "1");
        // Path A send model (only consulted in per-frame / cl_movement_perframe 1 mode). cl_netfps (DP-faithful,
        // default 72) = how many input datagrams/s the client sends; the client still PREDICTS every render frame.
        // cl_movement_send_all (default 0 = Base-faithful): 0 = gate sends to cl_netfps with bounded redundancy
        // (intermediate frames coalesce above ~cl_netfps×redundancy fps, exactly like Darkplaces); 1 = send every
        // predicted frame so the server replays the IDENTICAL command sequence and reconcile stays ~0 (more
        // bandwidth, ideal on a listen server). Read live by NetGame so it A/B-toggles in-session.
        // Paired with the 64 Hz server tick (sys_ticrate 0.015625 in vortex-server.cfg) exactly the way
        // Xonotic pairs cl_netfps 64 with its shipped 64 Hz tick ("should match or be a multiple of
        // sys_ticrate", xonotic-client.cfg:779). DP's engine default is 72.
        c.Register("cl_netfps", "64", save);
        c.Register("cl_movement_send_all", "0");
        // cl_netimmediatebuttons (DP-faithful, default ON): send a command IMMEDIATELY (bypassing the cl_netfps rate
        // gate) when it carries an impulse or a button-state change (fire/jump/crouch press/release), so above 72 fps
        // those reach the server with minimal latency instead of waiting up to one ~13.9ms interval; steady movement
        // input stays rate-limited to cl_netfps. `set cl_netimmediatebuttons 0` rate-limits everything uniformly.
        c.Register("cl_netimmediatebuttons", "1", save);
        // Render-clock damping (Path A #2): 1 (default) = free-run the render clock and gently creep it toward server
        // time (Base cl_nettimesyncboundmode), 0 = hard-rebase to the latest server time every snapshot (the old
        // behaviour, which jolts the camera/decay timeline when snapshots arrive in lumps). For A/B isolation.
        c.Register("cl_netclock_smooth", "1");
        // (parity audit 2026-07-11) Render-clock cushion: 1 (default) = DP boundmode-5 parity — the slew/step
        // target sits a full MEASURED snapshot interval behind the newest state (Base targets cl.mtime[1], the
        // previous snapshot's time), so the cushion grows exactly when a loaded listen server produces snapshots
        // late and interpolation never rides the f=1 clamp edge (raw tick-lumps). 0 = the r16 half-tick bias.
        c.Register("cl_interp_cushion", "1");
        // (parity audit 2026-07-11) Correction-law A/B: 1 = Base's exact cl_nettimesyncboundmode 5 stepped law
        // (snap >0.5s / halve >0.1s / creep -2ms/+1ms per SNAPSHOT, free-run between snapshots — cl_parse.c:3354),
        // 0 (default) = the r16 continuous rate slew (±5% playback-rate band). Both respect cl_interp_cushion.
        c.Register("cl_netclock_dp5", "0");
        // (WS1, 2026-07-11) sv_threaded — the listen-host threading decision, READ FROM THIS SHARED STORE at
        // StartListenServer (prefix = authority, not reader: it decides the SERVER's drive). DEFAULT ON: the
        // sim worker owns tick+encode with per-tick gate holds; the render thread never blocks on the common
        // path. 0 = single-threaded drive + the unified cvar store. Headless hosts ignore it (always inline).
        c.Register("sv_threaded", "1");
        // Post-hitch stall-aware reconcile (default ON). After a frame HITCH (GC / heavy streaming stalls the shared
        // listen-server thread), the server is transiently behind; this HOLDS a moderate reconcile correction for a
        // few snapshots instead of snapping the camera back, then resumes. Defensive (NOT the cause of any observed
        // bug — the spawn-stutter was the ENet throttle), so it's toggleable: `set cl_movement_hitch_hold 0` reverts
        // to immediate snapping. Rationale + the masking risk it carries: docs/TROUBLESHOOTING.md.
        c.Register("cl_movement_hitch_hold", "1");
        // (r16) DP parity switches: cl_movement 0 = NO client-side movement prediction — the view rides the
        // server-authoritative owner state (velocity-extrapolated over the sub-snapshot remainder); commands
        // still go to the server. The settings-Misc dialog already Dependent-binds on cl_movement (QC parity)
        // — this makes the cvar real. cl_nolerp 1 = remote entities render raw newest snapshots (no
        // two-snapshot interpolation). Both live-toggle in-session; both DP-archived.
        c.Register("cl_movement", "1", save);
        c.Register("cl_nolerp", "0", save);
        // cl_smoothdt: condition the client MOTION path's per-frame dt (rolling-median predicted,
        // hitch-passthrough, drift-corrected to wall time) instead of the measured delta. DEFAULT 0 since
        // 2026-07-26: it shipped ON as the r16 "variance fix" on the strength of an A/B whose "raw" leg was
        // itself engine-mangled (MainTimerSync rewrote the delta — the real wobble, now fixed via
        // physics_jitter_fix 0). Re-A/B'd on the honest clock: no felt difference, so the filter's costs stand
        // unpaid — it is the last dt-side felt-band contributor (0.01% -> 0.46% RMS on a 311 s release
        // capture), it is AUTHORITATIVE (the conditioned dt ships in InputCommand.DeltaTime, so filter error
        // is real movement-speed error), the driftcap sheds real wall time (+0.078% slow), and Base has no dt
        // filter. 1 = the filter, kept as an A/B — see NetGame.ConditionDt for what a "1 feels better" result
        // would mean. Server tick timing is unaffected either way (always raw).
        c.Register("cl_smoothdt", "0");
        // (2026-07-26 wobble audit) cl_smoothdt_driftcap: bound cl_smoothdt's drift-repayment ledger so a
        // large excursion can't ride the ±4% clamp for hundreds of ms (a sustained, FELT speed error — the
        // measured worst case was 1.5s), and widen the hitch gate so a 144↔250fps cadence transition passes
        // raw instead of loading the ledger. Sheds wall-time debt past the cap (DP's own trade under
        // overload). 0 = legacy r16 unbounded ledger (A/B).
        c.Register("cl_smoothdt_driftcap", "1");
        // (2026-07-26 wobble ROOT CAUSE) cl_engine_jitterfix: Godot's physics_jitter_fix, exposed live. It is
        // NOT a physics knob for us — Godot's physics has no consumers here; it is the gate on whether
        // MainTimerSync rewrites the frame delta before _Process sees it. Default 0 = report the measured
        // delta (DP cl.realframetime). 0.5 = Godot stock = the rewriting behaviour, for A/B. Full mechanism +
        // the measured displayed-speed error it produces: ApplyEngineTiming.
        c.Register("cl_engine_jitterfix", "0");
        // (r16) cl_frame_governor: adaptive frame pacing — every second, cap the engine at ~0.98/p75 of the
        // recent frame times so delivery is metronomic while the rate still adapts to load (the property both
        // smooth-feeling controls — vsync ON and a hard-engaged cap — share). 0 = off. An explicit cl_maxfps
        // remains the upper bound; floor 60.
        c.Register("cl_frame_governor", "0");
        // Run the player's own weapons ahead of the server: firing, ammo, refire, reloading and switching answer at
        // once, and the server's word replaces the guess when the two differ. The server can turn it off or on for
        // everyone (sv_predict_weapons).
        c.Register("cl_predict_weapons", "1");
        // Of a hit with those weapons, show the hit sound, the crosshair's flash, the blood and the damage number
        // at once (sv_predict_hits), and also announce the kill (sv_predict_kills). The server alone decides
        // whether anyone was hurt: a wrong guess is taken back quietly.
        c.Register("cl_predict_hits", "1");
        // Flying projectiles can miss a moving target even when the local impact looks direct.
        c.Register("cl_predict_projectile_hits", "0", CvarFlags.None,
            "predict hit feedback for close projectile impacts when cl_predict_hits is on (0 waits for server confirmation)");
        c.Register("cl_predict_kills", "0");
        c.Register("cl_country", "", save, "the country to show beside your name, as its two-letter code (\"de\") or gb-eng, gb-nir, gb-sct, gb-wls; empty for none. The game never works it out by itself");
        c.Register("cl_allow_country", "1", save, "let servers show other players your country (cl_country); 0 = your game does not send it");
        // Fly the projectiles of those weapons from the click on: 1 = and let them ease back to the server's time,
        // 2 = keep them ahead for the whole flight, 0 = show the server's only. And let the player's own explosions
        // push them at once, for blaster and rocket jumps.
        c.Register("cl_predict_projectiles", "1");
        c.Register("cl_projectile_blend_ms", "100", save,
            "milliseconds to blend small server corrections to your predicted projectile position and direction (0 = instant, maximum 200)");
        c.Register("cl_predict_push", "1");
        c.Register("cl_weaponfx_attach", "1");           // flashes, smoke, beams and trails follow the drawn gun
        c.Register("cl_weaponfx_inherit_velocity", "1"); // share of the shooter's speed that smoke and shells keep
        c.Register("cl_weaponfx_trail_attach", "0.1");   // seconds a projectile's trail stays joined to the muzzle
        // Release +attack/+attack2 (until a physical re-press) when the server FORCE-switches a weapon that ran
        // DRY while the trigger is still down, so the switched-to weapon doesn't surprise-fire the moment it
        // raises. Port addition, default ON: Base's cl_unpress_attack_on_weapon_switch covers EVERY switch and
        // ships 0 (holding fire through an out-of-ammo switch opens fire with the new gun); this narrower gate
        // keeps manual-switch hold-fire and non-dry forced cycles (NIX) Base-faithful. 0 = raw Base behavior.
        c.Register("cl_unpress_attack_on_empty_switch", "1");
        // Client-side projectile prediction (CSQC Projectile_Draw): snap+extrapolate vs the old ease. Default
        // ON; `set cl_projectile_prediction 0` reverts for A/B feel-testing (ClientWorld polls it live).
        c.Register("cl_projectile_prediction", "1");
        // Master view-smoothing mode (default 1 = FAITHFUL): render the eye via the Base CSQCPlayer_ApplySmoothing
        // algorithm (stairsmoothz glide + viewheightavg eye-height blend, error compensation forced OFF so
        // corrections SNAP) so the camera matches stock Xonotic exactly and the only intentional divergence is the
        // stepheight processing. 0 = the port path (adaptive stair catch-up + error-comp/knockback glide). Read
        // live by NetGame.UpdateCamera; the Settings→Misc dialog can bind it.
        c.Register("cl_movement_smoothing_faithful", "1");
        // Prediction-error view smoothing strength (stock DP/Xonotic cvar; the Settings→Misc checkbox binds it).
        // Base default is 0 (snap to truth) — a correction the smoother would smear into a drifting camera lag
        // instead lands as a clean snap. Only consulted on the PORT path (faithful mode forces it 0). >0 re-enables
        // the port's decaying error glide. Read live by NetGame via ConfigureErrorSmoothing.
        c.Register("cl_movement_errorcompensation", "0", save);
        // Eye-height smoothing time, seconds (stock Xonotic cl_smoothviewheight, default 0.05): how fast the eye
        // blends to the new view offset on crouch/stand (faithful viewheightavg). 0 = snap. Read live by NetGame.
        c.Register("cl_smoothviewheight", "0.05", save);
        // Knockback view-smoothing window, seconds (PORT EXTENSION, read live by NetGame via ConfigureErrorSmoothing):
        // how long an explosion/blaster shove glides the view instead of popping it. Stock Xonotic discards the spike
        // (it predates predicted jumppads/teleporters); this port smooths it. 0 = pop like stock. See Reconciler.
        c.Register("cl_movement_errorcompensation_force_time", "0.12");
        // Precache ALL weapon view-models at map load (default ON) vs only this match's expected loadout.
        // Warming all (~24) costs a little extra load time, hidden by the loading screen, but removes the
        // 30–300 ms stall the first time the player switches to / picks up / sees an unanticipated weapon
        // (planning/PERFORMANCE_REPORT.md A3). `set cl_precache_all_weapons 0` restores the smart expected-only warm
        // for memory-constrained machines (NetGame.PrecacheWeaponModelsAsync reads it).
        c.Register("cl_precache_all_weapons", "1");
        // Persist the shared asset caches (parsed models, decoded sounds, compiled materials/textures, parsed
        // shaders) across map changes AND server switches (default ON). When ON, every match reuses MenuState's
        // process-lifetime AssetLoader, so the second map load finds the stock assets already hot instead of
        // rebuilding them — the whole per-map model/sound/material warm collapses to cache hits. The cost is
        // that the warmed set stays resident between matches (plus each visited map's external lightmaps
        // accumulate). `set cl_persist_asset_cache 0` restores per-match loaders for memory-constrained machines
        // (NetGame._Ready reads it once when choosing its AssetLoader).
        c.Register("cl_persist_asset_cache", "1");
        // Warm the map-independent eager asset set (weapons, stock player models, combat sounds) into the shared
        // cache at GAME LOAD — in the background while the player sits at the menu — instead of at the first map
        // load (default ON). With cl_persist_asset_cache, this makes the first match's precache a cache hit so the
        // map loads fast. The warm runs off the main thread wherever Godot allows it — model parse and texture
        // decode go to the streamer's worker lane, and only the GPU upload lands on the main thread, one texture
        // at a time under an enforced per-frame budget (Shell.StartMenuAssetWarm → MenuAssetWarmer). It is
        // best-effort: whatever is still cold when a match starts is simply picked up by that match's own
        // precache. No effect when persistence is off (a per-match loader wouldn't see the warmed cache).
        // `set cl_warm_at_boot 0` disables it entirely.
        c.Register("cl_warm_at_boot", "1");
        // GPU texture compression for images this port decodes itself (TGA/PNG/JPG, and any DDS we had to
        // block-decode). 0 = None (default, current behaviour), 1 = "Fast" (S3TC: DXT1 for opaque, DXT5 with
        // alpha — ~8×/~4× less VRAM), 2 = "Good" (BPTC/BC7 — same size as DXT5, better quality, much slower to
        // compress). The Effects settings dialog has had this exact slider bound to this cvar name since it was
        // ported, but NOTHING READ IT — the menu moved a value that reached no code. It is read by
        // AssetSystem.MaybeCompress, mirrored into AssetSystem.TextureCompression by ApplyTextureCompression
        // below (the texture path runs on worker threads, where reading the cvar store concurrently with a
        // console write is not safe). Default stays 0: compression is lossy on top of already-lossy source art
        // and costs real CPU per texture, so it is a trade the player opts into rather than a silent default.
        // DDS files that ship already-compressed are passed through untouched either way.
        c.Register("gl_texturecompression", "0", save);
        // The eleven per-category gates DP registers alongside the master (gl_textures.c:38-48). The master
        // still wins outright — its own description says "a value of 0 disables compression (even if the
        // individual cvars are 1)" — so with the master at its default 0 these change nothing today; they
        // decide WHICH textures participate once it is turned on. Notably gl_texturecompression_normal
        // defaults 0, upstream's own judgement that block-compressing normal maps is not worth it.
        RegisterTextureCompressionCategories(c);
        // Show the development-release disclaimer over the main menu on a plain launch (default ON). PORT-ONLY:
        // Base ships releases and has no such notice. CvarFlags.Save because it's a genuine user preference —
        // the dialog's "Don't show this again" checkbox writes 0 and OK persists it — not a debug knob. Read
        // once by Shell on the plain-menu boot path; a --map/--host/--connect/--menu-screen boot never shows it.
        c.Register("cl_startup_disclaimer", "1", save);
        Vortex.Vx.RegisterDefaults(c);
        PlayerAccount.RegisterDefaults(c); // menu_account_server
        c.Register("cl_menu_stage_quality", "2", save,
            "the battle scene behind the menu: 0 still pictures (loads no map), 1 low, 2 medium, 3 high");
        c.Register("cl_menu_full_resolution", "0", save,
            "1 draws the battle scene behind the menu at the screen's full resolution at every quality; 0 lets low quality draw 77% of it and enlarge the picture");
        c.Register("menu_stage_keep_warm", "1", save,
            "keep the menu's battle scene in memory during a match, so that it is there at once afterwards (about 500 MB of video memory); 0 frees it and loads it again");
        // Paint weapon PICKUPS with their weapon's registry color (a two-tone base/icon duotone) and dropped
        // loot with the DROPPER's player colors (default ON). Port-only cosmetic: `set cl_weapon_item_colors 0`
        // restores the stock untinted item look. Read per frame by the ClientWorld item pass.
        c.Register("cl_weapon_item_colors", "1");
        // Off-screen / distant pose-cull for skeletal player models (3.3): when ON, PlayerModel.PushBones is
        // skipped for a REMOTE player whose model is off-screen, and distant on-screen players refresh the
        // Skeleton3D at half rate. The CPU locomotion clock keeps running every frame, so a model going
        // on-screen mid-stride shows a fresh (not stale) pose. Default OFF preserves the port's current
        // behaviour byte-for-byte; it's a perf opt-in (the local player's own model is NEVER skipped).
        // (§13 flip, 2026-06-12) Default ON: off-screen remote players skip the ~50-60 bone-pose interop
        // calls/frame and distant on-screen ones refresh at half rate; the local player is never culled and
        // the locomotion clock always runs (fresh pose on re-entry). `cl_pose_cull 0` restores full-rate.
        c.Register("cl_pose_cull", "1");
        c.Register("cl_player_locomotion_blend", "0.11", CvarFlags.None,
            "Seconds to blend player movement changes (0 to 0.3). Weapon actions keep their shorter transition.");
        c.Register("cl_player_procedural_motion", "1", CvarFlags.None,
            "Work out the steps and the body movement of players from how they move, with each boot planted on the ground under it. 0 plays the model's own walk, run and jump animations.");
        c.Register("cl_ragdoll", "1", CvarFlags.Save,
            "Dead players fall as jointed bodies that collide with the map (1), or play their death animation (0).");
        c.Register("cl_ragdoll_max", "8", CvarFlags.Save,
            "How many dead players may be falling at once. Whoever dies beyond that plays the death animation; bodies that lie still do not count.");
        c.Register("cl_gore", "1", CvarFlags.Save,
            "Players burst into their own limbs with guts and bones, and wounds spray blood away from the shot (1), or as in Xonotic (0). cl_gentle, cl_nogibs and cl_particles_blood apply to both.");
        c.Register("cl_player_weapon_scale", "0.75", CvarFlags.None,
            "Size of the weapons other players are seen holding (0.4 to 1.5). 1 is the size of the original models. Your own first-person weapon stays as it is.");
        // (perf 2026-11-19) The HUD's redraw cap - see HudManager.RedrawIntervalTicks.
        c.Register("hud_redraw_maxfps", "0", CvarFlags.None,
            "how often a HUD panel may be redrawn per second when the game renders faster than that: 0 follows the display's refresh rate, a negative value redraws every frame; the crosshair is never capped");
        // Quake units: beyond this an ON-SCREEN remote player refreshes at half rate (a per-model phase stagger
        // spreads the work). 0 disables the distance half-rate, keeping only the off-screen skip.
        c.Register("cl_pose_cull_distance", "1500");
        // (§13 flip, 2026-06-12) Default ON: animated MD3s morph in a vertex shader (2 uniforms/frame)
        // instead of re-uploading lerped vertex+normal buffers every frame (the 3.3 Tier-3 item). Eligible
        // models only (StandardMaterial3D surfaces — others keep the CPU path automatically); visual parity
        // verified on the stormkeep item set. `cl_gpu_morph 0` restores the CPU path.
        c.Register("cl_gpu_morph", "1");
        // Spawn-point idle glow + player-spawn flash (Xonotic QC autocvars; the Effects dialog binds the
        // first, makeMulti pokes the second). Stock defaults ON — SpawnPointParticles / the SPAWN effect
        // read these (absent → 0 would silently disable both).
        c.Register("cl_spawn_point_particles", "1", save);
        c.Register("cl_spawn_event_particles", "1", save);
        // Base xonotic-client.cfg:77: the idle glow is culled beyond this range (0 = no distance cull).
        // MUST be registered: SpawnPointParticles reads it live, and an absent cvar reads 0 = "no cull",
        // which would render the glow at EVERY spawn point map-wide (the Base default culls at 1200qu).
        c.Register("cl_spawn_point_dist_max", "1200", save);
        // Console/diagnostics verbosity (DP CF_CLIENT, NOT archived — a debug toggle shouldn't persist).
        c.Register("developer", "0");
        // Net input→movement pipeline diagnostic (default-off; NOT archived — a debug toggle shouldn't persist). `set
        // net_input_trace 1` logs the [nettrace] line every ~0.25s: client push/send → server recv/enq/batch → ENet
        // throttle/loss/rtt → predicted-vs-authoritative origin → reconcile error. The end-to-end view for diagnosing
        // movement/networking issues (it found the ENet packet-throttle spawn-stutter). See docs/NET-DEBUGGING.md.
        c.Register("net_input_trace", "0");
        // The same for the weapons the client runs ahead of the server: `set net_weapon_trace 1` logs [weapontrace].
        c.Register("net_weapon_trace", "0");
        // Play at a chosen ping on one machine (NetTransport.Client; NOT archived, so a test never sticks). It holds
        // back this client's packets in both directions, on a listen server too: net_sim_latency is the round trip
        // added in milliseconds, net_sim_jitter a random extra of up to that many milliseconds, net_sim_loss the
        // share of packets lost each way (0.02 = 2%). See docs/NET-DEBUGGING.md.
        c.Register("net_sim_latency", "0");
        c.Register("net_sim_jitter", "0");
        c.Register("net_sim_loss", "0");
        // Motion-timeline CSV diagnostic (default-off; NOT archived). Registered at boot so Developer Settings and
        // console search can inspect/toggle it before a match starts.
        c.Register("cl_motion_trace", "0", CvarFlags.None,
            "write a per-frame motion-timeline CSV for smoothness/wobble diagnostics");
        c.Register("shownetgraph", "0", save,
            "show a graph of packet sizes and network timing");
    }

    private static bool s_netLagAliasHooked;
    private static bool s_syncingNetLagAlias;

    /// <summary>Keep <c>net_fakelag</c> and its DarkPlaces alias <c>cl_netlocalping</c> mirrored both ways.</summary>
    private static void WireNetLagAliasSync(CvarService cvars)
    {
        if (s_netLagAliasHooked || cvars is null)
            return;
        s_netLagAliasHooked = true;
        cvars.Changed += name =>
        {
            if (s_syncingNetLagAlias)
                return;
            if (name.Equals(VortexArena.Net.NetLagCvars.FakeLag, System.StringComparison.OrdinalIgnoreCase))
            {
                s_syncingNetLagAlias = true;
                try { cvars.Set(VortexArena.Net.NetLagCvars.LocalPingAlias, cvars.GetString(VortexArena.Net.NetLagCvars.FakeLag)); }
                finally { s_syncingNetLagAlias = false; }
            }
            else if (name.Equals(VortexArena.Net.NetLagCvars.LocalPingAlias, System.StringComparison.OrdinalIgnoreCase))
            {
                s_syncingNetLagAlias = true;
                try { cvars.Set(VortexArena.Net.NetLagCvars.FakeLag, cvars.GetString(VortexArena.Net.NetLagCvars.LocalPingAlias)); }
                finally { s_syncingNetLagAlias = false; }
            }
        };
    }

    /// <summary>
    /// The stair-step view-smoothing cvars so the console/menu can see and drive them. <c>cl_stairsmoothspeed</c>
    /// (the Base default, 200) already ships in xonotic-client.cfg; the two <c>cl_stairsmooth_*</c> knobs are PORT
    /// EXTENSIONS that tame the stair "jitter" (NetGame reads all three live each frame via ClientNet.ConfigureStairSmoothing):
    /// <list type="bullet">
    ///   <item><c>cl_stairsmooth_snapspeed</c> (30): airborne <c>|velocity.z|</c> above which the camera snaps to the
    ///         real Z (a jump/fall) instead of smoothing — below it the smoother survives the one-tick onground
    ///         flicker a stair step produces. Kept low so a descent snaps fast: with <c>sv_step_upspeed_max</c>
    ///         capping a step launch, the eye briefly falls after the cap, and a high threshold smoothed-then-jolted
    ///         that fall on every step (the "jittery with the cap set" report).</item>
    ///   <item><c>cl_stairsmooth_catchuptime</c> (0.1): close a step-sized lag within this time so a fast climb stays
    ///         inside the one-step clamp and never yanks the camera. 0 = fixed-speed (old) behaviour.</item>
    /// </list>
    /// Both belong to the older smoothers, which are used with <c>cl_stairsmooth_predict 0</c>. With 1, the default,
    /// <see cref="VortexArena.Net.StairSmoother"/> looks for the next step and climbs at the angle of the stairs.
    /// <c>cl_stairsmoothspeed 0</c> turns either off.
    /// </summary>
    private static void RegisterStairSmoothDefaults(CvarService c)
    {
        c.Register("cl_stairsmooth_predict", "1", CvarFlags.None,
            "look for the next step and climb at the angle of the stairs; 0 = the older smoothing at cl_stairsmoothspeed");
        c.Register("cl_stairsmooth_time", "0.22", CvarFlags.None,
            "seconds the view takes to glide over a single step of 16 units");
        c.Register("cl_stairsmooth_players", "1", CvarFlags.None,
            "smooth the bodies of other players on stairs as well");
        c.Register("cl_stairsmoothspeed", "200");
        c.Register("cl_stairsmooth_snapspeed", "30");
        c.Register("cl_stairsmooth_catchuptime", "0.1");
    }

    /// <summary>
    /// The dynamic colour-tint cvars (<see cref="Game.WorldTint"/>), so the console/menu can see and drive them.
    /// <c>r_map_tint</c>/<c>r_scene_tint</c> are <c>"r g b"</c> colours (0..1) and the matching <c>_strength</c>
    /// cvars are 0..1, where 0 = off (the default — no tint until you opt in). NOT archived: a tint set for a quick
    /// test shouldn't silently survive a restart and override every map. Maps set their own baseline via worldspawn
    /// keys; a strength cvar &gt; 0 overrides it live (e.g. <c>set r_map_tint "1 0 0"; set r_map_tint_strength 0.6</c>).
    /// </summary>
    private static void RegisterTintDefaults(CvarService c)
    {
        c.Register("r_map_tint", "1 1 1");
        c.Register("r_map_tint_strength", "0");
        c.Register("r_scene_tint", "1 1 1");
        c.Register("r_scene_tint_strength", "0");
        // Lightgrid model lighting (playtest r14). r_model_light_gamma: 1 = DP-faithful gamma-space light
        // response on grid-lit models (display scales linearly with grid light — the "punch"), 0 = plain
        // linear multiply through the tonemap. Default 0: Bryan preferred the linear look in the r15
        // playtest A/B (both keep the full grid shading structure — this only picks the response curve).
        // r_model_light_scale multiplies the grid sample (1 = DP's absolute 1/128 scale). NOT archived,
        // same rationale as the tints: live-tuning knobs.
        // (Both values belong to the earlier look: with r_darkplaces_colour 1, the default below, every model
        // takes DarkPlaces' own light-grid arithmetic and this cvar is not consulted.)
        c.Register("r_model_light_gamma", "0");
        c.Register("r_fullbright", "0");
        c.Register("r_fakelight", "0");
        c.Register("r_fakelight_intensity", "0.75");
        // The colour arithmetic of the 3D picture (game/client/NativeColour.cs). 1 = DarkPlaces' (the default
        // since October 2026: stored texel times stored lightmap times two, blending on display values), 0 = the
        // earlier native look (linear-light combine), kept for one release. Read once at start.
        c.Register("r_darkplaces_colour", "1");
        c.Register("r_model_light_scale", "1");
        // (F1-B) r_model_lightgrid = DP mod_q3bsp_lightgrid_texture (default 1 there too): 1 samples the
        // map grid PER PIXEL from a 3-D texture, 0 falls back to the per-entity CPU sample. The A/B lever
        // for the per-pixel path, and the escape hatch if a driver dislikes the 3-D texture.
        // (C1) DP r_texture_dds_load / _save - the DDS cache. Default 1 here, unlike DP's 0: DP got its
        // compression free from the GL driver, this port has to encode, and the cache is what makes that
        // a one-time cost instead of ~100 s every launch.
        c.Register("r_texturecompression_cpubudget", "0.75");
        c.Register("r_texture_dds_load", "1");
        c.Register("r_texture_dds_save", "1");
        c.Register("r_texture_dds_debug", "0", CvarFlags.None,
            "Log every texture that reaches the block encoder, and whether a dds/ cache file for it already "
            + "exists - tells a cold cache apart from a cache that is not being read back.");
        // (C2) Where texture encoding runs and how wide the lane under it is. Port-only, both live-tunable so
        // an A/B is a console line rather than a rebuild. Defaults are set where they are measured, not here -
        // see AssetSystem.CompressOffThread and BackgroundAssetStreamer.SetWorkerCount for what each costs.
        c.Register("r_texturecompression_offthread", "1", CvarFlags.None,
            "Block-compress textures on the asset-streamer's worker lane (1) instead of on the frame thread "
            + "during load (0). Off-thread encoding is what r_streamer_workers widens.");
        c.Register("r_streamer_workers", "0", CvarFlags.None,
            "Asset-streamer worker threads. 0 = auto (a quarter of the machine, 2-4). Higher loads faster and "
            + "makes GC pauses and per-thread scratch memory scale with it.");
        c.Register("r_streamer_prepass", "0", CvarFlags.None,
            "Decode a map load's textures on the streamer workers ahead of the main-thread precache loops. "
            + "0 = off; N = on, holding at most N decoded images in RAM at once.");
        c.Register("r_model_lightgrid", "1");
        // ---- Real-time lights and shadows (N6 budget, F3-A dynamic shadows, F5 fake shadows) ----
        // DP names where DP has one, and DP/Xonotic defaults where Xonotic ships one. The two that decide
        // the frame cost default OFF, matching every Xonotic preset below ultimate: an omni shadow is SIX
        // shadow-map renders of every caster in range, so it is opt-in, budgeted, and never a free-for-all.
        c.Register("r_shadow_realtime_dlight", "1");          // master gate (Xonotic: 1 at med and above)
        c.Register("r_shadow_realtime_dlight_shadows", "0");  // Xonotic: 1 only at ultra/ultimate
        c.Register("r_shadow_dlight_shadow_budget", "4");     // port-only: how many may cast at once
        c.Register("r_shadow_dlight_max", "0");               // port-only: cap on visible dlights (0 = off)
        // World geometry casting into those shadows. Separate from the above because it is the OTHER half of
        // the cost (every world cell becomes a shadow caster) and because it was explicitly retired on
        // 2026-08-02 as unconsumed; it comes back only when something actually casts.
        c.Register("r_shadow_world_casts", "0");
        // (F5) r_fakeshadows = DP r_shadows: cheap projected blob shadows under models, with no shadow map.
        // Named for what it is rather than DP r_shadows, which reads like the master shadow switch and is not.
        // 0 = off (DP default too), 1 = throw along the model light direction, 2 = straight down.
        c.Register("r_fakeshadows", "0");
        c.Register("r_fakeshadows_darken", "0.5");            // DP r_shadows_darken
        c.Register("r_fakeshadows_throwdistance", "500");     // DP r_shadows_throwdistance
        c.Register("r_fakeshadows_size", "1");                // port-only: blob radius scale
        // ---- (N3) Volumetric fog + light shafts. Port-only; DP has no volumetric anything. OFF by
        // default and absent from the low/med/normal presets: it is a per-frame froxel volume pass, and
        // fog that hides players is a gameplay change, not a graphics one.
        c.Register("r_drawfog", "1", CvarFlags.Save, "Show map depth fog");
        c.Register(VortexArena.Common.Menu.MapClientVisualSettings.ServerSuggestionsCvar, "0", CvarFlags.Save,
            "Use native server suggestions for map bloom, sky and depth fog");
        c.Register("r_volumetricfog", "0");
        c.Register("r_volumetricfog_density", "0.015");
        c.Register("r_volumetricfog_shafts", "1");
        // ---- (N9) Real-time global illumination (SDFGI). Port-only; DP has a bounce grid but no Xonotic
        // preset ever enables it. Needs no bake, which is what makes it usable on a map pool nobody is
        // going to re-bake. Far above the frame budget outside an ultra preset.
        c.Register("r_gi", "0");
        c.Register("r_gi_cascades", "4");
        c.Register("r_gi_energy", "1");
        c.Register("r_gi_bounces", "1");
        // ---- (F2) Coronas. r_coronas 1 is set in EVERY Xonotic effects preset including low and omg, so
        // this is default-look parity, not a high-end extra. Only lights that AUTHOR a corona flare, which
        // in practice means .rtlights world lights; effect lights get none, and that is DP data rather than
        // a simplification (effectinfo.txt authors no coronas). The occlusion cvar keeps the DP name even
        // though the mechanism differs - a trace, because Godot exposes no per-object occlusion query.
        c.Register("r_coronas", "1");
        c.Register("r_coronas_occlusionquery", "1");
        // r_warpzone: warpzone portal views, split out of r_water. They are separate features and were only
        // ever conflated because DP names its portal pass r_water: turning off "Reflections" must not take
        // warpzones with it, which is what a shared cvar did. ON by default - a warpzone is level geometry a
        // player has to see THROUGH to navigate, not an ornament. (r_water itself gates the reflective and
        // refractive water of dp_water shaders: game/client/WaterRenderer.cs.)
        c.Register("r_warpzone", "1");
        // r_debug_frustum_probe: a diagnostic for Godot's "Condition \"!res\" is true" error from
        // RenderingLightCuller::prepare_camera, which names no camera. While on, game/client/FrustumProbe.cs
        // runs the same corner test against every current camera each frame and logs the ones that fail. Not
        // saved, so it cannot be left on by accident.
        c.Register("r_debug_frustum_probe", "0", CvarFlags.None,
            "1 = log every camera whose view frustum Godot's light culler cannot use (the prepare_camera \"!res\" error), with its projection and viewport; 0 = off");
        // vid_restart_resetrenderer: does vid_restart also reset the renderer (reload the map)? DP recreates
        // the GL context on vid_restart, which re-uploads every texture, so gl_picmip and
        // gl_texturecompression really are applied by it there. Default 1 keeps that expectation; 0 leaves
        // vid_restart touching only the window, with r_restart as the explicit way to ask for the reload.
        c.Register("vid_restart_resetrenderer", "1");
        // ---- (F4/F7) Realtime WORLD lighting from a map .rtlights file, and its cubemap light filters.
        // OFF by default, which is where Xonotic leaves it below the ultra preset - and only six stock maps
        // ship a .rtlights file at all, so this is fidelity for the maps that authored it rather than a
        // prerequisite for looking like Xonotic.
        c.Register("r_shadow_realtime_world", "0");
        // How bright the baked lightmaps stay while the mode is on. DP default 0 = the authored lights fully
        // replace them; DP own help suggests 0.5 for a tenebrae-like look.
        c.Register("r_shadow_realtime_world_lightmaps", "0");
        // Fall back to the map own light entities when no .rtlights exists (DP default 1).
        c.Register("r_shadow_realtime_world_importlightentitiesfrommap", "1");
        c.Register("r_editlights_quakelightsizescale", "1");
        // ---- (N2) Do dynamic lights reach GRID-LIT models? Port-only, and a real gap in DP: a light-grid
        // entity in DarkPlaces never samples dlights, so an explosion lights the walls and leaves the player
        // standing in it exactly as dim as before. ON by default because the alternative reads as a bug.
        c.Register("r_model_dlight", "1");
        c.Register("r_model_dlight_scale", "1");
        // ---- (N8) Gameplay rim light. Vortex-original. OFF by default: a rim makes a player easier to see
        // in the dark and around cover edges, which is a BALANCE decision, not a look one - so it ships off,
        // every driver toggles independently, and a server that wants it uniform can force these.
        c.Register("cl_rimlight", "0");
        c.Register("cl_rimlight_strength", "0.6");
        c.Register("cl_rimlight_teams", "1");
        c.Register("cl_rimlight_powerup", "1");
        c.Register("cl_rimlight_power", "2.5");
    }

    /// <summary>
    /// Apply <c>vid_vsync</c> onto the window and describe the resulting behavior in the console. DP applies
    /// vsync INSTANTLY on set — no vid_restart needed — so this is both the vid_restart slice and the live
    /// Changed-hook target (see <see cref="InstallLiveVideoCvars"/>; the 2026-07-11 "vid_restart didn't apply
    /// vsync mid-game" report: the apply worked but Mailbox is uncapped by design, so nothing VISIBLY changed —
    /// the mode's meaning is now spelled out).
    /// Vsync modes (vid_vsync, extended beyond DP's 0/1 — planning/PERFORMANCE_REPORT.md B1):
    ///   0 = off      — no sync; lowest latency, tears.
    ///   1 = on       — classic double-buffered vsync; fps LOCKS to refresh (a missed vblank halves it).
    ///   2 = mailbox  — triple-buffered: renders UNCAPPED, presents the newest frame at vblank. No tearing,
    ///                  no beat-doubling, and deliberately NO fps cap. Recommended for high-refresh displays.
    ///   3 = adaptive — vsync when fast enough, tears instead of stuttering when late.
    /// Drivers that don't support a mode fall back gracefully.
    /// </summary>
    public static void ApplyVsync(CvarService c)
    {
        int mode = (int)c.GetFloat("vid_vsync");
        DisplayServer.VSyncMode vsync = mode switch
        {
            <= 0 => DisplayServer.VSyncMode.Disabled,
            1 => DisplayServer.VSyncMode.Enabled,
            2 => DisplayServer.VSyncMode.Mailbox,
            _ => DisplayServer.VSyncMode.Adaptive,
        };
        DisplayServer.WindowSetVsyncMode(vsync);
        string meaning = vsync switch
        {
            DisplayServer.VSyncMode.Enabled => "classic vsync — fps locks to the refresh rate",
            DisplayServer.VSyncMode.Mailbox => "mailbox — no tearing, fps stays UNCAPPED by design",
            DisplayServer.VSyncMode.Adaptive => "adaptive — syncs when fast enough, tears when late",
            _ => "off — uncapped, may tear",
        };
        // Log the REQUESTED vs ACTUAL vsync mode — drivers can silently reject a mode (esp. Mailbox in windowed
        // mode), and the FrameProfiler env banner reads the mode BEFORE this runs, so this is the authoritative line.
        VortexArena.Common.Diagnostics.Log.Info(
            $"[video] vid_vsync {mode} → requested {vsync}, actual {DisplayServer.WindowGetVsyncMode()} ({meaning})");
    }

    private static bool s_idle;

    /// <summary>The game's window lost or got back the player's attention: <c>cl_maxidlefps</c> applies meanwhile.</summary>
    public static void SetIdle(CvarService c, bool idle)
    {
        if (s_idle == idle) return;
        s_idle = idle;
        ApplyMaxFps(c);
    }

    private static bool s_menuScene;

    /// <summary>The live scene behind the menu came up or went away: <c>cl_menu_maxfps</c> applies meanwhile.</summary>
    public static void SetMenuScene(CvarService c, bool shown)
    {
        if (s_menuScene == shown) return;
        s_menuScene = shown;
        ApplyMaxFps(c);
    }

    /// <summary>Apply <c>cl_maxfps</c> onto <see cref="Godot.Engine.MaxFps"/> (DP applies this live too).</summary>
    public static void ApplyMaxFps(CvarService c)
    {
        // Framerate cap (DP cl_maxfps): 0 = unlimited. Guidance (B1): with vsync off, a cap slightly UNDER the
        // worst-case sustainable rate is smoother than uncapped, and it bounds the per-frame Godot-interop alloc
        // rate (godot#105750). With vid_vsync 2 (mailbox) leave it at 0 (uncapped).
        int maxFps = (int)c.GetFloat("cl_maxfps");
        // "Auto" = the player has NOT chosen a cap, so cl_maxfps is still sitting at the value the shipped cfg
        // tree left there. That is not an fps target anyone picked, and uncapped lets the CPU outrun the
        // swapchain on a fast GPU -> present-jitter hitches, so it gets the engaging ceiling max(144, refresh).
        // Every explicit choice is honored as-is — including the menu's "Unlimited" (0 -> truly uncapped).
        //
        // (2026-08-03) This used to test `maxfps == 256` — the shipped default's VALUE — as the stand-in for
        // "nobody picked it". That silently overrode any player who picked 256, which is precisely the number
        // the settings slider and the stock config both put in front of them: `cl_maxfps 256` reported a cap of
        // 144 and no amount of setting it again could move it. WasSetByUser answers the actual question (was
        // this written after the shipped baseline was locked), so choosing the default value now means what it
        // says. Note the refresh rate itself is unreliable on this platform (Godot under-reports borderless
        // panels as 60Hz — same root cause as the delta_smooth note in project.godot), which is another reason
        // not to let the heuristic touch a value the player actually typed.
        bool chosen = c.WasSetByUser("cl_maxfps");
        int appliedFps = chosen
            ? maxFps
            : System.Math.Max(144, (int)DisplayServer.ScreenGetRefreshRate());
        // host.c: a lower cap while another window has the player's attention.
        int idle = (int)c.GetFloat("cl_maxidlefps");
        if (s_idle && idle > 0) appliedFps = appliedFps > 0 ? System.Math.Min(appliedFps, idle) : idle;
        // Behind the menu "unlimited" only burns power: the scene has every effect on and nobody is
        // aiming, so without a limit it keeps the graphics card at full load for as long as the menu is open.
        int menu = (int)c.GetFloat("cl_menu_maxfps");
        bool menuLimits = s_menuScene && menu > 0 && (appliedFps <= 0 || menu < appliedFps);
        if (menuLimits) appliedFps = menu;
        Godot.Engine.MaxFps = appliedFps;
        VortexArena.Common.Diagnostics.Log.Info(
            $"[video] cl_maxfps {maxFps} -> Engine.MaxFps {appliedFps} "
            + $"({(chosen ? "your setting" : $"auto: nothing set a cap, using max(144, refresh)")}; "
            + (menuLimits ? "limited by cl_menu_maxfps while the menu's scene is up; " : "")
            + $"refresh {DisplayServer.ScreenGetRefreshRate():0}Hz)");
    }

    /// <summary>
    /// Apply <c>cl_engine_jitterfix</c> onto <see cref="Godot.Engine.PhysicsJitterFix"/> — the knob that decides
    /// whether Godot reports the frame delta it MEASURED or a rewritten one.
    ///
    /// <para><b>Why this is a cvar at all</b> (2026-07-26 wobble root cause, planning/
    /// wobble-independent-audit-2026-07-26.md §3f). <c>MainTimerSync::advance_checked</c> runs three clamps over
    /// the wall-clock delta before it reaches <c>_Process</c>. Clamp 1 forces it into
    /// <c>[min_avg_physics_steps, max_avg_physics_steps] × physics_step</c>; clamp 2 then bounds it to
    /// <c>±physics_jitter_fix × physics_step</c> around the measured value and carries the difference in a
    /// <c>time_deficit</c> ledger repaid on later frames. None of this is gated by <c>run/delta_smooth</c> (that
    /// setting only disables <c>DeltaSmoother</c>, which additionally requires VSYNC_ENABLED and so was never
    /// running at our <c>vid_vsync 0</c> default).</para>
    ///
    /// <para>With this project's <c>physics_ticks_per_second = 10</c> the clamp band at ~144 fps is
    /// <c>[0, 100/12 ms] = [0, 8.333 ms]</c>: the ceiling sits ~1.4 ms above the median frame time and the floor
    /// collapses to zero, so it is a one-sided RECTIFIER — long frames are truncated, short frames are never
    /// extended. Measured in production traces: 23–40% of all frames report a time on the <c>100/N</c> ms grid,
    /// the deficit ledger rides its ±50 ms rails, and over 300 ms windows the time the game embodies differs from
    /// the time that elapsed by −20%/+28% (p1/p99), 23–38% of run time inside a >5% episode, worst episodes
    /// 460–550 ms. Motion integrates the reported delta while the display runs on wall time, so that IS a
    /// displayed-speed error — the felt wobble, generated below every port-side dt filter (which is why
    /// <c>cl_smoothdt</c>/<c>cl_smoothdt_driftcap</c> could not touch it: their input is already rewritten).</para>
    ///
    /// <para>0 (our default) makes clamp 2 degenerate to <c>clamp(measured, measured)</c>, which restores the exact
    /// measured delta and erases clamp 1's effect — DP-faithful <c>cl.realframetime</c> behaviour, and free for us
    /// because Godot's own physics has zero consumers here (see the project.godot rationale). 0.5 = Godot's stock
    /// value = the legacy behaviour, for A/B. Live-settable, so the A/B is a console toggle mid-match rather than
    /// a re-export: <c>cl_engine_jitterfix 0.5</c> / <c>cl_engine_jitterfix 0</c>. Score both legs with
    /// <c>tools/wobble-detect.py</c>.</para>
    /// </summary>
    public static void ApplyEngineTiming(CvarService c)
    {
        double jf = c.GetFloat("cl_engine_jitterfix");
        if (jf < 0d) jf = 0d;
        Godot.Engine.PhysicsJitterFix = jf;
        VortexArena.Common.Diagnostics.Log.Info(
            $"[video] cl_engine_jitterfix {jf:0.###} -> Engine.PhysicsJitterFix {Godot.Engine.PhysicsJitterFix:0.###} "
            + $"(physics {Godot.Engine.PhysicsTicksPerSecond} Hz, max steps/frame "
            + $"{Godot.Engine.MaxPhysicsStepsPerFrame}; 0 = report the measured delta)");
    }

    /// <summary>
    /// DP parity: <c>vid_vsync</c> and <c>cl_maxfps</c> take effect IMMEDIATELY when set (console `vid_vsync 1`,
    /// a cfg exec, a menu widget) — no <c>vid_restart</c> required. Resolution/fullscreen/borderless still go
    /// through vid_restart (they resize/recreate the window). Wire ONCE after boot-config load (Shell), so the
    /// bulk cfg exec doesn't re-apply per line.
    /// </summary>
    public static void InstallLiveVideoCvars(CvarService c)
    {
        c.Changed += name =>
        {
            if (string.Equals(name, "vid_vsync", StringComparison.Ordinal)) ApplyVsync(c);
            else if (name is "cl_maxfps" or "cl_maxidlefps" or "cl_menu_maxfps") ApplyMaxFps(c);
            // The wobble A/B has to be togglable mid-match to be feel-testable at all (see ApplyEngineTiming).
            else if (string.Equals(name, "cl_engine_jitterfix", StringComparison.Ordinal)) ApplyEngineTiming(c);
        };
    }

    /// <summary>
    /// The video cvars that only take effect on an explicit apply, because applying them resizes or
    /// recreates the window. Everything else video-ish is LIVE and deliberately absent from this list:
    /// <c>vid_vsync</c>, <c>cl_maxfps</c> and <c>cl_engine_jitterfix</c> are re-applied the moment they
    /// change (see <see cref="InstallLiveVideoCvars"/>), so listing them here would light the Apply button
    /// up for a change that has already happened.
    /// </summary>
    public static readonly string[] VideoApplyCvars =
        { "vid_width", "vid_height", "vid_fullscreen", "vid_borderless", "sys_priority_boost" };

    /// <summary>
    /// The render cvars consumed while the MAP is built, so only a map reload re-applies them: gl_picmip and
    /// gl_texturecompression as each texture is decoded, r_subdivisions_tolerance when the bezier patches are
    /// tessellated, r_shadow_world_casts when the world cells are created. Recorded by the map build (see
    /// NetGame) so the Effects tab's Apply button knows when one has drifted.
    /// </summary>
    public static readonly string[] MapBuildApplyCvars =
        { "gl_picmip", "gl_texturecompression", "r_subdivisions_tolerance", "r_shadow_world_casts" };

    /// <summary>
    /// The audio cvars that only take effect on the Audio tab's "Apply immediately": the attenuation method, which
    /// Xonotic applies through the <c>snd_attenuation_method_N</c> alias the button runs. The volumes are live (see
    /// <see cref="InstallLiveAudioCvars"/>); <c>snd_speed</c> and <c>snd_channels</c>, which Xonotic also links to
    /// the button, are not listed because nothing here reads them (the output format is the audio server's).
    /// </summary>
    public static readonly string[] AudioApplyCvars = { "menu_snd_attenuation_method" };

    /// <summary>
    /// Resolution + fullscreen + borderless + vsync from the <c>vid_*</c> cvars onto the window (QC vid_restart).
    /// </summary>
    public static void ApplyVideo()
    {
        CvarService c = MenuState.Cvars;
        RegisterEngineVideoDefaults(c);
        RegisterEngineTextDefaults(c);

        // vid_fullscreen is extended to a mode index (like vid_vsync): 0 windowed / 1 fullscreen (Godot's
        // composited borderless — the desktop compositor stays in the present path) / 2 EXCLUSIVE fullscreen.
        // (§12.7) Exclusive takes the compositor OUT of the present path on Windows, which removes the
        // biggest OS-stall class the forensics tag [external?] (rest-dominated ~100 ms frames with quiet
        // game-side numbers — DWM hiccups). Trade-offs are the classic ones: slower alt-tab, overlays may
        // flicker. 0/1 keep their stock DP meaning, so existing configs are unaffected.
        int fsMode = (int)c.GetFloat("vid_fullscreen");
        bool fullscreen = fsMode != 0;
        bool borderless = c.GetFloat("vid_borderless") != 0f;
        int w = (int)c.GetFloat("vid_width");
        int h = (int)c.GetFloat("vid_height");

        DisplayServer.WindowMode mode = fsMode switch
        {
            <= 0 => DisplayServer.WindowMode.Windowed,
            1 => DisplayServer.WindowMode.Fullscreen,
            _ => DisplayServer.WindowMode.ExclusiveFullscreen,
        };
        DisplayServer.WindowSetMode(mode);

        if (!fullscreen && w > 0 && h > 0)
            DisplayServer.WindowSetSize(new Vector2I(w, h));

        // Borderless only matters in windowed mode.
        if (!fullscreen)
            DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.Borderless, borderless);

        ApplyVsync(c);

        // Framerate cap (DP cl_maxfps): 0 = unlimited. Previously read by the menu but never enforced, so the
        // game ran uncapped — variable frame times beat against the fixed 72 Hz input/prediction tick and showed
        // as micro-stutter. Honouring the cap lets the player pin a steady framerate (a multiple of 72 is ideal).
        // Guidance (B1): with vsync off, a cap slightly UNDER the worst-case sustainable rate is smoother than
        // uncapped, and it bounds the per-frame Godot-interop alloc rate (godot#105750) that an uncapped 300–600
        // fps would multiply into a Gen0 GC treadmill. With vid_vsync 2 (mailbox) leave it at 0 (uncapped).
        // (hitch-fix 2026-06-14) On a fast GPU the DP default (256) lets the CPU outrun the swapchain under mailbox
        // vsync -> constant present-jitter hitches. Controlled interleaved A/B (RTX 3080, catharsis + 6 bots):
        // capping the applied rate 256 -> 144 cut total hitches ~5x (277/164 -> 40/55) and raised 1%-low 60 -> 84.
        // A cap only helps when it ENGAGES (sits below the achievable fps), and 256 rarely does on a 3080. The
        // display refresh is the ideal ceiling, but Godot under-reports it in borderless mode (reads 60 on this
        // box), so for the "auto" case (the DP-shipped 256) we apply max(144, detected-refresh). Every OTHER
        // explicit choice -- the menu's 128 / 512 / 1024 / 2048 or "Unlimited" (0) -- is the player's, honored as-is.
        ApplyMaxFps(c);

        // Engine frame-delta honesty (the 2026-07-26 wobble root cause) — applied here so it is live from the
        // first rendered frame, and re-applied on every vid_restart alongside vsync/maxfps.
        ApplyEngineTiming(c);

        // (§12.7) OS-stall resistance: lift the process to ABOVE_NORMAL so background work (AV scans, the
        // indexer, browsers) can't preempt the game's main/render threads mid-frame — the CPU-side half of
        // the [external?] rest-stall class (the compositor half is vid_fullscreen 2). Deliberately NOT High:
        // High can starve audio/driver threads and feels worse, not better. sys_priority_boost 0 opts out.
        // Idempotent per apply; silently ignored where the OS denies it.
        try
        {
            var proc = System.Diagnostics.Process.GetCurrentProcess();
            int boost = (int)c.GetFloat("sys_priority_boost");
            var want = boost != 0
                ? System.Diagnostics.ProcessPriorityClass.AboveNormal
                : System.Diagnostics.ProcessPriorityClass.Normal;
            if (proc.PriorityClass != want)
                proc.PriorityClass = want;
            // Always log the EFFECTIVE priority + the cvar that drove it. The old "only log on change" hid the
            // state in the common cases (already-AboveNormal, or sys_priority_boost 0 → Normal-and-unchanged),
            // so a config that pinned the boost off read as silence — indistinguishable from "boost on". This
            // line now makes "is the boost on?" answerable straight from the boot log.
            VortexArena.Common.Diagnostics.Log.Info(
                $"[video] process priority {proc.PriorityClass} (sys_priority_boost {boost})");
        }
        catch (Exception ex)
        {
            // Sandboxed / job-object-restricted environments can deny the change — run at stock priority,
            // but say so (an invisible no-op here would read as "the boost is on" when it isn't).
            VortexArena.Common.Diagnostics.Log.Info($"[video] process priority boost unavailable: {ex.Message}");
        }

        // Record what is now RUNNING, so the settings screen can grey its Apply button until one of these
        // drifts again (AppliedState / PendingApply). Done here rather than in the menu because this is the
        // only place that knows an apply actually happened - including a vid_restart typed at the console.
        AppliedState.Record(VideoApplyCvars);
    }

    /// <summary>
    /// The stock Darkplaces video-cvar defaults (vid_shared.c). Like the audio cvars these are ENGINE cvars —
    /// Darkplaces registers them in C, NOT in the .cfg tree Xonotic ships — so the port never picked up their
    /// defaults and they never entered the cvar store. The siblings (<c>vid_fullscreen</c>, <c>vid_width</c>,
    /// <c>vid_height</c>, …) only show up because xonotic-client.cfg happens to assign them as bare lines;
    /// <c>vid_vsync</c> and <c>vid_borderless</c> are assigned NOWHERE, so they were invisible to the console
    /// (cvarlist/apropos/Tab-completion all enumerate <see cref="CvarService.Names"/>) and <see cref="ApplyVideo"/>
    /// only ever read them with <see cref="ICvarService.GetFloat"/> (which returns 0 for an absent cvar without
    /// creating it — so vsync silently defaulted to OFF). Register them at boot (idempotent — keeps any value a
    /// cfg or config.cfg already set) so they're visible/bindable and reset correctly. Defaults + the archive
    /// flag (CF_ARCHIVE → Save) mirror vid_shared.c; "0" also preserves the current effective behaviour (vsync
    /// off, which matters for input latency).
    /// </summary>
    private static void RegisterEngineVideoDefaults(CvarService c)
    {
        const CvarFlags save = CvarFlags.Save;
        // vid_vsync is extended to a mode index (see ApplyVideo): 0 off / 1 on / 2 mailbox / 3 adaptive. The port
        // default is 0 (OFF — Bryan's 2026-07-06 call: −0.5 ms/frame AND better lows than the previous mailbox
        // default, uncapped decomposition in the perf-campaign doc); it's already set as a locked default in
        // MenuState.Boot, so this idempotent Register keeps that value and just carries the archive flag. A
        // player can still pick 1 / 2 (mailbox: no tearing, the pre-07-06 default) / 3 from console or menu.
        c.Register("vid_vsync", "0", save);
        c.Register("vid_borderless", "0", save);
        c.Register("r_viewscale", "1", save,
            "Live game 3D resolution per axis (0.5 to 1, native 1). HUD and editor stay native.");
        c.Register("r_upscaler", "1", save,
            "Below native: 0 bilinear, 1 FSR 1 spatial (default, keeps MSAA), 2 FSR 2.2 temporal (replaces MSAA; heavy at 4K). FSR requires Forward+, otherwise bilinear.");
        // (§12.7) AboveNormal process priority by default — see ApplyVideo's priority block. 0 = stock priority.
        c.Register("sys_priority_boost", "1", save);
        // Applied live by PictureSettings. DarkPlaces' own default is 1; 4 is what this game has always drawn with.
        c.Register("cl_maxidlefps", "32", save, "frame rate limit while another window is in front, 0 for none");
        c.Register("cl_menu_maxfps", "120", save, "frame rate limit while the menu's scene is up, 0 for none. cl_maxfps still applies");
        c.Register("vid_samples", "4", save,
            "anti-aliasing: how many samples each pixel of the world gets, 1 (off), 2, 4 or 8. Applies at once");
    }

    /// <summary>
    /// gl_draw.c's text-colour cvars, at Xonotic's values: DrawQ_String draws every string in
    /// <c>colour * r_textcontrast + r_textbrightness</c>, and xonotic-common.cfg sets them to 0.8 / 0.2 - a file
    /// the client boot does not run, so they were never there and the native text (and the name colorpicker,
    /// which simulates the same lift) came out darker than Xonotic's: the server list's ping greens most visibly.
    /// Idempotent, like the other engine defaults: a value from a cfg or config.cfg wins.
    /// </summary>
    private static void RegisterEngineTextDefaults(CvarService c)
    {
        c.Register("r_textcontrast", "0.8");    // xonotic-common.cfg (engine default 1)
        c.Register("r_textbrightness", "0.2");  // xonotic-common.cfg (engine default 0)
    }

    /// <summary>
    /// The <c>mastervolume</c> / <c>bgmvolume</c> / channel volumes (DP linear 0..1) onto the audio buses
    /// (QC snd_restart + the per-channel volume cvars). Creates per-channel buses (Weapon/Voice/Player/Ambient)
    /// on first call if they don't exist in the project layout.
    /// </summary>
    public static void ApplyAudio()
    {
        EnsureChannelBuses();

        CvarService c = MenuState.Cvars;
        RegisterEngineAudioDefaults(c);
        // All three go through ChannelVol's "unset → full" guard too: these are DP ENGINE cvars (registered in
        // C, not the .cfg tree), so without RegisterEngineAudioDefaults they'd read 0 → SetBusVolume would MUTE
        // the Master/Music/SFX buses (the "all volume defaults are 0" bug). The guard is belt-and-suspenders.
        // snd_darkplaces 1 (the default): every sound is a channel of DarkPlaces' mixer (game/audio/DpAudio.cs),
        // which applies mastervolume, volume, bgmvolume and the snd_channelNvolume cvars itself, per channel,
        // BEFORE its limiter - so the Master bus stays at unity. The few players still on engine nodes
        // (vehicle engines and alarms) keep their loudness by having mastervolume folded into their buses.
        VortexArena.Game.Audio.DpNative.Configure(c);
        ApplyVolumes(c);
    }

    /// <summary>
    /// The volume half of <see cref="ApplyAudio"/>: the volume cvars onto the mixer's settings and the buses. Run
    /// by <see cref="ApplyAudio"/> and, through <see cref="InstallLiveAudioCvars"/>, on every volume-cvar change.
    /// </summary>
    private static void ApplyVolumes(CvarService c)
    {
        // The mixer's own copy: a match refreshes it every frame (ClientWorld.DpFrame), but nothing does at the menu.
        VortexArena.Game.Audio.DpNative.ReadSettings();
        bool dpActive = VortexArena.Game.Audio.DpNative.Active;
        if (dpActive && !VortexArena.Game.Audio.DpAudio.Instance.GameIsUpdating)
            VortexArena.Game.Audio.DpAudio.Instance.Sound.RefreshVolumes();

        VortexArena.Engine.Audio.AudioBusVolumes.BusGains gains =
            VortexArena.Engine.Audio.AudioBusVolumes.Compute(c, dpActive);
        SetBusVolume(VortexArena.Engine.Audio.AudioBusVolumes.MasterBus, gains.Master);
        SetBusVolume(VortexArena.Engine.Audio.AudioBusVolumes.MusicBus, gains.Music);
        SetBusVolume(VortexArena.Engine.Audio.AudioBusVolumes.MenuBus, gains.Menu);
        SetBusVolume(VortexArena.Engine.Audio.AudioBusVolumes.SfxBus, gains.Sfx);
        SetBusVolume(VortexArena.Engine.Audio.AudioBusVolumes.WeaponBus, gains.Weapon);
        SetBusVolume(VortexArena.Engine.Audio.AudioBusVolumes.VoiceBus, gains.Voice);
        SetBusVolume(VortexArena.Engine.Audio.AudioBusVolumes.PlayerBus, gains.Player);
        SetBusVolume(VortexArena.Engine.Audio.AudioBusVolumes.AmbientBus, gains.Ambient);
    }

    /// <summary>
    /// The volume cvars, live: DarkPlaces reads <c>mastervolume</c>, <c>volume</c>, <c>bgmvolume</c> and every
    /// <c>snd_*volume</c> each frame (S_Update / SND_Spatialize), so a volume slider is heard while it is dragged
    /// and Xonotic's audio "Apply immediately" button is not linked to any of them. Here they were applied only by
    /// <see cref="ApplyAudio"/> (boot and <c>snd_restart</c>), so the sliders did nothing until Apply was pressed
    /// (playtest #60). Installed once at boot, beside <see cref="InstallLiveVideoCvars"/>.
    /// </summary>
    public static void InstallLiveAudioCvars(CvarService c)
    {
        c.Changed += name =>
        {
            if (IsVolumeCvar(name)) ApplyVolumes(c);
        };
    }

    /// <summary>True for a cvar that affects audio bus or mixer volume: mastervolume, volume, bgmvolume, r_weather_sound, snd_*volume.</summary>
    public static bool IsVolumeCvar(string name) =>
        VortexArena.Engine.Audio.AudioBusVolumes.IsVolumeCvar(name);

    /// <summary>
    /// The stock Darkplaces audio-cvar defaults (snd_main.c). These are ENGINE cvars — Darkplaces registers them
    /// in C, NOT in the .cfg tree Xonotic ships — so this port never picked up their defaults and every volume
    /// cvar read 0, leaving the menu sliders at 0% and (because <see cref="SetBusVolume"/> mutes at ≤0) the audio
    /// buses muted. Register them at boot (idempotent — <see cref="ICvarService.Register"/> keeps any value a cfg
    /// or the user's config.cfg already set, so overrides still win) so the defaults are authentic and the menu
    /// shows/resets them correctly. Values + flags (CF_ARCHIVE → Save) mirror snd_main.c verbatim.
    /// </summary>
    private static void RegisterEngineAudioDefaults(CvarService c)
    {
        const CvarFlags save = CvarFlags.Save;
        c.Register("mastervolume", "0.7", save);   // master volume
        c.Register("volume", "0.7", save);         // sound-effects volume
        c.Register("bgmvolume", "1", save);        // background-music volume
        c.Register("snd_menuvolume", "1", save, "volume of menu click and focus sounds");
        c.Register("snd_staticvolume", "1", save); // ambient/static sounds
        // Per-entity-channel multipliers snd_channel0volume..snd_channel9volume (8/9 are QC music/ambient).
        for (int ch = 0; ch <= 9; ch++)
            c.Register($"snd_channel{ch}volume", "1", save);
        // Output cvars the audio dialog also displays (cosmetic here — Godot drives its own mixer).
        c.Register("snd_speed", "48000", save);
        c.Register("snd_channels", "2", save);
        c.Register("snd_swapstereo", "0", save);
        c.Register("snd_spatialization_control", "0", save);
        c.Register("snd_mutewhenidle", "1", save);
        // The menu's music (VxMusic). The index must exist: a missing one would read as 0, which means "playing".
        c.Register("music_playlist_index", "-1", 0);
        c.Register("music_playlist_list0", "", save);
        c.Register("music_playlist_current0", "0", save);
        c.Register("music_playlist_random0", "0", save);
        c.Register("music_playlist_sampleposition0", "0", 0);
        c.Register("menu_cdtrack", "rising-of-the-phoenix", save);
        // The rest of what DarkPlaces' mixer reads (snd_main.c defaults; Xonotic's own values where its
        // configuration sets an engine cvar by bare name, which a store that has not registered it yet drops).
        c.Register("snd_darkplaces", "1", save);   // 0 = the previous engine-node audio path (kept for one release)
        c.Register("snd_softclip", "1", save);                              // xonotic-common.cfg: set snd_softclip 1
        c.Register("snd_maxchannelvolume", "0", save);                      // xonotic-common.cfg
        c.Register("snd_identicalsoundrandomization_time", "-0.1", 0);      // xonotic-client.cfg
        c.Register("snd_identicalsoundrandomization_tics", "1", 0);         // xonotic-client.cfg
        c.Register("snd_spatialization_occlusion", "1", save);
        c.Register("snd_spatialization_min", "0.70", save);
        c.Register("snd_spatialization_max", "0.95", save);
        c.Register("snd_spatialization_min_radius", "10000", save);
        c.Register("snd_spatialization_max_radius", "100", save);
        c.Register("snd_spatialization_power", "0", save);
        c.Register("snd_waterfx", "1", save);

        // Distance-attenuation curve (ClientWorld reads these live to spatialize 3D sounds — see DpDistanceGain).
        // Defaults = Xonotic's shipped "new style" method 1 (binds-xonotic.cfg `snd_attenuation_method_1`:
        // menu_snd_attenuation_method 1 → radius 2400 / exponent 4 / decibel 0), NOT the Quake default
        // (1200/1/0, a too-flat linear ramp). Exponent 4 makes distant sounds fall off steeply so far-away
        // explosions go quiet. Tunable at runtime: e.g. `set snd_attenuation_exponent 2` (gentler) or the
        // decibel method `set snd_attenuation_exponent 0; set snd_attenuation_decibel 10` (radius 1200).
        c.Register("snd_soundradius", "2400");
        c.Register("snd_attenuation_exponent", "4", save);
        c.Register("snd_attenuation_decibel", "0", save);
        c.Register("menu_snd_attenuation_method", "1", save);
        // xonotic-common.cfg: the volume sliders read 0..10 (0 decibels, 1 linear percent, 3 slider percent).
        c.Register("menu_snd_sliderscale", "2", save);
    }

    /// <summary>
    /// Ensure per-channel audio buses exist as children of Master. Safe to call multiple times (no-op if
    /// the buses already exist). These provide independent volume control for weapon/voice/player sounds.
    /// </summary>
    private static void EnsureChannelBuses()
    {
        // The Godot project ships no bus layout (.tres), so only the default "Master" bus exists — every other
        // bus this client routes to (MusicPlayer → "Music"; MenuSounds → "Menu"; BusForChannel → "SFX"/
        // "Weapon"/"Voice"/"Player"/"Ambient") must be created here. Without them their volume sliders silently
        // no-op and those players route to Master with a Godot "invalid bus" warning, so create the full set
        // under Master.
        foreach (string bus in VortexArena.Engine.Audio.AudioBusVolumes.ChildBuses)
            EnsureBus(bus, VortexArena.Engine.Audio.AudioBusVolumes.MasterBus);
    }

    /// <summary>Create a bus with the given name as a child of <paramref name="parentBus"/>, if it doesn't already exist.</summary>
    private static void EnsureBus(string busName, string parentBus)
    {
        if (AudioServer.GetBusIndex(busName) >= 0)
            return; // already exists
        int count = AudioServer.BusCount;
        AudioServer.AddBus(count);
        AudioServer.SetBusName(count, busName);
        AudioServer.SetBusSend(count, parentBus);
    }

    /// <summary>Convert a linear 0..1 volume to dB and set it on the named bus, if that bus exists (0 = mute).</summary>
    private static void SetBusVolume(string busName, float linear)
    {
        int idx = AudioServer.GetBusIndex(busName);
        if (idx < 0)
            return;
        bool mute = VortexArena.Engine.Audio.AudioBusVolumes.IsMuted(linear);
        AudioServer.SetBusMute(idx, mute);
        if (!mute)
            AudioServer.SetBusVolumeDb(idx, Mathf.LinearToDb(Mathf.Clamp(linear, 0f, 1f)));
    }
}

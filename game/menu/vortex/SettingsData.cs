using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using VortexArena.Common.Gameplay.Prediction;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Input;
using VortexArena.Common.Loading;
using VortexArena.Common.Localization;
using VortexArena.Common.Menu;
using VortexArena.Engine.Console;
using VortexArena.Engine.Rendering;
using VortexArena.Engine.Simulation;
using VortexArena.Legacy.Presentation;
using VortexArena.Net;
using S = VortexArena.Game.Menu.Vortex.VxSetting;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Every settings page as a list of lines. A setting that this game does not read is left out instead of being shown
/// and doing nothing (the classic settings, one row away under Other, still have them all).
/// </summary>
public sealed partial class SettingsPage
{
    private static readonly (string Title, Func<SettingsPage, List<S>> Fill)[] Pages =
    {
        ("Video", p => p.Video()), ("Effects", _ => Effects()), ("Audio", _ => Audio()), ("Game", p => p.Game()), ("Weapons", p => p.Weapons()),
        ("Crosshair", p => p.Crosshair()), ("HUD", p => p.Hud()), ("Controls", _ => Mouse()), ("Keys", p => p.Keys()), ("Other", p => p.Other()),
        ("Developer", p => p.Developer()),
    };

    private static string Times(float v) => v.ToString("0.##", CultureInfo.InvariantCulture) + "x";
    private static string Share(float v) => $"{Mathf.RoundToInt(v * 100f)}%";
    private static string Whole(float v) => v.ToString("0", CultureInfo.InvariantCulture);
    private static string Secs(float v) => $"{v.ToString("0.#", CultureInfo.InvariantCulture)} s";
    private static string Units(float v) => $"{v:0} qu";

    // ------------------------------------------------------------------------------------------------- video

    private List<S> Video() => new()
    {
        S.Group("Screen"),
        new() { Type = S.Kind.Choice, Label = "Window", Help = "Full screen lets other windows draw over the game. Exclusive gives the game the whole screen, which avoids some stutter and makes switching away slower. It changes when you press Apply.",
            Options = { ("Window", "0"), ("Borderless window", "1"), ("Full screen", "2"), ("Exclusive full screen", "3") }, Get = () => WantedMode.ToString(), Set = v => s_mode = int.Parse(v) },
        new() { Type = S.Kind.Choice, Label = "Resolution", Help = "The size of the window. Full screen always fills the desktop: to draw less there, lower the resolution scaling instead. It changes when you press Apply.",
            Options = Sizes(), Get = () => $"{WantedSize.X} {WantedSize.Y}", Set = v => { string[] t = v.Split(' '); s_size = new Vector2I(int.Parse(t[0]), int.Parse(t[1])); }, When = () => WantedMode < 2 },
        S.Choice("3D render scale", "r_viewscale", "Live in matches. Lower values draw fewer pixels and run faster at some cost to sharpness. Menus, HUD, and the editor stay native.",
            ("50%", "0.5"), ("59%", "0.59"), ("67%", "0.67"), ("75%", "0.75"), ("85%", "0.85"), ("Native", "1")),
        S.Choice("Upscaler", "r_upscaler", "Below native only. FSR 1 is the fast default: it sharpens edges and keeps anti-aliasing. Bilinear is softer. FSR 2.2 replaces anti-aliasing, can leave motion trails, and adds heavy 4K GPU cost and shader warmup.",
            ("Bilinear", "0"), ("FSR 1", "1"), ("FSR 2.2", "2")).If(() => Client.GameRenderScale.SupportsFsr && S.Num("r_viewscale") < 0.999f),
        S.Choice("Menu size", Vx.SizeCvar, "How large the menus are drawn. It changes nothing in a match.", ("Small", "65"), ("Medium", "75"), ("Large", "85")),
        S.Choice("Menu finish", Vx.FinishCvar, "Changes the menus, loading screen and Vortex scoreboard.", ("Slipstream", "0"), ("Afterburn", "1"), ("Aurora", "2")),
        S.Choice("Vertical sync", "vid_vsync", "Stops the picture tearing across the middle. On holds the frame rate to the screen's. Mailbox does not, and adds the least delay.", ("Off", "0"), ("On", "1"), ("Mailbox", "2"), ("Adaptive", "3")),

        S.Group("Picture"),
        S.Choice("Anti-aliasing", "vid_samples", "Smooths the jagged edges of walls, players and your weapon. 4x is a good middle; 8x costs a lot on a small graphics card.", ("Off", "1"), ("2x", "2"), ("4x", "4"), ("8x", "8")),
        S.Slide("Brightness", "v_brightness", 0f, 0.5f, 0.02f, "Lifts the darkest parts. Raise it until the second square from the left just shows.").See(Greys),
        S.Slide("Contrast", "v_contrast", 1f, 3f, 0.05f, "How bright white is. Too high and bright areas lose their detail.").See(Greys),
        S.Slide("Gamma", "v_gamma", 0.5f, 2f, 0.05f, "Brightens the middle tones and leaves black and white alone.").See(Greys),
        S.Slide("Contrast boost", "v_contrastboost", 1f, 5f, 0.1f, "Opens up dark corners more than bright ones.").See(Greys),
        S.Slide("Saturation", "r_glsl_saturation", 0.5f, 2f, 0.05f, "How strong colors are. 1.00 is how the maps were made.").See(Colors),
        S.Choice("Texture filtering", "gl_texture_anisotropy", "Keeps floors and walls sharp when you look along them. Costs very little.", ("Off", "1"), ("2x", "2"), ("4x", "4"), ("8x", "8"), ("16x", "16")),

        S.Group("Frame rate"),
        S.Choice("Highest", "cl_maxfps", "A steady rate just under what your computer manages feels smoother than an uneven higher one.", ("128", "128"), ("256", "256"), ("512", "512"), ("1024", "1024"), ("2048", "2048"), ("No limit", "0")),
        S.Choice("In the background", "cl_maxidlefps", "The highest rate while another window is in front. Low keeps the computer cool and quiet.", ("10", "10"), ("32", "32"), ("60", "60"), ("120", "120"), ("No limit", "0")),
        S.Toggle("Show frames per second", "showfps", "In the lower right corner during a match."),
        S.Toggle("Show ping", "showping", "The time to the server and back, above the frame rate."),
        S.Toggle("Show position", "showposition", "Where you stand on the map, as three numbers. For map makers."),

        S.Group("Menu"),
        S.Choice("Menu background", Stage.MenuStage.QualityCvar, "The battle behind this menu. Still pictures cost nothing. The others draw it live, with more light and shadow the higher they are.",
            ("Still pictures", "0"), ("Low", "1"), ("Medium", "2"), ("High", "3")),
        S.Toggle("Full-resolution menu", Stage.MenuStage.FullResolutionCvar, "Draws the scene behind the menu, and the player standing in it, at your screen's own resolution. Off lets the Low background draw fewer pixels and enlarge them, which is faster and softer. Medium and High are always full resolution.").If(Stage.MenuStage.QualityCvar),
        S.Toggle("Keep 3D menu loaded in matches", "menu_stage_keep_warm", "The menu is there at once when a match ends, for about 500 MB of video memory during it. Off frees that memory and loads the menu again afterwards.").If(Stage.MenuStage.QualityCvar),
    };

    private static Control Greys() => Strip(8, i => { float v = i * 0.035f + (i > 4 ? (i - 4) * 0.25f : 0f); return new Color(v, v, v); });
    private static Control Colors() => Strip(6, i => new[] { new Color("b5423a"), new Color("c98a2e"), new Color("6f9a3c"), new Color("3c8f97"), new Color("3f63b0"), new Color("8a4c9c") }[i]);

    private static Control Strip(int n, Func<int, Color> color)
    {
        HBoxContainer row = Vx.Row(0f);
        for (int i = 0; i < n; i++)
            row.AddChild(new ColorRect { Color = color(i), CustomMinimumSize = new Vector2(0f, Vx.F(48)), SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });
        return row;
    }

    // ----------------------------------------------------------------------------------------------- effects

    private static readonly (string Label, string File)[] Presets = { ("Lowest", "low"), ("Low", "med"), ("Normal", "normal"), ("High", "high"), ("Highest", "ultra") };
    private static List<(string Name, string Value)>[]? s_presets;

    /// <summary>Which preset the settings match right now: the one whose every line holds, or none.</summary>
    private static string PresetNow()
    {
        s_presets ??= Presets.Select(p => ReadPreset($"effects-{p.File}.cfg")).ToArray();
        for (int i = 0; i < s_presets.Length; i++)
            if (s_presets[i].Count > 0 && s_presets[i].All(x => Mathf.IsEqualApprox(S.Num(x.Name), float.TryParse(x.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f)))
                return Presets[i].File;
        return "Custom";
    }

    private static List<(string, string)> ReadPreset(string file)
    {
        var l = new List<(string, string)>();
        if (MenuState.Vfs is not { } vfs || !vfs.Exists(file)) return l;
        foreach (string raw in vfs.ReadText(file).Split('\n'))
        {
            string[] t = raw.Split("//")[0].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (t.Length == 2) l.Add((t[0], t[1].Trim('"')));
        }
        return l;
    }

    /// <summary>The classic menu goes below 0 and far above 4, which look the same as 0 and 4 here.</summary>
    private static S Textures()
    {
        S s = S.Choice("Textures", "gl_picmip", "How detailed surfaces are. Lower uses less graphics memory.", ("Lowest", "4"), ("Very low", "2"), ("Low", "1"), ("Full", "0"));
        s.Read = v => S.Str(Mathf.Clamp(float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float n) ? n : 0f, 0f, 4f));
        return s;
    }

    private static List<S> Effects()
    {
        bool Lit() => S.Num("mod_q3bsp_nolightmaps") == 0f;
        return new List<S>
        {
            new() { Type = S.Kind.Choice, Label = "Everything at once", Help = "Sets this whole page. Change a line afterwards and this one reads Custom.",
                Options = Presets.Select(p => (p.Label, p.File)).ToList(), Get = PresetNow, Set = v => MenuCommand.Run($"exec effects-{v}.cfg") },

            S.Group("Maps"),
            Textures(),
            S.Choice("Texture compression", "gl_texturecompression", "Fits more into graphics memory, for a slightly rougher picture.", ("None", "0"), ("Fast", "1"), ("Good", "2")),
            S.Choice("Curved surfaces", "r_subdivisions_tolerance", "How round pipes and arches are.", ("Lowest", "16"), ("Low", "8"), ("Normal", "4"), ("Good", "3"), ("Best", "2"), ("Highest", "1")),
            S.Toggle("Sky", "r_sky", "Off draws black instead, which is a little faster."),
            S.Choice("Sky detail", "r_sky_quality", "For the skies drawn by the game. Low uses small ready-made pictures.", ("Low", "1"), ("Medium", "2"), ("High", "3")).If("r_sky"),
            S.Toggle("Baked lighting", "mod_q3bsp_nolightmaps", "The light and shadow made with the map. Off is flat and bright.", "0", "1"),
            S.Toggle("Light direction", "r_glsl_deluxemapping", "Lets surface detail catch the light.").If(Lit),
            S.Toggle("Shine", "r_shadow_gloss", "Highlights on metal and wet stone.").If(Lit),
            S.Toggle("Reflections", "r_water", "Water and mirrors show the world around them."),
            S.Choice("Reflection sharpness", "r_water_resolutionmultiplier", "How finely reflections are drawn.", ("Blurred", "0.25"), ("Good", "0.5"), ("Sharp", "1")).If("r_water"),
            S.Toggle("Marks on walls", "cl_decals", "Bullet holes, scorches and blood."),
            S.Slide("Marks seen from", "r_drawdecals_drawdistance", 200f, 500f, 20f, "Marks farther away than this are not drawn.", Units).If("cl_decals"),
            S.Slide("Marks last", "cl_decals_fadetime", 1f, 20f, 1f, "How long until they fade.", Secs).If("cl_decals"),
            S.Toggle("Looks suggested by servers", MapClientVisualSettings.ServerSuggestionsCvar, "Some servers suggest fog, bloom or sky for a map. Off keeps your own."),

            S.Group("Light"),
            S.Toggle("Light from shots", "r_shadow_realtime_dlight", "Rockets and explosions light up the room."),
            S.Toggle("Shadows from shots", "r_shadow_realtime_dlight_shadows", "That light also throws shadows. Costs a lot in a big fight.").If("r_shadow_realtime_dlight"),
            S.Toggle("Live map lights", "r_shadow_realtime_world", "Lights the map again every frame, where the map has lights for it. Costs a lot."),
            S.Toggle("Shadows from map lights", "r_shadow_realtime_world_shadows", "Those lights throw shadows too.").If("r_shadow_realtime_world"),
            S.Toggle("Bumpy surfaces", "r_shadow_usenormalmap", "Detail in stone and metal that reacts to light."),
            S.Slide("Glare", "r_coronas", 0f, 1.5f, 0.1f, "The soft flare around lamps."),
            S.Toggle("Glare hides behind walls", "r_coronas_occlusionquery", "Checks whether each lamp can be seen.").If("r_coronas"),
            S.Toggle("Bloom", "r_bloom", "Bright things spill light around them."),
            S.Choice("Motion blur", "r_motionblur", "Smears the picture as you turn. Most players leave it off.", ("Off", "0"), ("Light", "0.2"), ("Medium", "0.4"), ("Strong", "0.7"), ("Strongest", "1")),

            S.Group("Weather"),
            S.Choice("Weather", "r_weather", "Rain, snow, puddles and fog, on maps that have them. A server can insist on the fog.", ("Off", "0"), ("Low", "1"), ("Medium", "2"), ("High", "3")),
            S.Slide("Lightning", "r_weather_flashes", 0f, 1f, 0.1f, "How bright the flashes are. Off if flashing light bothers you.", Share).If("r_weather"),

            S.Group("Particles"),
            S.Toggle("Particles", "cl_particles", "Smoke, sparks and trails."),
            S.Slide("Amount", "cl_particles_quality", 0f, 3f, 0.25f, "How many there are. Lower helps in big fights.", Times).If("cl_particles"),
            S.Slide("Seen from", "r_drawparticles_drawdistance", 200f, 3000f, 200f, "Particles farther away than this are not drawn.", Units).If("cl_particles"),
            S.Toggle("Glow on spawn points", "cl_spawn_point_particles", "Marks the places where players appear.").Also("cl_spawn_event_particles").If("cl_particles"),
        };
    }

    // ------------------------------------------------------------------------------------------------- audio

    private static List<S> Audio()
    {
        // The method is an alias to run, not a number the sound code reads.
        S fading = S.Toggle("Natural fading with distance", "menu_snd_attenuation_method", "Far sounds die away the way they do in the open. Off is how the oldest shooters did it.");
        fading.Set = v =>
        {
            MenuState.Cvars.Set("menu_snd_attenuation_method", v);
            MenuState.Cvars.MarkArchived("menu_snd_attenuation_method");
            MenuCommand.Run($"snd_restart; snd_attenuation_method_{v}");
            AppliedState.Record(ClientSettings.AudioApplyCvars);
        };
        return new List<S>
        {
            S.Group("Volume"),
            S.Volume("Everything", "All of the sound below, together.", "mastervolume"),
            S.Volume("Music", "In the menu and in matches.", "bgmvolume", "snd_channel8volume"),
            S.Volume("Menu", "Clicks and focus ticks in the menus.", "snd_menuvolume"),
            S.Volume("Surroundings", "Wind, machines and water in the map.", "snd_staticvolume", "snd_channel9volume"),
            S.Volume("Announcer", "Countdowns, medals and other messages.", "snd_channel0volume"),
            S.Volume("Weapons", "Firing, yours and everyone else's.", "snd_channel1volume", "snd_channel5volume"),
            S.Volume("Hits and explosions", "Where shots land.", "snd_channel4volume"),
            S.Volume("Items", "Pickups, and items coming back.", "snd_channel3volume"),
            S.Volume("Players", "Footsteps and landings.", "snd_channel7volume"),
            S.Volume("Pain", "Players being hurt.", "snd_channel6volume"),
            S.Volume("Voices", "Taunts and team calls.", "snd_channel2volume"),
            S.Volume("Weather", "Rain, wind and thunder.", "r_weather_sound").If("r_weather"),
            S.Toggle("Quiet when switched away", "snd_mutewhenidle", "No sound while another window is in front."),
            fading,
            S.Choice("Menu sounds", "menu_sounds", "Clicks in the menus.", ("Off", "0"), ("Clicks", "1"), ("Clicks and moving", "2")),

            S.Group("In a match"),
            S.Choice("Hit sound", "cl_hitsound", "A click when your shot lands. Its pitch can follow how much damage you did.", ("Off", "0"), ("Always the same", "1"), ("Lower for more", "2"), ("Higher for more", "3")),
            S.Toggle("Chat sound", "con_chatsound", "A beep when somebody writes."),
            S.Toggle("Chat mention chime", "con_chatsound_mention", "A chime of its own when somebody writes @ and your name.").If("con_chatsound"),
            S.Choice("Time warnings", "cl_announcer_maptime", "The announcer says how long is left.", ("Off", "0"), ("One minute", "1"), ("Five minutes", "2"), ("Both", "3")),
        };
    }

    // -------------------------------------------------------------------------------------------------- game

    private List<S> Game()
    {
        bool Eyes() => S.Num("chase_active") == 0f;
        S zooming = new()
        {
            Type = S.Kind.Choice, Label = "When zooming", Help = "What the camera behind you does while you hold the zoom key.",
            Options = new() { ("Moves closer", "closer"), ("Goes to first person", "eyes"), ("Stays", "stay") },
            Get = () => S.Num("chase_zoom_firstperson") != 0f ? "eyes" : S.Num("chase_zoom_pullin") != 0f ? "closer" : "stay",
            Set = v =>
            {
                MenuState.Cvars.Set("chase_zoom_firstperson", v == "eyes" ? "1" : "0");
                MenuState.Cvars.Set("chase_zoom_pullin", v == "stay" ? "0" : "1");
            },
        };
        BotBrainPage.EnsureCatalogLoaded();
        return new List<S>
        {
            S.Group("View"),
            S.Slide("Field of view", "fov", 60f, 130f, 5f, "How much you see to the sides. Wider shows more and makes everything smaller. Most players use 90 to 120.", v => $"{v:0}°"),
            S.Toggle("Shadow of your own body", "r_drawexteriormodel", "In first person you still throw a shadow. Needs shadows to be on."),
            S.Toggle("Dip on landing", "cl_bobfall", "The view drops a little when you land.", "0.05", "0").If(Eyes),
            S.Toggle("Smooth crouching and steps", "cl_smoothviewheight", "The view glides up and down instead of jumping.", "0.05", "0").If(Eyes),
            S.Toggle("Sway while running", "cl_bob", "The view swings with each step.", "0.01", "0").Also("cl_bob2").If(Eyes),
            S.Toggle("Sway standing still", "v_idlescale", "The view drifts slightly when you do nothing.").If(Eyes),
            S.Toggle("Fly through walls when watching", "cl_clippedspectating", "As a spectator nothing stops you.", "0", "1"),

            S.Group("Third-person camera"),
            S.Toggle("Third person", "chase_active", "See your own character from behind instead of looking through their eyes. There is a key for this too."),
            S.Toggle("Third person (legacy servers)", "legacy_chase_active", "Third-person view when playing on legacy Xonotic servers. Kept separate so native third person does not break legacy servers."),
            S.Slide("Camera distance", "chase_back", 20f, 160f, 4f, "How far behind you the camera is.", Units).If(() => S.Num("chase_active") != 0f || S.Num("legacy_chase_active") != 0f),
            S.Slide("Camera height", "chase_up", -10f, 80f, 2f, "How far above your eyes the camera is.", Units).If(() => S.Num("chase_active") != 0f || S.Num("legacy_chase_active") != 0f),
            S.Slide("Shoulder offset", "chase_right", 0f, 48f, 2f, "How far to the side the camera is. At 0 it is straight behind you.", Units).If("chase_active"),
            S.Choice("Shoulder", "chase_shoulder", "The side the camera looks past. There is a key to swap it during a match.", ("Left", "-1"), ("Right", "1")).If(() => !Eyes() && S.Num("chase_right") != 0f),
            S.Toggle("Shots go to the crosshair", "chase_aim_converge", "The crosshair stays in the middle and your shots meet it. Off moves the crosshair to where the shot goes.").If("chase_active"),
            S.Toggle("Move crosshair when blocked", "chase_muzzle_indicator", "Moves the crosshair to where a corner next to you would stop a shot that the camera can see past.").If(() => !Eyes() && S.Num("chase_aim_converge") != 0f),
            S.Toggle("Smooth camera", "chase_smooth", "Eases out again after a wall pushed the camera in. Turning is never slowed.").If("chase_active"),
            S.Toggle("Moves with speed", "chase_dynamic_fov", "The camera falls back and widens a little when you go fast.").If("chase_active"),
            S.Toggle("See through yourself", "chase_smart_fade", "Fades your character when a wall pushes the camera against it.").If("chase_active"),
            zooming.If("chase_active"),
            S.Choice("Switching", "chase_transition_speed", "How the view changes between first and third person.", ("Instant", "0"), ("Slow", "5"), ("Normal", "10"), ("Fast", "18")),
            S.Toggle("From behind when dead", "cl_eventchase_death", "The camera steps back when you die.", "2", "0"),
            S.Toggle("Show who killed you", "cl_killcam", "The view turns to the player who killed you, with their name and an outline you can see through walls."),
            S.Slide("Change lobby view after", "cl_lobby_cam_interval", 0f, 60f, 1f, "How long each view of the map lasts while you have not joined and watch nobody. At 0 it does not change.", v => v == 0f ? "Never" : $"{v:0} s"),

            S.Group("Zoom"),
            S.Slide("Strength", "cl_zoomfactor", 2f, 30f, 1f, "How much closer the zoom key brings things.", Times),
            S.Choice("Speed", "cl_zoomspeed", "How fast it gets there.", ("Very slow", "1"), ("Slow", "2"), ("Medium", "4"), ("Fast", "6"), ("Very fast", "8"), ("Instant", "-1")),
            S.Slide("Mouse speed while zoomed", "cl_zoomsensitivity", 0f, 1f, 0.05f, "At 0% the mouse slows down as much as the view closes in. At 100% it does not slow down.", Share),
            S.Toggle("Wheel changes the zoom", "cl_zoomscroll", "Turn the mouse wheel while zoomed."),
            S.Toggle("Let go when changing weapons", "cl_unpress_zoom_on_weapon_switch", "The zoom ends when you take another weapon, even with the key held."),
            S.Toggle("Let go when you die", "cl_unpress_zoom_on_death", "The zoom ends, and you press the key again after coming back.").Also("cl_unpress_zoom_on_spawn"),
            S.Toggle("Scope picture", "cl_reticle", "The dark ring of a scope while zoomed."),
            S.Toggle("Zoom with speed", "cl_velocityzoom_enabled", "The view changes as you go faster."),
            S.Slide("How much", "cl_velocityzoom_factor", -1f, 1f, 0.1f, "Below zero the view widens with speed. Above zero it closes in.").If("cl_velocityzoom_enabled"),

            S.Group("Players"),
            S.Toggle("Everyone looks like you", "cl_forceplayermodels", "Other players are drawn with your model, so all are equally easy to see. A model chosen below counts first.").If(() => Unset("cl_forceenemy_model") || Unset("cl_forceteam_model")),
            S.Choice("Same colors for enemies", "cl_forceplayercolors", "Draws every enemy in your own colors. To choose the color, use the enemy colors below.", ("Never", "0"), ("Except in team games", "1"), ("Only in duels", "3"), ("Only in team games", "4"), ("Team games and duels", "5"), ("Always", "2")).If(() => S.Num("cl_forceenemy_color_mode") == 0f),
            S.Toggle("Hats and capes", PlayerCosmetics.ShowCvar, "Draws the hats and capes players wear over their characters. Turned off, yours is hidden too, but others still see it."),
            S.Slide("Bodies fade over", "cl_deathglow", 0f, 2f, 0.2f, "Players lose their glow when they die, so you can tell they are dead.", Secs),
            S.Choice("Body parts", "cl_nogibs", "What is left after a rocket.", ("None", "1"), ("Few", "0.75"), ("Many", "0.5"), ("All of them", "0")).If(() => S.Num("cl_gentle") == 0f),
            S.Toggle("Enhanced gore & body-part gibs", "cl_gore", "Players burst into their own limbs, with guts and bones, and wounds spray blood away from the shot. Turned off, gore looks as it does in Xonotic.").If(() => S.Num("cl_gentle") == 0f),
            S.Toggle("No blood", "cl_gentle", "No blood or body parts, and calmer messages.").Also("cl_gentle_gibs cl_gentle_damage cl_gentle_messages"),

            S.Group("Other players"),
            Others("Enemies look like", "cl_forceenemy_model", "Draws all enemies as the same character. High-visibility was made to be seen. Only you see it.", true),
            S.Choice("Enemy colors", "cl_forceenemy_color_mode", "One color of your choice works in every kind of game, team games too.", ("Default", "0"), ("Team colors", "1"), ("One color", "2"), ("Different for each", "3")),
            Paint("Enemy color", "cl_forceenemy_color", "The color all enemies are painted with.").If(() => S.Num("cl_forceenemy_color_mode") == 2f),
            S.Slide("Enemy glow", "cl_forceenemy_glow", 0f, 1f, 0.05f, "Brightens the lights of enemies and draws a glowing outline around them, so they stand out in dark places.", Share),
            Others("Teammates look like", "cl_forceteam_model", "Draws all your teammates as the same character. Only you see it.", false),
            S.Choice("Teammate colors", "cl_forceteam_color_mode", "In team games.", ("Team colors", "0"), ("Their own", "1"), ("One color", "2")),
            Paint("Teammate color", "cl_forceteam_color", "The color all your teammates are painted with.").If(() => S.Num("cl_forceteam_color_mode") == 2f),

            S.Group("Items"),
            S.Toggle("Flat icons", "cl_simple_items", "Pickups are drawn as plain signs that always face you. Some servers do not allow it."),
            S.Choice("Icon style", "cl_simpleitems_postfix", "How those signs look.", ("Glowing", "_luma"), ("Plain", "_simple")).If("cl_simple_items"),
            S.Slide("Taken items", "cl_ghost_items", 0f, 1f, 0.1f, "How clearly you still see where an item will come back.", Share),
            S.Choice("Color of taken items", "cl_ghost_items_color", "What tells them apart from items you can take.", ("Black", "-1 -1 -1"), ("Dark", "0.1 0.1 0.1"), ("Tinted", "0.6 0.6 0.6"), ("Normal", "1 1 1"), ("Blue", "-1 -1 3")).If("cl_ghost_items"),

            S.Group("Bots"),
            BotBrainPage.BrainChoiceSetting(),
            BotBrainPage.ModelPickerSetting(Host),
            S.Toggle("Expert combat aiming", "bot_neural_expert_aim_ownership", "Let the expert combat logic aim and fire while the neural model steers.").If("bot_neural"),
            S.Toggle("Calm arrival settle guard", "bot_neural_settle_guard", "Stop small corrective movements once a bot reaches its destination.").If("bot_neural"),
            S.Toggle("Auto-bake navigation field", "bot_neural_bake", "Build and cache map navigation data when a matching field is missing.").If("bot_neural"),
            S.Toggle("Dynamic obstacle vision", "bot_neural_tracefan", "Spend per-think sweeps so neural bots react to doors, lifts and players.").If("bot_neural"),
            S.Slide("Neural decision rate", "bot_neural_hz", 10f, 36f, 1f, "How many times per second neural bots choose movement. The bundled model trained at 16 Hz.", v => $"{v:0} Hz").If("bot_neural"),

            S.Group("After a match"),
            S.Choice("Picture of the scoreboard", "cl_autoscreenshot", "Saves a screenshot when a match ends. It appears under Media.", ("Never", "0"), ("If the server asks", "1"), ("Always", "2")),
        };
    }

    private static bool Unset(string cvar) => string.IsNullOrEmpty(MenuState.Cvars.GetString(cvar));

    /// <summary>The character that other players are drawn as.</summary>
    private static S Others(string label, string cvar, string help, bool visible)
    {
        S s = S.Choice(label, cvar, help, ("Themselves", ""), ("Your own model", "mine"));
        if (visible) s.Options.Insert(1, ("High-visibility", ForgeModels.HighVis));
        s.Options.AddRange(PlayerModelSelector.FindForgeModels().Where(m => !m.IsHighVis).Select(m => (m.Title, m.Model)));
        // Its slug is another way to write a built-in character.
        s.Read = v => ForgeModels.SlugOf(v) == ForgeModels.HighVis ? ForgeModels.HighVis
            : v != ForgeModels.HighVis && ForgeModels.FromId(v) is { } path ? path : v;
        return s;
    }

    private static readonly (string, string)[] Vivid =
    {
        ("Neon green", "#39ff14"), ("Hot magenta", "#ff2bd6"), ("Electric cyan", "#00f0ff"), ("Solar yellow", "#ffe600"),
        ("Bright red", "#ff3333"), ("Bright orange", "#ff7a00"), ("Sky blue", "#39bcff"), ("White", "#ffffff"),
    };

    /// <summary>A colour other players are painted with ("#rrggbb").</summary>
    private S Paint(string label, string cvar, string help)
    {
        S s = S.Choice(label, cvar, help, Vivid);
        s.Swatch = true;
        s.Read = v => ForcedRgbColor.TryParse(v, out ForcedRgbColor c) ? c.ToString() : v;
        s.Open = row => Host.Pick(row, Vivid.Select(h => Localization.Tr(h.Item1)).Append(Localization.Tr("Another color...")).ToArray(), s.Index, i =>
        {
            if (i < Vivid.Length) { s.Write(Vivid[i].Item2); row.Changed(); return; }
            var pick = HslColorPicker.ForHexCvar(cvar);
            pick.CustomMinimumSize = new Vector2(Vx.F(560), Vx.F(300));
            Dialog(label, pick, row);
        });
        return s;
    }

    // ----------------------------------------------------------------------------------------------- weapons

    private List<S> Weapons()
    {
        static bool Attached() => S.Num("cl_weaponfx_attach") != 0f;
        static bool Ahead() => Allowed("cl_predict_weapons");
        static bool Allowed(string cvar) => PredictedWeaponSettings.Allows(MenuCommand.ServerRule(cvar), S.Num(cvar) != 0f);
        return new List<S>
        {
            S.Group("Choosing"),
            new() { Type = S.Kind.Do, Label = "Order of preference", Help = "Which weapons you would rather hold. It decides what the best weapon key and automatic switching pick.", Open = OpenWeapons },
            S.Toggle("Switch to better weapons", "cl_autoswitch", "Picking up a weapon higher in your order takes it in hand."),
            S.Choice("Switch in a race", "cl_autoswitch_cts", "The same, in race modes.", ("Never", "0"), ("As above", "-1"), ("Always", "1")),
            S.Toggle("Number keys go through a group", "cl_weaponimpulsemode", "Pressing a number again takes the next weapon with that number.", "0", "1"),
            S.Toggle("Stop firing when changing", "cl_unpress_attack_on_weapon_switch", "You press fire again for the new weapon, so it does not go off by surprise."),

        S.Group("Weapon wheel"),
        new() { Type = S.Kind.Do, Label = "Customize wheel layout", Help = "Opens the interactive wheel editor to assign weapons, drag-swap slices, adjust slice counts (4–12), and manage multiple layers for superweapons.",
            Get = () =>
            {
                WeaponWheelConfig cfg = WeaponWheelConfig.Load(MenuState.Cvars);
                string preset = cfg.DetectPreset() switch
                {
                    WeaponWheelConfig.PresetCore10 => "Core (10)",
                    WeaponWheelConfig.PresetWide8 => "Wide (8)",
                    _ => "Custom",
                };
                return $"{preset}  •  {cfg.Layers.Count} layers";
            },
            Open = OpenWeaponWheelEditor },
        new() { Type = S.Kind.Choice, Label = "Wheel layout preset", Help = "Core Ring fits all 9 core weapons plus a layer switch on Layer 1. Wide Ring gives bigger 8-way slices while keeping Blaster on Layer 1. Both include extra layers for non-core and superweapons.",
            Options = { ("Core ring (10 slices)", WeaponWheelConfig.PresetCore10), ("Wide ring (8 slices)", WeaponWheelConfig.PresetWide8) },
            Get = () => WeaponWheelConfig.Load(MenuState.Cvars).DetectPreset(),
            Set = v =>
            {
                VxServers.Save(WeaponWheelCvars.Preset, v);
                VxServers.Save(WeaponWheelCvars.Layout, "");
            } },
        S.Choice("How the wheel opens", WeaponWheelCvars.Mode, "Hold keeps it open while you hold Q and selects on release. Toggle stays open until you click. Smart lets a quick tap toggle and a hold-and-flick select on release.",
            ("Hold key", "0"), ("Press to toggle", "1"), ("Smart (tap or hold)", "2")),
        S.Choice("Show on each slice", WeaponWheelCvars.Display, "Choose whether each slice shows only the weapon icon, its name, or both plus live ammo.",
            ("Icon only", "0"), ("Icon and name", "1"), ("Name only", "2"), ("Icon, name and ammo", "3")),
        S.Choice("Unowned weapons", WeaponWheelCvars.Unowned, "Fixed positions never shift. Hide leaves unowned slices blank; Dim shows a faint ghost.",
            ("Hide (empty slice)", "0"), ("Dimmed", "1"), ("Full brightness", "2")),
        S.Toggle("Ammo rim on slices", WeaponWheelCvars.AmmoBar, "Draws a colored ammo gauge arc along the outer edge of owned weapons."),
        S.Choice("Wheel sound", WeaponWheelCvars.Sound, "Subtle audio cues when switching layers, selecting a weapon, or hovering slices.",
            ("Off", "0"), ("Layer and select", "1"), ("Hover, layer and select", "2")),
        S.Toggle("Remember last layer", WeaponWheelCvars.RememberLayer, "On reopens on whichever layer you used last; off always starts on Layer 1."),
        S.Slide("Wheel size", WeaponWheelCvars.Scale, 0.7f, 1.5f, 0.05f, "How large the radial wheel appears on screen.", Share),
        S.Slide("How solid", WeaponWheelCvars.Alpha, 0.4f, 1f, 0.05f, "Lower lets you see more of the arena behind the wheel.", Share),
        S.Slide("Mouse speed on wheel", WeaponWheelCvars.Sensitivity, 0.4f, 2.5f, 0.1f, "How far mouse movement pushes the wheel pointer.", Times),
        S.Slide("Center cancel zone", WeaponWheelCvars.Deadzone, 0.12f, 0.45f, 0.02f, "Releasing inside the center ring cancels without switching weapons.", Share),

            S.Group("In your hands"),
            S.Toggle("Show the weapon", "r_drawviewmodel", "Off leaves the view clear."),
            S.Choice("Held", "cl_gunalign", "Which hand the weapon is in.", ("On the left", "4"), ("In the middle", "1"), ("On the right", "3")).If("r_drawviewmodel").From("Next match"),
            S.Slide("How solid", "cl_viewmodel_alpha", 0.05f, 1f, 0.05f, "Lower lets you see through it.", Share).If("r_drawviewmodel"),
            S.Toggle("Moves with you", "cl_followmodel", "It lags behind a little as you turn.").Also("cl_leanmodel").If("r_drawviewmodel"),
            S.Toggle("Sways while running", "cl_bobmodel", "It swings with each step.").If("r_drawviewmodel"),
            S.Choice("Trails in team colors", "cl_tracers_teamcolor", "Beams and trails take the color of the team that fired.", ("Never", "0"), ("In team games", "1"), ("Always", "2")),
            S.Toggle("Smoke and flashes stay with the gun", "cl_weaponfx_attach", "Flash, smoke, beams and trails follow the weapon as it moves. Off leaves them where the shot was fired."),
            S.Slide("Smoke moves with you", "cl_weaponfx_inherit_velocity", 0f, 2f, 0.1f, "How much of your own speed smoke and shells take along.", Share).If(Attached),

            S.Group("Ahead of the server"),
            S.Toggle("Fire at once", "cl_predict_weapons", "Shots, ammo and weapon changes show the moment you press. The server still decides what you hit."),
            S.Choice("Your projectiles", "cl_predict_projectiles", "Eased, they slow down slightly until they are where the server has them. Kept ahead, they fly evenly but can pass through somebody before the hit is known.", ("From the server", "0"), ("At once, eased", "1"), ("At once, kept ahead", "2")).If(Ahead),
            S.Slide("Projectile correction", "cl_projectile_blend_ms", 0f, VortexArena.Net.PredictedProjectiles.MaxBlendMs, 10f,
                "How long your projectile takes to line up with the server after a correction. Longer looks smoother but can leave the trail farther from the impact. Zero snaps immediately.",
                v => $"{Mathf.RoundToInt(v)} ms").If(() => Ahead() && S.Num("cl_predict_projectiles") != 0f),
            S.Toggle("Push from your own shots", "cl_predict_push", "Blaster and rocket jumps lift you at once.").If(Ahead),
            S.Toggle("Hits", "cl_predict_hits", "Hit sound, crosshair flash and damage numbers come with the shot. A wrong guess is taken back quietly.").If(Ahead),
            S.Toggle("Projectile hits", "cl_predict_projectile_hits", "Also predict close projectile hits. Moving targets can dodge after you hear the hit. Off waits for confirmation and still shows the explosion immediately.").If(() => Ahead() && Allowed("cl_predict_hits")),
            S.Toggle("Kills", "cl_predict_kills", "The sound and message of a kill too. A server has to allow it, because your game then knows the health of enemies you see.").If(() => Ahead() && Allowed("cl_predict_hits")),
        };
    }

    // --------------------------------------------------------------------------------------------- crosshair

    private static readonly (string, string)[] Hues =
        { ("White", "1 1 1"), ("Light blue", "0.6 0.8 1"), ("Red", "1 0 0"), ("Orange", "1 0.5 0"), ("Yellow", "1 1 0"), ("Green", "0.2 1 0.2"), ("Cyan", "0 0.9 1"), ("Blue", "0.2 0.45 1"), ("Pink", "1 0.3 0.8") };

    private S Color(string label, string cvar, string help)
    {
        S s = S.Choice(label, cvar, help, Hues);
        s.Swatch = true;
        s.Open = row => Host.Pick(row, Hues.Select(h => Localization.Tr(h.Item1)).Append(Localization.Tr("Another color...")).ToArray(), s.Index, i =>
        {
            if (i < Hues.Length) { s.Write(Hues[i].Item2); row.Changed(); return; }
            var pick = HslColorPicker.ForStringCvar(cvar);
            pick.CustomMinimumSize = new Vector2(Vx.F(560), Vx.F(300));
            Dialog(label, pick, row);
        });
        return s;
    }

    private List<S> Crosshair()
    {
        bool On() => S.Num("crosshair_enabled") != 0f;
        bool Dot() => On() && S.Num("crosshair_dot") != 0f;
        bool Rings() => On() && S.Num("crosshair_ring") != 0f;
        var l = new List<S>
        {
            S.Group("Crosshair"),
            new() { Type = S.Kind.Choice, Label = "Crosshair", Help = "The game can give every weapon its own.", Options = { ("Off", "0"), ("The one below", "2"), ("One for each weapon", "1") },
                Get = () => !On() ? "0" : S.Num("crosshair_per_weapon") != 0f ? "1" : "2",
                Set = v => { VxServers.Save("crosshair_enabled", v); VxServers.Save("crosshair_per_weapon", v == "1" ? "1" : "0"); } },
            new() { Type = S.Kind.Choice, Label = "Shape", Cvars = new[] { "crosshair" }, Help = "Enter shows all of them.", Options = Enumerable.Range(31, 36).Select(i => ($"{i - 30} {Localization.Tr("of")} 36", i.ToString())).Prepend(("Standard", "16")).ToList(),
                When = () => On() && S.Num("crosshair_per_weapon") == 0f, Open = row => Dialog("Shape", new CrosshairPicker { CustomMinimumSize = new Vector2(Vx.F(960), Vx.F(240)) }, row) },
            S.Slide("Size", "crosshair_size", 0.1f, 1f, 0.05f, "How large it is drawn.", Share).If(On),
            S.Slide("How solid", "crosshair_alpha", 0f, 1f, 0.05f, "Lower lets you see through it.", Share).If(On),
            S.Choice("Color by", "crosshair_color_special", "Your own color, the weapon's, or how much health you have.", ("My color", "0"), ("Weapon", "1"), ("Health", "2")).If(On),
            Color("Color", "crosshair_color", "Enter shows more.").If(() => On() && S.Num("crosshair_color_special") == 0f),
            S.Toggle("Check what you would hit", "crosshair_hittest", "It shrinks over a teammate and blurs when something is in the way.", "1.25", "0").If(On),
            S.Toggle("Move on a hit", "crosshair_hitindication", "It jumps when your shot lands.", "0.5", "0").If(On),
            S.Toggle("Move on a pickup", "crosshair_pickup", "It swells for a moment when you take an item.", "0.25", "0").If(On),
            S.Toggle("Smooth changes", "crosshair_effect_scalefade", "Changes of size glide.").If(On),

            S.Group("Dot"),
            S.Toggle("Dot in the middle", "crosshair_dot", "For exact aim.").If(On),
            S.Slide("Size of the dot", "crosshair_dot_size", 0.2f, 2f, 0.1f, "How large it is drawn.", Times).If(Dot),
            S.Slide("How solid", "crosshair_dot_alpha", 0f, 1f, 0.05f, "Lower lets you see through it.", Share).If(Dot),
            S.Toggle("Its own color", "crosshair_dot_color_custom", "Otherwise it has the crosshair's.").If(Dot),
            Color("Color of the dot", "crosshair_dot_color", "Enter shows more.").If(() => Dot() && S.Num("crosshair_dot_color_custom") != 0f),

            S.Group("Rings"),
            S.Toggle("Rings", "crosshair_ring", "Charge, reload and ammunition, drawn around the crosshair in a match.").Also("crosshair_ring_reload").If(On),
            S.Slide("Size of the rings", "crosshair_ring_size", 1.5f, 4f, 0.25f, "Against the size of the crosshair.", Times).If(Rings),
            S.Slide("How solid", "crosshair_ring_alpha", 0f, 1f, 0.05f, "Lower lets you see through them.", Share).If(Rings),
        };
        foreach (S s in l) if (s.Type != S.Kind.Group) s.Sample = () => S.Num("crosshair_per_weapon") != 0f || !On() ? null : new CrosshairPreview { CustomMinimumSize = new Vector2(0f, Vx.F(150)) };
        return l;
    }

    // --------------------------------------------------------------------------------------------------- hud

    /// <summary>One switch for several of the game's messages.</summary>
    private static S Note(string label, string kind, string names, string help, string on, string off = "0")
    {
        string[] all = names.Split(' ').Select(n => $"notification_{kind}_{n}").ToArray();
        S s = S.Toggle(label, all[0], help, on, off);
        return all.Length > 1 ? s.Also(string.Join(' ', all.Skip(1))) : s;
    }

    /// <summary>On is two variables: how strong the blur is, and the bound that the effects presets set (0 hides it).</summary>
    private static S DamageBlur()
    {
        S s = S.Toggle("Blur when hurt (legacy servers)", LegacyPostProcess.DamageBlurCvar,
            "Blurs the whole screen when you are hit, on legacy Xonotic servers only. Vortex Arena matches never do this.");
        s.Get = () => LegacyPostProcess.DamageBlurVisible(MenuState.Cvars) ? "1" : "0";
        s.Set = v => LegacyPostProcess.SetDamageBlur(MenuState.Cvars, v != "0");
        return s;
    }

    private List<S> Hud()
    {
        const string Board = "hud_panel_scoreboard_";
        bool NewBoard() => !string.Equals(MenuState.Cvars.GetString(Board + "style"), "classic", StringComparison.OrdinalIgnoreCase);
        bool Names() => S.Num("hud_shownames") != 0f;
        bool Numbers() => S.Num("cl_damagetext") != 0f;
        bool Marks() => S.Num("cl_hidewaypoints") == 0f;
        bool Sprees() => S.Num("notification_show_sprees") != 0f;
        bool Edges() => S.Num(DamageEdgeSettings.StyleCvar) is 1f or 2f;
        return new List<S>
        {
            S.Group("Layout"),
            S.Button("Move and resize the panels", "Opens the editor over a match, where you drag each panel to where you want it.", () =>
            {
                if (VortexMenu.InMatch) MenuCommand.Run("togglemenu 0; _hud_configure 1");
                else Host.Ask("Enter HUD editor?", "To move and resize panels, start a local match on the HUD setup map.",
                    ("Start HUD editor", () => { MenuCommand.Run("map _hudsetup"); MenuCommand.Run("_hud_configure 1"); }),
                    ("Cancel", () => { }));
            }),
            S.Toggle("Sways as you move", "hud_dynamic_follow", "The panels lag behind the view a little."),
            S.Toggle("Shakes when you are hit", "hud_dynamic_shake", "Harder hits shake more."),
            S.Slide("Red edges when hurt", "hud_damage", 0f, 1f, 0.05f, "How strongly the edges of the screen turn red.", Share),
            S.Choice("Edge effect when hurt", DamageEdgeSettings.StyleCvar, "What the edges of the screen do for a moment when you are hit. The middle, where you aim, always stays sharp. Chromatic edge pulse is a light blur with the colors drawn slightly apart. Radial peripheral blur is a softer blur under a dark red edge.",
                ("Off", "0"), ("Chromatic edge pulse", "1"), ("Radial peripheral blur", "2")),
            S.Slide("Edge effect strength", DamageEdgeSettings.StrengthCvar, 0f, 1f, 0.05f, "How far the edges blur and redden, and how clear the hit direction arc is.", Share).OnlyIf(Edges),
            S.Slide("Edge effect color split", DamageEdgeSettings.ChromaticCvar, 0f, 1f, 0.05f, "How far red and blue drift apart in the corners. 0% leaves only the blur.", Share).OnlyIf(() => S.Num(DamageEdgeSettings.StyleCvar) == 1f),
            S.Slide("Edge effect clear middle", DamageEdgeSettings.RadiusCvar, DamageEdgeSettings.MinRadius, DamageEdgeSettings.MaxRadius, 0.01f, "How much of the screen the effect never touches, from the middle towards the edges.", Share).OnlyIf(Edges),
            S.Toggle("Edge effect hit direction", DamageEdgeSettings.CrescentCvar, "An arc near the edge, on the side the hit came from. Lava, falling and drowning have none.").OnlyIf(Edges),
            DamageBlur(),
            S.Choice("Speed shown in", "hud_speed_unit", "For the speed meter.", ("Game units", "1"), ("m/s", "2"), ("km/h", "3"), ("mph", "4"), ("Knots", "5")),

            S.Group("While a match loads"),
            S.Choice(LoadingStyles.SettingLabel, LoadingStyles.Cvar, LoadingStyles.SettingHelp, LoadingStyles.Options.ToArray()),

            S.Group("Scoreboard"),
            S.Choice("Look", Board + "style", "The new one covers less of the match. Classic is the one from Xonotic.", ("New", "vortex"), ("Classic", "classic")),
            S.Slide("Text size", Board + "textsize", 70f, 140f, 5f, "It still shrinks by itself when there are many players.", v => $"{v:0}%").If(NewBoard),
            S.Slide("Widest", Board + "maxwidth", 0.4f, 0.95f, 0.05f, "How much of the screen it may take from side to side.", Share).If(NewBoard),
            S.Choice("Place", Board + "align", "Automatic keeps the middle free where it can.", ("Automatic", "0"), ("Left", "1"), ("Middle", "2"), ("Right", "3")).If(NewBoard),
            S.Slide("How solid", Board + "opacity", 0.3f, 1f, 0.05f, "Lower lets you see the match through it.", Share).If(NewBoard),
            S.Toggle("Weapons and items below", Board + "details", "Your accuracy and pickups, under the scores. S hides them while the scoreboard is open.").If(NewBoard),
            S.Toggle("Mark every other line", "hud_panel_scoreboard_table_highlight", "Makes long lists easier to follow."),
            S.Toggle("Accuracy below the scores", "hud_panel_scoreboard_accuracy", "How often each of your weapons hit."),
            S.Choice("Countries", Board + "country", "Of players who chose to show one. Yours is under Profile.",
                ("Off", "0"), ("Flag before the name", "1"), ("Flag after the name", "2"), ("Flag and letters", "3"), ("Letters", "4")),
            S.Choice("Team sizes", "hud_panel_scoreboard_team_size_position", "How many are on each team, beside its score.", ("Off", "0"), ("On the left", "1"), ("On the right", "2")),

            S.Group("Names over players"),
            S.Toggle("Names", "hud_shownames", "The name of whoever you look at, and of your team."),
            S.Toggle("Health of your team", "hud_shownames_status", "Bars under their names.").If(Names),
            S.Slide("Size", "hud_shownames_fontsize", 5f, 16f, 1f, "How large the names are.", Whole).If(Names),
            S.Slide("How solid", "hud_shownames_alpha", 0.1f, 1f, 0.1f, "Lower lets you see through them.", Share).If(Names),
            S.Slide("Seen from", "hud_shownames_maxdistance", 2000f, 10000f, 500f, "Players farther away have no name.", Units).If(Names),
            S.Choice("Plain names", "hud_shownames_decolorize", "Drops the colors players put in their names.", ("Never", "0"), ("In team games", "1"), ("Always", "2")).If(Names),
            S.Choice("Countries", "hud_shownames_country", "Of players who chose to show one.",
                ("Off", "0"), ("Flag before the name", "1"), ("Flag above the name", "2"), ("Letters", "3")).If(Names),
            S.Toggle("Only near the crosshair", "hud_shownames_crosshairdistance", "Hides every other name.", "25", "0").If(Names),

            S.Group("Markers in the world"),
            S.Toggle("Markers", "cl_hidewaypoints", "Flags, control points and what your team points out.", "0", "1"),
            S.Toggle("With words", "g_waypointsprite_text", "Names instead of symbols.").If(Marks),
            S.Slide("Size", "g_waypointsprite_fontsize", 5f, 16f, 1f, "How large the words are.", Whole).If(Marks),
            S.Slide("How solid", "g_waypointsprite_alpha", 0.1f, 1f, 0.1f, "Lower lets you see through them.", Share).If(Marks),
            S.Slide("Kept from the edge", "g_waypointsprite_edgeoffset_bottom", 0f, 0.3f, 0.01f, "How far in from the edge of the screen they stop.", Share).Also("g_waypointsprite_edgeoffset_top g_waypointsprite_edgeoffset_left g_waypointsprite_edgeoffset_right").If(Marks),
            S.Toggle("Fade near the crosshair", "g_waypointsprite_crosshairfadealpha", "So they do not cover what you aim at.", "0.25", "1").If(Marks),

            S.Group("Damage numbers"),
            S.Toggle("Damage numbers", "cl_damagetext", "How much each of your hits did, where it landed."),
            S.Slide("Smallest", "cl_damagetext_size_min", 0f, 50f, 1f, "The size for a light hit.", Whole).If(Numbers),
            S.Slide("Largest", "cl_damagetext_size_max", 0f, 50f, 1f, "The size for a heavy hit.", Whole).If(Numbers),
            S.Toggle("Color by weapon", "cl_damagetext_color_per_weapon", "Otherwise all have the color below.").If(Numbers),
            Color("Color", "cl_damagetext_color", "Enter shows more.").If(() => Numbers() && S.Num("cl_damagetext_color_per_weapon") == 0f),
            S.Slide("Shown for", "cl_damagetext_alpha_lifetime", 1f, 5f, 0.5f, "How long until they are gone.", Secs).If(Numbers),
            S.Toggle("Hits on your own team", "cl_damagetext_friendlyfire", "Shows those too.").If(Numbers),

            S.Group("Messages"),
            S.Choice("Countries in the list of kills", "hud_panel_notify_country", "Of players who chose to show one.",
                ("Off", "0"), ("Flags outside the names", "1"), ("Flags beside the weapon", "2"), ("Letters", "3")),
            S.Choice("Country of who killed you", "hud_panel_killedby_country", "With their name, while the camera follows them.",
                ("Off", "0"), ("Flag before the name", "1"), ("Large flag", "2"), ("In words", "3")),
            S.Toggle("Kill streaks", "notification_show_sprees", "Says when somebody has several kills in a row."),
            S.Toggle("Streaks in the middle", "notification_show_sprees_center", "Your own, in large letters.").If(Sprees),
            S.Toggle("Streaks in the list of kills", "notification_show_sprees_info", "Everyone's, beside the kill.", "3", "0").If(Sprees),
            Note("More about each kill", "CHOICE", "FRAG FRAGGED TYPEFRAG TYPEFRAGGED FRAG_FIRE FRAGGED_FIRE FRAG_FREEZE FRAGGED_FREEZE", "The health, armor and ping of whoever killed you.", "2", "1"),
            S.Toggle("Where it happened", "notification_show_location", "Adds the place to kill messages."),
            Note("Capture times", "CHOICE", "CTF_CAPTURE_TIME CTF_CAPTURE_BROKEN CTF_CAPTURE_UNBROKEN", "How long a flag took, and the record.", "2", "1"),
            Note("Who took the flag", "CHOICE", "CTF_PICKUP_ENEMY CTF_PICKUP_ENEMY_TEAM CTF_PICKUP_ENEMY_NEUTRAL", "Names the player as well.", "2", "1"),
            Note("Players joining and leaving", "INFO", "JOIN_CONNECT QUIT_DISCONNECT QUIT_KICK_IDLING", "In the chat as well as the console.", "2", "1"),
            S.Toggle("Kills in the chat box", "notification_allow_chatboxprint", "What is in the list of kills appears in the chat too.", "2", "1"),
            Note("Powerups taken", "INFO", "POWERUP_INVISIBILITY POWERUP_SHIELD POWERUP_SPEED POWERUP_STRENGTH", "In the list of kills.", "1"),
            Note("Announcer counts you back in", "ANNCE", "NUM_RESPAWN_1 NUM_RESPAWN_2 NUM_RESPAWN_3 NUM_RESPAWN_4 NUM_RESPAWN_5 NUM_RESPAWN_6 NUM_RESPAWN_7 NUM_RESPAWN_8 NUM_RESPAWN_9 NUM_RESPAWN_10", "Three, two, one before you come back.", "2"),
            Note("Announcer calls streaks", "ANNCE", "KILLSTREAK_03 KILLSTREAK_05 KILLSTREAK_10 KILLSTREAK_15 KILLSTREAK_20 KILLSTREAK_25 KILLSTREAK_30", "Your own streaks, out loud.", "1"),
            Note("Announcer calls medals", "ANNCE", "ACHIEVEMENT_AIRSHOT ACHIEVEMENT_AMAZING ACHIEVEMENT_AWESOME ACHIEVEMENT_BOTLIKE ACHIEVEMENT_ELECTROBITCH ACHIEVEMENT_IMPRESSIVE ACHIEVEMENT_YODA", "Airshot, impressive and the others.", "1"),
        };
    }

    // ------------------------------------------------------------------------------------------------- mouse

    private static List<S> Mouse()
    {
        bool Faster() => S.Num("m_accelerate") > 1f;
        bool Pad() => S.Num("joy_enable") != 0f;
        static string Turn(float v) => $"{v:0}°/s";
        return new List<S>
        {
            S.Group("Mouse"),
            S.Slide("Speed", "sensitivity", 0.1f, 9.9f, 0.1f, "How far you turn for the same movement of your hand."),
            S.Toggle("Up is down", "m_pitch", "Moving the mouse forward looks down.", "-0.022", "0.022"),
            S.Toggle("Smooth movement", "m_filter", "Averages the last two readings. Steadier, and a little late."),

            S.Group("Acceleration"),
            S.Choice("Acceleration", "m_accelerate", "Fast movements turn you farther than slow ones. Most players leave it off.", ("Off", "1"), ("A little", "1.4"), ("Medium", "2"), ("Strong", "3"), ("Strongest", "4")),
            S.Slide("Starts at", "m_accelerate_minspeed", 0f, 10000f, 500f, "Slower movements are not changed.", Whole).If(Faster),
            S.Slide("Full at", "m_accelerate_maxspeed", 5000f, 20000f, 1000f, "Moving faster than this makes no more difference.", Whole).If(Faster),

            S.Group("Movement"),
            S.Toggle("Hold jump to keep jumping", "cl_movement_track_canjump", "Off means one press for every jump.", "0", "1"),
            S.Choice("Jump starts the jetpack", "cl_jetpack_jump", "Where there is one.", ("Never", "0"), ("In the air", "1"), ("Always", "2")),

            S.Group("Gamepad"),
            S.Toggle("Use a gamepad", "joy_enable", "Play and work the menus with one. Its buttons are set under Keys."),
            S.Slide("Turning speed", "cl_gamepad_look_h", 60f, 720f, 10f, "How fast you turn with the stick pushed all the way.", Turn).If(Pad),
            S.Slide("Looking up and down", "cl_gamepad_look_v", 60f, 720f, 10f, "The same, up and down. Slower is easier to aim with.", Turn).If(Pad),
            S.Slide("Fine aim", "cl_gamepad_curve", 1f, 4f, 0.25f, "Higher makes small movements of the stick gentler, and keeps full speed at the edge.").If(Pad),
            S.Toggle("Up is down", "cl_gamepad_invert", "Pushing the stick forward looks down.").If(Pad),
            S.Toggle("Swap the sticks", "cl_gamepad_swapsticks", "Move with the right one and look with the left.").If(Pad),
            S.Slide("Still zone for looking", "cl_gamepad_deadzone_look", 0f, 0.5f, 0.02f, "How far the stick moves before it counts. Raise it if the view drifts by itself.", Share).If(Pad),
            S.Slide("Still zone for moving", "cl_gamepad_deadzone_move", 0f, 0.5f, 0.02f, "The same for the other stick. Raise it if you walk by yourself.", Share).If(Pad),
            S.Slide("Vibration", "cl_gamepad_vibration", 0f, 1f, 0.1f, "When you are hit.", Share).If(Pad),

            S.Group("Menu"),
            S.Choice("Escape in match", VortexArena.Common.Menu.EscapeInMatch.Cvar, "What Escape opens while you play. Press it again to go back to the match.",
                ("Quick menu", VortexArena.Common.Menu.EscapeInMatch.QuickMenu), ("Main menu", VortexArena.Common.Menu.EscapeInMatch.MainMenu)),

            S.Group("Button hints"),
            S.Choice("Show keys for", VortexArena.Engine.Console.BindHints.ModeCvar, "The small keys at the bottom of the menus and in messages. Automatic follows what you used last.", ("What I use", "auto"), ("Keyboard", "keyboard"), ("Gamepad", "gamepad"), ("Nothing: no hints", "none")),
        };
    }

    // -------------------------------------------------------------------------------------------------- keys

    private List<S> Keys()
    {
        var presetOptions = new List<(string Label, string Value)>
        {
            ("Vortex Default", KeybindPresets.DefaultId),
            ("Classic Xonotic", KeybindPresets.ClassicId),
        };
        foreach (KeybindProfiles.SavedProfile profile in MenuState.ListKeybindProfiles())
            presetOptions.Add((profile.DisplayName, KeybindProfiles.ProfileOptionId(profile.Slug)));

        var l = new List<S>
        {
            S.Group("Presets"),
            new() { Type = S.Kind.Choice, Label = "Keybind preset", Help = "Switch between Vortex Default (E radial wheel, Q last weapon or offhand hook, Ctrl crouch, X best weapon), Classic Xonotic, or any of your saved personal keybind profiles.",
                Options = presetOptions,
                Get = () => MenuState.CurrentKeybindPreset(),
                Set = v => { MenuState.ApplyKeybindPreset(v); MenuState.SaveUserConfig(); } },
            new() { Type = S.Kind.Do, Label = "Saved keybind profiles", Help = "Save your current key bindings under a custom name, switch between personal profiles, or delete old ones. Saved under ~/XonData/keybinds/.",
                Get = () =>
                {
                    int n = MenuState.ListKeybindProfiles().Count;
                    return n == 0 ? "None saved" : n == 1 ? "1 saved" : $"{n} saved";
                },
                Open = OpenKeybindProfiles },
            new() { Type = S.Kind.Do, Label = "Customize weapon wheel", Help = "Configure the radial weapon wheel slices, layers, and layout presets.", Open = OpenWeaponWheelEditor },
            S.Button("Put every key back", "All of the keys below return to how they came.", () =>
                Host.Ask("Reset all key bindings?", "Every key binding returns to its default.",
                    ("Reset keys", () => { MenuState.ReloadDefaultBinds(); MenuState.SaveUserConfig(); MenuCommand.Run("-zoom; set _hud_showbinds_reload 1"); Changed(); }),
                    ("Keep mine", () => { }))),
            new() { Type = S.Kind.Do, Label = "Make your own command", Help = "Gives a key any console command, for example a line of team chat. Set its key at the end of this list.",
                Open = row => Host.Pick(row, Enumerable.Range(1, 32).Select(i => MenuState.Cvars.GetString($"userbind{i}_description") is { Length: > 0 } d ? d : $"{Localization.Tr("Custom command")} {i}").ToArray(), -1,
                    i => VxUserbindOverlay.Open(Host, $"userbind{i + 1}", () => { if (IsInstanceValid(this) && IsInsideTree()) Fill(); })) },
        };
        string group = "";
        foreach (QcKeyBinder.Entry e in QcKeyBinder.Functions())
        {
            if (e.Func.Length == 0) { if (e.Descr.Length > 0) group = e.Descr; continue; }
            if (group.Length > 0) { l.Add(S.Group(group)); group = ""; }
            l.Add(new S { Type = S.Kind.Key, Bind = e, Label = e.Descr.StartsWith('$') ? "" : e.Descr, Help = "Choose it, then press the key, mouse button or gamepad button you want. Esc, or Start on a gamepad, leaves it as it was." });
        }
        return l;
    }

    // ------------------------------------------------------------------------------------------------- other

    private List<S> Other()
    {
        List<LanguageEntry> spoken = Localization.LoadLanguages();
        int Now() => spoken.FindIndex(x => x.Id == MenuState.Cvars.GetString("prvm_language"));
        return new List<S>
        {
            S.Group("You"),
            S.Button("Name, model and colors", "How other players see you.", () => Host.Go("profile")),
            S.Button("Player Forge", "Design your own character.", () => Host.Go("forge")),
            new() { Type = S.Kind.Do, Label = "Language", Help = "The menu closes for a moment to change it.", Get = () => Now() is >= 0 and var at ? spoken[at].Localized : "English",
                Open = row => Host.Pick(row, spoken.Select(x => x.Percentage is "100%" or "" or null ? x.Localized : $"{x.Localized}  {x.Percentage}").ToArray(), Now(), i =>
                {
                    MenuState.Cvars.Set("_menu_prvm_language", spoken[i].Id);
                    MenuCommand.Run("prvm_language \"$_menu_prvm_language\"; menu_restart; menu_cmd languageselect");
                }) },

            S.Group("Screen"),
            S.Toggle("Clock", "showtime", "The time of day, in the lower right corner during a match."),
            S.Toggle("Date", "showdate", "Today's date, in the same place."),
            S.Toggle("Shadows under text", "r_textshadow", "Keeps the HUD readable over bright maps."),
            S.Toggle("Console key closes the console", "con_closeontoggleconsole", "Otherwise only Esc does."),
            S.Toggle("Smooth corrections", "cl_movement_errorcompensation", "When a server puts you somewhere else, the view glides there instead of jumping."),

            S.Group("More"),
            S.Button("Every classic setting", "The full settings of the old menu, including some that do nothing in this version.", () => Host.Menu?.Push(new DialogSettings())),
            S.Button("Look up any variable", "Every setting the game has, by its console name.", () => VxCvarListOverlay.Open(Host)),
            S.Button("Map editor", "What the map editor starts with.", () => VxEditorSettingsOverlay.Open(Host)),
            S.Button("Browse and Import…", "Choose a Radiant .map file to open in the map editor.", () => MenuCommand.Run("editor_import")),
            S.Button("Use the old menu", "Goes back to the classic menu.", () =>
                Host.Ask("Switch to the old menu?", "To come back here, open Settings there, then Misc, and press Use the Vortex menu.",
                    ("Switch", () => { VxServers.Save(Vx.StyleCvar, "classic"); MenuState.SaveUserConfig(); MenuCommand.Run("menu_restart"); }), ("Stay here", () => { }))),
            S.Button("Reset everything", "Puts all settings back to how they came. Yours are saved to a file first.", () =>
                Host.Ask("Reset all settings?", "Every setting returns to how it came. Your current config is saved to backup.cfg first.",
                    ("Reset everything", () => MenuState.FactoryReset()),
                    ("Keep mine", () => { }))),
            S.Button("Import from Xonotic…", "Brings over your settings, keys, favorite servers and identity key.", () => Host.Go("migrate")),
        };
    }

    // --------------------------------------------------------------------------------------------- developer

    private List<S> Developer()
    {
        static string MsOrOff(float v) => v <= 0.01f ? Localization.Tr("Off") : $"{v:0} ms";
        static string JitterOrOff(float v) => v <= 0.01f ? Localization.Tr("Off") : $"±{v:0} ms";
        static string PctOrOff(float v) => v <= 0.01f ? Localization.Tr("Off") : $"{v:0}%";
        static string Ms(float v) => $"{v:0} ms";

        bool ProfilerOn() => S.Num(HitchProfilerCvars.FrameProfiler) > 0f;
        bool HitchOn() => S.Num(HitchProfilerCvars.HitchDetect) != 0f;

        static void OpenUserSubfolder(string subfolder)
        {
            string sentinel = UserPaths.Resolve($"{subfolder}/.open");
            string dir = System.IO.Path.GetDirectoryName(sentinel) ?? UserPaths.BaseDir;
            System.IO.Directory.CreateDirectory(dir);
            OS.ShellOpen(dir);
        }

        return new List<S>
        {
            S.Group(DeveloperSettingsCatalog.SectionFrameProfiler),
            S.Choice("Frame profiler overlay", HitchProfilerCvars.FrameProfiler,
                "Shows the live frame-time graph, GC/alloc rate, and records per-frame CSV + session logs to ~/XonData/logs/. Verbose also records streaming asset build events.",
                ("Off", "0"), ("Overlay & log", "1"), ("Verbose (+stream)", "2")),
            S.Toggle("Expanded live scope tree", HitchProfilerCvars.Expanded,
                "Shows the top live per-scope timings and rolling baselines beneath the profiler graph (also toggled anywhere with Ctrl+F11).").If(ProfilerOn),
            S.Toggle("Show FPS counter", "showfps", "Displays rendered frames per second in the lower right corner during a match.").Also("cl_showfps"),
            S.Toggle("Show ping readout", "showping", "Displays live round-trip ping (including simulated fake lag) above the frame rate.").Also("cl_showping"),
            S.Toggle("Show world position", "showposition", "Displays your current Quake-unit map coordinates (x y z) on screen.").Also("cl_showposition"),
            S.Toggle("Show netgraph", "shownetgraph", "Shows a live graph of packet sizes and network timing."),
            S.Toggle("Render CPU / GPU timing", HitchProfilerCvars.RenderTime,
                "Measures render-thread CPU and GPU timings per frame. Synchronizes the main and render threads twice per frame — keep off for raw FPS numbers, turn on to attribute GPU vs. present hitches."),
            S.Toggle("Sampling watchdog thread", HitchProfilerCvars.Watchdog,
                "Runs a low-overhead background thread that samples the active scope during over-budget frames to catch stalls in unscoped code."),
            S.Button("Capture profiler snapshot",
                "Immediately emits a steady-state frame-time and per-scope snapshot into ~/XonData/logs/session-*.log and flushes to disk.",
                () => Client.FrameProfiler.Instance?.CaptureSnapshotNow()),
            S.Button("Dump forensic ring buffer",
                "Writes the last 240 frames (with top scopes, GC, draw calls, and pipeline compiles) to ~/XonData/frameprofile_ring.csv.",
                () => Client.FrameProfiler.Instance?.RequestRingDump()),

            S.Group(DeveloperSettingsCatalog.SectionHitchDetection),
            S.Toggle("Hitch detection", HitchProfilerCvars.HitchDetect,
                "Detects frame spikes exceeding both the millisecond floor and the rolling median multiplier. Works passively with near-zero overhead even while the profiler overlay is off."),
            S.Toggle("Quiet hitch file logging", HitchProfilerCvars.HitchLog,
                "Silently records structured JSONL hitch events to ~/XonData/logs/hitches-latest.jsonl and hitches-latest-summary.json so debugging agents can inspect hitches without console spam.").If(HitchOn),
            S.Toggle("Print hitches to console", HitchProfilerCvars.HitchConsole,
                "Also prints [hitch ...] lines to the in-game console. Off by default so the console stays clean while quiet file logging remains active.").If(HitchOn),
            S.Toggle("On-screen hitch alert flash", HitchProfilerCvars.Alert,
                "Briefly flashes HITCH <ms> <class> over the profiler graph whenever a severe hitch (>= 2x threshold) occurs.").If(HitchOn),
            S.Slide("Hitch threshold (ms)", HitchProfilerCvars.HitchMs, 4f, 100f, 1f,
                "Minimum frame duration in milliseconds before a frame can be flagged as a hitch. Default 12 ms.", Ms).If(HitchOn),
            S.Slide("Hitch spike multiplier", HitchProfilerCvars.HitchFactor, 1.2f, 5.0f, 0.1f,
                "A frame must also exceed this multiple of the rolling median frame time to count as a hitch. Default 1.8x.", Times).If(HitchOn),
            S.Slide("Hitch collapse window", HitchProfilerCvars.HitchWindow, 0.2f, 5.0f, 0.2f,
                "Consecutive hitches of the same class within this window collapse into a single summary run in the session log. Default 1.0 s.", Secs).If(HitchOn),
            S.Toggle("Post-hitch movement hold", "cl_movement_hitch_hold",
                "Holds client reconciliation briefly after a local frame hitch to prevent harsh camera snapping on single-frame stalls."),
            S.Button("Flush hitch logs now",
                "Flushes ~/XonData/logs/hitches-latest.jsonl, hitches-latest-summary.json, and active session logs to disk immediately.",
                () => Client.FrameProfiler.Instance?.FlushLogsNow()),
            S.Button("Open logs folder",
                "Opens ~/XonData/logs/ (quiet hitch JSONL files and FrameProfiler session logs) in your system file manager.",
                () => OpenUserSubfolder("logs")),

            S.Group(DeveloperSettingsCatalog.SectionNetworkSim),
            new()
            {
                Type = S.Kind.Choice,
                Label = "Fake lag preset",
                Help = "Quick presets for local ping, jitter, and packet loss testing. Applies immediately to local listen-server loopback and remote client connections.",
                Options = new()
                {
                    ("Off (0 ms)", NetLagCvars.PresetOff),
                    ("40 ms (broadband)", NetLagCvars.Preset40Ms),
                    ("80 ms (typical online)", NetLagCvars.Preset80Ms),
                    ("150 ms (high ping)", NetLagCvars.Preset150Ms),
                    ("Poor Wi-Fi (120 ms + jitter + loss)", NetLagCvars.PresetPoorWifi),
                },
                Get = () => NetLagCvars.DetectPreset(NetLagCvars.ReadConfig(MenuState.Cvars)),
                Set = v => { NetLagCvars.ApplyPreset(MenuState.Cvars, v); Changed(); },
            },
            S.Slide("Simulated ping (RTT)", NetLagCvars.FakeLag, 0f, 500f, 5f,
                "Adds synthetic round-trip latency in milliseconds (split evenly across outgoing and incoming packets). Also controllable via net_fakelag or cl_netlocalping. Zero overhead when Off.", MsOrOff),
            S.Slide("Latency jitter", NetLagCvars.FakeLagJitter, 0f, 150f, 5f,
                "Random +/- latency variation added to simulated ping (net_fakelag_jitter). Useful for testing interpolation and prediction stability on unstable connections.", JitterOrOff),
            S.Slide("Packet loss (both ways)", NetLagCvars.FakeLoss, 0f, 50f, 1f,
                "Drops this percentage of unreliable packets in both directions (net_fakeloss). Reliable control/handshake packets are delayed instead of dropped so connections stay alive.", PctOrOff),
            S.Slide("Outgoing packet loss", NetLagCvars.FakeLossSend, 0f, 50f, 1f,
                "Drops this percentage of outgoing unreliable client packets (net_fakeloss_send) to test input redundancy and prediction.", PctOrOff),
            S.Slide("Incoming packet loss", NetLagCvars.FakeLossReceive, 0f, 50f, 1f,
                "Drops this percentage of incoming unreliable server snapshots (net_fakeloss_receive) to test interpolation under loss.", PctOrOff),
            S.Slide("Duplicate packets", NetLagCvars.FakeDuplicate, 0f, 25f, 1f,
                "Duplicates this percentage of unreliable packets with a small extra delay (net_fakeduplicate) to test sequence deduplication.", PctOrOff),
            S.Toggle("Net input pipeline trace", "net_input_trace",
                "Logs periodic [nettrace] diagnostics covering client push/send, server recv/enq/batch, ENet throttle/loss/RTT, and reconciliation error."),
            S.Choice("Client send rate", "cl_netfps",
                "Rate at which the client transmits input datagrams to the server. 64 Hz matches the standard server tick rate.",
                ("32 Hz", "32"), ("64 Hz", "64"), ("72 Hz", "72"), ("128 Hz", "128")),
            S.Toggle("Motion trace CSV", "cl_motion_trace",
                "Writes a per-frame motion-timeline CSV for smoothness and wobble analysis."),

            S.Group(DeveloperSettingsCatalog.SectionConsole),
            S.Toggle("Autocomplete suggestion drawer", "con_autocomplete_drawer",
                "Shows a floating fuzzy-matched list of cvars and commands above the console input while typing."),
            S.Choice("Console timestamps", "con_timestamps",
                "Prefixes each console line with its local arrival time (con_timestamps).",
                ("Off", "0"), ("Seconds", "1"), ("Milliseconds", "2")),
            S.Toggle("Side live inspector panel", "con_inspector",
                "Shows live frame, network, and quick-cvar panels beside the console output (also toggled with Ctrl+I)."),
            S.Toggle("Pinned watches & macros bar", "con_watchbar",
                "Shows the compact strip of pinned cvar watches (pin/unpin) and one-click macro buttons (macro/unmacro) above the console input."),
            S.Slide("Console emblem opacity", "scr_conlogo_alpha", 0f, 1f, 0.02f,
                "Opacity of the Vortex Arena emblem drawn behind the console text.", Share),
            S.Button("Clear pinned console watches",
                "Clears all watches stored in con_watches.",
                () => VxServers.Save(ConsolePins.WatchesCvar, "")),
            S.Button("Clear console macros",
                "Clears all macro buttons stored in con_macros.",
                () => VxServers.Save(ConsolePins.MacrosCvar, "")),

            S.Group(DeveloperSettingsCatalog.SectionScreenshotsAndDev),
            S.Toggle("Screenshot comments prompt", ScreenshotComments.CvarName,
                "After taking a screenshot (F12 or `screenshot`), opens a lightweight overlay to type a developer note saved to a paired <basename>.txt file next to the image in ~/XonData/screenshots/."),
            new()
            {
                Type = S.Kind.Choice,
                Label = "Screenshot format",
                Help = "Image format written by F12 / `screenshot` (scr_screenshot_jpeg and scr_screenshot_png).",
                Options = new() { ("JPEG", "jpg"), ("PNG", "png"), ("TGA", "tga") },
                Get = () => S.Num("scr_screenshot_jpeg") != 0f ? "jpg" : S.Num("scr_screenshot_png") != 0f ? "png" : "tga",
                Set = v =>
                {
                    VxServers.Save("scr_screenshot_jpeg", v == "jpg" ? "1" : "0");
                    VxServers.Save("scr_screenshot_png", v == "png" ? "1" : "0");
                },
            },
            S.Button("Open screenshots folder",
                "Opens ~/XonData/screenshots/ (captured screenshots and their paired .txt comment files) in your system file manager.",
                () => OpenUserSubfolder("screenshots")),
            S.Choice("Developer log verbosity", "developer",
                "Controls verbose diagnostic logging in the console (0 = standard, 1 = developer, 2 = verbose).",
                ("Off (0)", "0"), ("Standard (1)", "1"), ("Verbose (2)", "2")),
            S.Toggle("Camera frustum error probe", "r_debug_frustum_probe",
                "Checks every current camera frustum per frame to diagnose Godot light-culler prepare_camera errors."),
            S.Button("Look up any cvar",
                "Opens the full searchable console variable browser.",
                () => VxCvarListOverlay.Open(Host)),
        };
    }
}

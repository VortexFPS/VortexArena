using System;
using System.Collections.Generic;
using System.Globalization;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;

namespace VortexArena.Legacy;

/// <summary>
/// Which of the player's settings mean the same in stock Xonotic and may therefore reach a session on a stock
/// server: how the picture, the HUD, the crosshair, the chat and the player's own controls behave. The session
/// has its own cvar store, so everything else (what the server or its program set, the network, prediction,
/// files, this game's own renderer) stays apart. Audio volumes are <see cref="LegacyAudioCvars"/>.
/// </summary>
public static class LegacyPlayerCvars
{
    private static readonly string[] Families =
        { "cl_", "crosshair", "hud_", "con_chat", "con_notify", "notification_", "g_waypointsprite_", "m_accelerate" };

    private static readonly HashSet<string> Single = new(StringComparer.Ordinal)
    {
        "sensitivity", "m_pitch", "m_yaw", "m_filter", "in_pitch_min", "in_pitch_max", "fov", "v_idlescale",
        "_cl_name", "name", "_cl_color", "_cl_playermodel", "playermodel", "_cl_playerskin", "playerskin",
        "_cl_rate", "rate", "_cl_rate_burstsize", "rate_burstsize",
        "showfps", "showtime", "showdate", "showspeed", "showtopspeed", "showsound", "showblur", "showtex", "shownetgraph",
        "con_closeontoggleconsole",
        "cl_movement_track_canjump", "cl_movement_errorcompensation", "cl_physics",
        "cl_allow_uidtracking", "cl_allow_uid2name", "cl_allow_uidranking",
        "chase_back", "chase_up", "chase_overhead", "chase_pitchangle",
        "r_drawviewmodel", "r_drawexteriormodel", "r_bloom", "r_coronas", "r_coronas_occlusionquery", "r_motionblur", "r_damageblur",
        "r_drawparticles", "r_drawparticles_drawdistance", "r_drawdecals", "r_drawdecals_drawdistance", "r_textshadow",
        "r_sky", "r_water", "r_water_resolutionmultiplier",
    };

    // String-typed identity cvars whose values may legitimately transition between numeric and non-numeric text
    // (for example, renaming from "123" to "Alice").
    private static readonly HashSet<string> StringTyped = new(StringComparer.OrdinalIgnoreCase)
    {
        "_cl_name", "name", "_cl_playermodel", "playermodel",
    };

    // Key client gameplay cvars replicated to a Xonotic server via `sendcvar` / `sentcvar`.
    private static readonly string[] ReplicatedGameplay =
    {
        "cl_weaponpriority*", "cl_autoswitch*", "cl_gunalign", "cl_allow_uid*", "cl_noantilag", "cl_physics",
        "cl_movement_track_canjump", "cl_weaponimpulsemode", "cl_unpress_attack_on_weapon_switch",
        "cl_unpress_zoom_on_death", "cl_unpress_zoom_on_spawn", "cl_unpress_zoom_on_weapon_switch",
        "cl_clippedspectating", "cl_jetpack_jump", "cl_dodging*", "cl_buffs_autoreplace",
        "cl_handicap*", "cl_gentle*", "cl_simple_items", "cl_autoscreenshot", "cl_autotaunt",
        "cl_damagetext*", "cl_nade_type", "cl_pokenade_type", "cl_vaporizerbeam",
    };

    // Inside the cl_ family: network, prediction, engine, file and bookkeeping settings, whose values here are
    // about this game's own client. A name ending in * stands for everything that starts with it.
    private static readonly string[] Private =
    {
        "cl_movement*", "cl_net*", "cl_maxfps*", "cl_minfps*", "cl_maxidlefps", "cl_maxphysicsframes*", "cl_port", "cl_curl*",
        "cl_capturevideo*", "cl_startdemos", "cl_autodemo*", "cl_demo*", "cl_nopred", "cl_nolerp", "cl_nodelta", "cl_lerp*",
        "cl_iplog*", "cl_world*", "cl_forwardspeed", "cl_backspeed", "cl_sidespeed", "cl_upspeed", "cl_yawspeed", "cl_pitchspeed",
        "cl_movespeedkey", "cl_anglespeedkey", "cl_areagrid*", "cl_gameplayfix*", "cl_csqc*", "cl_serverextension*",
        "cl_joinbeforedownloads*", "cl_db_*", "cl_firststart", "cl_startcount", "cl_matchcount", "cl_physics", "cl_lockview",
        "cl_orthoview*", "cl_prydoncursor*", "cl_readpicture*", "cl_video*", "cl_allow_uid*", "cl_rate*", "cl_engine*",
        "cl_allow_mods", "cl_menu*",
    };

    /// <summary>What the player wears on a stock server while their own model is one that such a server lacks.</summary>
    public const string LegacyModel = "_cl_legacy_playermodel";
    public const string LegacySkin = "_cl_legacy_playerskin";

    /// <summary>
    /// Separate third-person toggle for stock Xonotic servers, decoupled from Vortex Arena's native
    /// over-the-shoulder <c>chase_active</c> so enabling native third-person never breaks the view on a
    /// legacy server, while still allowing legacy third-person to be configured in the menu and persisted.
    /// </summary>
    public const string LegacyChaseActive = "legacy_chase_active";

    /// <summary>Whether <paramref name="name"/> is the player's legacy third-person toggle.</summary>
    public static bool IsLegacyChase(string name) =>
        name.Equals(LegacyChaseActive, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="name"/> is the legacy session's <c>chase_active</c> cvar.</summary>
    public static bool IsSessionChaseActive(string name) =>
        name.Equals("chase_active", StringComparison.OrdinalIgnoreCase);

    /// <summary>Copies the player's <see cref="LegacyChaseActive"/> into the session's <c>chase_active</c> (never native <c>chase_active</c>).</summary>
    public static bool CopyChase(ICvarService player, ICvarService session)
    {
        if (!player.Has(LegacyChaseActive) || !session.Has("chase_active")) return false;
        return Put(session, "chase_active", player.GetString(LegacyChaseActive));
    }

    /// <summary>
    /// Copies a legacy session's <c>chase_active</c> change (e.g. pressing the third-person toggle bind or
    /// running <c>chase_active 1</c> in the legacy console) back to <see cref="LegacyChaseActive"/> without
    /// altering native <c>chase_active</c>.
    /// </summary>
    public static bool ReturnChase(ICvarService session, ICvarService player, string name)
    {
        if (!IsSessionChaseActive(name) || !session.Has(name) || !player.Has(LegacyChaseActive)) return false;
        return Put(player, LegacyChaseActive, session.GetString(name));
    }

    /// <summary>
    /// The model and skin to show on a stock server: the player's own pick, or, when that is a Player Forge
    /// character (nobody there has it), <see cref="LegacyModel"/> and <see cref="LegacySkin"/>.
    /// </summary>
    public static (string Model, string Skin) Appearance(ICvarService player)
    {
        bool own = !UsesLegacyModel(player);
        string model = player.GetString(own ? "_cl_playermodel" : LegacyModel);
        string skin = player.GetString(own ? "_cl_playerskin" : LegacySkin);
        // A console slip must not bring the character back that this is here to replace.
        if (model.Length == 0 || SpawnSystem.IsForgeModel(model)) model = "models/player/erebus.iqm";
        return (model, skin.Length == 0 ? "0" : skin);
    }

    /// <summary>Whether the player's own model is one that a stock server does not have.</summary>
    public static bool UsesLegacyModel(ICvarService player) =>
        player.GetString("_cl_playermodel") is var model && (model.Length == 0 || SpawnSystem.IsForgeModel(model));

    /// <summary>Whether this setting decides what <see cref="Appearance"/> gives (or is another name of one that does).</summary>
    public static bool IsAppearance(string name) =>
        name.ToLowerInvariant() is "_cl_playermodel" or "playermodel" or "_cl_playerskin" or "playerskin" or LegacyModel or LegacySkin;

    /// <summary>Puts <see cref="Appearance"/> into a session, under every name it has there.</summary>
    /// <returns>True if one of the session's values was changed.</returns>
    public static bool CopyAppearance(ICvarService player, ICvarService session)
    {
        (string model, string skin) = Appearance(player);
        bool changed = false;
        foreach ((string name, string value) in new[]
                 { ("_cl_playermodel", model), ("playermodel", model), ("_cl_playerskin", skin), ("playerskin", skin) })
            changed |= Put(session, name, value);
        return changed;
    }

    /// <summary>
    /// A model or skin chosen inside the session goes back to the setting it stands for, so the choice of a Forge
    /// character survives a visit to a stock server.
    /// </summary>
    public static bool ReturnAppearance(ICvarService session, ICvarService player, string name)
    {
        string own = name.ToLowerInvariant() switch
        {
            "_cl_playermodel" or "playermodel" => "_cl_playermodel",
            "_cl_playerskin" or "playerskin" => "_cl_playerskin",
            _ => "",
        };
        if (own.Length == 0 || !session.Has(name)) return false;
        string target = !UsesLegacyModel(player) ? own : own == "_cl_playermodel" ? LegacyModel : LegacySkin;
        return Put(player, target, session.GetString(name));
    }

    public static bool IsPlayerSetting(string name)
    {
        name = name.ToLowerInvariant();
        if (Single.Contains(name)) return true;
        foreach (string entry in Private)
            if (entry[^1] == '*' ? name.StartsWith(entry[..^1], StringComparison.Ordinal) : name == entry)
                return false;
        foreach (string family in Families)
            if (name.StartsWith(family, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="name"/> is a replicated gameplay cvar that should be pushed to a connected
    /// legacy server via <c>sendcvar</c> whenever the player changes it in the settings menu.
    /// </summary>
    public static bool IsReplicatedGameplayCvar(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        string lower = name.ToLowerInvariant();
        foreach (string entry in ReplicatedGameplay)
            if (entry[^1] == '*' ? lower.StartsWith(entry[..^1], StringComparison.Ordinal) : lower == entry)
                return true;
        return false;
    }

    /// <summary>Copies one setting into the session, if it is the player's, the session knows it and it is plain text.</summary>
    /// <returns>True if the session's value was changed.</returns>
    public static bool Copy(ICvarService player, ICvarService session, string name) =>
        CopyAs(player, session, name, name);

    /// <summary>
    /// Copies one setting from <paramref name="sourceName"/> in <paramref name="source"/> to
    /// <paramref name="targetName"/> in <paramref name="target"/> (used for virtual aliases like
    /// <c>name</c> &lt;-&gt; <c>_cl_name</c> and <c>showfps</c> &lt;-&gt; <c>cl_showfps</c>).
    /// </summary>
    public static bool CopyAs(ICvarService source, ICvarService target, string sourceName, string targetName)
    {
        if ((!IsPlayerSetting(sourceName) && !IsPlayerSetting(targetName)) || !source.Has(sourceName))
            return false;
        return Put(target, targetName, source.GetString(sourceName));
    }

    private static bool Put(ICvarService target, string targetName, string value)
    {
        if (!target.Has(targetName)) return false;
        string old = target.GetString(targetName);
        if (value == old || value.Length > 512) return false;
        // The server's program may paste a value into a console line, so nothing that could end or expand one.
        foreach (char c in value)
            if (c < ' ' || c is '"' or ';' or '$' or '\\') return false;
        // A number stays a number (except string-typed identity cvars like player name / model):
        // a slip in the console must not turn the view or the mouse to 0.
        if (!StringTyped.Contains(targetName) && IsNumber(old) && !IsNumber(value)) return false;
        target.Set(targetName, value);
        return true;
    }

    private static bool IsNumber(string text) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float number) && float.IsFinite(number);
}

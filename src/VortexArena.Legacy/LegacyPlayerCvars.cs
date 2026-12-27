using System;
using System.Collections.Generic;
using System.Globalization;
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
        { "cl_", "crosshair", "hud_", "chase_", "con_chat", "con_notify", "notification_", "g_waypointsprite_", "m_accelerate" };

    private static readonly HashSet<string> Single = new(StringComparer.Ordinal)
    {
        "sensitivity", "m_pitch", "m_yaw", "m_filter", "fov", "v_idlescale", "_cl_color", "_cl_playermodel", "_cl_playerskin",
        "r_drawviewmodel", "r_drawexteriormodel", "r_bloom", "r_coronas", "r_coronas_occlusionquery", "r_motionblur", "r_damageblur",
        "r_drawparticles", "r_drawparticles_drawdistance", "r_drawdecals", "r_drawdecals_drawdistance", "r_textshadow",
        "r_sky", "r_water", "r_water_resolutionmultiplier",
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

    /// <summary>Copies one setting into the session, if it is the player's, the session knows it and it is plain text.</summary>
    /// <returns>True if the session's value was changed.</returns>
    public static bool Copy(ICvarService player, ICvarService session, string name)
    {
        if (!IsPlayerSetting(name) || !player.Has(name) || !session.Has(name)) return false;
        string value = player.GetString(name), old = session.GetString(name);
        if (value == old || value.Length > 512) return false;
        // The server's program may paste a value into a console line, so nothing that could end or expand one.
        foreach (char c in value)
            if (c < ' ' || c is '"' or ';' or '$' or '\\') return false;
        // A number stays a number: a slip in the console must not turn the view or the mouse to 0.
        if (IsNumber(old) && !IsNumber(value)) return false;
        session.Set(name, value);
        return true;
    }

    private static bool IsNumber(string text) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float number) && float.IsFinite(number);
}

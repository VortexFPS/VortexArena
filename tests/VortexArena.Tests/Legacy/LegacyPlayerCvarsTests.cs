using VortexArena.Engine.Simulation;
using VortexArena.Legacy;
using Xunit;

namespace VortexArena.Tests.Legacy;

public class LegacyPlayerCvarsTests
{
    [Theory]
    [InlineData("fov")]
    [InlineData("sensitivity")]
    [InlineData("_cl_name")]
    [InlineData("name")]
    [InlineData("_cl_color")]
    [InlineData("_cl_playermodel")]
    [InlineData("playermodel")]
    [InlineData("_cl_playerskin")]
    [InlineData("playerskin")]
    [InlineData("_cl_rate")]
    [InlineData("rate")]
    [InlineData("m_filter")]
    [InlineData("m_accelerate")]
    [InlineData("m_accelerate_power")]
    [InlineData("m_accelerate_natural_strength")]
    [InlineData("in_pitch_min")]
    [InlineData("in_pitch_max")]
    [InlineData("showfps")]
    [InlineData("cl_movement_track_canjump")]
    [InlineData("cl_physics")]
    [InlineData("cl_allow_uidtracking")]
    [InlineData("cl_allow_uid2name")]
    [InlineData("cl_zoomfactor")]
    [InlineData("cl_weaponpriority")]
    [InlineData("cl_hitsound")]
    [InlineData("cl_simple_items")]
    [InlineData("cl_particles_quality")]
    [InlineData("crosshair")]
    [InlineData("crosshair_size")]
    [InlineData("hud_panel_radar_pos")]
    [InlineData("con_chatsound")]
    [InlineData("chase_back")]
    [InlineData("chase_up")]
    [InlineData("chase_overhead")]
    [InlineData("chase_pitchangle")]
    [InlineData("r_drawviewmodel")]
    [InlineData("CL_ZoomFactor")]
    public void ThePlayersOwnSettingsCross(string name) => Assert.True(LegacyPlayerCvars.IsPlayerSetting(name));

    [Theory]
    [InlineData("sv_gravity")]
    [InlineData("g_balance_vortex_primary_damage")]
    [InlineData("vid_width")]
    [InlineData("vid_samples")]
    [InlineData("gl_picmip")]
    [InlineData("r_viewscale")]        // already applied to the whole window
    [InlineData("v_brightness")]       // the same
    [InlineData("chase_active")]       // native 3P is decoupled from legacy mode (uses legacy_chase_active)
    [InlineData("chase_right")]
    [InlineData("chase_shoulder")]
    [InlineData("chase_aim_converge")]
    [InlineData("chase_muzzle_indicator")]
    [InlineData("chase_smooth")]
    [InlineData("cl_movement")]
    [InlineData("cl_netfps")]
    [InlineData("cl_maxfps")]
    [InlineData("cl_autodemo")]
    [InlineData("cl_forwardspeed")]
    [InlineData("cl_startcount")]
    [InlineData("rcon_password")]
    [InlineData("con_logfile")]
    [InlineData("legacy_data")]
    public void EverythingElseStays(string name) => Assert.False(LegacyPlayerCvars.IsPlayerSetting(name));

    [Theory]
    [InlineData("cl_weaponpriority", true)]
    [InlineData("cl_weaponpriority0", true)]
    [InlineData("cl_autoswitch", true)]
    [InlineData("cl_autoswitch_blacklist", true)]
    [InlineData("cl_gunalign", true)]
    [InlineData("cl_allow_uid2name", true)]
    [InlineData("cl_allow_uidtracking", true)]
    [InlineData("cl_noantilag", true)]
    [InlineData("cl_physics", true)]
    [InlineData("cl_movement_track_canjump", true)]
    [InlineData("sensitivity", false)]
    [InlineData("fov", false)]
    [InlineData("rcon_password", false)]
    public void IdentifiesReplicatedGameplayCvars(string name, bool expected) =>
        Assert.Equal(expected, LegacyPlayerCvars.IsReplicatedGameplayCvar(name));

    [Fact]
    public void StringIdentityCvarsCanChangeFromNumericToText()
    {
        var player = new CvarService();
        var session = new CvarService();
        player.Register("_cl_name", "Alice");
        session.Register("_cl_name", "123");

        Assert.True(LegacyPlayerCvars.Copy(player, session, "_cl_name"));
        Assert.Equal("Alice", session.GetString("_cl_name"));
    }

    [Theory]
    [InlineData("crosshair_size", "0.4", "0.6", true)]
    [InlineData("cl_zoomfactor", "5", "", false)]
    [InlineData("cl_zoomfactor", "5", "fast", false)]
    [InlineData("cl_zoomfactor", "5", "NaN", false)]
    [InlineData("hud_panel_chat_pos", "0 0.7", "0.1 0.6", true)]
    [InlineData("cl_weaponpriority", "vortex", "arc; quit", false)]
    [InlineData("cl_weaponpriority", "vortex", "$rcon_password", false)]
    [InlineData("cl_weaponpriority", "vortex", "arc\nquit", false)]
    [InlineData("sv_gravity", "800", "100", false)]
    public void CopiesPlainValuesOnly(string name, string before, string chosen, bool copied)
    {
        var player = new CvarService();
        var session = new CvarService();
        player.Register(name, chosen);
        session.Register(name, before);

        Assert.Equal(copied, LegacyPlayerCvars.Copy(player, session, name));
        Assert.Equal(copied ? chosen : before, session.GetString(name));
    }

    [Fact]
    public void FollowsAChangeAndTheWayBackToTheDefault()
    {
        var player = new CvarService();
        var session = new CvarService();
        player.Register("cl_zoomfactor", "5");
        session.Register("cl_zoomfactor", "5");
        player.Changed += name => LegacyPlayerCvars.Copy(player, session, name);

        player.Set("cl_zoomfactor", "8");
        Assert.Equal("8", session.GetString("cl_zoomfactor"));
        player.ResetToDefault("cl_zoomfactor");
        Assert.Equal("5", session.GetString("cl_zoomfactor"));
    }

    [Fact]
    public void NeverAddsASettingTheSessionDoesNotKnow()
    {
        var player = new CvarService();
        var session = new CvarService();
        player.Register("cl_newthing", "1");

        Assert.False(LegacyPlayerCvars.Copy(player, session, "cl_newthing"));
        Assert.False(session.Has("cl_newthing"));
    }

    [Fact]
    public void NativeChaseActiveIsDecoupledFromLegacyWhileLegacyChaseActiveSyncsBothWays()
    {
        var player = new CvarService();
        var session = new CvarService();
        player.Register("chase_active", "1");
        player.Register(LegacyPlayerCvars.LegacyChaseActive, "0");
        player.Register("chase_back", "48");
        player.Register("chase_up", "24");
        player.Register("chase_right", "18");

        session.Register("chase_active", "0");
        session.Register("chase_back", "48");
        session.Register("chase_up", "24");

        // Seeding copies legacy_chase_active (0), NOT native chase_active (1).
        Assert.False(LegacyPlayerCvars.Copy(player, session, "chase_active"));
        session.Set("chase_active", "1");
        Assert.True(LegacyPlayerCvars.CopyChase(player, session));
        Assert.Equal("0", session.GetString("chase_active"));

        using var sync = new LegacyCvarSync(player, session);

        // Toggling native chase_active or Vortex-only chase_right does not affect the legacy session.
        player.Set("chase_active", "0");
        player.Set("chase_active", "1");
        player.Set("chase_right", "32");
        Assert.Equal("0", session.GetString("chase_active"));
        Assert.False(session.Has("chase_right"));

        // Toggling legacy_chase_active in the menu reaches the legacy session's chase_active without altering native chase_active.
        player.Set(LegacyPlayerCvars.LegacyChaseActive, "1");
        Assert.Equal("1", session.GetString("chase_active"));
        Assert.Equal("1", player.GetString("chase_active"));

        // Toggling chase_active inside the legacy session updates legacy_chase_active, leaving native chase_active untouched.
        session.Set("chase_active", "0");
        Assert.Equal("0", player.GetString(LegacyPlayerCvars.LegacyChaseActive));
        Assert.Equal("1", player.GetString("chase_active"));

        // Shared camera distance & height still sync cleanly in both directions.
        player.Set("chase_back", "72");
        player.Set("chase_up", "30");
        Assert.Equal("72", session.GetString("chase_back"));
        Assert.Equal("30", session.GetString("chase_up"));

        session.Set("chase_back", "60");
        Assert.Equal("60", player.GetString("chase_back"));
    }
}

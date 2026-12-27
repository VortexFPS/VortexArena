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
    [InlineData("chase_active")]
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
}

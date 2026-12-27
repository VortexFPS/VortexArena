using VortexArena.Common.Gameplay;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The "Other players" settings: which model and colours the local player sees on enemies and team mates, in
/// free-for-all and team games, and how they sit on top of Xonotic's cl_forceplayermodels / cl_forceplayercolors.
/// </summary>
public class OtherPlayersAppearanceTests
{
    private const string Vesper = "models/player/forge/vesper.iqm";
    private const string HighVis = "models/player/forge/highvis.iqm";
    private const string Nyx = "models/player/nyx.iqm";
    private const int Red = 4, Blue = 13, Spectator = CsqcModelAppearance.NumSpectator;

    private static readonly OtherPlayerMatch Ffa = new(false, false, 0, 0);
    private static readonly OtherPlayerMatch TeamGame = new(true, false, 2, Red);

    private static int TeamPaint(int team) => 1024 + 17 * team;

    private static OtherPlayerSettings Settings(params (string Name, string Value)[] cvars)
    {
        var all = cvars.ToDictionary(c => c.Name, c => c.Value);
        return OtherPlayerSettings.Read(name => all.GetValueOrDefault(name));
    }

    private static OtherPlayerState Them(int team = 0, int entity = 3, int? colormap = null) =>
        new(entity, false, team, Vesper, 0, colormap ?? (team > 0 ? TeamPaint(team) : 1024 + 0x25));

    private static OtherPlayerState Me(int team = 0) =>
        new(1, true, team, Vesper, 0, team > 0 ? TeamPaint(team) : 1024 + 0x61);

    private static OtherPlayerAppearance Look(
        OtherPlayerSettings set, OtherPlayerMatch match, OtherPlayerState who, Func<string, bool>? usable = null) =>
        CsqcModelAppearance.ResolveOtherPlayerAppearance(set, match, who, usable);

    // ---- who is who ------------------------------------------------------------------------------------------------

    [Fact]
    public void Relations()
    {
        Assert.Equal(PlayerRelation.Enemy, CsqcModelAppearance.RelationOf(Ffa, Them()));
        Assert.Equal(PlayerRelation.Self, CsqcModelAppearance.RelationOf(Ffa, Me()));
        Assert.Equal(PlayerRelation.Teammate, CsqcModelAppearance.RelationOf(TeamGame, Them(Red)));
        Assert.Equal(PlayerRelation.Enemy, CsqcModelAppearance.RelationOf(TeamGame, Them(Blue)));
        Assert.Equal(PlayerRelation.Self, CsqcModelAppearance.RelationOf(TeamGame, Me(Red)));
        // Somebody who only watches has no enemies.
        Assert.Equal(PlayerRelation.Neutral, CsqcModelAppearance.RelationOf(TeamGame with { MyTeam = Spectator }, Them(Blue)));
        Assert.Equal(PlayerRelation.Neutral, CsqcModelAppearance.RelationOf(TeamGame with { MyTeam = 0 }, Them(Red)));
    }

    [Fact]
    public void NothingSetChangesNothing()
    {
        OtherPlayerSettings set = Settings();
        Assert.False(set.ForcesModels);
        foreach (OtherPlayerMatch match in new[] { Ffa, TeamGame })
        foreach (OtherPlayerState who in new[] { Me(Red), Them(Red), Them(Blue) })
        {
            OtherPlayerAppearance look = Look(set, match, who);
            Assert.Null(look.Model);
            Assert.Null(look.Color);
            Assert.Equal(who.OwnColormap, look.Colormap);
            Assert.Equal(0f, look.EnemyGlowBoost);
            Assert.Equal(who.OwnColormap, look.Packed);
        }
    }

    // ---- models ----------------------------------------------------------------------------------------------------

    [Fact]
    public void EnemiesAndTeammatesHaveTheirOwnModels()
    {
        OtherPlayerSettings set = Settings(("cl_forceenemy_model", "highvis"), ("cl_forceteam_model", Nyx));
        Assert.Equal(HighVis, Look(set, Ffa, Them()).Model);
        Assert.Equal(HighVis, Look(set, TeamGame, Them(Blue)).Model);
        Assert.Equal(Nyx, Look(set, TeamGame, Them(Red)).Model);
        Assert.Null(Look(set, Ffa, Me()).Model);
        Assert.Null(Look(set, TeamGame, Me(Red)).Model);
        Assert.Null(Look(set, TeamGame with { MyTeam = Spectator }, Them(Blue)).Model);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("0", null)]
    [InlineData("off", null)]
    [InlineData("nobody", null)]
    [InlineData("highvis", HighVis)]
    [InlineData("HighVis", HighVis)]
    [InlineData("vesper", Vesper)]
    [InlineData(Nyx, Nyx)]
    [InlineData("mine", "models/player/forge/meridian.iqm")]
    public void ModelSettingsNameACharacterAPathOrOnesOwn(string value, string? model) =>
        Assert.Equal(model, OtherPlayerSettings.ModelOf(value, ForgeModels.Default));

    [Fact]
    public void MineBringsTheSkinAlong()
    {
        OtherPlayerSettings set = Settings(("cl_forceenemy_model", "mine"), ("_cl_playermodel", Nyx), ("_cl_playerskin", "2"));
        OtherPlayerAppearance look = Look(set, Ffa, Them());
        Assert.Equal((Nyx, 2), (look.Model, look.Skin));
        // Forge characters have one skin, whatever a stock model left in the cvar.
        set = Settings(("cl_forceenemy_model", "mine"), ("_cl_playermodel", Vesper), ("_cl_playerskin", "2"));
        look = Look(set, Ffa, Them());
        Assert.Equal((Vesper, 0), (look.Model, look.Skin));
    }

    [Fact]
    public void XonoticsForceplayermodelsStillWorksAndTheNewSettingWins()
    {
        OtherPlayerSettings older = Settings(("cl_forceplayermodels", "1"), ("_cl_playermodel", Nyx));
        Assert.Equal(Nyx, Look(older, Ffa, Them()).Model);
        Assert.Equal(Nyx, Look(older, TeamGame, Them(Blue)).Model);

        OtherPlayerSettings both = Settings(("cl_forceplayermodels", "1"), ("_cl_playermodel", Nyx), ("cl_forceenemy_model", "highvis"));
        Assert.Equal(HighVis, Look(both, Ffa, Them()).Model);
        Assert.Equal(Nyx, Look(both, TeamGame, Them(Red)).Model);

        OtherPlayerSettings friends = Settings(("cl_forcemyplayermodel", Nyx), ("cl_forcemyplayerskin", "1"));
        OtherPlayerAppearance mate = Look(friends, TeamGame, Them(Red));
        Assert.Equal((Nyx, 1), (mate.Model, mate.Skin));
        Assert.Null(Look(friends, TeamGame, Them(Blue)).Model);
        Assert.Null(Look(friends, Ffa, Them()).Model);
    }

    [Fact]
    public void AModelThatCannotBeDrawnIsPassedOver()
    {
        OtherPlayerSettings set = Settings(
            ("cl_forceenemy_model", "models/player/gone.iqm"), ("cl_forceplayermodels", "1"), ("_cl_playermodel", Nyx));
        Assert.Equal(Nyx, Look(set, Ffa, Them(), m => m != "models/player/gone.iqm").Model);
        OtherPlayerAppearance own = Look(set, Ffa, Them() with { Skin = 1 }, _ => false);
        Assert.Null(own.Model);
        Assert.Equal(1, own.Skin);
    }

    // ---- colours ---------------------------------------------------------------------------------------------------

    [Fact]
    public void AnExactEnemyColorAppliesInEveryGame()
    {
        OtherPlayerSettings set = Settings(("cl_forceenemy_color_mode", "2"), ("cl_forceenemy_color", "#ff00cc"));
        ForcedRgbColor pink = new(0xff, 0, 0xcc);
        Assert.Equal(pink, Look(set, Ffa, Them()).Color);
        Assert.Equal(pink, Look(set, TeamGame, Them(Blue)).Color);
        // Over the older cvars too.
        Assert.Equal(pink, Look(set with { ForcePlayerColors = 2, MyColors = 0x22, ForceUniqueColors = true }, Ffa, Them()).Color);

        Assert.Null(Look(set, TeamGame, Them(Red)).Color);
        Assert.Equal(TeamPaint(Red), Look(set, TeamGame, Them(Red)).Colormap);
        Assert.Null(Look(set, Ffa, Me()).Color);
        Assert.Null(Look(set, TeamGame, Me(Red)).Color);
    }

    [Fact]
    public void TeamColorsBeatTheOlderCvars()
    {
        // 4 forces the local player's colours on enemies in two-team games.
        OtherPlayerSettings older = Settings(("cl_forceplayercolors", "4"), ("_cl_color", "34"));
        Assert.Equal(1024 + 34, Look(older, TeamGame, Them(Blue)).Colormap);
        OtherPlayerSettings set = older with { EnemyColors = EnemyColorMode.Team };
        Assert.Equal(TeamPaint(Blue), Look(set, TeamGame, Them(Blue)).Colormap);
        OtherPlayerState free = Them();
        Assert.Equal(free.OwnColormap, Look(set, Ffa, free).Colormap);
    }

    [Fact]
    public void EveryEnemyCanHaveColorsOfTheirOwn()
    {
        OtherPlayerSettings set = Settings(("cl_forceenemy_color_mode", "3"));
        foreach (OtherPlayerMatch match in new[] { Ffa, TeamGame })
        {
            int[] maps = Enumerable.Range(1, 64).Select(n => Look(set, match, Them(match.Teamplay ? Blue : 0, n)).Colormap).ToArray();
            Assert.Equal(64, maps.Distinct().Count());
            Assert.All(maps, m => Assert.InRange(m, 1024, 1024 + 255));
        }
        Assert.Equal(TeamPaint(Red), Look(set, TeamGame, Them(Red, 7)).Colormap);
    }

    [Fact]
    public void TeammatesKeepTheirPaintTakeItOffOrGetAnExactColor()
    {
        OtherPlayerSettings set = Settings(("cl_forceteam_color", "39bcff"));
        Assert.Equal(TeamPaint(Red), Look(set, TeamGame, Them(Red)).Colormap);

        OtherPlayerAppearance own = Look(set with { TeamColors = TeamColorMode.Own }, TeamGame, Them(Red));
        Assert.Equal((0, null), (own.Colormap, own.Color));

        set = set with { TeamColors = TeamColorMode.Custom };
        Assert.Equal(new ForcedRgbColor(0x39, 0xbc, 0xff), Look(set, TeamGame, Them(Red)).Color);
        Assert.Null(Look(set, TeamGame, Them(Blue)).Color);
        Assert.Null(Look(set, Ffa, Them()).Color); // nobody is a team mate there
    }

    [Fact]
    public void XonoticsForceplayercolorsStillWorks()
    {
        OtherPlayerSettings set = Settings(("cl_forceplayercolors", "1"), ("_cl_color", "34"));
        Assert.Equal(1024 + 34, Look(set, Ffa, Them()).Colormap);
        Assert.Equal(TeamPaint(Blue), Look(set, TeamGame, Them(Blue)).Colormap); // 1 is for free-for-all only

        OtherPlayerSettings unique = Settings(("cl_forceuniqueplayercolors", "1"));
        Assert.Equal(CsqcModelAppearance.UniqueColormap(4), Look(unique, Ffa, Them(entity: 5)).Colormap);

        OtherPlayerSettings mine = Settings(("cl_forcemyplayercolors", "51"));
        Assert.Equal(1024 + 51, Look(mine, Ffa, Me()).Colormap);
        Assert.Equal(1024 + 51, Look(mine, TeamGame, Them(Red)).Colormap);
        Assert.Equal(TeamPaint(Blue), Look(mine, TeamGame, Them(Blue)).Colormap);
    }

    [Fact]
    public void OnlyEnemiesGlow()
    {
        OtherPlayerSettings set = Settings(("cl_forceenemy_glow", "0.5"));
        Assert.Equal(.5f, Look(set, Ffa, Them()).EnemyGlowBoost);
        Assert.Equal(.5f, Look(set, TeamGame, Them(Blue)).EnemyGlowBoost);
        Assert.Equal(0f, Look(set, TeamGame, Them(Red)).EnemyGlowBoost);
        Assert.Equal(0f, Look(set, Ffa, Me()).EnemyGlowBoost);
        Assert.Equal(0f, Look(set, TeamGame with { MyTeam = Spectator }, Them(Blue)).EnemyGlowBoost);
    }

    // ---- reading and passing on --------------------------------------------------------------------------------------

    [Fact]
    public void NonsenseInACvarFallsBackToSomethingUsable()
    {
        OtherPlayerSettings set = Settings(
            ("cl_forceenemy_color_mode", "9"), ("cl_forceteam_color_mode", "-4"), ("cl_forceenemy_glow", "7"),
            ("cl_forceenemy_color", "green"), ("cl_forceteam_color", "#12345"));
        Assert.Equal(EnemyColorMode.Unique, set.EnemyColors);
        Assert.Equal(TeamColorMode.Team, set.TeamColors);
        Assert.Equal(1f, set.EnemyGlow);
        Assert.Equal(OtherPlayerSettings.DefaultEnemyColor, set.EnemyColor);
        Assert.Equal(OtherPlayerSettings.DefaultTeamColor, set.TeamColor);
        Assert.Equal(0f, Settings(("cl_forceenemy_glow", "NaN")).EnemyGlow);
    }

    [Theory]
    [InlineData("#39ff14", 0x39, 0xff, 0x14)]
    [InlineData("39FF14", 0x39, 0xff, 0x14)]
    [InlineData(" #3f1 ", 0x33, 0xff, 0x11)]
    public void HexColors(string text, int r, int g, int b)
    {
        Assert.True(ForcedRgbColor.TryParse(text, out ForcedRgbColor color));
        Assert.Equal(new((byte)r, (byte)g, (byte)b), color);
        Assert.True(ForcedRgbColor.TryParse(color.ToString(), out ForcedRgbColor again));
        Assert.Equal(color, again);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(.5f)]
    [InlineData(1f)]
    public void TintAndGlowTravelInOneNumber(float glow)
    {
        foreach (ForcedRgbColor color in new ForcedRgbColor[] { new(0, 0, 0), new(255, 255, 255), new(0x39, 0xff, 0x14) })
        {
            int packed = CsqcModelAppearance.Pack(1024 + 34, color, glow);
            Assert.True(packed > 0);
            Assert.True(CsqcModelAppearance.TryUnpackColor(packed, out ForcedRgbColor back));
            Assert.Equal(color, back);
            Assert.Equal(0, CsqcModelAppearance.UnpackColormap(packed));
            Assert.Equal(glow, CsqcModelAppearance.UnpackGlow(packed), .01f);
        }
        int plain = CsqcModelAppearance.Pack(1024 + 34, null, glow);
        Assert.False(CsqcModelAppearance.TryUnpackColor(plain, out _));
        Assert.Equal(1024 + 34, CsqcModelAppearance.UnpackColormap(plain));
        Assert.Equal(glow, CsqcModelAppearance.UnpackGlow(plain), .01f);
    }
}

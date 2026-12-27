// How the other players are drawn: the "Other players" settings (cl_forceenemy_* / cl_forceteam_*), and below them
// Xonotic's own cl_forceplayermodels / cl_forceplayercolors family, which still decides wherever these are unset.

using System;
using System.Globalization;
using VortexArena.Common.Gameplay;

namespace VortexArena.Engine.Simulation;

/// <summary>An exact colour a player is painted with, instead of one of the fifteen of the palette.</summary>
public readonly record struct ForcedRgbColor(byte R, byte G, byte B)
{
    /// <summary>Reads <c>#39ff14</c>, <c>39ff14</c> or <c>#3f1</c>.</summary>
    public static bool TryParse(string? text, out ForcedRgbColor color)
    {
        color = default;
        ReadOnlySpan<char> hex = (text ?? "").AsSpan().Trim();
        if (hex.Length > 0 && hex[0] == '#')
            hex = hex[1..];
        if (hex.Length is not (3 or 6)
            || !int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int v))
            return false;
        color = hex.Length == 6
            ? new((byte)(v >> 16), (byte)(v >> 8), (byte)v)
            : new((byte)((v >> 8) * 17), (byte)(((v >> 4) & 15) * 17), (byte)((v & 15) * 17));
        return true;
    }

    public override string ToString() => $"#{R:x2}{G:x2}{B:x2}";
}

/// <summary>What another player is to the one at the keyboard.</summary>
public enum PlayerRelation
{
    /// <summary>The player at the keyboard.</summary>
    Self,
    Teammate,
    Enemy,
    /// <summary>A player of a team game, seen by somebody who is on no team: nobody's enemy.</summary>
    Neutral,
}

/// <summary>What <c>cl_forceenemy_color_mode</c> can be.</summary>
public enum EnemyColorMode
{
    /// <summary>Their own colours, or their team's. Xonotic's older cvars apply.</summary>
    Default = 0,
    /// <summary>Their team's colours, whatever the older cvars say.</summary>
    Team = 1,
    /// <summary><c>cl_forceenemy_color</c>, in every kind of game.</summary>
    Custom = 2,
    /// <summary>A pair of palette colours of their own for each enemy.</summary>
    Unique = 3,
}

/// <summary>What <c>cl_forceteam_color_mode</c> can be.</summary>
public enum TeamColorMode
{
    /// <summary>The team's colours. Xonotic's older cvars apply.</summary>
    Team = 0,
    /// <summary>The colours of the character itself, without the team's paint.</summary>
    Own = 1,
    /// <summary><c>cl_forceteam_color</c>.</summary>
    Custom = 2,
}

/// <summary>The settings that decide how other players are drawn, read once and kept until a cvar changes.</summary>
public sealed record OtherPlayerSettings
{
    public static readonly ForcedRgbColor DefaultEnemyColor = new(0x39, 0xff, 0x14);
    public static readonly ForcedRgbColor DefaultTeamColor = new(0x39, 0xbc, 0xff);

    /// <summary>The model every enemy is drawn with, or null for their own.</summary>
    public string? EnemyModel { get; init; }
    public int EnemyModelSkin { get; init; }
    /// <summary>The model every team mate is drawn with, or null for their own.</summary>
    public string? TeamModel { get; init; }
    public int TeamModelSkin { get; init; }
    public EnemyColorMode EnemyColors { get; init; }
    public ForcedRgbColor EnemyColor { get; init; } = DefaultEnemyColor;
    public TeamColorMode TeamColors { get; init; }
    public ForcedRgbColor TeamColor { get; init; } = DefaultTeamColor;
    /// <summary>0 to 1: how much brighter an enemy's lights are, with a glowing outline.</summary>
    public float EnemyGlow { get; init; }

    // Xonotic's own.
    public bool ForcePlayerModels { get; init; }        // cl_forceplayermodels
    public string MyModel { get; init; } = "";          // _cl_playermodel
    public int MySkin { get; init; }                    // _cl_playerskin
    public string ForceMyModel { get; init; } = "";     // cl_forcemyplayermodel
    public int ForceMySkin { get; init; }               // cl_forcemyplayerskin
    public int ForcePlayerColors { get; init; }         // cl_forceplayercolors
    public int ForceMyColors { get; init; }             // cl_forcemyplayercolors
    public int MyColors { get; init; }                  // _cl_color
    public bool ForceUniqueColors { get; init; }        // cl_forceuniqueplayercolors

    /// <summary>Whether any setting can change which model somebody is drawn with.</summary>
    public bool ForcesModels => EnemyModel != null || TeamModel != null || ForcePlayerModels || ForceMyModel.Length > 0;

    /// <summary>Reads them all through <paramref name="cvar"/>, which returns null or "" for one that is not set.</summary>
    public static OtherPlayerSettings Read(Func<string, string?> cvar)
    {
        string mine = cvar("_cl_playermodel") ?? "";
        int skin = SpawnSystem.IsForgeModel(mine) ? 0 : Int("_cl_playerskin");
        string? enemy = ModelOf(cvar("cl_forceenemy_model"), mine), team = ModelOf(cvar("cl_forceteam_model"), mine);
        return new()
        {
            EnemyModel = enemy,
            EnemyModelSkin = enemy == mine ? skin : 0,
            TeamModel = team,
            TeamModelSkin = team == mine ? skin : 0,
            EnemyColors = (EnemyColorMode)Math.Clamp(Int("cl_forceenemy_color_mode"), 0, 3),
            EnemyColor = ForcedRgbColor.TryParse(cvar("cl_forceenemy_color"), out var e) ? e : DefaultEnemyColor,
            TeamColors = (TeamColorMode)Math.Clamp(Int("cl_forceteam_color_mode"), 0, 2),
            TeamColor = ForcedRgbColor.TryParse(cvar("cl_forceteam_color"), out var t) ? t : DefaultTeamColor,
            EnemyGlow = Math.Clamp(Number("cl_forceenemy_glow"), 0f, 1f),
            ForcePlayerModels = Number("cl_forceplayermodels") != 0f,
            MyModel = mine,
            MySkin = skin,
            ForceMyModel = cvar("cl_forcemyplayermodel") ?? "",
            ForceMySkin = Int("cl_forcemyplayerskin"),
            ForcePlayerColors = Int("cl_forceplayercolors"),
            ForceMyColors = Int("cl_forcemyplayercolors"),
            MyColors = Int("_cl_color"),
            ForceUniqueColors = Number("cl_forceuniqueplayercolors") != 0f,
        };

        float Number(string name) =>
            float.TryParse(cvar(name), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v) ? v : 0f;
        int Int(string name) => (int)Number(name);
    }

    /// <summary>The model a setting names: <c>mine</c>, a built-in character (<c>highvis</c>) or a path. Null for
    /// none, and for a word that is neither.</summary>
    public static string? ModelOf(string? setting, string mine)
    {
        string s = (setting ?? "").Trim();
        if (s.Length == 0 || s is "0" or "off")
            return null;
        if (s.Equals("mine", StringComparison.OrdinalIgnoreCase))
            return mine.Length > 0 ? mine : null;
        if (s.Contains('/'))
            return s;
        string built = ForgeModels.PathOf(s.ToLowerInvariant());
        return ForgeModels.IsBuiltin(built) ? built : null;
    }
}

/// <summary>The match, as far as it matters to how players are drawn.</summary>
public readonly record struct OtherPlayerMatch(bool Teamplay, bool Is1v1, int TeamCount, int MyTeam);

/// <summary>One player: number, team (as networked), model, and the colormap they have when nothing is forced.</summary>
public readonly record struct OtherPlayerState(int EntityNum, bool IsLocal, int Team, string Model, int Skin, int OwnColormap);

/// <summary>
/// How to draw a player. <paramref name="Model"/> is null when they keep the one they came with. An exact
/// <paramref name="Color"/> wins over <paramref name="Colormap"/>; a colormap of 0 is a character in its own colours.
/// </summary>
public readonly record struct OtherPlayerAppearance(
    PlayerRelation Relation, string? Model, int Skin, int Colormap, ForcedRgbColor? Color, float EnemyGlowBoost)
{
    /// <summary>Colour and glow in the one number the tint code passes around (<see cref="CsqcModelAppearance.Pack"/>).</summary>
    public int Packed => CsqcModelAppearance.Pack(Colormap, Color, EnemyGlowBoost);
}

public static partial class CsqcModelAppearance
{
    /// <summary>
    /// How a player is drawn under the "Other players" settings, in free-for-all and team games alike. Wherever those
    /// are unset the older cl_force* cvars decide, as in Xonotic. <paramref name="usable"/> says whether a model can
    /// be drawn at all; one that cannot is passed over for the next in line.
    /// </summary>
    public static OtherPlayerAppearance ResolveOtherPlayerAppearance(
        OtherPlayerSettings set, in OtherPlayerMatch match, in OtherPlayerState who, Func<string, bool>? usable = null)
    {
        PlayerRelation relation = RelationOf(match, who);
        (string? model, int skin) = ResolveOtherPlayerModel(set, match, who, usable);
        (int colormap, ForcedRgbColor? color) = ResolveOtherPlayerColor(set, match, who);
        return new(relation, model, model == null ? who.Skin : skin, colormap, color,
            relation == PlayerRelation.Enemy ? set.EnemyGlow : 0f);
    }

    public static PlayerRelation RelationOf(in OtherPlayerMatch match, in OtherPlayerState who)
    {
        if (who.IsLocal)
            return PlayerRelation.Self;
        if (!match.Teamplay)
            return PlayerRelation.Enemy;
        if (match.MyTeam <= 0 || match.MyTeam == NumSpectator)
            return PlayerRelation.Neutral;
        return who.Team == match.MyTeam ? PlayerRelation.Teammate : PlayerRelation.Enemy;
    }

    /// <summary>The model half of <see cref="ResolveOtherPlayerAppearance"/>; null when they keep their own.</summary>
    public static (string? Model, int Skin) ResolveOtherPlayerModel(
        OtherPlayerSettings set, in OtherPlayerMatch match, in OtherPlayerState who, Func<string, bool>? usable = null)
    {
        if (!set.ForcesModels)
            return (null, 0);
        PlayerRelation relation = RelationOf(match, who);
        if (relation == PlayerRelation.Enemy && Good(set.EnemyModel))
            return (set.EnemyModel, set.EnemyModelSkin);
        if (relation == PlayerRelation.Teammate && Good(set.TeamModel))
            return (set.TeamModel, set.TeamModelSkin);
        // csqcmodel_hooks.qc:205-210: a friend is the own team in team games, else only oneself.
        bool friend = match.Teamplay ? who.Team == match.MyTeam : who.IsLocal;
        ForcedModelDecision older = ResolveForcedModel(
            set.ForceMyModel.Length > 0, Good(set.ForceMyModel), set.ForceMySkin, friend,
            set.ForcePlayerModels, Good(set.MyModel), set.MySkin, ownGood: true, who.Skin);
        return older.Source switch
        {
            ForcedModelSource.MyModel => (set.ForceMyModel, older.Skin),
            ForcedModelSource.ForcedModel => (set.MyModel, older.Skin),
            _ => (null, 0),
        };

        bool Good(string? model) => !string.IsNullOrEmpty(model) && usable?.Invoke(model) != false;
    }

    /// <summary>The colour half of <see cref="ResolveOtherPlayerAppearance"/>. Runs for every player in every frame.</summary>
    public static (int Colormap, ForcedRgbColor? Color) ResolveOtherPlayerColor(
        OtherPlayerSettings set, in OtherPlayerMatch match, in OtherPlayerState who)
    {
        switch (RelationOf(match, who))
        {
            case PlayerRelation.Enemy when set.EnemyColors == EnemyColorMode.Team:
                return (who.OwnColormap, null);
            case PlayerRelation.Enemy when set.EnemyColors == EnemyColorMode.Custom:
                return (who.OwnColormap, set.EnemyColor);
            case PlayerRelation.Enemy when set.EnemyColors == EnemyColorMode.Unique:
                return (UniqueColormap(Math.Max(who.EntityNum - 1, 0)), null);
            case PlayerRelation.Teammate when set.TeamColors == TeamColorMode.Own:
                return (0, null);
            case PlayerRelation.Teammate when set.TeamColors == TeamColorMode.Custom:
                return (who.OwnColormap, set.TeamColor);
        }
        bool enabled = ForcePlayerColorsEnabled(set.ForcePlayerColors, match.Is1v1, match.Teamplay, match.TeamCount, match.MyTeam);
        // QC compares colormaps, 1024 + 17 * team: the networked team in that form.
        int forced = ResolveForcedColormap(
            enabled, set.ForceMyColors, set.MyColors, set.ForceUniqueColors, who.IsLocal, match.Is1v1, match.Teamplay,
            match.MyTeam, 1024 + 17 * who.Team, who.EntityNum, match.TeamCount);
        return (forced != 0 ? forced : who.OwnColormap, null);
    }

    // A colormap needs eleven bits. The tint code passes that one number from the player to the body, the outline and
    // the weapon in their hand, so an exact colour and the glow travel inside it: bits 0-23 the colour when bit 24 is
    // set, else the colormap; bits 25-30 the glow, in 63 steps.
    private const int ExactColor = 1 << 24, GlowShift = 25, GlowSteps = 63;

    /// <summary>One number for a colormap or an exact colour, with the glow boost (0 to 1).</summary>
    public static int Pack(int colormap, ForcedRgbColor? color, float glow = 0f)
    {
        int paint = color is { } c ? ExactColor | (c.R << 16) | (c.G << 8) | c.B : colormap & (ExactColor - 1);
        return paint | ((int)MathF.Round(Bound(0f, glow, 1f) * GlowSteps) << GlowShift);
    }

    /// <summary>The colormap in a packed number, 0 when it holds an exact colour.</summary>
    public static int UnpackColormap(int packed) => (packed & ExactColor) != 0 ? 0 : packed & (ExactColor - 1);

    /// <summary>The exact colour in a packed number, if it holds one.</summary>
    public static bool TryUnpackColor(int packed, out ForcedRgbColor color)
    {
        color = new((byte)(packed >> 16), (byte)(packed >> 8), (byte)packed);
        return packed > 0 && (packed & ExactColor) != 0;
    }

    /// <summary>The glow boost in a packed number, 0 to 1.</summary>
    public static float UnpackGlow(int packed) => packed <= 0 ? 0f : (packed >> GlowShift) / (float)GlowSteps;
}

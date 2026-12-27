// Typed, Godot-free DTOs and display helpers for the XonStat API client (stats.xonotic.org).
// Designed to be consumed directly by the Legacy XonStat Browser UI and unit tests.
using System.Text;

namespace VortexArena.Legacy.XonStat;

/// <summary>Outcome of an async <see cref="XonStatClient"/> request.</summary>
public sealed class XonStatResult<T>
{
    public bool IsSuccess { get; }
    public T? Value { get; }
    public int? HttpStatusCode { get; }
    public string? ErrorMessage { get; }
    public bool FromCache { get; }

    private XonStatResult(bool isSuccess, T? value, int? httpStatusCode, string? errorMessage, bool fromCache)
    {
        IsSuccess = isSuccess;
        Value = value;
        HttpStatusCode = httpStatusCode;
        ErrorMessage = errorMessage;
        FromCache = fromCache;
    }

    public static XonStatResult<T> Ok(T value, bool fromCache = false, int? httpStatusCode = 200) =>
        new(true, value, httpStatusCode, null, fromCache);

    public static XonStatResult<T> Fail(string errorMessage, int? httpStatusCode = null) =>
        new(false, default, httpStatusCode, errorMessage, false);

    public override string ToString() =>
        IsSuccess
            ? $"XonStatResult.Ok(fromCache={FromCache}, status={HttpStatusCode})"
            : $"XonStatResult.Fail(status={HttpStatusCode}, error={ErrorMessage})";
}

/// <summary>Overall career aggregates for a player on XonStat.</summary>
public sealed class XonStatOverallStats
{
    public int Games { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
    public double WinPct { get; init; }
    public int Kills { get; init; }
    public int Deaths { get; init; }
    public double Kdr { get; init; }
    public long AliveTimeSeconds { get; init; }
    public string? FavoriteMap { get; init; }
    public long? DamageDealt { get; init; }
    public long? DamageTaken { get; init; }
}

/// <summary>Per-gametype rating, rank, and record for a player.</summary>
public sealed class XonStatGametypeStats
{
    public string Gametype { get; init; } = "";
    public string GametypeName { get; init; } = "";
    public double? Elo { get; init; }
    public double? Glicko { get; init; }
    public double? GlickoRd { get; init; }
    public double? SkillMu { get; init; }
    public double? SkillSigma { get; init; }
    public int? Rank { get; init; }
    public int? RankMax { get; init; }
    public double? Percentile { get; init; }
    public int Games { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
    public double WinPct { get; init; }
    public int Kills { get; init; }
    public int Deaths { get; init; }
    public double Kdr { get; init; }
    public long AliveTimeSeconds { get; init; }
    public string? FavoriteMap { get; init; }
}

/// <summary>Per-weapon damage, hit/fired counts, accuracy percentage, and frags.</summary>
public sealed class XonStatWeaponStats
{
    public string WeaponCode { get; init; } = "";
    public string WeaponName { get; init; } = "";
    public long Actual { get; init; }
    public long Max { get; init; }
    public long Hit { get; init; }
    public long Fired { get; init; }
    public double AccuracyPct { get; init; }
    public int Frags { get; init; }
    public int Games { get; init; }
}

/// <summary>Full player profile returned by <c>/player/{id}.json</c> or <c>/player/me</c>.</summary>
public sealed class XonStatPlayerProfile
{
    public int PlayerId { get; init; }
    public string Nick { get; init; } = "";
    public string StrippedNick { get; init; } = "";
    public string? CryptoIdFp { get; init; }
    public DateTimeOffset? JoinedDate { get; init; }
    public bool ActiveInd { get; init; }
    public XonStatOverallStats Overall { get; init; } = new();
    public IReadOnlyList<XonStatGametypeStats> Gametypes { get; init; } = Array.Empty<XonStatGametypeStats>();
    public IReadOnlyList<XonStatWeaponStats> Weapons { get; init; } = Array.Empty<XonStatWeaponStats>();
    public IReadOnlyList<XonStatGameSummary> RecentGames { get; init; } = Array.Empty<XonStatGameSummary>();
    public IReadOnlyList<XonStatMapSummary> TopMaps { get; init; } = Array.Empty<XonStatMapSummary>();
}

/// <summary>Compact player row for player search (<c>/players.json</c>) and leaderboards (<c>/ranks/{gametype}.json</c>).</summary>
public sealed class XonStatPlayerSummary
{
    public int Rank { get; init; }
    public int PlayerId { get; init; }
    public string Nick { get; init; } = "";
    public string StrippedNick { get; init; } = "";
    public double? Elo { get; init; }
    public double? Glicko { get; init; }
    public double? SkillMu { get; init; }
    public double? SkillSigma { get; init; }
    public int Games { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
    public double WinPct { get; init; }
    public int Kills { get; init; }
    public int Deaths { get; init; }
    public double Kdr { get; init; }
    public DateTimeOffset? JoinedDate { get; init; }
}

/// <summary>Compact match summary for recent games lists (<c>/games.json</c>, <c>/player/{id}/games.json</c>).</summary>
public sealed class XonStatGameSummary
{
    public int GameId { get; init; }
    public string Gametype { get; init; } = "";
    public string GametypeName { get; init; } = "";
    public string MapName { get; init; } = "";
    public int? MapId { get; init; }
    public string ServerName { get; init; } = "";
    public int? ServerId { get; init; }
    public DateTimeOffset? StartDt { get; init; }
    public int DurationSeconds { get; init; }
    public int PlayerCount { get; init; }
    public string? Winner { get; init; }
    public int? WinnerTeam { get; init; }
}

/// <summary>Team score entry inside <see cref="XonStatGameDetail"/>.</summary>
public sealed class XonStatGameTeamScore
{
    public int Team { get; init; }
    public string TeamName { get; init; } = "";
    public int Score { get; init; }
    public int? Caps { get; init; }
    public int? Rounds { get; init; }
}

/// <summary>Single player scoreboard row inside <see cref="XonStatGameDetail"/>.</summary>
public sealed class XonStatGamePlayerRow
{
    public int? PlayerId { get; init; }
    public string Nick { get; init; } = "";
    public string StrippedNick { get; init; } = "";
    public int Team { get; init; }
    public int Score { get; init; }
    public int Kills { get; init; }
    public int Deaths { get; init; }
    public int Suicides { get; init; }
    public long AliveTimeSeconds { get; init; }
    public double? AccuracyPct { get; init; }
    public double? EloBefore { get; init; }
    public double? EloDelta { get; init; }
    public int? Rank { get; init; }
    public IReadOnlyList<XonStatWeaponStats> Weapons { get; init; } = Array.Empty<XonStatWeaponStats>();
}

/// <summary>Full match detail and scoreboard returned by <c>/game/{id}.json</c>.</summary>
public sealed class XonStatGameDetail
{
    public int GameId { get; init; }
    public string Gametype { get; init; } = "";
    public string GametypeName { get; init; } = "";
    public string MapName { get; init; } = "";
    public int? MapId { get; init; }
    public string ServerName { get; init; } = "";
    public int? ServerId { get; init; }
    public DateTimeOffset? StartDt { get; init; }
    public int DurationSeconds { get; init; }
    public int PlayerCount { get; init; }
    public string? Winner { get; init; }
    public IReadOnlyList<XonStatGameTeamScore> TeamScores { get; init; } = Array.Empty<XonStatGameTeamScore>();
    public IReadOnlyList<XonStatGamePlayerRow> Players { get; init; } = Array.Empty<XonStatGamePlayerRow>();
}

/// <summary>Tracked server entry returned by <c>/servers.json</c>.</summary>
public sealed class XonStatServerSummary
{
    public int ServerId { get; init; }
    public string Name { get; init; } = "";
    public string StrippedName { get; init; } = "";
    public int GameCount { get; init; }
    public int PlayerCount { get; init; }
    public DateTimeOffset? LastActive { get; init; }
    public string? Location { get; init; }
    public string? Revision { get; init; }
}

/// <summary>Tracked map entry returned by <c>/maps.json</c> or a player's top maps.</summary>
public sealed class XonStatMapSummary
{
    public int MapId { get; init; }
    public string Name { get; init; } = "";
    public int GameCount { get; init; }
    public string? TopGametype { get; init; }
    public DateTimeOffset? LastPlayed { get; init; }
}

/// <summary>Skill rating row returned by <c>/skill?game_type_cd=...&amp;hashkey=...</c>.</summary>
public sealed class XonStatSkillEntry
{
    public string Gametype { get; init; } = "";
    public double Mu { get; init; }
    public double Sigma { get; init; }
    public int? Rank { get; init; }
    public double? Elo { get; init; }
    public int? PlayerId { get; init; }
    public string? Nick { get; init; }
}

/// <summary>Text and code formatting helpers for XonStat data.</summary>
public static class XonStatText
{
    /// <summary>Strips Quake/Xonotic color codes (<c>^0</c>-<c>^9</c>, <c>^xRGB</c>, <c>^^</c> -> <c>^</c>).</summary>
    public static string StripColors(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        if (!text.Contains('^'))
            return text;

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '^' && i + 1 < text.Length)
            {
                char next = text[i + 1];
                if (next == '^')
                {
                    sb.Append('^');
                    i++;
                    continue;
                }
                if (next is >= '0' and <= '9')
                {
                    i++;
                    continue;
                }
                if ((next is 'x' or 'X') && i + 4 < text.Length
                    && IsHex(text[i + 2]) && IsHex(text[i + 3]) && IsHex(text[i + 4]))
                {
                    i += 4;
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static string GametypeDisplayName(string? code) => (code ?? "").Trim().ToLowerInvariant() switch
    {
        "dm" => "Deathmatch",
        "duel" => "Duel",
        "tdm" => "Team Deathmatch",
        "ctf" => "Capture the Flag",
        "ca" => "Clan Arena",
        "ft" or "freezetag" => "Freeze Tag",
        "ka" => "Keepaway",
        "tka" => "Team Keepaway",
        "kh" => "Key Hunt",
        "dom" => "Domination",
        "lms" => "Last Man Standing",
        "ons" => "Onslaught",
        "as" => "Assault",
        "rc" or "race" => "Race",
        "cts" => "Complete the Stage",
        "nb" or "nexball" => "Nexball",
        "inv" => "Invasion",
        "mayhem" => "Mayhem",
        "tmayhem" => "Team Mayhem",
        "surv" => "Survival",
        "overall" => "Overall",
        var other => string.IsNullOrEmpty(other) ? "Unknown" : other.ToUpperInvariant(),
    };

    public static string WeaponDisplayName(string? code) => (code ?? "").Trim().ToLowerInvariant() switch
    {
        "blaster" or "laser" => "Blaster",
        "shotgun" => "Shotgun",
        "machinegun" or "uzi" => "Machine Gun",
        "mortar" or "grenadelauncher" => "Mortar",
        "minelayer" or "mine" => "Mine Layer",
        "electro" => "Electro",
        "crylink" => "Crylink",
        "vortex" or "nex" => "Vortex",
        "hagar" => "Hagar",
        "devastator" or "rocketlauncher" => "Devastator",
        "porto" => "Port-O-Launch",
        "vaporizer" or "minstanex" => "Vaporizer",
        "hook" => "Grappling Hook",
        "hlac" => "HLAC",
        "tuba" => "Tuba",
        "rifle" or "campingrifle" => "Rifle",
        "fireball" => "Fireball",
        "seeker" => "Seeker",
        "arc" => "Arc",
        "overkill_hmg" or "hmg" => "Heavy Machine Gun",
        "overkill_rpc" or "rpc" => "Rocket Propelled Chainsaw",
        "overkill_machinegun" => "Overkill Machine Gun",
        "overkill_nex" => "Overkill Vortex",
        "overkill_shotgun" => "Overkill Shotgun",
        var other => string.IsNullOrEmpty(other) ? "Unknown" : other,
    };

    public static string TeamDisplayName(int team) => team switch
    {
        5 or 1 => "Red",
        14 or 2 => "Blue",
        13 or 3 => "Yellow",
        10 or 4 => "Pink",
        _ => team > 0 ? $"Team {team}" : "None",
    };

    private static bool IsHex(char c) =>
        (c is >= '0' and <= '9') || (c is >= 'a' and <= 'f') || (c is >= 'A' and <= 'F');
}

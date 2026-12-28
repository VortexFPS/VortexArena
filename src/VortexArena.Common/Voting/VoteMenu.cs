using System;
using System.Collections.Generic;
using System.Text;

namespace VortexArena.Common.Voting;

/// <summary>What a tile of the vote menu asks the caller for before the vote is called.</summary>
public enum VoteInput : byte { None, Map, Mode, Player, Team, Number }

/// <summary>Who may call the vote of a tile.</summary>
public enum VoteWho : byte { Everyone, Players, Masters }

/// <summary>One thing that can be voted for.</summary>
public sealed record VoteTile
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public string Text { get; init; } = "";

    /// <summary>The name of an icon the client has; an unknown one draws the generic icon.</summary>
    public string Icon { get; init; } = "";

    /// <summary>What runs when the vote passes. Only the server knows it: it is empty in a menu that came over the
    /// network, and set on a client only in its own fallback menu (<see cref="VoteMenuBuilder.Fallback"/>).</summary>
    public string Command { get; init; } = "";

    public VoteInput Input { get; init; }
    public float Min { get; init; }
    public float Max { get; init; } = 100f;
    public float Step { get; init; } = 1f;

    /// <summary>The share of voters needed, or null for the server's own majority settings.</summary>
    public float? Pass { get; init; }

    /// <summary>Seconds before anyone can call this vote again.</summary>
    public float Wait { get; init; }

    public VoteWho Who { get; init; }
    public int MinPlayers { get; init; }

    /// <summary>The modes the tile is offered in; empty = all of them.</summary>
    public IReadOnlyList<string> Modes { get; init; } = [];

    /// <summary>Ask the caller once more before calling the vote.</summary>
    public bool Confirm { get; init; }

    /// <summary>First in its section, and first where a design has room for only a few.</summary>
    public bool Pin { get; init; }

    /// <summary>Made by the server from its vote settings, so the command must still be in <c>sv_vote_commands</c>.</summary>
    public bool BuiltIn { get; init; }
}

public sealed record VoteSection(string Id, string Label, int Order, IReadOnlyList<VoteTile> Tiles);

/// <summary>A mode offered in the mode picker: the name to send back and the name to show.</summary>
public readonly record struct VoteMode(string Id, string Label);

/// <summary>Everything a client needs to draw "Call a vote". The server writes it; the client decides how it looks.</summary>
public sealed record VoteMenu(int Revision, string Title, IReadOnlyList<VoteSection> Sections)
{
    /// <summary>The maps the map picker offers, and the modes the mode picker offers.</summary>
    public IReadOnlyList<string> Maps { get; init; } = [];
    public IReadOnlyList<VoteMode> Modes { get; init; } = [];

    /// <summary>All tiles, in the order <see cref="VoteMenuState.Tiles"/> uses.</summary>
    public IEnumerable<VoteTile> AllTiles
    {
        get
        {
            foreach (VoteSection section in Sections)
                foreach (VoteTile tile in section.Tiles)
                    yield return tile;
        }
    }

    public VoteTile? Tile(string id)
    {
        foreach (VoteTile tile in AllTiles)
            if (tile.Id == id) return tile;
        return null;
    }
}

public enum VoteTileStatus : byte { Ready, Waiting, NotAllowed, Hidden }

/// <summary>Whether one player can call one tile now.</summary>
/// <param name="Until">When a waiting tile is ready, in server time.</param>
/// <param name="Reason">Why it is not allowed, in words for the player.</param>
public readonly record struct VoteTileState(VoteTileStatus Status, float Until = 0f, string Reason = "")
{
    public static VoteTileState Ready => new(VoteTileStatus.Ready);
    public static VoteTileState Hidden => new(VoteTileStatus.Hidden);
    public static VoteTileState WaitUntil(float time) => new(VoteTileStatus.Waiting, time);
    public static VoteTileState Refused(string reason) => new(VoteTileStatus.NotAllowed, 0f, reason);
}

/// <param name="Caller">Whether the player can call any vote at all: their own waiting time, a running vote, a ban.</param>
/// <param name="Tiles">One per tile, in the order of <see cref="VoteMenu.AllTiles"/>.</param>
public sealed record VoteMenuState(int Revision, float ServerTime, VoteTileState Caller, IReadOnlyList<VoteTileState> Tiles)
{
    public bool SameAs(VoteMenuState? other)
    {
        if (other is null || other.Revision != Revision || other.Caller != Caller || other.Tiles.Count != Tiles.Count)
            return false;
        for (int i = 0; i < Tiles.Count; i++)
            if (Tiles[i] != other.Tiles[i]) return false;
        return true;
    }
}

/// <summary>A player's request for a vote: which tile, and what they picked. Never a command.</summary>
public readonly record struct VoteMenuCall(int Revision, string TileId, string Value);

/// <summary>A player who has voted in the running vote. <c>Choice</c>: 1 yes, -1 no, -2 abstained.</summary>
public readonly record struct VoteVoter(int NetId, int Choice);

/// <summary>The vote that is running, as one player sees it. <see cref="Active"/> false = there is none.</summary>
public sealed record VoteStatus
{
    public static readonly VoteStatus None = new();

    public bool Active { get; init; }
    public string Caller { get; init; } = "";
    public string Label { get; init; } = "";
    public int Yes { get; init; }
    public int No { get; init; }
    public int Abstained { get; init; }

    /// <summary>Yes votes that pass it at once.</summary>
    public int Needed { get; init; }

    /// <summary>Everyone whose vote counts, those who abstained included.</summary>
    public int Voters { get; init; }

    public float ServerTime { get; init; }
    public float EndTime { get; init; }
    public float Duration { get; init; }

    /// <summary>This player's own choice: 1 yes, -1 no, -2 abstained, 0 not yet.</summary>
    public int Own { get; init; }

    /// <summary>Whether this player may end the vote (they called it, or they are a vote master).</summary>
    public bool CanStop { get; init; }

    /// <summary>Who voted for what; empty unless the server shows it.</summary>
    public IReadOnlyList<VoteVoter> VoterList { get; init; } = [];

    /// <summary>Everything but the clock.</summary>
    public bool SameAs(VoteStatus? other)
    {
        if (other is null || other.VoterList.Count != VoterList.Count) return false;
        for (int i = 0; i < VoterList.Count; i++)
            if (VoterList[i] != other.VoterList[i]) return false;
        return this with { ServerTime = 0f, VoterList = [] } == other with { ServerTime = 0f, VoterList = [] };
    }
}

/// <summary>The limits a menu keeps, whoever wrote it, and the cleaning of the words in it.</summary>
public static class VoteMenuLimits
{
    public const int MaxSections = 8, MaxTiles = 48, MaxBytes = 16 * 1024;
    public const int MaxId = 32, MaxLabel = 32, MaxText = 64, MaxTitle = 48, MaxModes = 32, MaxCommand = 160, MaxValue = 64;

    /// <summary>A tile or section id: <c>a-z 0-9 _</c>, up to 32 characters.</summary>
    public static bool IsId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxId) return false;
        foreach (char c in id)
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_')) return false;
        return true;
    }

    /// <summary>One line of plain words: no colour codes, no control or direction characters, no more than
    /// <paramref name="max"/> characters.</summary>
    public static string Plain(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var clean = new StringBuilder(System.Math.Min(text.Length, max * 4));
        foreach (Rune rune in text.EnumerateRunes())
        {
            var kind = Rune.GetUnicodeCategory(rune);
            if (kind is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator
                or System.Globalization.UnicodeCategory.PrivateUse || rune.Value == 0xFFFD)
            {
                if (rune.Value is '\n' or '\r' or '\t') clean.Append(' ');
                continue;
            }
            clean.Append(rune.ToString());
        }
        // Removing one code can put the parts of another beside each other ("^^11"), so until none is left.
        string plain = clean.ToString();
        for (string next = StripColors(plain); next != plain; next = StripColors(plain)) plain = next;
        plain = plain.Trim();
        if (plain.Length <= max) return plain;
        int cut = char.IsHighSurrogate(plain[max - 1]) ? max - 1 : max;
        return plain[..cut].TrimEnd();
    }

    private static string StripColors(string s)
    {
        if (!s.Contains('^')) return s;
        var kept = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '^' && i + 1 < s.Length)
            {
                if (char.IsAsciiDigit(s[i + 1])) { i++; continue; }
                if (s[i + 1] == 'x' && i + 4 < s.Length && char.IsAsciiHexDigit(s[i + 2])
                    && char.IsAsciiHexDigit(s[i + 3]) && char.IsAsciiHexDigit(s[i + 4])) { i += 4; continue; }
            }
            kept.Append(s[i]);
        }
        return kept.ToString();
    }
}

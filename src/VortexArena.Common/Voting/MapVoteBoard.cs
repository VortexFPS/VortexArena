using System;
using System.Collections.Generic;

namespace VortexArena.Common.Voting;

public readonly record struct BoardRect(float X, float Y, float W, float H)
{
    public float Right => X + W;
    public float Bottom => Y + H;
    public bool Holds(float x, float y) => x >= X && y >= Y && x < Right && y < Bottom;
}

/// <summary>
/// Where everything on the end-of-match vote stands: a heading, a grid of picture cards (two columns of three for the
/// usual six maps) and a row of buttons for "again", "random" and "don't care". Also how the keys move over it.
/// </summary>
public sealed class MapVoteBoard
{
    private readonly List<int> _cards = new(), _buttons = new();
    private readonly BoardRect[] _places;

    public BoardRect Sheet { get; }
    public BoardRect Heading { get; }
    public int Columns { get; }
    public int Rows { get; }
    /// <summary>Pixels per design unit: the sheet is drawn for a height of 720.</summary>
    public float Unit { get; }
    /// <summary>The choices on cards and on buttons, by their place on the ballot.</summary>
    public IReadOnlyList<int> Cards => _cards;
    public IReadOnlyList<int> Buttons => _buttons;

    public BoardRect Place(int choice) => _places[choice];

    public MapVoteBoard(IReadOnlyList<MapVoteChoice> choices, float width, float height)
    {
        width = MathF.Max(width, 160f);
        height = MathF.Max(height, 120f);
        Unit = MathF.Min(height / 720f, width / 460f);
        for (int i = 0; i < choices.Count; i++)
            (choices[i].Kind == MapVoteKind.Map ? _cards : _buttons).Add(i);
        _places = new BoardRect[choices.Count];

        float margin = 20f * Unit, gap = 10f * Unit, head = 82f * Unit, foot = _buttons.Count > 0 ? 44f * Unit + gap : 0f;
        float roomW = width - 2f * margin, roomH = MathF.Max(40f, height - 2f * margin - head - foot);
        (Columns, Rows) = Grid(_cards.Count, roomW, roomH, gap);
        float cardH = (roomH - (Rows - 1) * gap) / Rows;
        // Cards wider than 2:1 cut too much off the picture, so on a wide screen the sheet is narrower than the screen.
        float cardW = MathF.Min((roomW - (Columns - 1) * gap) / Columns, cardH * MaxAspect);
        float sheetW = MathF.Min(roomW, MathF.Max(Columns * cardW + (Columns - 1) * gap, MathF.Min(roomW, 560f * Unit)));
        cardW = (sheetW - (Columns - 1) * gap) / Columns;
        float x = MathF.Round((width - sheetW) * 0.5f), y = margin;
        Heading = new BoardRect(x, y, sheetW, head);
        for (int i = 0; i < _cards.Count; i++)
            _places[_cards[i]] = new BoardRect(x + i % Columns * (cardW + gap), y + head + i / Columns * (cardH + gap), cardW, cardH);
        for (int i = 0; i < _buttons.Count; i++)
        {
            float w = (sheetW - (_buttons.Count - 1) * gap) / _buttons.Count;
            _places[_buttons[i]] = new BoardRect(x + i * (w + gap), y + head + roomH + gap, w, 44f * Unit);
        }
        Sheet = new BoardRect(x - margin, 0f, sheetW + 2f * margin, height);
    }

    private const float MaxAspect = 2f, BestAspect = 1.8f;

    private static (int Columns, int Rows) Grid(int cards, float w, float h, float gap)
    {
        if (cards <= 1) return (1, 1);
        if (cards <= 6 && w >= h * 0.8f) return (2, (cards + 1) / 2);     // the usual ballot
        int best = 1;
        float score = float.MaxValue;
        for (int c = 1; c <= cards; c++)
        {
            int rows = (cards + c - 1) / c;
            float cw = (w - (c - 1) * gap) / c, ch = (h - (rows - 1) * gap) / rows;
            if (cw <= 0f || ch <= 0f) continue;
            cw = MathF.Min(cw, ch * MaxAspect);
            // Large pictures first, then the right shape, then no holes in the last row.
            float s = -MathF.Sqrt(cw * MathF.Min(ch, cw / BestAspect)) + (c * rows - cards) * 0.02f * w / c;
            if (s < score) (score, best) = (s, c);
        }
        return (best, (cards + best - 1) / best);
    }

    /// <summary>The choice at a point, or -1.</summary>
    public int At(float x, float y)
    {
        for (int i = 0; i < _places.Length; i++)
            if (_places[i].Holds(x, y)) return i;
        return -1;
    }

    /// <summary>The choice an arrow key leads to: the nearest open one that way, or the same when there is none.
    /// From nowhere (-1) it is the first open one.</summary>
    public int Move(MapVoteBallot ballot, int from, int right, int down)
    {
        if (from < 0 || from >= _places.Length)
        {
            for (int i = 0; i < _places.Length; i++)
                if (Open(ballot, i)) return i;
            return -1;
        }
        BoardRect a = _places[from];
        float ax = a.X + a.W * 0.5f, ay = a.Y + a.H * 0.5f, best = float.MaxValue;
        int to = from;
        for (int i = 0; i < _places.Length; i++)
        {
            if (i == from || !Open(ballot, i)) continue;
            float dx = _places[i].X + _places[i].W * 0.5f - ax, dy = _places[i].Y + _places[i].H * 0.5f - ay;
            float along = right != 0 ? dx * right : dy * down, aside = MathF.Abs(right != 0 ? dy : dx);
            if (along <= 1f || (right != 0 && aside > a.H * 0.5f)) continue;     // sideways stays in the row
            float far = along + aside * 2f;
            if (far < best) (best, to) = (far, i);
        }
        return to;
    }

    /// <summary>Whether a choice can be picked now.</summary>
    public static bool Open(MapVoteBallot ballot, int choice) =>
        ballot.CanChoose && ballot.Phase != MapVotePhase.Decided && choice >= 0 && choice < ballot.Choices.Count
        && ballot.Choices[choice].State == MapVoteChoiceState.Open
        // A team bans a map; the rest is for the vote that follows.
        && (ballot.Phase != MapVotePhase.Ban || ballot.Choices[choice].Kind == MapVoteKind.Map);

    /// <summary>How much of a card's name bar is filled: its share of all votes, so the bars can be compared.</summary>
    public static float Fill(MapVoteBallot ballot, int choice)
    {
        if (ballot.Phase == MapVotePhase.Ban || !ballot.Detail) return 0f;
        float all = 0f;
        foreach (MapVoteChoice c in ballot.Choices)
            if (c.State == MapVoteChoiceState.Open && c.Kind != MapVoteKind.Abstain) all += c.Weight;
        MapVoteChoice own = ballot.Choices[choice];
        return all > 0f && own.State == MapVoteChoiceState.Open && own.Kind != MapVoteKind.Abstain ? System.Math.Clamp(own.Weight / all, 0f, 1f) : 0f;
    }

    /// <summary>The choices with the most votes: they are marked as leading. None while nobody has voted.</summary>
    public static bool Leads(MapVoteBallot ballot, int choice)
    {
        if (ballot.Phase == MapVotePhase.Ban || !ballot.Detail) return false;
        MapVoteChoice own = ballot.Choices[choice];
        if (own.Weight <= 0f || own.Kind == MapVoteKind.Abstain || own.State != MapVoteChoiceState.Open) return false;
        foreach (MapVoteChoice c in ballot.Choices)
            if (c.Kind != MapVoteKind.Abstain && c.State == MapVoteChoiceState.Open && c.Weight > own.Weight + 0.0001f) return false;
        return true;
    }

    /// <summary>The number key of a choice: 1 to 9, 0 for the tenth, two digits (typed with Ctrl) after that.</summary>
    public static string KeyOf(int choice) => choice == 9 ? "0" : (choice + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The share of the current stretch still to go, for the ring around the seconds. The ballot does not say when
    /// the stretch began, so the caller keeps the longest time it has seen.</summary>
    public static float Ring(float left, float longest) => longest > 0f ? System.Math.Clamp(left / longest, 0f, 1f) : 0f;
}

/// <summary>What the end-of-match vote says about itself. <c>Text</c> is a sentence to translate, with <c>%s</c> for each
/// of <c>Args</c>.</summary>
public readonly record struct MapVoteLine(string Text, params string[] Args)
{
    public string Fill(Func<string, string> translate)
    {
        string s = translate(Text);
        int from = 0;     // past what was filled in: a name may have %s in it
        foreach (string arg in Args)
        {
            int at = s.IndexOf("%s", from, StringComparison.Ordinal);
            if (at < 0) break;
            s = s[..at] + arg + s[(at + 2)..];
            from = at + arg.Length;
        }
        return s;
    }

    public static readonly MapVoteLine None = new("");
}

public static class MapVoteText
{
    private static string N(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static MapVoteLine Title(MapVoteBallot b, string team) => b.Phase switch
    {
        MapVotePhase.Ban => b.CanChoose ? new("Ban a map") : new("%s bans a map", team),
        MapVotePhase.Decided => b.Gametype ? new("Next mode") : new("Next map"),
        _ when b.Gametype => new("Vote for the next mode"),
        _ => new("Vote for the next map"),
    };

    /// <summary>How the winner is found, under the title: only where it is not plain "most votes".</summary>
    public static MapVoteLine Rule(MapVoteBallot b) => b.Phase switch
    {
        MapVotePhase.Ban => b.CanChoose ? new("Your team's turn. The most votes decide.") : new("Each team takes maps away in turn, then everyone votes."),
        MapVotePhase.Final => new("Final round: the best %s are left", N(Left(b))),
        MapVotePhase.Decided => MapVoteLine.None,
        _ when b.Style == MapVoteStyle.Weighted => new("Votes of players and spectators count differently"),
        _ when b.Style == MapVoteStyle.Veto => new("The bans are done. Most votes win."),
        _ => MapVoteLine.None,
    };

    public static MapVoteLine Turnout(MapVoteBallot b) =>
        b.Phase == MapVotePhase.Decided || b.Voters <= 0 ? MapVoteLine.None : new("%s of %s voted", N(b.Voted), N(b.Voters));

    public static MapVoteLine Runoff(MapVoteBallot b, float now) =>
        b.Phase == MapVotePhase.Vote && b.ReduceTime > now && b.ReduceCount > 0
            ? new("Top %s stay in %s s", N(b.ReduceCount), N(VoteBoard.Seconds(b.ReduceTime, now))) : MapVoteLine.None;

    private static int Left(MapVoteBallot b)
    {
        int n = 0;
        foreach (MapVoteChoice c in b.Choices)
            if (c.State == MapVoteChoiceState.Open && c.Kind != MapVoteKind.Abstain) n++;
        return n;
    }
}

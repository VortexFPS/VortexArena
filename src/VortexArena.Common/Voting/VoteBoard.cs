using System;
using System.Collections.Generic;
using System.Globalization;

namespace VortexArena.Common.Voting;

/// <summary>Where the tiles of "Call a vote" stand and how the arrow keys move between them. The drawing is the menu's.</summary>
public sealed class VoteBoard
{
    /// <summary>One tile on the board. <c>Index</c> is its place in <see cref="VoteMenu.AllTiles"/>.</summary>
    public readonly record struct Slot(int Index, VoteTile Tile);
    public sealed record Section(string Label, IReadOnlyList<Slot> Slots);

    // What a heading and a tile take up, in the board's own units.
    public const float HeadingHigh = 34f, TileHigh = 64f, SectionGap = 12f;

    public IReadOnlyList<IReadOnlyList<Section>> Columns { get; }
    private readonly List<List<int>> _order = new();
    private readonly List<List<float>> _middle = new();

    /// <param name="state">What the server says about each tile; hidden ones are left out. Null = all can be shown.</param>
    public VoteBoard(VoteMenu menu, VoteMenuState? state, int columns = 2)
    {
        var sections = new List<Section>();
        int index = 0;
        bool known = state is not null && state.Revision == menu.Revision;
        foreach (VoteSection section in menu.Sections)
        {
            var slots = new List<Slot>();
            foreach (VoteTile tile in section.Tiles)
            {
                if (!known || index >= state!.Tiles.Count || state.Tiles[index].Status != VoteTileStatus.Hidden) slots.Add(new Slot(index, tile));
                index++;
            }
            if (slots.Count > 0) sections.Add(new Section(section.Label, slots));
        }
        Columns = Split(sections, System.Math.Max(1, columns));
        foreach (IReadOnlyList<Section> column in Columns)
        {
            var order = new List<int>();
            var middle = new List<float>();
            float y = 0f;
            foreach (Section section in column)
            {
                y += HeadingHigh;
                foreach (Slot slot in section.Slots)
                {
                    order.Add(slot.Index);
                    middle.Add(y + TileHigh * 0.5f);
                    y += TileHigh;
                }
                y += SectionGap;
            }
            _order.Add(order);
            _middle.Add(middle);
        }
    }

    public static float High(Section s) => HeadingHigh + s.Slots.Count * TileHigh + SectionGap;

    /// <summary>The first tile, or -1 on an empty board.</summary>
    public int First => _order.Count > 0 && _order[0].Count > 0 ? _order[0][0] : -1;

    // The sections stay in the server's order, read down the first column and then the next. The cut goes where the
    // tallest column is lowest.
    private static List<IReadOnlyList<Section>> Split(List<Section> sections, int columns)
    {
        var made = new List<IReadOnlyList<Section>>();
        if (sections.Count == 0) return made;
        if (columns == 1 || sections.Count == 1) { made.Add(sections); return made; }
        float total = 0f;
        foreach (Section s in sections) total += High(s);
        int cut = 1;
        float best = float.MaxValue, left = 0f;
        for (int i = 1; i < sections.Count; i++)
        {
            left += High(sections[i - 1]);
            float tallest = MathF.Max(left, (total - left) / (columns - 1));
            if (tallest < best) (best, cut) = (tallest, i);
        }
        made.Add(sections.GetRange(0, cut));
        made.AddRange(Split(sections.GetRange(cut, sections.Count - cut), columns - 1));
        return made;
    }

    /// <summary>The tile an arrow key leads to from <paramref name="from"/>; the same tile at the edge of the board.
    /// Sideways it is the one nearest in height.</summary>
    public int Move(int from, int right, int down)
    {
        for (int c = 0; c < _order.Count; c++)
        {
            int at = _order[c].IndexOf(from);
            if (at < 0) continue;
            if (down != 0) return _order[c][System.Math.Clamp(at + down, 0, _order[c].Count - 1)];
            int to = System.Math.Clamp(c + right, 0, _order.Count - 1);
            if (to == c) return from;
            int nearest = 0;
            for (int i = 1; i < _middle[to].Count; i++)
                if (MathF.Abs(_middle[to][i] - _middle[c][at]) < MathF.Abs(_middle[to][nearest] - _middle[c][at])) nearest = i;
            return _order[to][nearest];
        }
        return First;
    }

    /// <summary>What stands in the way of a tile now. The caller's own state comes first: it holds for every tile.</summary>
    public static VoteTileState StateOf(VoteMenu menu, VoteMenuState? state, int index, float now)
    {
        if (state is null || state.Revision != menu.Revision) return VoteTileState.Ready;
        VoteTileState tile = index >= 0 && index < state.Tiles.Count ? state.Tiles[index] : VoteTileState.Ready;
        if (tile.Status is VoteTileStatus.NotAllowed or VoteTileStatus.Hidden) return tile;
        VoteTileState caller = Now(state.Caller, now);
        tile = Now(tile, now);
        if (caller.Status == VoteTileStatus.Ready) return tile;
        return tile.Status == VoteTileStatus.Waiting && caller.Status == VoteTileStatus.Waiting && tile.Until > caller.Until ? tile : caller;
    }

    // A wait that has run out is over, even before the server says so again.
    private static VoteTileState Now(VoteTileState s, float now) => s.Status == VoteTileStatus.Waiting && s.Until <= now ? VoteTileState.Ready : s;

    /// <summary>"0:42", "3:05": how long until <paramref name="until"/>, never less than nothing.</summary>
    public static string Clock(float until, float now)
    {
        int s = Seconds(until, now);
        return string.Create(CultureInfo.InvariantCulture, $"{s / 60}:{s % 60:00}");
    }

    public static int Seconds(float until, float now)
    {
        float left = until - now;
        return float.IsFinite(left) && left > 0f ? (int)MathF.Min(MathF.Ceiling(left), 35999f) : 0;
    }

    /// <summary>The value a number tile starts at and each step up or down, kept inside its range.</summary>
    public static float StepNumber(VoteTile tile, float value, int steps)
    {
        float step = tile.Step > 0f ? tile.Step : 1f;
        float at = MathF.Round((value - tile.Min) / step) + steps;
        float most = MathF.Floor((tile.Max - tile.Min) / step + 0.0001f);
        return (float)System.Math.Round(tile.Min + System.Math.Clamp(at, 0f, MathF.Max(0f, most)) * step, 4);
    }

    public static float NumberStart(VoteTile tile) => StepNumber(tile, tile.Min + (tile.Max - tile.Min) * 0.5f, 0);

    public static string Number(float value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>The command a client runs for a tile of its own fallback menu, on a server that sends no menu: the same
    /// words the player could type. Null when the value has not been picked or could be read as more than one word; only a
    /// player's name may have spaces, and goes in quotes.</summary>
    public static string? FallbackCommand(VoteTile tile, string value)
    {
        if (tile.Command.Length == 0) return null;
        if (tile.Input == VoteInput.None) return "vote call " + tile.Command;
        if (value.Length is 0 or > VoteMenuLimits.MaxValue) return null;
        bool spaces = false;
        foreach (char c in value)
        {
            if (c is '"' or ';' or '$' or '\\' || char.IsControl(c)) return null;
            if (!char.IsWhiteSpace(c)) continue;
            if (c != ' ' || tile.Input != VoteInput.Player) return null;
            spaces = true;
        }
        return spaces ? $"vote call {tile.Command} \"{value}\"" : $"vote call {tile.Command} {value}";
    }
}

/// <summary>The running vote as the banner shows it.</summary>
public static class VoteBanner
{
    public enum Part : byte { Empty, Yes, No }

    /// <summary>One segment for each voter: yes from the left, no from the right. More than <paramref name="most"/>
    /// voters share the segments, and a side with any vote at all has at least one.</summary>
    public static Part[] Segments(VoteStatus v, int most = 24)
    {
        int voters = System.Math.Max(System.Math.Max(v.Voters, v.Yes + v.No), 1), n = System.Math.Min(voters, System.Math.Max(2, most));
        int yes = Share(v.Yes, voters, n), no = System.Math.Min(Share(v.No, voters, n), n - System.Math.Min(yes, n - (v.No > 0 ? 1 : 0)));
        yes = System.Math.Min(yes, n - no);
        var parts = new Part[n];
        for (int i = 0; i < yes; i++) parts[i] = Part.Yes;
        for (int i = 0; i < no; i++) parts[n - 1 - i] = Part.No;
        return parts;
    }

    private static int Share(int votes, int voters, int n) => votes <= 0 ? 0 : System.Math.Clamp((int)MathF.Round(votes * n / (float)voters), 1, n);

    /// <summary>Where along the bar the vote passes, from 0 to 1.</summary>
    public static float Quorum(VoteStatus v)
    {
        int voters = System.Math.Max(System.Math.Max(v.Voters, v.Yes + v.No), 1);
        return System.Math.Clamp(v.Needed / (float)voters, 0f, 1f);
    }

    /// <summary>How many more yes votes pass it at once.</summary>
    public static int StillNeeded(VoteStatus v) => System.Math.Max(0, v.Needed - v.Yes);
}

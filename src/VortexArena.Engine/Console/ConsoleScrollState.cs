using System;

namespace VortexArena.Engine.Console;

/// <summary>
/// Whether the console view follows new output or is frozen where the reader scrolled to, how many lines have
/// arrived since it froze, and which old lines the ring buffer may drop without moving the text being read.
///
/// <para>Godot-free: the overlay feeds it the scrollbar's numbers and applies what it answers.</para>
/// </summary>
public sealed class ConsoleScrollState
{
    /// <summary>How many extra lines may pile up before old ones are dropped while FOLLOWING. Dropping lines
    /// makes the text widget lay everything out again, so it is done in batches rather than once per line.</summary>
    public const int FollowSlack = 128;

    /// <summary>The same while FROZEN. Larger, so that a reader near the top keeps their text for longer.</summary>
    public const int FrozenSlack = 2048;

    /// <summary>Past <c>capacity × this</c> lines, old lines go even if the reader is looking at them: a console
    /// left scrolled up overnight must not grow without limit.</summary>
    public const int HardLimitFactor = 8;

    private readonly int _capacity;

    public ConsoleScrollState(int capacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    /// <summary>True while the view is held where the user scrolled to.</summary>
    public bool IsFrozen { get; private set; }

    /// <summary>Lines printed since the view froze.</summary>
    public int UnreadLines { get; private set; }

    /// <summary>The jump button's caption.</summary>
    public string BadgeText => UnreadLines switch
    {
        0 => "↓ Jump to bottom",
        1 => "↓ 1 new line",
        _ => $"↓ {UnreadLines} new lines",
    };

    /// <summary>
    /// The user moved the scrollbar. More than <paramref name="threshold"/> pixels above the bottom freezes the
    /// view; anything nearer resumes following and clears the unread count.
    /// </summary>
    public void OnScrolled(double value, double max, double page, double threshold)
    {
        double distance = Math.Max(0, max - page) - value;
        if (distance > threshold)
            IsFrozen = true;
        else
            Resume();
    }

    /// <summary>Lines were appended below. Counted only while frozen: a following view has shown them.</summary>
    public void OnAppended(int lines)
    {
        if (IsFrozen && lines > 0)
            UnreadLines += lines;
    }

    /// <summary>Follow the output again and forget the unread count.</summary>
    public void Resume()
    {
        IsFrozen = false;
        UnreadLines = 0;
    }

    /// <summary>Freeze a view that was just rebuilt, with <paramref name="unread"/> lines below the place it was
    /// frozen at.</summary>
    public void Hold(int unread)
    {
        IsFrozen = true;
        UnreadLines = Math.Max(0, unread);
    }

    /// <summary>
    /// How many of the oldest lines to drop now, given <paramref name="lineCount"/> held. While frozen, never
    /// line <paramref name="firstVisibleLine"/> or anything after it, unless the hard limit is passed.
    /// </summary>
    public int LinesToTrim(int lineCount, int firstVisibleLine)
    {
        int excess = lineCount - _capacity;
        if (excess <= (IsFrozen ? FrozenSlack : FollowSlack))
            return 0;
        if (!IsFrozen || lineCount > _capacity * HardLimitFactor)
            return excess;
        return Math.Clamp(firstVisibleLine, 0, excess);
    }

    /// <summary>True when a trim could be due, so the caller can skip looking up the first visible line.</summary>
    public bool TrimDue(int lineCount) => lineCount - _capacity > (IsFrozen ? FrozenSlack : FollowSlack);

    /// <summary>The scroll offset that keeps the same text on screen after <paramref name="removedHeight"/>
    /// pixels of lines were removed above it.</summary>
    public static double OffsetAfterTrim(double value, double removedHeight) => Math.Max(0, value - removedHeight);

    /// <summary>
    /// The last line starting at or above <paramref name="scroll"/>, by binary search over
    /// <paramref name="lineTop"/> (each line's top edge, ascending).
    /// </summary>
    public static int FirstVisibleLine(int lineCount, double scroll, Func<int, double> lineTop)
    {
        int low = 0, high = lineCount - 1;
        while (low < high)
        {
            int mid = low + (high - low + 1) / 2;
            if (lineTop(mid) <= scroll)
                low = mid;
            else
                high = mid - 1;
        }
        return Math.Max(0, low);
    }

    /// <summary>The scroll offset <paramref name="progress"/> (0..1) of the way through a jump to
    /// <paramref name="target"/>: quick at first, easing out at the end.</summary>
    public static double JumpOffset(double start, double target, double progress)
    {
        double left = 1 - Math.Clamp(progress, 0, 1);
        return target + (start - target) * left * left * left;
    }
}

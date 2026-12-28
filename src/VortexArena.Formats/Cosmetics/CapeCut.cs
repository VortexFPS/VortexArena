namespace VortexArena.Formats.Cosmetics;

/// <summary>How a style of cape is cut and how its cloth behaves.</summary>
/// <param name="Columns">Nodes across, all panels together.</param>
/// <param name="Rows">Nodes down, the first of which hangs from the shoulders.</param>
/// <param name="Panels">Strips that hang side by side without being sewn together.</param>
/// <param name="Top">The part of the shoulder line it hangs from.</param>
/// <param name="Hem">Half its width at the hem, in units.</param>
/// <param name="Length">How far down it reaches: 0 is the shoulders, 1 the soles.</param>
/// <param name="Drag">How strongly air takes hold of it, per second. With <see cref="Weight"/> it decides how far
/// running lifts it.</param>
/// <param name="Weight">The pull downwards, in units per second squared.</param>
/// <param name="Stiff">How much it resists folding, from 0 to 1.</param>
public sealed record CapeCut(int Columns, int Rows, int Panels, float Top, float Hem, float Length, float Drag,
    float Weight, float Stiff)
{
    public int Nodes => Columns * Rows;
    public int Wide => Columns / Panels;

    public static CapeCut Of(int cape) => cape switch
    {
        2 => new(9, 12, 1, 1, 9.5f, .80f, 1.95f, 800, .22f),    // battle: worn, a little lighter
        3 => new(9, 13, 1, 1, 12f, .93f, 1.35f, 860, .32f),     // mantle: velvet and fur, the heaviest
        4 => new(8, 13, 2, .42f, 5.4f, .82f, 2.3f, 760, .2f),   // twintail: two narrow tails
        5 => new(9, 12, 1, .96f, 9f, .78f, 1.6f, 800, .45f),    // cyber: stiff panels
        6 => new(9, 13, 1, 1, 10.5f, .90f, 1.6f, 830, .28f),    // hooded: thick wool
        _ => new(9, 13, 1, 1, 10.5f, .88f, 1.8f, 800, .24f),    // classic
    };
}

namespace FacadeLab;

// A and B are the two halves of ONE wide arch. A dial or wide arch needs
// a quiet reed or fan between it and the next accent. Ends must close.
static class Rhythm
{
    const string Tiles = "RFDAB";
    static readonly int[] Weights = [6, 4, 2, 3, 3];
    const int All = 31;
    static readonly string[][] Rules =
    [
        [],
        ["R", "F", "R", "D", "F"],
        ["RF", "FR", "AB", "RD", "AB"],
        ["RDR", "FAB", "FRF", "ABF", "RFR"],
        ["RABR", "FABF", "RDFR", "FRDR"],
        ["RFDFR", "FRDRF", "ABRAB", "RFRFR"],
        ["RFABFR", "ABRFAB", "FRABRF", "RDFRDR"]
    ];

    static uint Roll(string key, int seed)
    {
        uint h = (uint)seed ^ 2166136261;
        foreach (char c in key) h = unchecked((h ^ c) * 16777619);
        h ^= h >> 16;
        h = unchecked(h * 0x7feb352d);
        return h ^ (h >> 15);
    }

    static bool Fits(char left, char right)
    {
        if (left == 'A' || right == 'B') return left == 'A' && right == 'B';
        return left != right && !(left is 'D' or 'B' && right is 'D' or 'A');
    }

    public static bool Legal(string word) => word.Length > 0 && word[0] != 'B' && word[^1] != 'A'
        && word.All(Tiles.Contains) && Enumerable.Range(1, word.Length - 1).All(i => Fits(word[i - 1], word[i]));

    // '.' is free. Pins are hard constraints even when a solve times out.
    public static string? Grammar(SpanSite s, int seed, string? pins = null)
    {
        if (pins != null && pins.Length != s.Count) return null;
        var choices = Rules[s.Count];
        int start = (int)(Roll(s.Key, seed) % choices.Length);
        for (int j = 0; j < choices.Length; j++)
        {
            var word = choices[(start + j) % choices.Length];
            if (pins == null || Match(word, pins)) return word;
        }
        return null;
    }

    static bool Match(string word, string pins)
    {
        for (int i = 0; i < word.Length; i++)
            if (pins[i] != '.' && pins[i] != word[i]) return false;
        return true;
    }

    // Precompute support masks and weighted Shannon entropy for each small domain.
    static readonly int[] Left = new int[32], Right = new int[32];
    static readonly double[] Entropy = new double[32];
    static Rhythm()
    {
        for (int mask = 1; mask <= All; mask++)
        {
            double total = 0, weighted = 0;
            for (int i = 0; i < Tiles.Length; i++)
            {
                if ((mask & 1 << i) == 0) continue;
                total += Weights[i];
                weighted += Weights[i] * Math.Log(Weights[i]);
                for (int j = 0; j < Tiles.Length; j++)
                {
                    if (Fits(Tiles[j], Tiles[i])) Left[mask] |= 1 << j;
                    if (Fits(Tiles[i], Tiles[j])) Right[mask] |= 1 << j;
                }
            }
            Entropy[mask] = Math.Log(total) - weighted / total;
        }
    }

    public static string? Collapse(SpanSite s, int seed, out string status, string? pins = null, int budget = 6)
    {
        int n = s.Count;
        if (pins != null && (pins.Length != n || pins.Any(c => c != '.' && !Tiles.Contains(c))))
        {
            status = "invalid";
            return null;
        }
        int[] wave = new int[n];
        for (int i = 0; i < n; i++)
            wave[i] = pins == null || pins[i] == '.' ? All : 1 << Tiles.IndexOf(pins[i]);
        wave[0] &= ~(1 << Tiles.IndexOf('B'));
        wave[^1] &= ~(1 << Tiles.IndexOf('A'));
        uint hash = Roll(s.Key, seed);
        for (;;)
        {
            // On a chain a forward and reverse pass establish arc consistency.
            for (int i = 1; i < n; i++) wave[i] &= Right[wave[i - 1]];
            for (int i = n - 2; i >= 0; i--) wave[i] &= Left[wave[i + 1]];
            if (wave.Contains(0)) { status = "contradiction"; return null; }
            double min = double.PositiveInfinity;
            int pick = -1;
            for (int j = 0; j < n; j++)
            {
                int i = (int)((hash + j) % n);
                if (!BitOperations.IsPow2(wave[i]) && Entropy[wave[i]] < min)
                    (min, pick) = (Entropy[wave[i]], i);
            }
            if (pick < 0)
            {
                status = "ok";
                return new string(wave.Select(m => Tiles[BitOperations.TrailingZeroCount(m)]).ToArray());
            }
            if (budget-- <= 0) { status = "budget"; return Grammar(s, seed, pins); }
            int sum = 0;
            for (int k = 0; k < Tiles.Length; k++)
                if ((wave[pick] & 1 << k) != 0) sum += Weights[k];
            hash = unchecked(hash * 1664525 + 1013904223);
            int ticket = (int)((hash >> 8) % sum);
            for (int k = 0; k < Tiles.Length; k++)
                if ((wave[pick] & 1 << k) != 0 && (ticket -= Weights[k]) < 0)
                {
                    wave[pick] = 1 << k;
                    break;
                }
        }
    }

    // Start with the authored rhythm. On one edit, pin all unedited tiles outside
    // the smallest feasible radius. Never cross the end of the current span.
    public static string? Repair(SpanSite s, int seed, string original, int index, char pin)
    {
        if (original.Length != s.Count || !Legal(original) || (uint)index >= s.Count || !Tiles.Contains(pin))
            return null;
        if (original[index] == pin) return original;
        var pins = original.ToCharArray();
        pins[index] = pin;
        for (int radius = 0; radius < s.Count; radius++)
        {
            if (radius > 0)
            {
                if (index >= radius) pins[index - radius] = '.';
                if (index + radius < pins.Length) pins[index + radius] = '.';
            }
            var word = Collapse(s, seed, out _, new string(pins));
            if (word != null) return word;
        }
        return null;
    }
}

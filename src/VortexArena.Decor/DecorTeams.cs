using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// The sides of a team map. Flags, goals, generators and team spawns say whose base is where, and the way a player walks from
/// each says how far its side reaches. Areas on a side are painted and lit in the colour of the team that holds it.
/// </summary>
public static class DecorTeams
{
    /// <summary>One team, counted from 1 as in the game: red, blue, yellow, pink.</summary>
    public readonly record struct Base(int Team, Vector3 Origin);

    public static string NameOf(int team) => team switch { 1 => "Red", 2 => "Blue", 3 => "Yellow", 4 => "Pink", _ => "Common ground" };

    /// <summary>Where each team of a map lives, most telling evidence first. Empty where there are fewer than two teams.</summary>
    public static IReadOnlyList<Base> Find(VmapDocument doc)
    {
        var flags = new List<Base>();
        var others = new List<Base>();
        var starts = new List<Base>();
        foreach (var e in doc.Entities)
        {
            string name = e.ClassName;
            int Suffix(string stem) => name.Length == stem.Length + 1 && name.StartsWith(stem, StringComparison.OrdinalIgnoreCase) && name[^1] is >= '1' and <= '4' ? name[^1] - '0' : 0;
            if (Suffix("item_flag_team") is > 0 and var flag) flags.Add(new(flag, e.Origin()));
            else if (Suffix("info_player_team") is > 0 and var start) starts.Add(new(start, e.Origin()));
            else if (name.Equals("team_CTF_redflag", StringComparison.OrdinalIgnoreCase)) flags.Add(new(1, e.Origin()));
            else if (name.Equals("team_CTF_blueflag", StringComparison.OrdinalIgnoreCase)) flags.Add(new(2, e.Origin()));
            else if (name.StartsWith("team_CTF_red", StringComparison.OrdinalIgnoreCase)) starts.Add(new(1, e.Origin()));
            else if (name.StartsWith("team_CTF_blue", StringComparison.OrdinalIgnoreCase)) starts.Add(new(2, e.Origin()));
            else if (name.Equals("onslaught_generator", StringComparison.OrdinalIgnoreCase))
                others.Add(new(e.Fields.GetValueOrDefault("team") switch { "5" => 1, "14" => 2, "13" => 3, "10" => 4, _ => 0 }, e.Origin()));
            else if (e.BrushIds.Count > 0 && name.StartsWith("nexball_", StringComparison.OrdinalIgnoreCase) && name.EndsWith("goal", StringComparison.OrdinalIgnoreCase))
            {
                int team = name.ToLowerInvariant() switch { "nexball_redgoal" => 1, "nexball_bluegoal" => 2, "nexball_yellowgoal" => 3, "nexball_pinkgoal" => 4, _ => 0 };
                if (doc.FindBrush(e.BrushIds[0]) is { } goal && VmapWinding.TryGetBounds(goal, out var lo, out var hi)) others.Add(new(team, (lo + hi) * .5f));
            }
        }
        foreach (var kind in new[] { flags, others, starts })
        {
            kind.RemoveAll(b => b.Team == 0);
            if (kind.Select(b => b.Team).Distinct().Count() > 1) return kind;
        }
        return [];
    }

    /// <summary>Whose ground every place of a map is.</summary>
    internal sealed class Ground
    {
        // A place is on a side when the way to that base is clearly the shorter one.
        private const float Near = .43f;
        private readonly DecorPlaces _places;
        private readonly (int Team, Func<Vector3, float> Way)[] _ways;
        private readonly int[] _side;
        private readonly bool[] _shared;
        private readonly float[] _lead;

        /// <summary>The teams of the map in the order their colours are numbered.</summary>
        public IReadOnlyList<int> Teams { get; }

        /// <summary>The middle of the base of each of the first two teams.</summary>
        public (Vector3 First, Vector3 Second) Homes { get; private init; }

        internal static Ground? Survey(VmapDocument doc, DecorPlaces places)
        {
            var bases = Find(doc);
            if (bases.Count == 0) return null;
            var ways = bases.GroupBy(b => b.Team).OrderBy(g => g.Key).Select(g => (g.Key, Way: places.Ways(g.Select(b => b.Origin + Vector3.UnitZ * 24)))).ToArray();
            var held = ways.Where(w => w.Way != null).Select(w => (w.Key, w.Way!)).ToArray();
            Vector3 Home(int team) => bases.Where(b => b.Team == team).Aggregate(Vector3.Zero, (sum, b) => sum + b.Origin) / bases.Count(b => b.Team == team);
            return held.Length < 2 ? null : new(places, held) { Homes = (Home(held[0].Key), Home(held[1].Key)) };
        }

        private Ground(DecorPlaces places, (int Team, Func<Vector3, float> Way)[] ways)
        {
            _places = places;
            _ways = ways;
            Teams = [.. ways.Select(w => w.Team)];
            (_side, _shared, _lead) = (new int[places.Count], new bool[places.Count], new float[places.Count]);
            for (int p = 0; p < places.Count; p++)
            {
                var spots = places.Spots(p).ToArray();
                var held = new int[ways.Length + 2];
                foreach (var s in spots) held[SideAt(s)]++;
                _shared[p] = held.Skip(1).Take(ways.Length).Count(h => h > spots.Length * .15f) > 1;
                // A long corridor from the base to the middle still belongs to someone: ask for the average, not for the majority.
                var mean = Balance(spots);
                _side[p] = mean.Share < Near ? mean.Side : ways.Length + 1;
                _lead[p] = 1 - 2 * mean.Share;
            }
        }

        /// <summary>1 and up for a team in <see cref="Teams"/>, one more than there are teams for common ground.</summary>
        public int SideOf(int place) => _side[place];
        /// <summary>True for a place so large that several teams hold a part of it.</summary>
        public bool Shared(int place) => _shared[place];
        public int SideAt(Vector3 p) => Balance([p]) is var b && b.Share < Near ? b.Side : _ways.Length + 1;
        /// <summary>The team whose base is nearer, however little: 1 and up, never common ground.</summary>
        public int HalfAt(Vector3 p) => Math.Max(1, Balance([p]).Side);
        /// <summary>0 halfway between the bases, 1 in the middle of one.</summary>
        public float Lead(int place) => _lead[place];
        public float Lead(IEnumerable<Vector3> spots) => 1 - 2 * Balance(spots).Share;

        // The nearest base, and the way to it as a share of the way from it to the next one.
        private (int Side, float Share) Balance(IEnumerable<Vector3> spots)
        {
            var sum = new float[_ways.Length];
            int n = 0;
            foreach (var p in spots)
            {
                var far = _ways.Select(w => w.Way(p)).ToArray();
                if (far.Any(float.IsNaN)) continue;
                for (int i = 0; i < far.Length; i++) sum[i] += far[i];
                n++;
            }
            if (n == 0) return (0, .5f);
            var order = Enumerable.Range(0, sum.Length).OrderBy(i => sum[i]).ThenBy(i => i).ToArray();
            float near = sum[order[0]], next = sum[order[1]];
            return (order[0] + 1, near / MathF.Max(1, near + next));
        }
    }

    // Linear reflectance of the paint, and the light of a lamp behind coloured glass.
    private static (Vector3 Paint, Vector3 Lamp) ColoursOf(int team) => team switch
    {
        1 => (new(.62f, .045f, .03f), new(1, .34f, .22f)),
        2 => (new(.035f, .13f, .62f), new(.3f, .52f, 1)),
        3 => (new(.68f, .45f, .03f), new(1, .8f, .3f)),
        _ => (new(.62f, .07f, .32f), new(1, .4f, .75f)),
    };

    private static float Luma(Vector3 c) => Vector3.Dot(c, new(.2126f, .7152f, .0722f));

    /// <summary>How plainly a pigment says one team: brick and brass are not red, slate is not blue.</summary>
    internal static float Claims(Vector3 c, int team)
    {
        float top = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
        if (top < 1e-3f) return 0;
        c /= top;
        static float Ramp(float x, float none, float full) => Math.Clamp((x - none) / (full - none), 0, 1);
        return team switch
        {
            1 => c.X < 1 ? 0 : Ramp(c.Y, .5f, .22f) * Ramp(c.Z, .62f, .35f),
            2 => c.Z < 1 ? 0 : Ramp(c.X, .72f, .4f) * Ramp(c.Y, .9f, .6f),
            3 => c.X < 1 ? 0 : Ramp(c.Y, .5f, .66f) * Ramp(c.Z, .4f, .15f),
            _ => c.X < 1 ? 0 : Ramp(c.Y, .5f, .2f) * Ramp(c.Z, .3f, .5f),
        };
    }

    /// <summary>
    /// The districts of a theme once as they are, once for each team and once for the ground between them. Paint that would name the
    /// wrong team is replaced whatever the strength of the tint, since a blue base with red walls is worse than one without colour.
    /// </summary>
    internal static DecorDistrict[] Paint(IReadOnlyList<DecorDistrict> districts, IReadOnlyList<int> teams, float strength)
    {
        strength = Math.Clamp(strength, 0, 1);
        var all = new List<DecorDistrict>(districts);
        for (int side = 1; side <= teams.Count + 1; side++)
        {
            int team = side <= teams.Count ? teams[side - 1] : 0;
            all.AddRange(districts.Select(d => Dress(d, team, teams, strength)));
        }
        return [.. all];
    }

    private static DecorDistrict Dress(DecorDistrict d, int team, IReadOnlyList<int> teams, float strength)
    {
        var (paint, lamp) = team > 0 ? ColoursOf(team) : (new Vector3(.40f, .36f, .28f), Vector3.One);
        // The pigment of the side, as light or as dark as the one it replaces. The strong colour stays pure: lightened, red is pink.
        Vector3 Shade(Vector3 c, float least, bool pure)
        {
            float level = MathF.Max(Luma(c), least), share = Math.Clamp(level / Luma(paint), .04f, 2.2f);
            var rgb = paint * share;
            float top = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
            return top <= .85f ? rgb : pure ? rgb * (.85f / top) : Vector3.Lerp(rgb * (.85f / top), new(.6f), Math.Clamp(top - .85f, 0, .4f));
        }
        // Orange under blue makes purple. The more a pigment lies across from the colour of the side, the more of it goes before the coat.
        (Vector3 Paint, float Lost) Prime(Vector3 c)
        {
            float level = Luma(c), top = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
            Vector3 hue = c - new Vector3(level), own = paint - new Vector3(Luma(paint));
            if (team == 0 || top < 1e-3f || hue.LengthSquared() < 1e-8f) return (c, 0);
            float across = .5f - .5f * Vector3.Dot(Vector3.Normalize(hue), Vector3.Normalize(own)), strong = 1 - MathF.Min(c.X, MathF.Min(c.Y, c.Z)) / top;
            float lost = Math.Clamp(across * strong * strength * 2.6f, 0, .92f);
            return (Vector3.Lerp(c, new(level), lost), lost * strong);
        }
        Vector3 Coat(Vector3 c, float amount, float least = 0, bool pure = false)
        {
            if (c == Vector3.Zero) return c;
            float wrong = teams.Where(t => t != team).Select(t => Claims(c, t)).DefaultIfEmpty().Max();
            // On common ground nothing takes a side, but a theme keeps some of its own colour there.
            // What lost its own colour gets more of the new one, or a teal wall ends as mud in a red base.
            var (primed, lost) = Prime(c);
            float mix = team > 0 ? MathF.Max((amount + .4f * lost) * strength, wrong * MathF.Min(1, .35f + strength)) : wrong * MathF.Min(.9f, strength + .25f);
            return Vector3.Lerp(primed, Shade(c, least, pure), Math.Clamp(mix, 0, 1));
        }
        var accent = d.Accent == Vector3.Zero && d.Frame != Vector3.Zero ? d.Frame * .7f : d.Accent;
        return d with
        {
            Wall = Coat(d.Wall, .3f),
            Dado = Coat(d.Dado, 1.15f, .028f),
            Frame = Coat(d.Frame, .22f),
            Metal = Coat(d.Metal, .12f),
            Accent = Coat(accent, 1.5f, .1f, true),
            Floor = Coat(d.Floor, .16f),
            Tile = Coat(d.Tile, .75f, .02f),
            Lamp = new(lamp, team > 0 ? Math.Clamp(strength * 1.1f, 0, .9f) : 0),
        };
    }

    /// <summary>
    /// The enamel of a pipe, a valve or a housing in a district. Its orange is the same in every theme, and on the ground of a team it
    /// says the wrong thing, so there it takes the colour of that team, as light or as dark as it was. Steel, brass and lit parts stay.
    /// </summary>
    internal static Vector4 Enamel(Vector4 colour, DecorDistrict? d)
    {
        if (d == null || d.Lamp.W <= 0 || d.Accent == Vector3.Zero || colour.W is 0 or .5f) return colour;
        var c = new Vector3(colour.X, colour.Y, colour.Z);
        float top = MathF.Max(c.X, MathF.Max(c.Y, c.Z)), low = MathF.Min(c.X, MathF.Min(c.Y, c.Z));
        if (top < .15f || low > top * .15f) return colour;
        var own = d.Accent / MathF.Max(d.Accent.X, MathF.Max(d.Accent.Y, d.Accent.Z));
        float share = Math.Clamp(Luma(c) / MathF.Max(Luma(own), .01f), .2f, .9f);
        return new(Vector3.Lerp(c, own * share, Math.Clamp(d.Lamp.W * 1.5f, 0, 1)), colour.W);
    }

    /// <summary>
    /// The cloth of a banner in a district. A banner is red or blue in the drawing of its theme, and on a team map that names a side.
    /// There it takes the strong colour of the ground it hangs on, also between the bases. Without teams it stays as drawn.
    /// </summary>
    internal static Vector4 Cloth(Vector4 colour, DecorDistrict? d)
    {
        if (d == null || d.Lamp == default || d.Accent == Vector3.Zero || colour.W is 0 or .5f) return colour;
        var c = new Vector3(colour.X, colour.Y, colour.Z);
        if (MathF.Max(Claims(c, 1), Claims(c, 2)) < .5f) return colour;
        var own = d.Accent / MathF.Max(d.Accent.X, MathF.Max(d.Accent.Y, d.Accent.Z));
        return new(own * Math.Clamp(Luma(c) / MathF.Max(Luma(own), .01f), .2f, .9f), colour.W);
    }

    /// <summary>The colour of a lamp in a district: tinted glass keeps the lamp as bright as it was.</summary>
    internal static Vector3 LampColour(Vector3 colour, DecorDistrict? d)
    {
        if (d == null) return colour;
        colour *= d.Light;
        if (d.Lamp.W <= 0) return colour;
        float top = MathF.Max(colour.X, MathF.Max(colour.Y, colour.Z));
        return Vector3.Lerp(colour, new Vector3(d.Lamp.X, d.Lamp.Y, d.Lamp.Z) * top, d.Lamp.W);
    }
}

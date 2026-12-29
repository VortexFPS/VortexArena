using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using VortexArena.Common.MapCameras;
using VortexArena.Common.Math;

namespace VortexArena.Engine.MapCameras;

/// <summary>
/// Finds good places to look at a map from when nobody has saved any. It looks for the busy spots (big items, flags,
/// jump pads, clusters of weapons and spawns), tries several hundred raised places around each by casting rays, and
/// keeps the few that see the most, see it from different sides, and have nothing in front of the lens. The same map
/// always gives the same cameras.
/// </summary>
public static class MapCameraGenerator
{
    public const int MinCameras = 4, MaxCameras = 6;

    /// <summary>Nothing solid is nearer to a camera than this. The drifting lobby camera needs some of it.</summary>
    public const float Clearance = 28f;

    /// <summary>A camera with something this near in the middle of its picture looks at a wall.</summary>
    public const float WallDistance = 240f;

    private const float SightRange = 3200f;
    private const float Beyond = 32000f;        // through any map, so a ray that meets nothing has left it
    private const int Columns = 13, Rows = 7;   // the rays that sample a picture
    private const float Aspect = 16f / 9f;

    /// <summary>What a camera would show.</summary>
    /// <param name="Interest">Weight of the things in sight, less for far ones.</param>
    /// <param name="Depth">Mean distance of the picture, 0 to 1.</param>
    /// <param name="Floor">Share of the picture that is ground.</param>
    /// <param name="Near">Share taken by things right in front of the lens.</param>
    /// <param name="Sky">Share that is sky.</param>
    /// <param name="Bare">Share that looks past the map's drawn surfaces.</param>
    /// <param name="Middle">Distance of what is in the middle.</param>
    public readonly record struct View(float Interest, float Depth, float Floor, float Near, float Sky, float Bare, float Middle);

    private sealed class Candidate
    {
        public Vector3 Eye, Angles;
        public int Hub;
        public float Quick, Score;
        public View View;
        public ulong[] Sees = Array.Empty<ulong>();
        public bool Authored;
    }

    private readonly record struct Hub(Vector3 At, float Weight, MapInterest Main);

    /// <summary>The cameras of a map, the preview's first. Empty only for a map with nothing in it.</summary>
    /// <param name="floor">The playable floor if it is known already; otherwise it is searched for.</param>
    public static MapCameraCatalog Generate(MapSpace space, PlayableSpace? floor = null, CancellationToken cancel = default)
    {
        floor ??= PlayableSpace.Build(space, cancel);
        List<MapInterest> interests = Interests(space, floor);
        List<Hub> hubs = Hubs(space, interests, floor);
        List<Candidate> candidates = Candidates(space, interests, hubs, floor, cancel);
        List<Candidate> chosen = Choose(candidates, interests);
        return new MapCameraCatalog(space.Map, Name(chosen, interests, floor), generated: true);
    }

    /// <summary>What the map offers to look at. A map without items, such as a race track, is known by its floor.</summary>
    private static List<MapInterest> Interests(MapSpace space, PlayableSpace? floor)
    {
        var list = new List<MapInterest>(space.Interests);
        if (floor is not null && list.Count < 12)
        {
            int step = Math.Max(1, floor.Floor.Count / 24);
            for (int i = step / 2; i < floor.Floor.Count; i += step)
                list.Add(new MapInterest(floor.Floor[i] + new Vector3(0f, 0f, 40f), 0.4f, "area", "Area", true));
        }
        return list;
    }

    /// <summary>The busy spots, busiest first, apart from each other.</summary>
    private static List<Hub> Hubs(MapSpace space, List<MapInterest> interests, PlayableSpace? floor)
    {
        var scored = new List<Hub>(interests.Count);
        foreach (MapInterest a in interests)
        {
            float sum = 0f;
            foreach (MapInterest b in interests)
            {
                float d = Vector3.Distance(a.Position, b.Position);
                if (d < 1200f) sum += b.Weight * MathF.Exp(-d * d / (500f * 500f));
            }
            scored.Add(new Hub(a.Position, sum + a.Weight, a));
        }
        // The middle of the map is where paths cross, whether or not anything lies there.
        if (floor is { Floor.Count: > 0 })
        {
            Vector3 mean = Vector3.Zero;
            foreach (Vector3 p in floor.Floor) mean += p;
            mean /= floor.Floor.Count;
            Vector3 mid = floor.Floor.MinBy(p => Vector3.DistanceSquared(p, mean)) + new Vector3(0f, 0f, 40f);
            float busiest = scored.Count > 0 ? scored.Max(h => h.Weight) : 1f;
            scored.Add(new Hub(mid, busiest * 0.8f, new MapInterest(mid, 1.5f, "mid", "Middle", true)));
        }

        var hubs = new List<Hub>();
        float apart = Math.Clamp((space.Maxs - space.Mins).Length() * 0.07f, 250f, 700f);
        foreach (Hub h in scored.OrderByDescending(h => h.Weight))
        {
            if (hubs.Count >= 12) break;
            if (hubs.All(o => Vector3.Distance(o.At, h.At) > apart)) hubs.Add(h);
        }
        return hubs;
    }

    private static List<Candidate> Candidates(MapSpace space, List<MapInterest> interests, List<Hub> hubs,
        PlayableSpace? floor, CancellationToken cancel)
    {
        var all = new List<Candidate>();
        ReadOnlySpan<float> elevations = [10f, 20f, 32f, 46f];
        ReadOnlySpan<float> distances = [380f, 620f, 950f, 1400f];
        for (int h = 0; h < hubs.Count; h++)
        {
            cancel.ThrowIfCancellationRequested();
            // From a little above the hub, so its own pedestal is not in the way.
            Vector3 aim = hubs[h].At + new Vector3(0f, 0f, 30f);
            if (!space.Open(aim, 1f)) aim = hubs[h].At;
            for (int turn = 0; turn < 24; turn++)
                foreach (float elevation in elevations)
                {
                    (float sy, float cy) = MathF.SinCos((turn * 15f + elevation) * QMath.Deg2Rad);
                    (float sp, float cp) = MathF.SinCos(elevation * QMath.Deg2Rad);
                    var way = new Vector3(cy * cp, sy * cp, sp);
                    MapSpace.Sight sight = space.Look(aim, aim + way * (distances[^1] + 64f));
                    if (sight.StartSolid) continue;
                    float reach = sight.Fraction * (distances[^1] + 64f) - 48f;
                    float last = 0f;
                    foreach (float distance in distances)
                    {
                        float d = MathF.Min(distance, reach);
                        if (d < 300f || d - last < 120f) break;
                        last = d;
                        Add(aim + way * d, MapSpace.AnglesTo(-way), h, authored: false);
                    }
                }
        }
        foreach ((Vector3 eye, Vector3 angles) in space.Intermissions)
            Add(eye, angles, -1, authored: true);

        // The full look at a picture costs a hundred rays, so only the promising ones get it: the best of each hub.
        var finalists = all.GroupBy(c => c.Hub).SelectMany(g => g.OrderByDescending(c => c.Quick).Take(36)).ToList();
        ReadOnlySpan<float> turns = [0f, -18f, 18f], tilts = [0f, -8f, 8f];
        foreach (Candidate c in finalists)
        {
            cancel.ThrowIfCancellationRequested();
            float best = float.NegativeInfinity;
            Vector3 straight = c.Angles;
            // Turning a little, or looking lower, often trades a bare wall for the rest of the room.
            foreach (float yaw in c.Authored ? turns[..1] : turns)
                foreach (float pitch in c.Authored ? tilts[..1] : tilts)
                {
                    var angles = new Vector3(Math.Clamp(straight.X + pitch, -20f, 60f), straight.Y + yaw, 0f);
                    View view = Examine(space, interests, c.Eye, angles, MapCameraPoint.DefaultFov, null);
                    float score = Score(view, HeightAboveGround(space, c.Eye)) - (yaw == 0f ? 0f : 0.05f);
                    if (score <= best) continue;
                    best = score;
                    c.Angles = angles;
                    c.View = view;
                }
            c.Score = best + (c.Authored ? 0.5f : 0f);
            c.Sees = new ulong[(interests.Count + 63) / 64];
            Examine(space, interests, c.Eye, c.Angles, MapCameraPoint.DefaultFov, c.Sees);
        }
        return finalists;

        void Add(Vector3 eye, Vector3 angles, int hub, bool authored)
        {
            eye = MapCameraCatalog.Round(eye, 0);
            if (!space.Open(eye, Clearance)) return;
            if (floor is not null && (eye.X < floor.Mins.X || eye.Y < floor.Mins.Y || eye.X > floor.Maxs.X || eye.Y > floor.Maxs.Y)) return;
            float seen = 0f;
            foreach (MapInterest i in interests)
                if (InPicture(eye, angles, i.Position, 0.9f, out float d) && space.Sees(eye, i.Position)) seen += Worth(i, d);
            all.Add(new Candidate { Eye = eye, Angles = angles, Hub = hub, Quick = seen, Authored = authored });
        }
    }

    private static float HeightAboveGround(MapSpace space, Vector3 eye)
    {
        const float Far = 1500f;
        return space.Look(eye, eye - new Vector3(0f, 0f, Far)).Fraction * Far;
    }

    private static float Worth(MapInterest i, float distance) => i.Weight / (1f + distance * distance / (1500f * 1500f));

    private static bool InPicture(Vector3 eye, Vector3 angles, Vector3 p, float part, out float distance)
    {
        QMath.AngleVectors(angles, out Vector3 forward, out Vector3 right, out Vector3 up);
        Vector3 d = p - eye;
        distance = d.Length();
        float ahead = Vector3.Dot(d, forward);
        if (ahead < 64f || distance > SightRange) return false;
        Vector2 half = new MapCameraPoint { Id = "" }.HalfExtents(Aspect) * part;
        return MathF.Abs(Vector3.Dot(d, right)) < ahead * half.X && MathF.Abs(Vector3.Dot(d, up)) < ahead * half.Y;
    }

    /// <summary>Look through a camera. Used by the solver, and by the tests on what it found.</summary>
    public static View Examine(MapSpace space, MapCameraPoint camera) =>
        Examine(space, space.Interests, camera.Origin, camera.Angles, camera.EffectiveFov, null);

    private static View Examine(MapSpace space, IReadOnlyList<MapInterest> interests, Vector3 eye, Vector3 angles, float fov, ulong[]? sees)
    {
        float interest = 0f;
        for (int i = 0; i < interests.Count; i++)
        {
            if (!InPicture(eye, angles, interests[i].Position, 0.92f, out float d) || !space.Sees(eye, interests[i].Position)) continue;
            interest += Worth(interests[i], d);
            if (sees is not null) sees[i / 64] |= 1UL << (i % 64);
        }
        if (sees is not null) return default;

        QMath.AngleVectors(angles, out Vector3 forward, out Vector3 right, out Vector3 up);
        Vector2 half = new MapCameraPoint { Id = "", Fov = fov }.HalfExtents(Aspect);
        float depth = 0f, ground = 0f, near = 0f, sky = 0f, bare = 0f, middle = 0f;
        for (int row = 0; row < Rows; row++)
            for (int column = 0; column < Columns; column++)
            {
                float x = (column - (Columns - 1) / 2) / (Columns / 2f), y = (row - (Rows - 1) / 2) / (Rows / 2f);
                Vector3 way = Vector3.Normalize(forward + right * (x * half.X) + up * (y * half.Y));
                MapSpace.Sight s = space.Look(eye, eye + way * Beyond);
                float d = s.Fraction * Beyond;
                if (row == Rows / 2 && column == Columns / 2) middle = d;
                depth += MathF.Min(d, 1800f) / 1800f;
                if (s.Sky) sky++;
                else if (s.Bare) bare++;
                else if (s.Normal.Z > 0.7f) ground++;
                if (d < 170f) near++;
            }
        const float Rays = Rows * Columns;
        return new View(interest, depth / Rays, ground / Rays, near / Rays, sky / Rays, bare / Rays, middle);
    }

    /// <summary>How good a picture is. The parts are of a size, so none wins alone.</summary>
    internal static float Score(View v, float height)
    {
        float score = 3f * (1f - MathF.Exp(-v.Interest / 6f)) + 1.6f * MathF.Min(v.Depth, 0.75f) + 1.2f * MathF.Min(v.Floor, 0.45f);
        score += 0.4f * Math.Clamp((height - 60f) / 140f, 0f, 1f);
        score -= 5f * v.Near + 4f * v.Bare + 2f * MathF.Max(0f, v.Sky - 0.35f);
        if (v.Middle < WallDistance) score -= 2f;
        return score;
    }

    /// <summary>A picture without a flaw that no score makes up for: a wall in the middle or close by, or the
    /// undrawn outside of the map in view.</summary>
    private static bool Clean(View v) => v.Middle >= WallDistance && v.Near < 0.2f && v.Bare < 0.1f && v.Interest > 0f;

    /// <summary>The best clean pictures, and flawed ones only when the map does not give enough of those.</summary>
    private static List<Candidate> Choose(List<Candidate> candidates, List<MapInterest> interests)
    {
        var chosen = new List<Candidate>();
        Choose(chosen, candidates.Where(c => Clean(c.View)), interests, MaxCameras);
        if (chosen.Count < MinCameras) Choose(chosen, candidates.Where(c => !Clean(c.View)), interests, MinCameras);
        return chosen;
    }

    /// <summary>The best picture first, then whichever adds most to those already taken.</summary>
    private static void Choose(List<Candidate> chosen, IEnumerable<Candidate> from, List<MapInterest> interests, int most)
    {
        var left = from.Where(c => chosen.All(o => Vector3.Distance(c.Eye, o.Eye) >= 160f)).OrderByDescending(c => c.Score).ToList();
        while (chosen.Count < most && left.Count > 0)
        {
            Candidate? best = null;
            float gain = float.NegativeInfinity;
            foreach (Candidate c in left)
            {
                float alike = 0f;
                foreach (Candidate o in chosen) alike = MathF.Max(alike, Alike(c, o, interests));
                float g = c.Score - 2.5f * alike;
                if (g > gain) { gain = g; best = c; }
            }
            // Four are always taken, more only while they are worth it.
            if (chosen.Count >= MinCameras && gain < 0.35f * chosen[0].Score) break;
            chosen.Add(best!);
            left.RemoveAll(c => Vector3.Distance(c.Eye, best!.Eye) < 160f);
        }
    }

    private static float Alike(Candidate a, Candidate b, List<MapInterest> interests)
    {
        float both = 0f, either = 0.001f;
        for (int i = 0; i < interests.Count; i++)
        {
            ulong bit = 1UL << (i % 64);
            bool x = (a.Sees[i / 64] & bit) != 0, y = (b.Sees[i / 64] & bit) != 0;
            if (x || y) either += interests[i].Weight;
            if (x && y) both += interests[i].Weight;
        }
        float near = MathF.Exp(-Vector3.DistanceSquared(a.Eye, b.Eye) / (600f * 600f));
        return 0.65f * both / either + 0.35f * near;
    }

    private static IEnumerable<MapInterest> Seen(Candidate c, List<MapInterest> interests) =>
        interests.Where((_, i) => (c.Sees[i / 64] & (1UL << (i % 64))) != 0);

    /// <summary>What a view is of: the weightiest thing in it, near ones and those in the middle first.</summary>
    private static MapInterest? Main(Candidate c, List<MapInterest> interests)
    {
        QMath.AngleVectors(c.Angles, out Vector3 forward, out _, out _);
        MapInterest? main = null;
        float best = 0f;
        foreach (MapInterest i in Seen(c, interests))
        {
            Vector3 d = i.Position - c.Eye;
            float worth = i.Weight * i.Weight / (1f + d.LengthSquared() / (900f * 900f)) * Vector3.Dot(Vector3.Normalize(d), forward);
            if (worth <= best) continue;
            best = worth;
            main = i;
        }
        return main;
    }

    private static List<MapCameraPoint> Name(List<Candidate> chosen, List<MapInterest> interests, PlayableSpace? floor)
    {
        var cameras = new List<MapCameraPoint>(chosen.Count);
        float top = chosen.Count > 0 ? MathF.Max(chosen.Max(c => c.View.Interest), 0.01f) : 1f;
        foreach (Candidate c in chosen)
        {
            MapInterest? main = Main(c, interests);
            string label = c.Authored ? "Map maker's view" : main?.Label ?? "Area";
            string id = MapCameraCatalog.Slug(label);
            int n = 1;
            while (cameras.Any(o => o.Id == (n == 1 ? id : $"{id}-{n}"))) n++;
            var tags = new List<string>();
            if (c.Authored) tags.Add("intermission");
            foreach (string tag in Seen(c, interests).OrderByDescending(i => i.Weight).Select(i => i.Tag).Distinct().Take(3)) tags.Add(tag);
            if (floor is not null && c.Eye.Z > floor.ReferenceZ + 250f && c.View.Depth > 0.35f) tags.Add("overview");
            cameras.Add(new MapCameraPoint
            {
                Id = n == 1 ? id : $"{id}-{n}",
                Label = n == 1 ? label : $"{label} {n}",
                Origin = c.Eye,
                Angles = MapCameraCatalog.Round(new Vector3(c.Angles.X, MathF.IEEERemainder(c.Angles.Y, 360f), 0f), 1),
                ActionWeight = MathF.Round(0.5f + 1.5f * c.View.Interest / top, 2),
                IsHeroPreview = cameras.Count == 0,
                Tags = tags,
            });
        }
        return cameras;
    }
}

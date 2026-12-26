using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public sealed partial class DecorFieldSampler
{
    // Room edits and dial changes must not depend on which neighbouring rooms have
    // already been solved. Cache only views of the source map, never placed pieces.
    private LandmarkViews? _landmarkViews;
    internal LandmarkViews Landmarks => _landmarkViews ??= new(this);

    private DecorPlaces? _places;
    private (bool Known, DecorTeams.Ground? Ground) _teams;
    /// <summary>The rooms of the map and what can be seen from each.</summary>
    internal DecorPlaces Places => _places ??= new(_map);

    /// <summary>Traces the trim and finds the places at the same time. A whole map needs both, and neither uses the other.</summary>
    internal void Survey()
    {
        if (_places == null) Parallel.Invoke(() => _ = TrimLines, () => _places = new(_map));
    }
    /// <summary>Whose side every place is on, or null on a map without teams.</summary>
    internal DecorTeams.Ground? Teams
    {
        get
        {
            if (!_teams.Known) _teams = (true, DecorTeams.Ground.Survey(_document, Places));
            return _teams.Ground;
        }
    }

    internal sealed class LandmarkViews
    {
        private readonly DecorFieldSampler _fields;
        private readonly VmapPickIndex _curves = new();
        private readonly List<(Vector3 Eye, int Kind)> _eyes = [];
        private readonly Dictionary<int,int> _silhouettes = [];

        internal int PrincipalRoom { get; }

        internal LandmarkViews(DecorFieldSampler fields)
        {
            _fields = fields;
            var map = fields.Map;
            var halls = map.Surfaces.Where(w => !w.Ignored && !w.IsPatch && w.Class == SurfaceClass.Wall &&
                w.Height >= 132 && w.SpanLength >= 166).Select(w => w.RoomId).ToHashSet();
            // Exterior air pockets above buildings can be larger than every
            // playable hall on an open map. Prefer a hall players enter directly.
            var starts = map.Entities.Where(e => e.Kind == GameplayEntityKind.Spawn)
                .Select(e => e.RoomId).ToHashSet();
            PrincipalRoom = map.Rooms.Where(r => !r.Ignored && halls.Contains(r.Id))
                .OrderByDescending(r => starts.Contains(r.Id)).ThenByDescending(r => r.VoxelCount)
                .ThenBy(r => r.Id).Select(r => r.Id).FirstOrDefault();
            var cells = new HashSet<(int, int, int, int)>();
            void Add(Vector3 p, int kind)
            {
                if (!fields.TryCameraEye(p, out var eye) || !map.Voxels.TryGetCell(eye, out var air)
                    || air.InLiquid || air.ClearanceHeight < 56) return;
                // Multiple ammo boxes on a shelf should contribute as one viewpoint.
                if (cells.Add(((int)MathF.Floor(eye.X/96), (int)MathF.Floor(eye.Y/96),
                    (int)MathF.Floor(eye.Z/64), kind))) _eyes.Add((eye, kind));
            }
            foreach (var e in map.Entities.OrderBy(e => e.EntityId))
            {
                if (e.Kind == GameplayEntityKind.Spawn) Add(e.Origin, 0);
                else if (e.Kind is GameplayEntityKind.Item or GameplayEntityKind.Weapon or GameplayEntityKind.Flag)
                    Add(e.Origin + Vector3.UnitZ * 12, 1);
                else if (e.Kind is GameplayEntityKind.Teleporter or GameplayEntityKind.JumpPad)
                    Add(e.Origin + Vector3.UnitZ * 24, 2);
            }
            foreach (var portal in map.Portals.Where(p => p.IsWalkable))
                Add(portal.Center with { Z = portal.ClearMin.Z + 38 }, 2);
            foreach (var f in map.Features.Where(f => !f.Ignored))
            {
                if (f.Kind is InterpretedFeatureKind.Doorway or InterpretedFeatureKind.Passage)
                    Add(f.Center with { Z = f.ClearMin.Z + 38 }, 2);
                else if (f.Kind == InterpretedFeatureKind.Ramp || (f.Kind == InterpretedFeatureKind.Stairs && f.StepCount >= 3))
                    Add(f.Center + Vector3.UnitZ * 40, 2);
            }
            var patchDoc = new VmapDocument();
            patchDoc.Patches.AddRange(fields.Patches.Values);
            _curves.EnsureBuilt(patchDoc, 0);

            // Start with the main halls. Prefer a different crown and support layout
            // on the far side of a portal. Densely connected hubs reuse the least
            // common neighbouring silhouette once all three have been assigned.
            foreach (var room in map.Rooms.OrderByDescending(r => r.FootprintArea).ThenBy(r => r.Id))
            {
                int[] counts = new int[3];
                foreach (int other in room.AdjacentRoomIds)
                    if (_silhouettes.TryGetValue(other, out int shape)) counts[shape]++;
                _silhouettes[room.Id] = Array.IndexOf(counts, counts.Min());
            }
        }

        internal int Silhouette(int roomId) => _silhouettes.GetValueOrDefault(roomId);

        // Three samples distinguish an exposed facade from a glimpse through a
        // keyhole. Trace across room boundaries, including curved obstructions.
        internal float Exposure(Vector3 center, Vector3 normal, Vector3 right, float width)
        {
            if (_eyes.Count == 0) return 1;
            var target = center + normal * 2;
            var shoulder = right * Math.Min(width * .32f, 180);
            Span<float> best = stackalloc float[3];
            best.Clear();
            bool Clear(Vector3 eye, Vector3 wall)
            {
                var ray = wall - eye;
                float length = ray.Length();
                return !_fields.BlocksLight(eye, ray / length, length)
                    && (_curves.Patches.Count == 0 || !VmapPicking.IsOccluded(_curves, eye, wall));
            }
            foreach (var (eye, kind) in _eyes)
            {
                var delta = eye - target;
                float d2 = delta.LengthSquared();
                if (d2 < 96*96 || d2 > 1500*1500) continue;
                float distance = MathF.Sqrt(d2);
                float facing = Vector3.Dot(delta, normal) / distance;
                if (facing < .36f || MathF.Abs(delta.Z) > .66f * distance) continue;
                // Reward a broad field seen close to head-on at a readable size.
                float score = facing * Math.Clamp(width / distance, .2f, 1);
                if (score <= best[kind] || !Clear(eye, target)) continue;
                float visible = .3f;
                if (Clear(eye, target - shoulder)) visible += .35f;
                if (Clear(eye, target + shoulder)) visible += .35f;
                best[kind] = Math.Max(best[kind], score * visible);
            }
            return best[0] * 1.15f + best[1] + best[2] * .85f;
        }
    }
}

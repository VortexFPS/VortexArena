using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;

namespace VortexArena.Server.Bot.Neural;

/// <summary>The kinds of map furniture the policy is told about, one-hot in the observation.</summary>
public enum MapFeatureKind : byte
{
    None = 0,
    /// <summary><c>trigger_push</c> / <c>trigger_push_velocity</c>: a launch, with a known landing point.</summary>
    JumpPad = 1,
    /// <summary><c>trigger_teleport</c>: an instant relocation, with a known exit.</summary>
    Teleporter = 2,
    /// <summary>A warpzone plane: continuous space, so the exit direction matters more than the exit point.</summary>
    Warpzone = 3,
    /// <summary><c>trigger_hurt</c>: a volume to avoid, or to escape from if already inside.</summary>
    Hurt = 4,
    /// <summary><c>func_plat</c> / <c>func_door</c> / <c>func_train</c>: a floor that moves.</summary>
    Mover = 5,
    /// <summary><c>func_ladder</c> / <c>func_water</c>: gravity-free climbing.</summary>
    Ladder = 6,
}

/// <summary>
/// One piece of map furniture, reduced to what the policy needs: where it is, what it does, and
/// <b>where it puts you</b>.
///
/// <para>That last part is the whole point. A jump pad the policy can only see is a thing to avoid; a jump
/// pad whose landing point is in the observation is a route. The same for a teleporter's exit. Baking the
/// outcome is the difference between the network learning "stay off the blue glow" and learning to plan
/// through it.</para>
/// </summary>
public struct MapFeature
{
    public MapFeatureKind Kind;

    /// <summary>Volume the feature occupies (world AABB).</summary>
    public Vector3 Mins, Maxs;

    /// <summary>Centre of the volume, precomputed because every query uses it.</summary>
    public Vector3 Centre;

    /// <summary>
    /// Where entering this feature puts you. For a jump pad, the solved landing point; for a teleporter,
    /// the destination origin; for a warpzone, a point just past the exit plane. Equal to
    /// <see cref="Centre"/> for features that do not move you (hurt volumes, ladders).
    /// </summary>
    public Vector3 Exit;

    /// <summary>
    /// Seconds between entering and arriving at <see cref="Exit"/>. Jump-pad flight time; ~0 for a
    /// teleporter. Lets the policy weigh a 2.5 s pad ride against running around.
    /// </summary>
    public float TransitTime;

    /// <summary>
    /// Live state, refreshed per think for the movers: 0..1 travel phase (0 = at Pos1, 1 = at Pos2). Zero
    /// for static features.
    /// </summary>
    public float State;

    /// <summary>Damage per application for <see cref="MapFeatureKind.Hurt"/>; 0 elsewhere.</summary>
    public float Damage;

    /// <summary>True when <see cref="Exit"/> was resolved from a usable live destination (never self-centre fallback).</summary>
    public bool HasResolvedExit;

    /// <summary>The entity this was derived from, so <see cref="State"/> can be refreshed.</summary>
    public Entity? Source;

    public readonly bool Contains(Vector3 p)
        => p.X >= Mins.X && p.X <= Maxs.X && p.Y >= Mins.Y && p.Y <= Maxs.Y && p.Z >= Mins.Z && p.Z <= Maxs.Z;

    /// <summary>Squared distance from <paramref name="p"/> to the volume (0 when inside).</summary>
    public readonly float DistanceSquared(Vector3 p)
    {
        float dx = p.X < Mins.X ? Mins.X - p.X : p.X > Maxs.X ? p.X - Maxs.X : 0f;
        float dy = p.Y < Mins.Y ? Mins.Y - p.Y : p.Y > Maxs.Y ? p.Y - Maxs.Y : 0f;
        float dz = p.Z < Mins.Z ? Mins.Z - p.Z : p.Z > Maxs.Z ? p.Z - Maxs.Z : 0f;
        return dx * dx + dy * dy + dz * dz;
    }
}

/// <summary>
/// The map's furniture list, built once from the entity table and queried per think for the K nearest.
///
/// <para><b>Built from entities, not waypoints.</b> Parity finding D3 records that the port only creates
/// teleporter and jumppad waypoints on the no-file fallback path, so every shipped map reports
/// <c>teleportWps = 0</c> and the whole teleport-traversal machinery is live code that never fires. Reading
/// the entities directly (what Base does at <c>jumppads.qc:720</c> and <c>teleporters.qc:260</c>) sidesteps
/// that bug rather than inheriting it.</para>
/// </summary>
public sealed class MapFeatures
{
    /// <summary>How many nearest features the observation carries.</summary>
    public const int ObservedCount = 4;

    /// <summary>Floats per observed feature: direction (3), log distance (1), kind one-hot (7), exit dir (3), transit (1), state (1).</summary>
    public const int FloatsPerFeature = 16;

    /// <summary>Total floats this channel contributes.</summary>
    public const int ObservationFloats = ObservedCount * FloatsPerFeature;

    /// <summary>Beyond this range a feature is not worth an observation slot.</summary>
    public const float RelevanceRadius = 1400f;

    private const float BucketCellSize = 512f;
    private const float InvBucketCellSize = 1f / BucketCellSize;
    private const int BucketThreshold = 16;
    private const int MaxCellsPerFeature = 16;

    private readonly List<MapFeature> _features = new();
    private readonly List<int> _moverIndices = new();
    private readonly List<int> _oversizedStatic = new();
    private readonly Dictionary<long, List<int>> _staticBuckets = new();
    private bool _useSpatialBuckets;
    private int[] _visitTag = Array.Empty<int>();
    private int _visitEpoch;

    private readonly int[] _nearestScratch = new int[ObservedCount];
    private readonly float[] _nearestDist = new float[ObservedCount];

    private static long BucketKey(int cx, int cy) => ((long)cx << 32) | (uint)cy;
    private static int BucketCoord(float v) => (int)MathF.Floor(v * InvBucketCellSize);

    public IReadOnlyList<MapFeature> All => _features;
    public int Count => _features.Count;
    internal ReadOnlySpan<MapFeature> AsSpan() => CollectionsMarshal.AsSpan(_features);

    /// <summary>
    /// Scan an entity list and build the feature set. Safe to call again after the map's entities settle;
    /// the previous set is discarded.
    /// </summary>
    public void Build(IEnumerable<Entity> entities, IReadOnlyList<Warpzone>? warpzones = null)
    {
        _features.Clear();
        foreach (Entity e in entities)
        {
            if (e.IsFreed) continue;
            MapFeatureKind kind = Classify(e.ClassName);
            if (kind == MapFeatureKind.None) continue;
            // Once the world's linked warpzone records are available they are authoritative: the trigger
            // entity alone knows its box, but not the paired exit transform. Adding both would spend two of
            // the four observation slots on one portal, with one of them falsely claiming it exits in place.
            if (kind == MapFeatureKind.Warpzone && warpzones is not null) continue;

            Vector3 mins = e.AbsMin, maxs = e.AbsMax;
            if (mins == maxs) { mins = e.Origin + e.Mins; maxs = e.Origin + e.Maxs; }
            if (mins == maxs)
            {
                // A point entity (a target_position destination used as a ladder marker, say). Give it a
                // nominal box so distance queries behave.
                mins = e.Origin - new Vector3(16f, 16f, 16f);
                maxs = e.Origin + new Vector3(16f, 16f, 16f);
            }

            Vector3 centre = (mins + maxs) * 0.5f;
            var f = new MapFeature
            {
                Kind = kind,
                Mins = mins,
                Maxs = maxs,
                Centre = centre,
                Exit = centre,
                TransitTime = 0f,
                State = 0f,
                Damage = kind == MapFeatureKind.Hurt ? e.Dmg : 0f,
                Source = e,
            };

            ResolveExit(ref f, e);
            _features.Add(f);
        }

        if (warpzones is not null)
        {
            foreach (Warpzone wz in warpzones)
            {
                if (!wz.Linked || wz.Trigger is not { IsFreed: false } trigger) continue;
                Vector3 mins = trigger.AbsMin, maxs = trigger.AbsMax;
                if (mins == maxs)
                {
                    mins = trigger.Origin + trigger.Mins;
                    maxs = trigger.Origin + trigger.Maxs;
                }
                if (mins == maxs)
                {
                    mins = wz.Transform.InOrigin - new Vector3(24f, 64f, 64f);
                    maxs = wz.Transform.InOrigin + new Vector3(24f, 64f, 64f);
                }

                _features.Add(new MapFeature
                {
                    Kind = MapFeatureKind.Warpzone,
                    Mins = mins,
                    Maxs = maxs,
                    Centre = wz.Transform.InOrigin,
                    // The plane itself often lies inside the wall that owns the portal. One nav cell along the
                    // exit normal lands in the room the player actually emerges into and therefore on a usable span.
                    Exit = wz.Transform.OutOrigin + wz.Transform.OutForward * NavField.CellSize,
                    HasResolvedExit = true,
                    TransitTime = 0f,
                    State = 1f,
                    Source = trigger,
                });
            }
        }

        RebuildSpatialIndex();
    }

    private void RebuildSpatialIndex()
    {
        _moverIndices.Clear();
        _oversizedStatic.Clear();
        _staticBuckets.Clear();

        ReadOnlySpan<MapFeature> span = CollectionsMarshal.AsSpan(_features);
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i].Kind == MapFeatureKind.Mover)
                _moverIndices.Add(i);
        }

        _useSpatialBuckets = span.Length > BucketThreshold;
        if (!_useSpatialBuckets)
            return;

        if (_visitTag.Length < span.Length)
            _visitTag = new int[span.Length];
        _visitEpoch = 0;

        for (int i = 0; i < span.Length; i++)
        {
            ref readonly MapFeature f = ref span[i];
            if (f.Kind == MapFeatureKind.Mover) continue;
            int x0 = BucketCoord(f.Mins.X), y0 = BucketCoord(f.Mins.Y);
            int x1 = BucketCoord(f.Maxs.X), y1 = BucketCoord(f.Maxs.Y);
            if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) > MaxCellsPerFeature)
            {
                _oversizedStatic.Add(i);
                continue;
            }
            for (int cx = x0; cx <= x1; cx++)
            {
                for (int cy = y0; cy <= y1; cy++)
                {
                    long k = BucketKey(cx, cy);
                    if (!_staticBuckets.TryGetValue(k, out List<int>? list))
                        _staticBuckets[k] = list = new List<int>(4);
                    list.Add(i);
                }
            }
        }
    }

    private static MapFeatureKind Classify(string cn) => cn switch
    {
        "trigger_push" or "trigger_push_velocity" => MapFeatureKind.JumpPad,
        "trigger_teleport" or "target_teleporter" => MapFeatureKind.Teleporter,
        "trigger_warpzone" or "func_warpzone" => MapFeatureKind.Warpzone,
        "func_ladder" or "func_water" => MapFeatureKind.Ladder,
        _ =>
            cn.StartsWith("trigger_hurt", StringComparison.Ordinal) ? MapFeatureKind.Hurt
            : cn.StartsWith("func_plat", StringComparison.Ordinal)
              || cn.StartsWith("func_door", StringComparison.Ordinal)
              || cn.StartsWith("func_train", StringComparison.Ordinal)
              || cn.StartsWith("func_bobbing", StringComparison.Ordinal) ? MapFeatureKind.Mover
            : MapFeatureKind.None,
    };

    /// <summary>
    /// Work out where the feature deposits whoever enters it. Jump pads get the real destination and a
    /// ballistic flight time; teleporters validate usability with <see cref="Teleporters.TryResolveUsableDestination"/>
    /// so missing targets and observer-only teleporters/destinations leave <see cref="MapFeature.HasResolvedExit"/>
    /// false rather than falsely claiming a usable warp exit.
    /// </summary>
    private static void ResolveExit(ref MapFeature f, Entity e)
    {
        switch (f.Kind)
        {
            case MapFeatureKind.JumpPad:
            {
                Entity? dest = e.Enemy is { IsFreed: false } ? e.Enemy : null;
                if (dest is null && !string.IsNullOrEmpty(e.Target))
                {
                    foreach (Entity d in MapMover.FindByTargetName(e.Target))
                    {
                        if (!d.IsFreed) { dest = d; break; }
                    }
                }
                if (dest is null)
                {
                    f.HasResolvedExit = false;
                    return;
                }
                Vector3 torg = dest.Origin + (dest.Mins + dest.Maxs) * 0.5f;
                f.Exit = torg;
                f.HasResolvedExit = true;
                // QC trigger_push_calculatevelocity solves an arc that apexes `height` above the higher of
                // the two endpoints; the flight time is the fall from that apex to the destination. Height 0
                // means "use the default arc", which the solver treats as a 100 qu rise.
                float rise = e.Height > 0f ? e.Height : 100f;
                float gravity = MathF.Max(1f, Cvars.FloatOr("sv_gravity", 800f));
                float apex = MathF.Max(f.Centre.Z, torg.Z) + rise;
                float upTime = MathF.Sqrt(MathF.Max(0f, 2f * (apex - f.Centre.Z) / gravity));
                float downTime = MathF.Sqrt(MathF.Max(0f, 2f * (apex - torg.Z) / gravity));
                f.TransitTime = upTime + downTime;
                break;
            }
            case MapFeatureKind.Teleporter:
            {
                if (!Teleporters.TryResolveUsableDestination(e, out Entity? dest) || dest is null)
                {
                    f.HasResolvedExit = false;
                    f.TransitTime = 0f;
                    return;
                }
                f.Exit = dest.Origin;
                f.HasResolvedExit = true;
                f.TransitTime = 0f;
                break;
            }
            case MapFeatureKind.Mover:
            {
                // The exit of a lift is the top of its travel: that is where riding it gets you.
                f.Exit = e.Pos2 != Vector3.Zero ? e.Pos2 : f.Centre;
                f.HasResolvedExit = e.Pos2 != Vector3.Zero;
                break;
            }
        }
    }

    /// <summary>
    /// Refresh the per-think live state of the movers (their travel phase). Everything else is static, so
    /// this touches only the handful of entities whose height changes.
    /// </summary>
    public void RefreshState()
    {
        if (_moverIndices.Count == 0) return;
        Span<MapFeature> span = CollectionsMarshal.AsSpan(_features);
        for (int mi = 0; mi < _moverIndices.Count; mi++)
        {
            int i = _moverIndices[mi];
            ref MapFeature f = ref span[i];
            if (f.Source is not { IsFreed: false } src) continue;
            Vector3 p1 = src.Pos1, p2 = src.Pos2;
            float spanLen = (p2 - p1).Length();
            f.State = spanLen > 1f ? Math.Clamp((src.Origin - p1).Length() / spanLen, 0f, 1f) : 0f;
            // The volume moves with the platform, so the AABB has to follow or the distance query points at
            // where the lift used to be.
            Vector3 mins = src.AbsMin, maxs = src.AbsMax;
            if (mins != maxs)
            {
                f.Mins = mins; f.Maxs = maxs; f.Centre = (mins + maxs) * 0.5f;
            }
        }
    }

    /// <summary>
    /// Write the K nearest features to <paramref name="origin"/> into <paramref name="dest"/>, egocentric
    /// and rotated into the frame given by <paramref name="forward"/>. Unused slots are zeroed, which reads
    /// as "no feature" because the kind one-hot is all-zero there.
    /// </summary>
    public void WriteObservation(Vector3 origin, Vector3 forward, Span<float> dest)
    {
        if (dest.Length < ObservationFloats)
            throw new ArgumentException($"need {ObservationFloats} floats", nameof(dest));

        float fx = forward.X, fy = forward.Y;
        float flen = MathF.Sqrt(fx * fx + fy * fy);
        if (flen < 1e-4f) { fx = 1f; fy = 0f; } else { fx /= flen; fy /= flen; }

        WriteObservationNormalized(origin, fx, fy, dest, alreadyCleared: false);
    }

    internal void WriteObservationNormalized(Vector3 origin, float fx, float fy, Span<float> dest, bool alreadyCleared)
    {
        if (!alreadyCleared)
            dest[..ObservationFloats].Clear();

        ReadOnlySpan<MapFeature> features = CollectionsMarshal.AsSpan(_features);
        if (features.Length == 0)
            return;

        int[] nearestIdx = _nearestScratch;
        float[] nearestDist = _nearestDist;
        for (int i = 0; i < ObservedCount; i++) { nearestIdx[i] = -1; nearestDist[i] = float.MaxValue; }

        float maxSq = RelevanceRadius * RelevanceRadius;
        float ox = origin.X, oy = origin.Y, oz = origin.Z;

        if (!_useSpatialBuckets)
        {
            for (int i = 0; i < features.Length; i++)
                ConsiderFeature(in features[i], i, ox, oy, oz, ref maxSq, nearestIdx, nearestDist);
        }
        else
        {
            if (++_visitEpoch == int.MaxValue)
            {
                Array.Clear(_visitTag);
                _visitEpoch = 1;
            }
            int epoch = _visitEpoch;
            int[] visitTag = _visitTag;

            for (int i = 0; i < _oversizedStatic.Count; i++)
            {
                int idx = _oversizedStatic[i];
                visitTag[idx] = epoch;
                ConsiderFeature(in features[idx], idx, ox, oy, oz, ref maxSq, nearestIdx, nearestDist);
            }
            for (int i = 0; i < _moverIndices.Count; i++)
            {
                int idx = _moverIndices[i];
                visitTag[idx] = epoch;
                ConsiderFeature(in features[idx], idx, ox, oy, oz, ref maxSq, nearestIdx, nearestDist);
            }

            int x0 = BucketCoord(ox - RelevanceRadius), y0 = BucketCoord(oy - RelevanceRadius);
            int x1 = BucketCoord(ox + RelevanceRadius), y1 = BucketCoord(oy + RelevanceRadius);
            for (int cx = x0; cx <= x1; cx++)
            {
                for (int cy = y0; cy <= y1; cy++)
                {
                    if (!_staticBuckets.TryGetValue(BucketKey(cx, cy), out List<int>? list))
                        continue;
                    for (int bi = 0; bi < list.Count; bi++)
                    {
                        int idx = list[bi];
                        if (visitTag[idx] == epoch) continue;
                        visitTag[idx] = epoch;
                        ConsiderFeature(in features[idx], idx, ox, oy, oz, ref maxSq, nearestIdx, nearestDist);
                    }
                }
            }
        }

        for (int k = 0; k < ObservedCount; k++)
        {
            int idx = nearestIdx[k];
            if (idx < 0) break;
            ref readonly MapFeature f = ref features[idx];
            int w = k * FloatsPerFeature;

            WriteLocalDir(dest, ref w, f.Centre - origin, fx, fy);
            dest[w++] = MathF.Log(1f + MathF.Sqrt(nearestDist[k])) * 0.2f;

            // Kind one-hot (slots already zeroed by dest.Clear()).
            dest[w + (int)f.Kind] = 1f;
            w += 7;

            WriteLocalDir(dest, ref w, f.Exit - origin, fx, fy);
            dest[w++] = MathF.Min(f.TransitTime, 8f) * 0.25f;
            dest[w++] = f.Kind == MapFeatureKind.Hurt ? MathF.Min(f.Damage / 100f, 2f) : f.State;
        }
    }

    private static void ConsiderFeature(in MapFeature f, int idx, float ox, float oy, float oz,
        ref float maxSq, int[] nearestIdx, float[] nearestDist)
    {
        float dx = ox < f.Mins.X ? f.Mins.X - ox : ox > f.Maxs.X ? ox - f.Maxs.X : 0f;
        float dx2 = dx * dx;
        if (dx2 > maxSq) return;
        float dy = oy < f.Mins.Y ? f.Mins.Y - oy : oy > f.Maxs.Y ? oy - f.Maxs.Y : 0f;
        float dxy2 = dx2 + dy * dy;
        if (dxy2 > maxSq) return;
        float dz = oz < f.Mins.Z ? f.Mins.Z - oz : oz > f.Maxs.Z ? oz - f.Maxs.Z : 0f;
        float d = dxy2 + dz * dz;
        if (d > maxSq) return;

        // Insertion into a K=4 sorted list, breaking equal-distance ties by smaller feature index so spatial
        // bucket order is 100% bit-identical to a linear scan.
        for (int k = 0; k < ObservedCount; k++)
        {
            float dk = nearestDist[k];
            if (d > dk || (d == dk && idx >= nearestIdx[k])) continue;
            for (int j = ObservedCount - 1; j > k; j--)
            {
                nearestDist[j] = nearestDist[j - 1];
                nearestIdx[j] = nearestIdx[j - 1];
            }
            nearestDist[k] = d;
            nearestIdx[k] = idx;
            if (nearestIdx[ObservedCount - 1] >= 0)
                maxSq = nearestDist[ObservedCount - 1];
            return;
        }
    }

    /// <summary>
    /// Write a world offset as (forward, right, up) in the goal frame, each scaled so a typical arena
    /// distance lands inside [-1,1]. 512 qu is roughly a room. Same handedness as
    /// <c>NeuralObservation.ToFrame</c>.
    /// </summary>
    private static void WriteLocalDir(Span<float> dest, ref int w, Vector3 delta, float fx, float fy)
    {
        const float scale = 1f / 512f;
        dest[w++] = Math.Clamp((delta.X * fx + delta.Y * fy) * scale, -4f, 4f);
        dest[w++] = Math.Clamp((delta.X * fy - delta.Y * fx) * scale, -4f, 4f);
        dest[w++] = Math.Clamp(delta.Z * scale, -4f, 4f);
    }

    /// <summary>
    /// The feature the given point is standing inside, if any. Used by the reward (entering a hurt volume)
    /// and by the training env's episode-abort test.
    /// </summary>
    public bool TryFind(Vector3 point, MapFeatureKind kind, out MapFeature found)
    {
        for (int i = 0; i < _features.Count; i++)
        {
            if (_features[i].Kind != kind || !_features[i].Contains(point)) continue;
            found = _features[i];
            return true;
        }
        found = default;
        return false;
    }

    /// <summary>
    /// Returns true if the world AABB [<paramref name="boxMins"/>, <paramref name="boxMaxs"/>] overlaps any
    /// <see cref="MapFeatureKind.Hurt"/> volume (matching <c>TriggerTouch</c> bounding-box overlap semantics,
    /// including overhead hurt triggers that intersect the upper standing hull 40–50 qu above floor).
    /// </summary>
    public bool OverlapsHurtBox(Vector3 boxMins, Vector3 boxMaxs)
    {
        // Match TriggerTouch.Run's 1-qu DP areagrid expansion (SV_LinkEdict_TouchAreaGrid).
        for (int i = 0; i < _features.Count; i++)
        {
            MapFeature f = _features[i];
            if (f.Kind != MapFeatureKind.Hurt) continue;
            if (boxMins.X - 1f <= f.Maxs.X && boxMaxs.X + 1f >= f.Mins.X
                && boxMins.Y - 1f <= f.Maxs.Y && boxMaxs.Y + 1f >= f.Mins.Y
                && boxMins.Z - 1f <= f.Maxs.Z && boxMaxs.Z + 1f >= f.Mins.Z)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns true if a hull [<paramref name="hullMins"/>, <paramref name="hullMaxs"/>] swept linearly from
    /// <paramref name="from"/> to <paramref name="to"/> overlaps any <see cref="MapFeatureKind.Hurt"/> volume.
    /// </summary>
    public bool SweptHullOverlapsHurt(Vector3 from, Vector3 to, Vector3 hullMins, Vector3 hullMaxs)
    {
        Vector3 boxMins = Vector3.Min(from, to) + hullMins;
        Vector3 boxMaxs = Vector3.Max(from, to) + hullMaxs;
        return OverlapsHurtBox(boxMins, boxMaxs);
    }
}

using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests.FairPlay;

public sealed class ServerVisibilityCullerTests
{
    /// <summary>Minimal analytic AABB wall trace service for deterministic unit tests.</summary>
    private sealed class BoxWallTraceService : ITraceService
    {
        public (Vector3 Min, Vector3 Max)[] Walls { get; }
        public int TraceCount { get; private set; }

        public BoxWallTraceService(params (Vector3 Min, Vector3 Max)[] walls) => Walls = walls;

        public TraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, MoveFilter filter, Entity? ignore)
        {
            TraceCount++;
            float bestT = 1f;
            bool startSolid = false;
            for (int i = 0; i < Walls.Length; i++)
            {
                var (wMin, wMax) = Walls[i];
                if (Contains(wMin, wMax, start))
                {
                    startSolid = true;
                    bestT = 0f;
                    break;
                }
                if (IntersectSegmentAabb(start, end, wMin, wMax, out float t) && t < bestT)
                    bestT = t;
            }
            return new TraceResult
            {
                StartSolid = startSolid,
                AllSolid = startSolid,
                Fraction = bestT,
                EndPos = start + (end - start) * bestT,
            };
        }

        public int PointContents(Vector3 point) => 0;
        public bool CheckPvs(Vector3 viewpoint, Vector3 target) => true;

        private static bool Contains(Vector3 min, Vector3 max, Vector3 p)
            => p.X >= min.X && p.X <= max.X && p.Y >= min.Y && p.Y <= max.Y && p.Z >= min.Z && p.Z <= max.Z;

        private static bool IntersectSegmentAabb(Vector3 a, Vector3 b, Vector3 min, Vector3 max, out float tEnter)
        {
            Vector3 d = b - a;
            float tmin = 0f, tmax = 1f;
            for (int axis = 0; axis < 3; axis++)
            {
                float o = axis == 0 ? a.X : axis == 1 ? a.Y : a.Z;
                float dir = axis == 0 ? d.X : axis == 1 ? d.Y : d.Z;
                float lo = axis == 0 ? min.X : axis == 1 ? min.Y : min.Z;
                float hi = axis == 0 ? max.X : axis == 1 ? max.Y : max.Z;
                if (MathF.Abs(dir) < 1e-7f)
                {
                    if (o < lo || o > hi) { tEnter = 1f; return false; }
                }
                else
                {
                    float inv = 1f / dir;
                    float t1 = (lo - o) * inv;
                    float t2 = (hi - o) * inv;
                    if (t1 > t2) (t1, t2) = (t2, t1);
                    tmin = MathF.Max(tmin, t1);
                    tmax = MathF.Min(tmax, t2);
                    if (tmin > tmax) { tEnter = 1f; return false; }
                }
            }
            tEnter = tmin;
            return tmin >= 0f && tmin <= 1f;
        }
    }

    [Fact]
    public void UnobstructedEnemy_IsVisibleInSingleTrace()
    {
        var trace = new BoxWallTraceService();
        var state = new PeerLosCullState(123u);
        ReadOnlySpan<Vector3> eyes = stackalloc Vector3[] { new(0, 0, 24) };

        bool vis = ServerVisibilityCuller.CanSeeEntity(
            trace, state, in LosCullSettings.Default, entityId: 2, isPlayer: true, now: 10f,
            eyes, Vector3.Zero, 0.05f,
            new Vector3(300 - 16, -16, -24), new Vector3(300 + 16, 16, 45), Vector3.Zero,
            out bool directLos);

        Assert.True(vis);
        Assert.True(directLos);
        Assert.Equal(1, trace.TraceCount);
    }

    [Fact]
    public void SolidWall_CullsEnemyAndThinWallClampsEyeJitter()
    {
        // Thin 12-unit wall right in front of the viewer at X in [8, 20], spanning wide Y/Z.
        // Without wall-clamped eye jitter (EyeJitter=16), jittering X by +16 would poke through X=20.
        var trace = new BoxWallTraceService((new Vector3(8, -500, -500), new Vector3(20, 500, 500)));
        var state = new PeerLosCullState(42u);
        ReadOnlySpan<Vector3> eyes = stackalloc Vector3[] { new(0, 0, 24) };

        for (int tick = 0; tick < 20; tick++)
        {
            bool vis = ServerVisibilityCuller.CanSeeEntity(
                trace, state, in LosCullSettings.Default, entityId: 2, isPlayer: true, now: 10f + tick * 0.015f,
                eyes, Vector3.Zero, 0f,
                new Vector3(200 - 16, -16, -24), new Vector3(200 + 16, 16, 45), Vector3.Zero,
                out bool directLos);

            Assert.False(vis);
            Assert.False(directLos);
        }
    }

    [Fact]
    public void LingerWindow_HoldsVisibilityBrieflyThenCulls()
    {
        var openTrace = new BoxWallTraceService();
        var wallTrace = new BoxWallTraceService((new Vector3(100, -500, -500), new Vector3(120, 500, 500)));
        var state = new PeerLosCullState(7u);
        var cfg = LosCullSettings.Default with { DelayPlayers = 0.25f };
        ReadOnlySpan<Vector3> eyes = stackalloc Vector3[] { new(0, 0, 24) };
        Vector3 bMin = new(300 - 16, -16, -24), bMax = new(300 + 16, 16, 45);

        // Seen at t=10.0s -> linger until 10.25s.
        Assert.True(ServerVisibilityCuller.CanSeeEntity(openTrace, state, in cfg, 5, true, 10.0f, eyes, Vector3.Zero, 0f, bMin, bMax, Vector3.Zero, out bool los1));
        Assert.True(los1);

        // Occluded at t=10.15s -> still visible via linger, but directLos == false.
        Assert.True(ServerVisibilityCuller.CanSeeEntity(wallTrace, state, in cfg, 5, true, 10.15f, eyes, Vector3.Zero, 0f, bMin, bMax, Vector3.Zero, out bool los2));
        Assert.False(los2);

        // Still occluded at t=10.30s -> linger expired -> culled.
        Assert.False(ServerVisibilityCuller.CanSeeEntity(wallTrace, state, in cfg, 5, true, 10.30f, eyes, Vector3.Zero, 0f, bMin, bMax, Vector3.Zero, out bool los3));
        Assert.False(los3);
    }

    [Fact]
    public void PeekLookahead_RevealsCornerPeekBeforeLatePopIn_WithoutPiercingWall()
    {
        // Corner wall occupies X in [80, 120], Y in [-500, 50]. Past Y > 50 is an open hallway.
        var trace = new BoxWallTraceService((new Vector3(80, -500, -500), new Vector3(120, 50, 500)));
        var state = new PeerLosCullState(99u);
        ReadOnlySpan<Vector3> eyes = stackalloc Vector3[] { new(0, 0, 24) };
        Vector3 enemyMin = new(240 - 16, 120 - 16, -24), enemyMax = new(240 + 16, 120 + 16, 45);

        // Standing still at Y=0: wall blocks line from (0,0) to (240,120) since at X=100, Y=50 hits wall.
        var stateStill = new PeerLosCullState(99u);
        bool stillVis = ServerVisibilityCuller.CanSeeEntity(
            trace, stateStill, in LosCullSettings.Default, 3, true, 5f,
            eyes, Vector3.Zero, 0.10f, enemyMin, enemyMax, Vector3.Zero, out _);
        Assert.False(stillVis);

        // Strafing toward the open doorway (+Y at 500 qu/s with 100 ms ping -> lookahead 0.15 s -> +75 qu in Y):
        // lookahead eye moves cleanly to (0, 75, 24) past the corner and sees the enemy early!
        bool peekVis = ServerVisibilityCuller.CanSeeEntity(
            trace, state, in LosCullSettings.Default, 3, true, 5f,
            eyes, new Vector3(0, 500, 0), 0.10f, enemyMin, enemyMax, Vector3.Zero, out bool directLos);
        Assert.True(peekVis);
        Assert.True(directLos);

        // Running straight INTO the solid wall (+X at 1000 qu/s): lookahead clamps at wall face and still culls!
        var stateWall = new PeerLosCullState(99u);
        bool wallVis = ServerVisibilityCuller.CanSeeEntity(
            trace, stateWall, in LosCullSettings.Default, 3, true, 5f,
            eyes, new Vector3(1000, 0, 0), 0.15f, enemyMin, enemyMax, Vector3.Zero, out _);
        Assert.False(wallVis);
    }

    [Fact]
    public void WarpzoneExitEye_KeepsPortalVisibleEnemyUnculled()
    {
        // Solid wall blocks direct line from primary eye (0,0,24) to enemy at (500,0,24).
        var trace = new BoxWallTraceService((new Vector3(100, -500, -500), new Vector3(120, 500, 500)));
        var state = new PeerLosCullState(55u);
        // Second eye is the warpzone exit transformed eye at (400, 0, 24), which has clear LOS to (500, 0, 24).
        ReadOnlySpan<Vector3> eyes = stackalloc Vector3[] { new(0, 0, 24), new(400, 0, 24) };

        bool vis = ServerVisibilityCuller.CanSeeEntity(
            trace, state, in LosCullSettings.Default, 9, true, 2f,
            eyes, Vector3.Zero, 0f,
            new Vector3(500 - 16, -16, -24), new Vector3(500 + 16, 16, 45), Vector3.Zero,
            out bool directLos);

        Assert.True(vis);
        Assert.True(directLos);
    }
}

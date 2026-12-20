using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Bsp;
using Xunit;

namespace VortexArena.Tests;

public sealed class BspCollisionCacheTests
{
    private static BspData MakeTestBsp(float floorZ = 0f)
    {
        // A minimal valid BSP with two brushes: one worldspawn floor box and one inline "*1" moving box.
        var textures = new[]
        {
            new BspTexture("textures/common/caulk", 0, Q3Contents.Solid),
            new BspTexture("textures/metal/floor", Q3SurfaceFlags.Slick, Q3Contents.Solid),
        };
        var planes = new[]
        {
            // World floor box: [-128,128] x [-128,128] x [floorZ-32, floorZ]
            new BspPlane(new Vector3(-1, 0, 0), 128),
            new BspPlane(new Vector3( 1, 0, 0), 128),
            new BspPlane(new Vector3(0, -1, 0), 128),
            new BspPlane(new Vector3(0,  1, 0), 128),
            new BspPlane(new Vector3(0, 0, -1), -(floorZ - 32f)),
            new BspPlane(new Vector3(0, 0,  1), floorZ),
            // Inline submodel *1 box: [-16,16]^3
            new BspPlane(new Vector3(-1, 0, 0), 16),
            new BspPlane(new Vector3( 1, 0, 0), 16),
            new BspPlane(new Vector3(0, -1, 0), 16),
            new BspPlane(new Vector3(0,  1, 0), 16),
            new BspPlane(new Vector3(0, 0, -1), 16),
            new BspPlane(new Vector3(0, 0,  1), 16),
        };
        var sides = new BspBrushSide[12];
        for (int i = 0; i < 12; i++)
            sides[i] = new BspBrushSide(i, i == 5 ? 1 : 0, -1);

        var brushes = new[]
        {
            new BspBrush(0, 6, 1),
            new BspBrush(6, 6, 0),
        };
        var models = new[]
        {
            new BspModel(new Vector3(-128, -128, floorZ - 32f), new Vector3(128, 128, floorZ), 0, 0, 0, 1),
            new BspModel(new Vector3(-16, -16, -16), new Vector3(16, 16, 16), 0, 0, 1, 1),
        };
        return new BspData
        {
            Version = BspReader.VersionQ3,
            Textures = textures,
            Planes = planes,
            BrushSides = sides,
            Brushes = brushes,
            Models = models,
            Nodes = Array.Empty<BspNode>(),
            Leafs = Array.Empty<BspLeaf>(),
            LeafFaces = Array.Empty<int>(),
            Vertices = Array.Empty<BspVertex>(),
            Triangles = Array.Empty<int>(),
            Faces = Array.Empty<BspFace>(),
            Lightmaps = Array.Empty<byte[]>(),
            Deluxemaps = Array.Empty<byte[]>(),
            RawLumps = Array.Empty<RawLump>(),
        };
    }

    [Fact]
    public void BuildOrLoad_RoundTripsBitForBit_AndRecoversFromCorruption()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"va_colcache_test_{Guid.NewGuid():N}");
        try
        {
            BspData bsp = MakeTestBsp(floorZ: 0f);
            BspCollisionBuilder.Result fresh = BspCollisionCache.BuildOrLoad(bsp, dir, writeAsync: false);
            string[] files = Directory.GetFiles(dir, "bspcol_*.bin");
            Assert.Single(files);

            BspCollisionBuilder.Result loaded = BspCollisionCache.BuildOrLoad(bsp, dir, writeAsync: false);
            Assert.Equal(fresh.World.Brushes.Count, loaded.World.Brushes.Count);
            Assert.Equal(fresh.World.WorldMins, loaded.World.WorldMins);
            Assert.Equal(fresh.World.WorldMaxs, loaded.World.WorldMaxs);
            Assert.Equal(fresh.World.UseBih, loaded.World.UseBih);
            Assert.Equal(fresh.World.Bih!.LeafOrder.ToArray(), loaded.World.Bih!.LeafOrder.ToArray());
            Assert.Equal(fresh.Submodels.Count, loaded.Submodels.Count);
            Assert.Equal(fresh.Submodels[0].Name, loaded.Submodels[0].Name);
            Assert.Equal(fresh.Submodels[0].Brushes[0].Points, loaded.Submodels[0].Brushes[0].Points);
            Assert.Equal(fresh.Submodels[0].Brushes[0].EdgeDirs, loaded.Submodels[0].Brushes[0].EdgeDirs);

            // Traces against cached world match fresh world exactly.
            var traceFresh = new TraceService(fresh.World);
            var traceLoaded = new TraceService(loaded.World);
            var r1 = traceFresh.Trace(new Vector3(0, 0, 64), new Vector3(-16, -16, -24), new Vector3(16, 16, 32), new Vector3(0, 0, -64), MoveFilter.NoMonsters, null);
            var r2 = traceLoaded.Trace(new Vector3(0, 0, 64), new Vector3(-16, -16, -24), new Vector3(16, 16, 32), new Vector3(0, 0, -64), MoveFilter.NoMonsters, null);
            Assert.Equal(r1.Fraction, r2.Fraction);
            Assert.Equal(r1.EndPos, r2.EndPos);
            Assert.Equal(r1.DpHitTextureName, r2.DpHitTextureName);

            // Corrupt cache file -> gracefully rebuilds without throwing.
            File.WriteAllBytes(files[0], new byte[] { 1, 2, 3, 4, 5 });
            BspCollisionBuilder.Result recovered = BspCollisionCache.BuildOrLoad(bsp, dir, writeAsync: false);
            Assert.Equal(fresh.World.Brushes.Count, recovered.World.Brushes.Count);

            // Modified BSP produces a distinct cache key and distinct result.
            BspData bspMoved = MakeTestBsp(floorZ: 32f);
            BspCollisionBuilder.Result moved = BspCollisionCache.BuildOrLoad(bspMoved, dir, writeAsync: false);
            Assert.Equal(32f, moved.World.WorldMaxs.Z);
            Assert.Equal(2, Directory.GetFiles(dir, "bspcol_*.bin").Length);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void CollisionWorld_ConcurrentBihQueries_AreThreadSafe()
    {
        BspData bsp = MakeTestBsp(floorZ: 0f);
        CollisionWorld world = BspCollisionBuilder.Build(bsp).World;
        CollisionWorld shared = world.ShareForThread();

        Parallel.For(0, 8, t =>
        {
            var trace = new TraceService(t % 2 == 0 ? world : shared);
            for (int i = 0; i < 500; i++)
            {
                var r = trace.Trace(
                    new Vector3((i % 17) - 8, (t * 3) - 12, 64),
                    new Vector3(-16, -16, -24),
                    new Vector3(16, 16, 32),
                    new Vector3((i % 17) - 8, (t * 3) - 12, -64),
                    MoveFilter.NoMonsters,
                    null);
                Assert.True(r.Fraction < 1f);
                Assert.InRange(r.EndPos.Z, 24f, 24.05f);
            }
        });
    }

    [Fact]
    public void FingerprintPreload_VerifiesMatchAndRejectsModifiedBsp()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"va_bspcol_fp_{Guid.NewGuid():N}");
        try
        {
            const ulong fp = 0x123456789ABCDEF0UL;
            BspData bsp = MakeTestBsp(floorZ: 0f);
            BspCollisionBuilder.Result built = BspCollisionCache.BuildOrLoad(
                bsp, dir, writeAsync: false, bspFingerprint: fp, gametype: "dm");

            BspCollisionCache.PreloadedCollision? pre = BspCollisionCache.TryPreloadByFingerprint(dir, fp, "dm");
            Assert.NotNull(pre);

            BspCollisionBuilder.Result? verified = BspCollisionCache.VerifyPreloaded(bsp, pre);
            Assert.NotNull(verified);
            Assert.Equal(built.World.Brushes.Count, verified!.World.Brushes.Count);
            Assert.Equal(built.World.WorldMaxs, verified.World.WorldMaxs);

            // Modified BSP must fail verification cleanly instead of returning stale geometry.
            BspData modified = MakeTestBsp(floorZ: 48f);
            Assert.Null(BspCollisionCache.VerifyPreloaded(modified, pre));
            // Different dropped-submodel set must also fail verification.
            Assert.Null(BspCollisionCache.VerifyPreloaded(bsp, pre, droppedSubmodels: new HashSet<int> { 1 }));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}

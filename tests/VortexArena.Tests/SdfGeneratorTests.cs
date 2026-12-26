using System;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Particles;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Tests the chunked SDF generator (planning/particles-dual-system.md §A.3) and the .psdf reader/writer (§A.2):
/// a single axis-aligned box brush generates a field that is negative inside the box and clamps to +Band far
/// away; the .psdf round-trips chunk distances within R16F tolerance; and the param/bsp hashes are stable.
/// </summary>
public class SdfGeneratorTests
{
    /// <summary>Build a static collision world holding a single solid box brush spanning [mins,maxs].</summary>
    private static CollisionWorld BoxWorld(Vector3 mins, Vector3 maxs)
    {
        var world = new CollisionWorld();
        // A real (non-AABB) convex box would also work, but FromBox carries the SOLID contents the generator
        // filters on and gives exact plane/point data for the signed-distance test.
        world.AddBrush(Brush.FromBox(mins, maxs, SuperContents.Solid));
        world.BuildGrid();
        return world;
    }

    /// <summary>Sample the generated field at a world point: find the covering chunk + nearest voxel.</summary>
    private static bool TrySample(SdfField field, Vector3 p, out float dist)
    {
        dist = 0f;
        float chunk = field.ChunkSize;
        float voxel = field.VoxelSize;

        int cx = (int)MathF.Floor((p.X - field.GridMins.X) / chunk);
        int cy = (int)MathF.Floor((p.Y - field.GridMins.Y) / chunk);
        int cz = (int)MathF.Floor((p.Z - field.GridMins.Z) / chunk);

        SdfChunk? c = field.Chunks.FirstOrDefault(ch => ch.Cx == cx && ch.Cy == cy && ch.Cz == cz);
        if (c is null)
            return false;

        int vx = Math.Clamp((int)MathF.Floor((p.X - c.CellMins.X) / voxel), 0, c.Res - 1);
        int vy = Math.Clamp((int)MathF.Floor((p.Y - c.CellMins.Y) / voxel), 0, c.Res - 1);
        int vz = Math.Clamp((int)MathF.Floor((p.Z - c.CellMins.Z) / voxel), 0, c.Res - 1);

        dist = c.Distances[vz * c.Res * c.Res + vy * c.Res + vx];
        return true;
    }

    private static SdfGenParams SmallParams() => new()
    {
        // Small chunk + voxel keeps the test field tiny (res = 16) while exercising the real code paths.
        ChunkSize = 256f,
        VoxelSize = 16f,
        Skirt = 64f,
        Band = 64f,
        Thickness = 0f,
    };

    [Fact]
    public void Generate_Box_Center_Is_Negative_And_Far_Is_Positive_Band()
    {
        // A 128qu box centered at the origin region.
        Vector3 mins = new(0, 0, 0), maxs = new(128, 128, 128);
        CollisionWorld world = BoxWorld(mins, maxs);

        var gen = new SdfGenerator(SmallParams());
        SdfField field = gen.Generate(world);

        Assert.NotEmpty(field.Chunks);

        // Box center is deep inside → negative signed distance.
        Assert.True(TrySample(field, new Vector3(64, 64, 64), out float center), "center voxel should exist");
        Assert.True(center < 0f, $"box center should be inside (negative), got {center}");

        // A point well outside (and well within the band reach via skirt) → positive, clamped near +Band.
        Assert.True(TrySample(field, new Vector3(64, 64, 248), out float above), "above-box voxel should exist");
        Assert.True(above > 0f, $"point above the box should be outside (positive), got {above}");
        Assert.True(above <= SmallParams().Band + 1e-3f, $"distance must clamp to +Band, got {above}");
    }

    [Fact]
    public void Generate_Distance_Magnitude_Is_Reasonable_Near_Surface()
    {
        Vector3 mins = new(0, 0, 0), maxs = new(128, 128, 128);
        CollisionWorld world = BoxWorld(mins, maxs);

        var gen = new SdfGenerator(SmallParams());
        SdfField field = gen.Generate(world);

        // A voxel center ~24qu above the top face (z=128). Voxel centers sit at cellMins + (i+0.5)*voxel;
        // for z=152 the covering voxel center is exactly 152, true surface distance 24, minus 8qu dilation = 16.
        Assert.True(TrySample(field, new Vector3(64, 64, 152), out float near));
        Assert.True(near > 0f, $"voxel above the surface should be positive, got {near}");
        // Small (near the surface), not slammed to the band.
        Assert.True(near < 40f, $"near-surface distance should be small, got {near}");
    }

    [Fact]
    public void Psdf_RoundTrips_Chunk_Distances_Within_R16F_Tolerance()
    {
        Vector3 mins = new(0, 0, 0), maxs = new(128, 128, 128);
        CollisionWorld world = BoxWorld(mins, maxs);

        var gen = new SdfGenerator(SmallParams());
        SdfField field = gen.Generate(world);
        field.BspHash = PsdfFile.ComputeBspHash(new byte[] { 1, 2, 3, 4 });
        field.ParamsHash = PsdfFile.ComputeParamsHash(SmallParams());

        using var ms = new MemoryStream();
        PsdfFile.Write(ms, field);
        ms.Position = 0;
        SdfField loaded = PsdfFile.Read(ms);

        // Metadata survives the round trip.
        Assert.Equal(field.VoxelSize, loaded.VoxelSize);
        Assert.Equal(field.ChunkSize, loaded.ChunkSize);
        Assert.Equal(field.GridMins, loaded.GridMins);
        Assert.Equal(field.GridDimsX, loaded.GridDimsX);
        Assert.Equal(field.GridDimsY, loaded.GridDimsY);
        Assert.Equal(field.GridDimsZ, loaded.GridDimsZ);
        Assert.Equal(field.ParamsHash, loaded.ParamsHash);
        Assert.Equal(field.BspHash, loaded.BspHash);
        Assert.Equal(field.Chunks.Count, loaded.Chunks.Count);

        // Distances match within half-float tolerance (R16F has ~3 decimal digits; |value| ≤ 64 here →
        // the ulp near 64 is ~0.0625, so a generous absolute tolerance covers it).
        for (int ci = 0; ci < field.Chunks.Count; ci++)
        {
            SdfChunk src = field.Chunks[ci];
            SdfChunk dst = loaded.Chunks[ci];
            Assert.Equal(src.Cx, dst.Cx);
            Assert.Equal(src.Cy, dst.Cy);
            Assert.Equal(src.Cz, dst.Cz);
            Assert.Equal(src.Res, dst.Res);
            Assert.Equal(src.CellMins, dst.CellMins);
            Assert.Equal(src.Distances.Length, dst.Distances.Length);
            for (int v = 0; v < src.Distances.Length; v++)
                Assert.True(MathF.Abs(src.Distances[v] - dst.Distances[v]) <= 0.1f,
                    $"voxel {v}: {src.Distances[v]} vs {dst.Distances[v]}");
        }
    }

    [Fact]
    public void Psdf_Read_Throws_On_Bad_Magic()
    {
        using var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(0xDEADBEEFu);   // wrong magic
        w.Write(PsdfFile.Version);
        w.Flush();
        ms.Position = 0;
        Assert.Throws<InvalidDataException>(() => PsdfFile.Read(ms));
    }

    [Fact]
    public void ComputeParamsHash_Changes_When_A_Param_Changes()
    {
        var a = new SdfGenParams { ChunkSize = 1024f, VoxelSize = 8f, Skirt = 128f, Thickness = 0f };
        uint baseHash = PsdfFile.ComputeParamsHash(a);

        Assert.NotEqual(baseHash, PsdfFile.ComputeParamsHash(
            new SdfGenParams { ChunkSize = 1024f, VoxelSize = 16f, Skirt = 128f, Thickness = 0f }));   // voxel
        Assert.NotEqual(baseHash, PsdfFile.ComputeParamsHash(
            new SdfGenParams { ChunkSize = 512f, VoxelSize = 8f, Skirt = 128f, Thickness = 0f }));      // chunk
        Assert.NotEqual(baseHash, PsdfFile.ComputeParamsHash(
            new SdfGenParams { ChunkSize = 1024f, VoxelSize = 8f, Skirt = 256f, Thickness = 0f }));     // skirt
        Assert.NotEqual(baseHash, PsdfFile.ComputeParamsHash(
            new SdfGenParams { ChunkSize = 1024f, VoxelSize = 8f, Skirt = 128f, Thickness = 4f }));     // thickness

        // Same params → same hash (stable).
        Assert.Equal(baseHash, PsdfFile.ComputeParamsHash(
            new SdfGenParams { ChunkSize = 1024f, VoxelSize = 8f, Skirt = 128f, Thickness = 0f }));
    }

    [Fact]
    public void ComputeBspHash_Is_Deterministic()
    {
        byte[] bytes = { 10, 20, 30, 40, 50, 60 };
        byte[] h1 = PsdfFile.ComputeBspHash(bytes);
        byte[] h2 = PsdfFile.ComputeBspHash((byte[])bytes.Clone());

        Assert.Equal(32, h1.Length);                  // SHA256 = 32 bytes
        Assert.Equal(h1, h2);                         // deterministic
        Assert.NotEqual(h1, PsdfFile.ComputeBspHash(new byte[] { 10, 20, 30, 40, 50, 61 }));  // sensitive
    }

    [Fact]
    public void CacheFileName_Includes_First16Hex_Of_Hash()
    {
        byte[] hash = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        string name = PsdfFile.CacheFileName("dance", hash);
        // First 8 bytes → 16 hex chars: 00 01 02 03 04 05 06 07.
        Assert.Equal("dance-0001020304050607.psdf", name);
    }

    [Fact]
    public void Generate_ConvexWedgeAndBox_Matches_Exact_SignedDistance()
    {
        // Build a non-AABB convex wedge (triangular prism): x in [0, 128], y in [0, 128], z in [0, 128 - x].
        Vector3 nSlope = Vector3.Normalize(new Vector3(1, 0, 1));
        float dSlope = Vector3.Dot(nSlope, new Vector3(128, 0, 0));
        var wedgeSides = new[]
        {
            new BrushPlane(new Vector3(-1, 0, 0), 0f),
            new BrushPlane(new Vector3(0, -1, 0), 0f),
            new BrushPlane(new Vector3(0, 1, 0), 128f),
            new BrushPlane(new Vector3(0, 0, -1), 0f),
            new BrushPlane(nSlope, dSlope),
        };
        var wedgePts = new[]
        {
            new Vector3(0, 0, 0), new Vector3(128, 0, 0), new Vector3(0, 0, 128),
            new Vector3(0, 128, 0), new Vector3(128, 128, 0), new Vector3(0, 128, 128),
        };
        var wedge = new Brush(wedgeSides, wedgePts, Array.Empty<Vector3>(), SuperContents.Solid);

        // Plus an overlapping AABB pillar.
        var pillar = Brush.FromBox(new Vector3(112, 32, 0), new Vector3(176, 96, 128), SuperContents.Solid);

        var world = new CollisionWorld();
        world.AddBrush(wedge);
        world.AddBrush(pillar);
        world.BuildGrid();

        SdfGenParams prms = SmallParams();
        SdfField field = new SdfGenerator(prms).Generate(world, maxDegreeOfParallelism: 1);
        Assert.NotEmpty(field.Chunks);

        // Deep inside wedge: (24, 64, 24) has plane dists: -24, -64, -64, -24, (48-128)/sqrt(2)=-56.57 -> max=-24.
        // After dilate (0.5*16 = 8): -32.
        Assert.True(TrySample(field, new Vector3(24, 64, 24), out float insideWedge));
        Assert.InRange(insideWedge, -32.1f, -31.9f);

        // Outside the sloped face: voxel center (88, 64, 88) -> slope dist = (88+88-128)/sqrt(2) = 48/sqrt(2) ≈ 33.941.
        // Distance to pillar [112..176] is 112-88 = 24 (closer!). After dilate 8 -> 16.
        Assert.True(TrySample(field, new Vector3(88, 64, 88), out float nearPillar));
        Assert.InRange(nearPillar, 15.9f, 16.1f);

        // Outside the sloped face far from pillar: voxel center (88, 8, 88).
        // Dist to slope = 48/sqrt(2) ≈ 33.941; dist to pillar (112,32,88) = sqrt(24^2+24^2) = 33.941.
        // After dilate 8 -> ~25.941.
        Assert.True(TrySample(field, new Vector3(88, 8, 88), out float nearSlope));
        Assert.InRange(nearSlope, 25.8f, 26.1f);

        // Far empty tile (beyond band=64): returns band - dilate = 56.
        Assert.True(TrySample(field, new Vector3(248, 248, 248), out float far));
        Assert.InRange(far, 55.9f, 56.1f);
    }

    [Fact]
    public void Generate_RuntimeMaxDegreeOfParallelism_IsBounded_And_MatchesSerialOutput()
    {
        Assert.InRange(SdfGenerator.RuntimeMaxDegreeOfParallelism, 1, 2);

        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new Vector3(0, 0, 0), new Vector3(600, 600, 64), SuperContents.Solid));
        world.AddBrush(Brush.FromBox(new Vector3(300, 300, 64), new Vector3(420, 420, 300), SuperContents.Solid));
        world.BuildGrid();

        SdfGenParams prms = SmallParams();
        SdfField serial = new SdfGenerator(prms).Generate(world, maxDegreeOfParallelism: 1);
        SdfField bounded = new SdfGenerator(prms).Generate(world, maxDegreeOfParallelism: 2);

        Assert.Equal(serial.Chunks.Count, bounded.Chunks.Count);
        for (int i = 0; i < serial.Chunks.Count; i++)
        {
            Assert.Equal(serial.Chunks[i].Cx, bounded.Chunks[i].Cx);
            Assert.Equal(serial.Chunks[i].Cy, bounded.Chunks[i].Cy);
            Assert.Equal(serial.Chunks[i].Cz, bounded.Chunks[i].Cz);
            Assert.Equal(serial.Chunks[i].Distances, bounded.Chunks[i].Distances);
        }
    }

    [Fact]
    public void Generate_Honors_CancellationToken()
    {
        CollisionWorld world = BoxWorld(new Vector3(0, 0, 0), new Vector3(128, 128, 128));
        using var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            new SdfGenerator(SmallParams()).Generate(world, ct: cts.Token, maxDegreeOfParallelism: 1));
    }

    [Fact]
    public void Generate_Skips_Chunks_Containing_Only_Degenerate_Solid_Brushes()
    {
        var world = new CollisionWorld();
        // A solid brush with zero planes and zero vertices prepares to null and must not emit an empty chunk.
        world.AddBrush(new Brush(Array.Empty<BrushPlane>(), Array.Empty<Vector3>(), Array.Empty<Vector3>(), SuperContents.Solid));
        world.BuildGrid();

        SdfField field = new SdfGenerator(SmallParams()).Generate(world, maxDegreeOfParallelism: 1);
        Assert.Empty(field.Chunks);
    }

    [Fact]
    public void SdfCollisionService_AddsNodesToTree_BeforeSettingGlobalPosition()
    {
        // Regression pin for issue #46: setting GlobalPosition in the object initializer before AddChild
        // emitted Godot `!is_inside_tree()` errors on every generated chunk and debug box.
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string svcPath = Path.Combine(repoRoot, "game", "client", "particles", "SdfCollisionService.cs");
        string src = File.ReadAllText(svcPath);

        int addChunkIdx = src.IndexOf("private void AddChunkNode(", StringComparison.Ordinal);
        int addDebugIdx = src.IndexOf("private MeshInstance3D AddDebugBox(", StringComparison.Ordinal);
        Assert.True(addChunkIdx > 0 && addDebugIdx > addChunkIdx);

        string addChunkBody = src.Substring(addChunkIdx, addDebugIdx - addChunkIdx);
        int chunkAddChild = addChunkBody.IndexOf("AddChild(node);", StringComparison.Ordinal);
        int chunkGlobalPos = addChunkBody.IndexOf("GlobalPosition", StringComparison.Ordinal);
        Assert.True(chunkAddChild > 0 && chunkGlobalPos > chunkAddChild,
            "AddChunkNode must call AddChild(node) before setting GlobalPosition");

        string addDebugBody = src.Substring(addDebugIdx, src.IndexOf("private void FinishBuild(", StringComparison.Ordinal) - addDebugIdx);
        int debugAddChild = addDebugBody.IndexOf("AddChild(mi);", StringComparison.Ordinal);
        int debugGlobalPos = addDebugBody.IndexOf("GlobalPosition", StringComparison.Ordinal);
        Assert.True(debugAddChild > 0 && debugGlobalPos > debugAddChild,
            "AddDebugBox must call AddChild(mi) before setting GlobalPosition");

        // Also ensure StartAsyncGeneration does not run unbounded Task.Run or drop GridMins from the cached field.
        Assert.Contains("SdfGenerator.RuntimeMaxDegreeOfParallelism", src);
        Assert.Contains("ThreadPriority.BelowNormal", src);
        Assert.Contains("WriteUserCache(cacheVpath, generatedField);", src);
        Assert.Contains("_genGate.CancelAll();", src);
        Assert.Contains("_genGate.Begin();", src);
    }

    [Fact]
    public void GenerationGate_CancelAll_After_NormalCompletion_DoesNotThrow_ObjectDisposed()
    {
        var gate = new SdfGenerationGate();
        long gen;
        using (var handle = gate.Begin())
        {
            gen = handle.Generation;
            Assert.True(gate.IsCurrent(gen));
            Assert.False(handle.Token.IsCancellationRequested);
        }

        // Regression test for Clear() / _ExitTree() after async worker completed and disposed its CTS.
        gate.CancelAll();
        Assert.False(gate.IsCurrent(gen));
        // Repeated Clear() / _ExitTree() stays safe.
        gate.CancelAll();
    }

    [Fact]
    public void GenerationGate_CancelAll_WhileRunning_CancelsToken_And_RejectsDeferredCallbacks()
    {
        var gate = new SdfGenerationGate();
        var handle = gate.Begin();
        long gen = handle.Generation;

        gate.CancelAll();
        Assert.True(handle.Token.IsCancellationRequested);
        Assert.False(gate.IsCurrent(gen));

        // Worker teardown after cancellation disposes cleanly.
        handle.Dispose();
        gate.CancelAll();
    }

    [Fact]
    public void GenerationGate_SecondBegin_SupersedesFirst_And_NeverRacesWithCompletion()
    {
        var gate = new SdfGenerationGate();
        using var first = gate.Begin();
        long gen1 = first.Generation;

        using var second = gate.Begin();
        long gen2 = second.Generation;

        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(gate.IsCurrent(gen1));
        Assert.True(gate.IsCurrent(gen2));
        Assert.False(second.Token.IsCancellationRequested);

        // First worker completing late must not disturb second generation.
        first.Dispose();
        Assert.True(gate.IsCurrent(gen2));
        Assert.False(second.Token.IsCancellationRequested);
    }

    [Fact]
    public async System.Threading.Tasks.Task GenerationGate_ConcurrentCancelAndComplete_NeverThrows()
    {
        var gate = new SdfGenerationGate();
        for (int i = 0; i < 200; i++)
        {
            var handle = gate.Begin();
            var t1 = System.Threading.Tasks.Task.Run(() => gate.CancelAll());
            var t2 = System.Threading.Tasks.Task.Run(() => handle.Dispose());
            await System.Threading.Tasks.Task.WhenAll(t1, t2);
        }
    }
}

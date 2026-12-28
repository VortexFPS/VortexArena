using System;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Formats.Iqm;
using Xunit;

namespace VortexArena.Tests;

/// <summary>Vertices an exporter left without a bone (<see cref="IqmSkinRepair"/>).</summary>
public class IqmSkinRepairTests
{
    /// <summary>The three shipped player models that have such vertices: 5, 16 and 2 of them in the files.</summary>
    [Theory]
    [InlineData("megaerebus.iqm")]
    [InlineData("ignismasked.iqm")]
    [InlineData("seraphinamasked.iqm")]
    public void Shipped_model_has_no_vertex_without_a_bone(string name)
    {
        string path = Path.Combine(TestPaths.Data, "core.pk3dir", "models", "player", name);
        if (!File.Exists(path)) return; // game data not present

        IqmData iqm = IqmReader.Read(File.ReadAllBytes(path));
        byte[] weights = iqm.BlendWeights!, bones = iqm.BlendIndexes!;
        Assert.Equal(iqm.VertexCount * 4, weights.Length);
        for (int v = 0; v < iqm.VertexCount; v++)
        {
            Assert.False(IqmSkinRepair.IsUnweighted(weights, v), $"vertex {v} has no weights");
            // Stored as bytes, so 1.0 is 255, give or take the rounding of four of them.
            int sum = weights[v * 4] + weights[v * 4 + 1] + weights[v * 4 + 2] + weights[v * 4 + 3];
            Assert.True(sum is >= 253 and <= 257, $"vertex {v} sums to {sum}");
            float normalized = Enumerable.Range(v * 4, 4).Sum(i => weights[i] / (float)sum);
            Assert.Equal(1f, normalized, 5);
            for (int i = v * 4; i < v * 4 + 4; i++)
                Assert.True(weights[i] == 0 || bones[i] < iqm.Joints.Length, $"vertex {v} names bone {bones[i]}");
        }
    }

    /// <summary>The five vertices of megaerebus, found by reading the file: each takes the skin right beside it.</summary>
    [Fact]
    public void Megaerebus_vertices_follow_the_skin_beside_them()
    {
        string path = Path.Combine(TestPaths.Data, "core.pk3dir", "models", "player", "megaerebus.iqm");
        if (!File.Exists(path)) return; // game data not present

        IqmData iqm = IqmReader.Read(File.ReadAllBytes(path));
        int[] repaired = { 746, 749, 752, 3504, 3506 };
        IqmMesh mesh = iqm.Meshes[0];
        foreach (int v in repaired)
        {
            int nearest = Enumerable.Range(mesh.FirstVertex, mesh.VertexCount).Except(repaired)
                .MinBy(o => Vector3.DistanceSquared(iqm.Positions[o], iqm.Positions[v]));
            Assert.Equal(iqm.BlendIndexes!.AsSpan(nearest * 4, 4).ToArray(), iqm.BlendIndexes!.AsSpan(v * 4, 4).ToArray());
            Assert.Equal(iqm.BlendWeights!.AsSpan(nearest * 4, 4).ToArray(), iqm.BlendWeights!.AsSpan(v * 4, 4).ToArray());
        }
    }

    private static readonly IqmJoint[] Joints =
    {
        new("root", -1, Vector3.Zero, Quaternion.Identity, Vector3.One),
        new("arm", 0, new Vector3(10, 0, 0), Quaternion.Identity, Vector3.One),
        new("hand", 1, new Vector3(10, 0, 0), Quaternion.Identity, Vector3.One), // 20 from the root
    };

    [Fact]
    public void Takes_the_nearest_weighted_vertex_of_its_own_mesh()
    {
        // Vertex 1 is bare. Vertex 2, also bare, is closer than 0; vertex 3 is closest of all but in another mesh.
        IqmMesh[] meshes = { new("a", "a", 0, 3, 0, 0), new("b", "b", 3, 1, 0, 0) };
        Vector3[] at = { new(0, 0, 0), new(5, 0, 0), new(6, 0, 0), new(5, 0, 0) };
        byte[] bones = { 1, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0 };
        byte[] weights = { 200, 55, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 255, 0, 0, 0 };

        Assert.Equal(2, IqmSkinRepair.Apply(Joints, meshes, at, bones, weights));
        Assert.Equal(new byte[] { 1, 2, 0, 0, 1, 2, 0, 0, 1, 2, 0, 0, 2, 0, 0, 0 }, bones);
        Assert.Equal(new byte[] { 200, 55, 0, 0, 200, 55, 0, 0, 200, 55, 0, 0, 255, 0, 0, 0 }, weights);
        Assert.Equal(0, IqmSkinRepair.Apply(Joints, meshes, at, bones, weights));
    }

    [Fact]
    public void Mesh_without_any_weights_takes_the_nearest_joint_of_the_rest_pose()
    {
        IqmMesh[] meshes = { new("a", "a", 0, 2, 0, 0) };
        Vector3[] at = { new(19, 0, 0), new(1, 0, 0) };
        byte[] bones = { 7, 7, 7, 7, 7, 7, 7, 7 }, weights = new byte[8];

        Assert.Equal(2, IqmSkinRepair.Apply(Joints, meshes, at, bones, weights));
        Assert.Equal(new byte[] { 2, 0, 0, 0, 0, 0, 0, 0 }, bones);
        Assert.Equal(new byte[] { 255, 0, 0, 0, 255, 0, 0, 0 }, weights);
    }

    [Fact]
    public void Model_without_a_skeleton_is_left_alone()
    {
        IqmMesh[] meshes = { new("a", "a", 0, 1, 0, 0) };
        Assert.Equal(0, IqmSkinRepair.Apply(System.Array.Empty<IqmJoint>(), meshes, new Vector3[1], null, null));
        Assert.Equal(0, IqmSkinRepair.Apply(System.Array.Empty<IqmJoint>(), meshes, new Vector3[1], new byte[4], new byte[4]));
    }
}

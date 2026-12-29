using System;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Formats.Iqm;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The simpler versions of a player model that are drawn further away have to fit the full one.</summary>
public class IqmVariantTests
{
    [Fact]
    public void Materials_are_found_in_another_order_and_each_only_once()
    {
        Assert.Equal([1, 0], IqmVariant.MatchMaterials(["a", "b"], ["b", "a"]));
        Assert.Equal([0, 2, 1], IqmVariant.MatchMaterials(["a", "a", "b"], ["a", "b", "a"]));
        Assert.Null(IqmVariant.MatchMaterials(["a", "a"], ["a", "b"]));
    }

    [Fact]
    public void A_skeleton_is_the_same_with_its_rotations_negated_but_not_with_a_bone_moved()
    {
        static IqmData One(Quaternion turn, Vector3 at) => new()
        {
            Joints = [new IqmJoint { Name = "root", Parent = -1, Translate = at, Rotate = turn, Scale = Vector3.One }],
        };
        Quaternion q = Quaternion.CreateFromYawPitchRoll(0.4f, 0.2f, 0.1f);
        Assert.True(IqmVariant.SameSkeleton(One(q, Vector3.UnitX), One(-q, Vector3.UnitX)));
        Assert.False(IqmVariant.SameSkeleton(One(q, Vector3.UnitX), One(q, 2f * Vector3.UnitX)));
        Assert.False(IqmVariant.SameSkeleton(One(q, Vector3.UnitX), One(Quaternion.Identity, Vector3.UnitX)));
    }

    [Fact]
    public void Every_stock_player_model_has_two_simpler_versions_that_fit_it()
    {
        string dir = Path.Combine(TestPaths.CorePk3Dir, "models", "player");
        if (!Directory.Exists(dir))
            return;
        string[] models = Directory.GetFiles(dir, "*.iqm").Where(f => !Path.GetFileName(f).Contains("_lod")).ToArray();
        Assert.NotEmpty(models);
        foreach (string file in models)
        {
            IqmData full = IqmReader.Read(File.ReadAllBytes(file));
            int triangles = full.Triangles.Length;
            for (int lod = 1; lod <= 2; lod++)
            {
                string path = file[..^4] + $"_lod{lod}.iqm";
                Assert.True(File.Exists(path), path);
                IqmData simple = IqmReader.Read(File.ReadAllBytes(path), frames: false);
                Assert.Empty(simple.Frames);
                Assert.True(IqmVariant.SameSkeleton(full, simple), path);
                Assert.True(IqmVariant.MatchMaterials(full.Meshes.Select(m => m.Material).ToArray(),
                    simple.Meshes.Select(m => m.Material).ToArray()) is not null, path);
                Assert.True(simple.Triangles.Length < triangles, path);
                triangles = simple.Triangles.Length;
            }
        }
    }
}

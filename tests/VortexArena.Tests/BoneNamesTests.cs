using VortexArena.Formats;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// <see cref="BoneNames"/> — the shared rule that turns a model file's bone names into names Godot's
/// <c>Skeleton3D.add_bone</c> accepts (it refuses empty names, names containing ':' or '/', and repeats).
/// Regression for 2026-12-20: the DPM player models in <c>zzz-quake1-champions_3x.pk3</c> on a legacy server
/// carry Mixamo names (<c>mixamorig:Hips</c>), DpmBuilder passed them in raw, and every bone was refused.
/// </summary>
public class BoneNamesTests
{
    [Theory]
    [InlineData("mixamorig:Hips", "mixamorig_Hips")]
    [InlineData("a/b", "a_b")]
    [InlineData("x@y%z.w", "x_y_z_w")]
    [InlineData("bip01 r hand", "bip01 r hand")] // spaces are legal and common in DPM rigs
    [InlineData("tag_weapon", "tag_weapon")]
    [InlineData("", "")]
    public void Sanitize_replaces_only_the_characters_godot_refuses_or_misreads(string raw, string expected)
    {
        Assert.Equal(expected, BoneNames.Sanitize(raw));
        Assert.Equal(raw != expected, BoneNames.NeedsSanitizing(raw));
    }

    [Fact]
    public void Sanitize_returns_the_same_instance_when_nothing_changes()
    {
        string raw = "spine2";
        Assert.Same(raw, BoneNames.Sanitize(raw));
    }

    [Fact]
    public void ResolveUnique_gives_every_bone_a_name_add_bone_accepts()
    {
        string[] names = BoneNames.ResolveUnique(new string?[]
        {
            "mixamorig:Hips", // sanitized
            "",               // empty -> bone1
            null,             // empty -> bone2
            "mixamorig_Hips", // only collides AFTER sanitizing -> suffixed
            "mixamorig:Hips", // a plain repeat -> suffixed
        });

        Assert.Equal(new[] { "mixamorig_Hips", "bone1", "bone2", "mixamorig_Hips~3", "mixamorig_Hips~4" }, names);
        foreach (string n in names)
        {
            Assert.False(string.IsNullOrEmpty(n));
            Assert.DoesNotContain(':', n);
            Assert.DoesNotContain('/', n);
        }
        Assert.Equal(names.Length, new System.Collections.Generic.HashSet<string>(names).Count);
    }

    [Fact]
    public void ResolveUnique_keeps_suffixing_when_the_suffixed_name_is_itself_taken()
    {
        // "a~2" exists literally, so the repeat of "a" at index 2 cannot take the plain "~2" suffix.
        string[] names = BoneNames.ResolveUnique(new string?[] { "a~2", "a", "a" });
        Assert.Equal(new[] { "a~2", "a", "a~2~2" }, names);
    }

    [Fact]
    public void ResolveUnique_names_an_empty_bone_after_its_index_with_the_given_prefix()
    {
        Assert.Equal(new[] { "root", "bone_1" }, BoneNames.ResolveUnique(new string?[] { "root", "" }, "bone_"));
    }
}

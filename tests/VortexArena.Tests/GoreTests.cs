using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using VortexArena.Common.Services;
using VortexArena.Engine.Effects;
using VortexArena.Engine.Rendering;
using VortexArena.Formats.Iqm;
using VortexArena.Game.Client;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The gibs: limbs cut from the player's own model, guts, how they fly and what they leave.</summary>
public class GoreTests
{
    private static IqmData? Load(string name)
    {
        string path = Path.Combine(TestPaths.Data, "core.pk3dir", "models", "player", name);
        return File.Exists(path) ? IqmReader.Read(File.ReadAllBytes(path)) : null;
    }

    private static GoreSource[] Sources(IqmData iqm) => iqm.Meshes.Select(m =>
    {
        int first = m.FirstVertex, count = m.VertexCount;
        return new GoreSource(iqm.Positions[first..(first + count)], iqm.Normals![first..(first + count)],
            iqm.TexCoords[first..(first + count)],
            iqm.BlendIndexes![(first * 4)..((first + count) * 4)].Select(b => (int)b).ToArray(),
            iqm.BlendWeights![(first * 4)..((first + count) * 4)].Select(b => b / 255f).ToArray(),
            iqm.Triangles[(m.FirstTriangle * 3)..((m.FirstTriangle + m.TriangleCount) * 3)].Select(i => i - first).ToArray());
    }).ToArray();

    private static float Area(IReadOnlyList<Vector3> at, IReadOnlyList<int> tri)
    {
        float sum = 0f;
        for (int i = 0; i < tri.Count; i += 3)
            sum += Vector3.Cross(at[tri[i + 1]] - at[tri[i]], at[tri[i + 2]] - at[tri[i]]).Length() * 0.5f;
        return sum;
    }

    [Theory]
    [InlineData("erebus.iqm")]
    [InlineData("gak.iqm")]
    [InlineData("nyx.iqm")]
    [InlineData("seraphina.iqm")]
    [InlineData("erebus_lod1.iqm")]
    public void PlayerModel_ComesApartIntoSixClosedPieces(string name)
    {
        if (Load(name) is not { } iqm)
            return;
        GoreSource[] sources = Sources(iqm);
        GorePartMesh[]? parts = GoreMeshBuilder.Build(sources, iqm.Joints.Select(j => j.Name).ToArray(),
            iqm.Joints.Select(j => j.Parent).ToArray());

        Assert.NotNull(parts);
        Assert.Equal(Enum.GetValues<GorePart>(), parts!.Select(p => p.Part));

        // Together the pieces are the whole body: no skin lost, none doubled. (A triangle that
        // three limbs share keeps a small hole where they meet; coarse models show it most.)
        float whole = sources.Sum(s => Area(s.Positions, s.Indices));
        float cut = parts.Sum(p => p.Skin.Sum(s => Area(s.Positions, s.Indices)));
        Assert.InRange(cut / whole, 0.995f, 1.001f);

        foreach (GorePartMesh part in parts)
        {
            Assert.True(part.Cuts >= 1, $"{part.Part} has no cut");
            Assert.NotEmpty(part.Flesh.Indices);
            Assert.InRange(part.Anchor, 0, iqm.Joints.Length - 1);
            Assert.InRange(part.Thickness, 0.5f, 16f);
            Assert.InRange(part.HalfLength, 3f, 48f);
            Assert.Equal(1f, part.LongAxis.Length(), 1e-3f);
            foreach (GoreSurface surface in part.Skin.Append(part.Flesh))
            {
                Assert.Equal(surface.Positions.Count, surface.Normals.Count);
                Assert.Equal(surface.Positions.Count, surface.Uvs.Count);
                Assert.Equal(surface.Positions.Count, surface.Colors.Count);
                Assert.All(surface.Indices, i => Assert.InRange(i, 0, surface.Positions.Count - 1));
                Assert.All(surface.Positions, p => Assert.True(p.Length() < 80f));  // false for NaN too
                Assert.All(surface.Normals, n => Assert.InRange(n.Length(), 0.98f, 1.02f));
            }
            foreach (GoreSurface skin in part.Skin)
            {
                Assert.InRange(skin.Source, 0, sources.Length - 1);
                Assert.All(skin.Colors, c => Assert.True(c.X is > 0.2f and <= 1f && c.Y == 1f));
            }
            // Soaked where it was cut.
            Assert.True(part.Skin.SelectMany(s => s.Colors).Max(c => c.X) > 0.9f);
            // The flesh is marked so the coat of blood leaves it alone.
            Assert.All(part.Flesh.Colors, c => Assert.True(c.Y < 0.99f));
        }

        // Where the limbs are: the head on top, the legs below, one arm on each side,
        // whichever way the file has the body face.
        Vector3 At(GorePart p) => parts[(int)p].Center;
        Assert.True(At(GorePart.Head).Z > At(GorePart.Torso).Z);
        Assert.True(At(GorePart.LeftLeg).Z < At(GorePart.Torso).Z && At(GorePart.RightLeg).Z < At(GorePart.Torso).Z);
        Vector3 left = At(GorePart.LeftArm) - At(GorePart.Torso), right = At(GorePart.RightArm) - At(GorePart.Torso);
        Assert.True(left.X * right.X + left.Y * right.Y < -16f, $"left arm {left}, right arm {right}");
    }

    [Fact]
    public void WhatIsNotABody_IsNotCut()
    {
        Assert.Null(GoreMeshBuilder.Regions(new[] { "root", "barrel", "trigger" }, new[] { -1, 0, 0 }));
        Assert.Null(GoreMeshBuilder.Build(Array.Empty<GoreSource>(), new[] { "head", "spine1" }, new[] { -1, 0 }));
    }

    [Fact]
    public void Organs_AreSoundAndLieAsHighAsTheyRest()
    {
        Assert.Equal(GoreMeshes.Count, Enum.GetValues<GoreOrgan>().Length);
        foreach (GoreOrgan organ in Enum.GetValues<GoreOrgan>())
        {
            GoreSurface mesh = GoreMeshes.Build(organ);
            Assert.InRange(mesh.Indices.Count / 3, 20, 1200);
            Assert.All(mesh.Indices, i => Assert.InRange(i, 0, mesh.Positions.Count - 1));
            Assert.All(mesh.Positions, p => Assert.True(p.Length() < 16f));
            Assert.All(mesh.Normals, n => Assert.InRange(n.Length(), 0.98f, 1.02f));
            Assert.Equal(mesh.Positions, GoreMeshes.Build(organ).Positions);
            // Engine space: y is up. No more than a little of it may sink into the floor.
            Assert.InRange(-mesh.Positions.Min(p => p.Y), 0.2f, GoreMeshes.RestHeight(organ) + 1.6f);
        }
    }

    // ---- what makes a mark right in fog is a property of the text ----

    private static string RenderModes(string shader) => Regex.Match(shader, @"render_mode ([^;]+);").Groups[1].Value;
    private static string Code(string shader) => Regex.Replace(shader, @"//[^\n]*", "");

    [Fact]
    public void DecalShader_IsFoggedOnceByTheEngine()
    {
        string modes = RenderModes(GoreShaders.Decal), code = Code(GoreShaders.Decal);
        // A multiplying mark darkens the fog in front of the wall: a black shape in white fog.
        Assert.Contains("blend_mix", modes);
        Assert.DoesNotContain("blend_mul", code);
        Assert.DoesNotContain("fog_disabled", code);
        Assert.DoesNotContain("particle_fog", code);
        Assert.DoesNotMatch(@"\bFOG\b", code);
        Assert.Contains("depth_draw_never", modes);
        Assert.Contains("lightgrid_tex", code); // lit by the place it is in, so it does not glow in the dark
    }

    [Theory]
    [InlineData(nameof(GoreShaders.Decal))]
    [InlineData(nameof(GoreShaders.BloodCoat))]
    [InlineData(nameof(GoreShaders.Flesh))]
    public void GoreShaders_CastNoShadowAndKeepTheShadowMapStill(string which)
    {
        string shader = which switch
        {
            nameof(GoreShaders.Decal) => GoreShaders.Decal,
            nameof(GoreShaders.BloodCoat) => GoreShaders.BloodCoat,
            _ => GoreShaders.Flesh,
        };
        string code = Code(shader);
        Assert.StartsWith("shader_type spatial;", shader.TrimStart());
        Assert.Contains("shadows_disabled", RenderModes(shader));
        Assert.DoesNotContain("fog_disabled", code);
        Assert.DoesNotMatch(@"\bTIME\b", code);
        Assert.DoesNotMatch(@"\bdiscard\b", code);
        Assert.Equal(code.Count(c => c == '{'), code.Count(c => c == '}'));
        Assert.Equal(code.Count(c => c == '('), code.Count(c => c == ')'));
        // A name declared twice is a compile error that only a running game would show.
        var uniforms = Regex.Matches(code, @"uniform \w+ (\w+)").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(uniforms.Distinct(), uniforms);
        // Godot forbids passing a varying directly as an `out` parameter (e.g. gore_light(..., v_light, v_to_light)).
        var varyings = new HashSet<string>(
            Regex.Matches(code, @"varying\s+(?:flat\s+)?\w+\s+(\w+)\s*;").Select(m => m.Groups[1].Value));
        foreach (Match call in Regex.Matches(code, @"gore_light\s*\([^,]+,[^,]+,\s*(\w+)\s*,\s*(\w+)\s*\)"))
        {
            Assert.DoesNotContain(call.Groups[1].Value, varyings);
            Assert.DoesNotContain(call.Groups[2].Value, varyings);
        }
    }

    // ---- blood ----

    [Theory]
    [InlineData(GoreKind.Blood)]
    [InlineData(GoreKind.Alien)]
    [InlineData(GoreKind.Machine)]
    public void BloodEffects_ParseAsWritten(GoreKind kind)
    {
        var all = new Dictionary<string, List<EffectInfoEmitter>>();
        Assert.Equal(5, EffectInfoParser.Parse(GoreEffects.Text(kind), all));
        Assert.All(all.Values, blocks => Assert.Single(blocks));
        Assert.All(all.Values, blocks => Assert.Equal(EiBlend.InvMod, blocks[0].Blend));

        // The spray keeps the way of the shot; the mist mostly hangs.
        Assert.Equal(1f, all[GoreEffects.Spray][0].VelocityMultiplier);
        Assert.True(all[GoreEffects.Mist][0].VelocityMultiplier < 0.5f);
        Assert.True(all[GoreEffects.Drops][0].Gravity > 0.5f);
        Assert.True(all[GoreEffects.Trail][0].TrailSpacing > 0f);
        Assert.True(all[GoreEffects.Burst][0].CountMultiplier > all[GoreEffects.Spray][0].CountMultiplier);
        // Marks where the spray lands, none from the trail: a limb would otherwise use up every mark there is.
        Assert.True(all[GoreEffects.Spray][0].StainTex0 >= 0);
        Assert.True(all[GoreEffects.Trail][0].StainTex0 < 0);
    }

    [Fact]
    public void AHit_AlwaysBleedsAndNeverWithoutEnd()
    {
        Assert.Equal(1f, GoreEffects.HitStrength(50f));
        Assert.True(GoreEffects.HitStrength(1f) > 0f);
        Assert.Equal(2f, GoreEffects.HitStrength(1e9f));
        Assert.True(float.IsFinite(GoreEffects.HitStrength(float.NaN)));
    }

    // ---- motion and slots ----

    // An open floor at z = 0 with a wall at x = 60 facing back.
    private static TraceResult Room(Vector3 from, Vector3 to, Vector3 half)
    {
        TraceResult best = TraceResult.Miss(to);
        void Plane(Vector3 n, float at)
        {
            float a = Vector3.Dot(from, n) - at - half.X, b = Vector3.Dot(to, n) - at - half.X;
            if (a < -1e-3f || b >= 0f || a <= b)
                return;
            float t = Math.Clamp((a - 1e-3f) / (a - b), 0f, 1f);
            if (t < best.Fraction)
                best = new TraceResult { Fraction = t, EndPos = Vector3.Lerp(from, to, t), PlaneNormal = n };
        }
        Plane(Vector3.UnitZ, 0f);
        Plane(-Vector3.UnitX, -60f);
        return best;
    }

    [Fact]
    public void ALimb_BouncesTellsWhatItStruckAndComesToRest()
    {
        var motion = new DebrisMotion(new Vector3(0, 0, 40), new Vector3(300, 0, 120), new Vector3(200, 90, 0));
        var half = new Vector3(3f);
        var normals = new List<Vector3>();
        float speed = float.MaxValue;
        for (int i = 0; i < 200 && !motion.Resting; i++)
        {
            Assert.True(motion.Step(0.05f, 800f, 0.4f, float.NegativeInfinity, half, Room, false, true, false, out DebrisImpact? touch));
            if (touch is { } hit)
            {
                normals.Add(hit.Normal);
                Assert.True(Vector3.Dot(hit.Velocity, hit.Normal) < 0f, "the flight is the one before the bounce");
                if (hit.Normal == Vector3.UnitZ)
                {
                    Assert.True(-hit.Velocity.Z < speed, "each fall is softer than the last");
                    speed = -hit.Velocity.Z;
                }
            }
        }
        Assert.True(motion.Resting);
        Assert.Contains(-Vector3.UnitX, normals);
        Assert.Contains(Vector3.UnitZ, normals);
        Assert.InRange(motion.Origin.Z, 2.9f, 3.2f); // lies on its side, not in the floor
        Assert.True(motion.Origin.X < 57.1f);
        Assert.Equal(Vector3.Zero, motion.AngularVelocity);
    }

    [Fact]
    public void ABeadOfBlood_EndsWhereItLandsAndSaysWhere()
    {
        var motion = new DebrisMotion(new Vector3(0, 0, 10), new Vector3(50, 0, 0), default);
        DebrisImpact? touch = null;
        bool alive = true;
        for (int i = 0; i < 100 && alive; i++)
            alive = motion.Step(0.05f, 800f, 0.5f, float.NegativeInfinity, default, Room, true, true, false, out touch);
        Assert.False(alive);
        Assert.Equal(Vector3.UnitZ, touch!.Value.Normal);
        Assert.InRange(touch.Value.Origin.Z, -0.01f, 0.1f);
        Assert.True(touch.Value.Speed > 50f);
    }

    [Fact]
    public void Pool_KeepsToItsLimitAndGivesUpTheOldest()
    {
        var pool = new RubblePool<int>();
        for (int i = 0; i < 100; i++)
        {
            Assert.True(pool.TrySpawn(8, out int slot));
            pool[slot] = i;
        }
        int[] live = Enumerable.Range(0, pool.Length).Where(pool.IsActive).Select(i => pool[i]).Order().ToArray();
        Assert.Equal(Enumerable.Range(92, 8), live);
        Assert.True(pool.Length <= 16); // the slots are used again

        Assert.False(pool.TrySpawn(0, out _));
        Assert.True(pool.IsEmpty);
    }
}

using System;
using System.Linq;
using System.Numerics;
using VortexArena.Engine.Rendering;
using Xunit;

namespace VortexArena.Tests;

/// <summary>Marks bend round the map's corners and never smear, streak or reach through a wall.</summary>
public class DecalWrapTests
{
    private const float Half = 16f;

    private static DecalWrap Floor(float depth = Half)
    {
        var wrap = new DecalWrap();
        wrap.Begin(new DecalWrap.Mark(Vector3.Zero, Vector3.UnitZ, Vector3.UnitX, Vector3.UnitY, Half, Half, depth, 1f));
        return wrap;
    }

    private static void Quad(DecalWrap wrap, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        wrap.AddTriangle(a, b, c);
        wrap.AddTriangle(a, c, d);
    }

    // The floor left of x = 6, and what stands or falls away at x = 6.
    private static void FloorTo(DecalWrap wrap, float x)
        => Quad(wrap, new(-100, -100, 0), new(x, -100, 0), new(x, 100, 0), new(-100, 100, 0));
    private static void WallFacingLeft(DecalWrap wrap, float x, float low, float high)
        => Quad(wrap, new(x, -100, low), new(x, -100, high), new(x, 100, high), new(x, 100, low));
    private static void WallFacingRight(DecalWrap wrap, float x, float low, float high)
        => Quad(wrap, new(x, -100, low), new(x, 100, low), new(x, 100, high), new(x, -100, high));

    [Fact]
    public void FlatFloor_IsCutToTheMarkAndKeepsThePicture()
    {
        DecalWrap wrap = Floor();
        FloorTo(wrap, 100f);
        Assert.True(wrap.TriangleCount >= 2);
        Assert.Equal(4f * Half * Half, Area(wrap), 0.5f);
        Assert.All(wrap.Corners, c =>
        {
            Assert.InRange(MathF.Abs(c.Position.X), 0f, Half + 1e-3f);
            Assert.InRange(MathF.Abs(c.Position.Y), 0f, Half + 1e-3f);
            Assert.Equal(MathF.Abs(c.Position.X) / (2f * Half), MathF.Abs(c.Uv.X - 0.5f), 1e-4f);
            Assert.Equal(MathF.Abs(c.Position.Y) / (2f * Half), MathF.Abs(c.Uv.Y - 0.5f), 1e-4f);
        });
    }

    [Theory]
    [InlineData(true)]  // a wall rises from the floor
    [InlineData(false)] // the floor ends and drops away
    public void RightAngle_TravelsRoundTheCornerWithoutStretch(bool rises)
    {
        DecalWrap wrap = Floor();
        FloorTo(wrap, 6f);
        int floor = wrap.Corners.Count;
        if (rises) WallFacingLeft(wrap, 6f, 0f, 100f);
        else WallFacingRight(wrap, 6f, -100f, 0f);

        DecalWrap.Corner[] wall = wrap.Corners.Skip(floor).ToArray();
        Assert.NotEmpty(wall);
        float sign = MathF.Sign(wrap.Corners.Take(floor).MaxBy(c => c.Position.X).Uv.X - 0.5f);
        foreach (DecalWrap.Corner c in wall)
        {
            // As far along the picture as a finger running over the floor and then along the wall.
            float travelled = 6f + MathF.Abs(c.Position.Z);
            Assert.Equal(0.5f + sign * travelled / (2f * Half), c.Uv.X, 1e-3f);
            Assert.InRange(c.Uv.X, -1e-3f, 1.001f);
        }
        // The picture covers the wall as densely as the floor.
        for (int i = 0; i < wall.Length; i += 3)
            Assert.Equal(Area3(wall, i), UvArea(wall, i) * 4f * Half * Half, 0.05f * Area3(wall, i) + 1e-3f);
        // It does not jump at the fold.
        float atFold = wall.Where(c => MathF.Abs(c.Position.Z) < 1e-3f).Select(c => c.Uv.X).Distinct().First();
        Assert.Equal(wrap.Corners.Take(floor).Where(c => c.Position.X > 5.999f).First().Uv.X, atFold, 1e-3f);
    }

    [Fact]
    public void Step_MarksTreadRiserAndLowerTread()
    {
        DecalWrap wrap = Floor();
        FloorTo(wrap, 4f);
        WallFacingRight(wrap, 4f, -8f, 0f);
        int before = wrap.Corners.Count;
        Quad(wrap, new(4, -100, -8), new(100, -100, -8), new(100, 100, -8), new(4, 100, -8));
        Assert.True(before > 6);
        DecalWrap.Corner[] lower = wrap.Corners.Skip(before).ToArray();
        Assert.NotEmpty(lower);
        Assert.True(lower.Max(c => c.Strength) < wrap.Corners.Take(6).Max(c => c.Strength));
        Assert.All(wrap.Corners, c => Assert.True(float.IsFinite(c.Uv.X + c.Uv.Y + c.Strength) && c.Strength >= 0f));
    }

    [Fact]
    public void WhatFacesAwayIsNotMarked()
    {
        DecalWrap wrap = Floor();
        // The underside of the slab that was hit, and a wall leaning away under an overhang.
        Quad(wrap, new(-100, -100, -2), new(-100, 100, -2), new(100, 100, -2), new(100, -100, -2));
        Assert.Equal(0, wrap.TriangleCount);

        wrap.BothSides = true;
        Quad(wrap, new(-100, -100, -2), new(-100, 100, -2), new(100, 100, -2), new(100, -100, -2));
        Assert.True(wrap.TriangleCount > 0);
    }

    [Fact]
    public void StrengthFallsSmoothlyWithTheAngle()
    {
        Assert.Equal(1f, DecalWrap.AngleStrength(1f));
        Assert.Equal(0f, DecalWrap.AngleStrength(-1f));
        float last = 0f;
        for (float c = -1f; c <= 1f; c += 0.01f)
        {
            float now = DecalWrap.AngleStrength(c);
            Assert.InRange(now - last, 0f, 0.06f);
            last = now;
        }
    }

    [Fact]
    public void OutOfReachOrDegenerate_GivesNothing()
    {
        DecalWrap wrap = Floor(depth: 8f);
        Quad(wrap, new(-100, -100, -20), new(100, -100, -20), new(100, 100, -20), new(-100, 100, -20));
        wrap.AddTriangle(Vector3.Zero, Vector3.Zero, Vector3.UnitX);
        wrap.AddTriangle(new(200, 0, 0), new(210, 0, 0), new(200, 10, 0));
        Assert.Equal(0, wrap.TriangleCount);
    }

    private static float Area(DecalWrap wrap)
    {
        DecalWrap.Corner[] all = wrap.Corners.ToArray();
        return Enumerable.Range(0, wrap.TriangleCount).Sum(i => Area3(all, i * 3));
    }

    private static float Area3(DecalWrap.Corner[] c, int i)
        => Vector3.Cross(c[i + 1].Position - c[i].Position, c[i + 2].Position - c[i].Position).Length() * 0.5f;

    private static float UvArea(DecalWrap.Corner[] c, int i)
    {
        Vector2 a = c[i + 1].Uv - c[i].Uv, b = c[i + 2].Uv - c[i].Uv;
        return MathF.Abs(a.X * b.Y - a.Y * b.X) * 0.5f;
    }
}

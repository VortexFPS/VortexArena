using System.Numerics;
using VortexArena.Decor;
using Xunit;

namespace VortexArena.Tests.Decor;

/// <summary>Light is stored per face, at a resolution that follows its size. None of that may show.</summary>
public sealed class DecorSeamTests
{
    private static readonly Func<Vector3, Vector3, bool> Open = (_, _) => false;

    /// <summary>A rectangle of samples from a corner along two edges, as the solver sets them out.</summary>
    private static DecorMaskFrame Face(int res, Vector3 corner, Vector3 u, Vector3 v, Vector3 normal)
    {
        var frame = new DecorMaskFrame(new()
        {
            Normal = normal, BoundsMin = Vector3.Min(corner, Vector3.Min(corner + u, Vector3.Min(corner + v, corner + u + v))),
            BoundsMax = Vector3.Max(corner, Vector3.Max(corner + u, Vector3.Max(corner + v, corner + u + v))),
        }, res);
        for (int i = 0; i < res * res; i++) frame.Store(i, default, corner + u * ((i % res + .5f) / res) + v * ((i / res + .5f) / res), normal);
        return frame;
    }

    private static DecorMaskFrame Floor(int res, float x, float y, float w, float d, float z = 0) => Face(res, new(x, y, z), new(w, 0, 0), new(0, d, 0), Vector3.UnitZ);
    private static Vector4[] Even(DecorMaskFrame f, float value) => Enumerable.Repeat(new Vector4(value), f.Res * f.Res).ToArray();
    private static float[] Row(Vector4[] light, int res, int y) => Enumerable.Range(0, res).Select(x => light[y * res + x].X).ToArray();

    [Fact]
    public void TwoPartsOfOneFloorAgreeAtTheirSeam()
    {
        // The near part has a sample every 24 units and the far one every 64. A third part on the far side is dark.
        DecorMaskFrame[] floor = [Floor(8, 0, -192, 192, 192), Floor(3, 0, 0, 192, 192), Floor(8, 0, 192, 192, 192)];
        var light = DecorMaskFrame.Weld(floor, [Even(floor[0], .2f), Even(floor[1], .6f), Even(floor[2], 0)], Open);
        float near = Row(light[0]!, 8, 7)[4], far = Row(light[1]!, 3, 0)[1];
        Assert.InRange(MathF.Abs(near - far), 0, .02f);
        // The finer side knows the light at the seam better: its sample lies closer.
        Assert.InRange(near, .2f, .4f);
        // Away from the seam nothing changes, and the dark part does not reach across the middle one.
        Assert.All(Row(light[0]!, 8, 5), v => Assert.Equal(.2f, v));
        Assert.Equal(.6f, Row(light[1]!, 3, 1)[1]);
        Assert.InRange(MathF.Abs(Row(light[1]!, 3, 2)[1] - Row(light[2]!, 8, 0)[4]), 0, .02f);
    }

    /// <summary>A kerb often lies on top of a floor, between two rows of its samples. It is not what the floor runs on into.</summary>
    [Fact]
    public void AKerbLyingOnAFloorDoesNotChangeItsSeam()
    {
        DecorMaskFrame[] floor = [Floor(8, 0, -192, 192, 192), Floor(3, 0, 0, 192, 192), Floor(8, 0, 40, 192, 48)];
        var light = DecorMaskFrame.Weld(floor, [Even(floor[0], .2f), Even(floor[1], .6f), Even(floor[2], 1)], Open);
        Assert.InRange(MathF.Abs(Row(light[0]!, 8, 7)[4] - Row(light[1]!, 3, 0)[1]), 0, .02f);
        Assert.Equal(.6f, Row(light[1]!, 3, 1)[1]);
    }

    [Fact]
    public void LightDoesNotCrossAWallACornerOrAStep()
    {
        DecorMaskFrame one = Floor(8, 0, 0, 192, 192), two = Floor(8, 192, 0, 192, 192);
        Assert.All(DecorMaskFrame.Weld([one, two], [Even(one, .2f), Even(two, .6f)], (_, _) => true)[0]!, v => Assert.Equal(.2f, v.X));
        var wall = Face(8, new(192, 0, 0), new(0, 192, 0), new(0, 0, 192), -Vector3.UnitX);
        Assert.All(DecorMaskFrame.Weld([one, wall], [Even(one, .2f), Even(wall, .6f)], Open)[0]!, v => Assert.Equal(.2f, v.X));
        var step = Floor(8, 192, 0, 192, 192, 16);
        Assert.All(DecorMaskFrame.Weld([one, step], [Even(one, .2f), Even(step, .6f)], Open)[0]!, v => Assert.Equal(.2f, v.X));
    }

    [Theory]
    [InlineData(40, 40, 2)]
    [InlineData(100, 100, 4)]
    [InlineData(256, 256, 8)]
    [InlineData(1000, 200, 16)]
    [InlineData(4000, 4000, 24)]
    public void LargeFacesAreSampledMoreFinely(float width, float depth, int samples)
    {
        InterpretedSurfaceRun run = new() { Normal = Vector3.UnitZ, BoundsMax = new(width, depth, 0), Area = width * depth };
        Assert.Equal(samples, DecorSolver.FieldResolution(run, false));
        Assert.True(DecorSolver.FieldResolution(run, true) >= 8);
    }
}

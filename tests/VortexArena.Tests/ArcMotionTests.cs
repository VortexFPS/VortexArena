using System;
using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

public sealed class ArcMotionTests
{
    private static readonly Arc.BeamBalance Beam = new() { Range = 1500, ReturnSpeed = 8, MaxAngle = 10 };

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    [InlineData(7.9f)]
    [InlineData(10f)]
    public void ReachMatchesTheLastOriginalTraceSample(float segments)
    {
        var aim = Vector3.UnitX;
        var lag = Vector3.Normalize(new Vector3(1, -.14f, .05f));
        Vector3 control = aim * (.4f * Beam.Range), end = lag * Beam.Range;
        Vector3 last = default;
        for (int i = 1; i <= segments; i++)
        {
            float t = i / segments;
            last = (end - 2 * control) * (t * t) + control * (2 * t);
        }
        Assert.InRange(MathF.Abs(ArcMotion.Reach(aim, lag, Beam.Range, .6f, segments) - last.Length()), 0, .001f);
    }

    [Fact]
    public void SteadyAimMovesInsideRippleBoundWithoutChangingRange()
    {
        var motion = new ArcMotion();
        Vector3 first = default;
        float movement = 0;
        for (int i = 0; i < 120; i++)
        {
            motion.Push(Vector3.UnitX, i / 120f, i == 0);
            Vector3 p = motion.Offset(Beam.Range, Beam);
            Assert.InRange(Vector3.Distance(p, Vector3.UnitX * Beam.Range), 0, ArcMotion.Ripple + .001f);
            Assert.InRange(MathF.Abs(p.Length() - Beam.Range), 0, .001f);
            if (i == 0) first = p;
            movement = MathF.Max(movement, Vector3.Distance(first, p));
        }
        Assert.True(movement > 2);
    }

    [Fact]
    public void TurnPropagatesDownTheBeamReboundsThenSettles()
    {
        var motion = new ArcMotion();
        Vector3 aim = Vector3.Normalize(new Vector3(1, .12f, 0));
        motion.Push(Vector3.UnitX, 0, true);
        motion.Push(Vector3.UnitX, .49f, false);
        motion.Push(aim, .5f, false);
        motion.Push(aim, .56f, false);
        Assert.InRange(Vector3.Distance(motion.Offset(150, Beam), aim * 150), 0, 2);
        Assert.InRange(MathF.Abs(motion.Offset(1500, Beam).Y), 0, 2);
        motion.Push(aim, .7f, false);
        Assert.True(motion.Offset(1500, Beam).Y > aim.Y * 1500 + 10);
        motion.Push(aim, .82f, false);
        Assert.InRange(Vector3.Distance(motion.Offset(1500, Beam), aim * 1500), 0, 2);
        motion.Push(Vector3.UnitZ, .83f, true);
        Assert.InRange(Vector3.Distance(motion.Offset(1500, Beam), Vector3.UnitZ * 1500), 0, 2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(ArcMotion.MaxSegments)]
    public void WirePreservesSectionAndEndpointsAndRejectsTruncation(int segments)
    {
        var points = new Vector3[segments + 1];
        for (int i = 0; i <= segments; i++)
            points[i] = new Vector3(75 * i, MathF.Sin(i) * 1.8f, -2);
        var path = new ArcPath(401, 2, 1, points);
        var writer = new BitWriter();
        ArcPathWire.Write(writer, path);
        Assert.Equal(ArcPathWire.Size(path), writer.Length);
        var reader = new BitReader(writer.WrittenSpan);
        var decoded = Assert.IsType<ArcPath>(ArcPathWire.Read(ref reader, points[0], points[^1]));
        Assert.Equal((401, 2, 1), (decoded.Shooter, decoded.Slot, decoded.Section));
        Assert.Equal(points[0], decoded.Points[0]);
        Assert.Equal(points[^1], decoded.Points[^1]);
        for (int i = 1; i < segments; i++)
            Assert.InRange(Vector3.Distance(points[i], decoded.Points[i]), 0, .02f);
        Assert.Equal(0, reader.Remaining);
        reader = new BitReader(writer.WrittenSpan[..^1]);
        Assert.Null(ArcPathWire.Read(ref reader, points[0], points[^1]));
    }
}

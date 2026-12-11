using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Vmap;

/// <summary>
/// Comprehensive unit tests for the Phase 1 Shape Builder framework (backlog T11) and all 10 parametric
/// shapes (backlog T12): geometry validity via <see cref="VmapWinding.BuildBrushWindings"/>, player-scale
/// fit evaluation, CSG doorway/window carving with frames, atomic undo/redo, state-machine transitions,
/// and Command Finder registration.
/// </summary>
public class EditorShapeBuilderTests
{
    public static IEnumerable<object[]> AllShapeKinds()
    {
        foreach (EditorShapeKind kind in VmapShapeBuilders.AllShapes)
            yield return new object[] { kind };
    }

    // =========================================================================
    //  1. All 10 shapes produce valid, non-degenerate closed convex brushes
    // =========================================================================

    [Fact]
    public void CatalogListsAllTenDistinctShapesAndParsesRoundTrip()
    {
        Assert.Equal(10, VmapShapeBuilders.AllShapes.Count);
        Assert.Equal(10, Enum.GetValues<EditorShapeKind>().Length);

        var seenTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (EditorShapeKind kind in VmapShapeBuilders.AllShapes)
        {
            string token = VmapShapeBuilders.CommandToken(kind);
            Assert.True(seenTokens.Add(token), $"Duplicate command token '{token}'");
            Assert.True(VmapShapeBuilders.TryParseKind(token, out EditorShapeKind parsed));
            Assert.Equal(kind, parsed);
            Assert.False(string.IsNullOrWhiteSpace(VmapShapeBuilders.DisplayName(kind)));
            Assert.False(string.IsNullOrWhiteSpace(VmapShapeBuilders.ShortLabel(kind)));
        }

        // Common mapper aliases
        Assert.True(VmapShapeBuilders.TryParseKind("stairs", out EditorShapeKind stairs));
        Assert.Equal(EditorShapeKind.StraightStairs, stairs);
        Assert.True(VmapShapeBuilders.TryParseKind("spiral", out EditorShapeKind spiral));
        Assert.Equal(EditorShapeKind.SpiralStairs, spiral);
        Assert.True(VmapShapeBuilders.TryParseKind("room", out EditorShapeKind room));
        Assert.Equal(EditorShapeKind.HollowRoom, room);
        Assert.True(VmapShapeBuilders.TryParseKind("doorway", out EditorShapeKind doorway));
        Assert.Equal(EditorShapeKind.CutOpening, doorway);
        Assert.True(VmapShapeBuilders.TryParseKind("window", out EditorShapeKind window));
        Assert.Equal(EditorShapeKind.CutOpening, window);
    }

    [Theory]
    [MemberData(nameof(AllShapeKinds))]
    public void EveryShapeKind_GeneratesValidClosedConvexBrushes(EditorShapeKind kind)
    {
        ShapeBuilderSpec spec = VmapShapeBuilders.DefaultSpecFor(kind, Vector3.Zero, "textures/exx/base_wall01");
        int nextId = 1;
        List<VmapBrush> brushes = VmapShapeBuilders.GenerateBrushes(spec, () => nextId++);

        Assert.NotEmpty(brushes);
        AssertAllBrushesValidClosedConvex(brushes);

        ShapeFitReport fit = VmapShapeBuilders.EvaluateFit(spec);
        Assert.Equal(ShapeFitVerdict.Ok, fit.Verdict);
        Assert.False(string.IsNullOrWhiteSpace(fit.Summary));
    }

    // =========================================================================
    //  2. Per-shape geometric correctness
    // =========================================================================

    [Fact]
    public void Box_HasExactBoundsAndVolume()
    {
        var spec = new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.Box,
            Min = new Vector3(16f, 32f, 0f),
            Max = new Vector3(144f, 96f, 80f),
        };

        int id = 1;
        List<VmapBrush> brushes = VmapShapeBuilders.GenerateBrushes(spec, () => id++);
        Assert.Single(brushes);
        AssertAllBrushesValidClosedConvex(brushes);

        Assert.True(VmapWinding.TryGetBounds(brushes[0], out Vector3 lo, out Vector3 hi));
        AssertVecApprox(spec.Min, lo);
        AssertVecApprox(spec.Max, hi);
        Assert.Equal(128f * 64f * 80f, VmapWinding.Volume(brushes[0]), precision: 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Ramp_AllFourDirectionsProduceExactHalfBoxWedge(int direction)
    {
        var spec = new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.Ramp,
            Min = new Vector3(0f, 0f, 0f),
            Max = new Vector3(192f, 128f, 96f),
            Direction = direction,
        };

        int id = 1;
        List<VmapBrush> brushes = VmapShapeBuilders.GenerateBrushes(spec, () => id++);
        Assert.Single(brushes);
        AssertAllBrushesValidClosedConvex(brushes);

        VmapBrush wedge = brushes[0];
        Assert.Equal(5, CountContributingFaces(wedge));
        float expectedVol = 0.5f * 192f * 128f * 96f;
        float actualVol = VmapWinding.Volume(wedge);
        Assert.True(
            MathF.Abs(actualVol - expectedVol) <= expectedVol * 1e-3f,
            $"Ramp dir={direction} volume {actualVol} drifted from expected {expectedVol}");

        // Verify the sloped plane normal has positive Z and opposes the climb direction.
        VmapFace sloped = Assert.Single(wedge.Faces, f => f.Plane.Normal.Z > 0.1f && f.Plane.Normal.Z < 0.99f);
        switch (direction)
        {
            case 0: Assert.True(sloped.Plane.Normal.X < -0.1f); break;
            case 1: Assert.True(sloped.Plane.Normal.Y < -0.1f); break;
            case 2: Assert.True(sloped.Plane.Normal.X > +0.1f); break;
            case 3: Assert.True(sloped.Plane.Normal.Y > +0.1f); break;
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(12)]
    [InlineData(32)]
    public void Cylinder_ValidAcrossFullSideRange(int sides)
    {
        var spec = new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.Cylinder,
            Min = new Vector3(-48f, -48f, 0f),
            Max = new Vector3(48f, 48f, 128f),
            Sides = sides,
        };

        int id = 1;
        List<VmapBrush> brushes = VmapShapeBuilders.GenerateBrushes(spec, () => id++);
        Assert.Single(brushes);
        AssertAllBrushesValidClosedConvex(brushes);
        Assert.Equal(sides + 2, CountContributingFaces(brushes[0]));
    }

    [Theory]
    [InlineData(3, 0f)]
    [InlineData(8, 0f)]
    [InlineData(24, 0f)]
    [InlineData(32, 0f)]
    [InlineData(8, 24f)]
    [InlineData(16, 16f)]
    public void Cone_PointedAndTruncatedProduceValidConvexSolid(int sides, float topRadius)
    {
        var spec = new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.Cone,
            Min = new Vector3(-48f, -48f, 0f),
            Max = new Vector3(48f, 48f, 128f),
            Sides = sides,
            TopRadius = topRadius,
        };

        int id = 1;
        List<VmapBrush> brushes = VmapShapeBuilders.GenerateBrushes(spec, () => id++);
        Assert.Single(brushes);
        AssertAllBrushesValidClosedConvex(brushes);

        int expectedFaces = topRadius > 0f ? sides + 2 : sides + 1;
        Assert.Equal(expectedFaces, CountContributingFaces(brushes[0]));
    }

    [Theory]
    [InlineData(4, 2)]
    [InlineData(12, 6)]
    [InlineData(24, 10)]
    public void Sphere_LatheBandsAreClosedConvexAndMatchBounds(int sides, int rings)
    {
        var spec = new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.Sphere,
            Min = new Vector3(-64f, -64f, 0f),
            Max = new Vector3(64f, 64f, 128f),
            Sides = sides,
            Rings = rings,
        };

        int id = 1;
        List<VmapBrush> brushes = VmapShapeBuilders.GenerateBrushes(spec, () => id++);
        Assert.Equal(rings, brushes.Count);
        AssertAllBrushesValidClosedConvex(brushes);

        (Vector3 mins, Vector3 maxs) = CombinedBounds(brushes);
        Assert.Equal(0f, mins.Z, precision: 1);
        Assert.Equal(128f, maxs.Z, precision: 1);

        // Faceted sphere volume stays strictly positive and below the circumscribing analytic sphere volume.
        float totalVol = brushes.Sum(VmapWinding.Volume);
        float analyticSphereVol = (4f / 3f) * MathF.PI * 64f * 64f * 64f;
        Assert.True(totalVol > analyticSphereVol * 0.25f);
        Assert.True(totalVol <= analyticSphereVol * 1.05f);
    }

    [Theory]
    [InlineData(2, 0f)]
    [InlineData(8, 0f)]
    [InlineData(12, 90f)]
    [InlineData(8, 45f)]
    public void Arch_GeneratesValidPiersAndSegmentsWithClearOpening(int segments, float rotationDeg)
    {
        var spec = new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.Arch,
            Min = new Vector3(-80f, -16f, 0f),
            Max = new Vector3(80f, 16f, 160f),
            Segments = segments,
            OpeningWidth = 96f,
            OpeningHeight = 112f,
            Thickness = 32f,
            Rotation = rotationDeg,
        };

        int id = 1;
        List<VmapBrush> brushes = VmapShapeBuilders.GenerateBrushes(spec, () => id++);
        // 2 side piers + segments arch voussoirs
        Assert.Equal(segments + 2, brushes.Count);
        AssertAllBrushesValidClosedConvex(brushes);

        // Walk-through center of the opening must be strictly clear (not inside any solid brush).
        Assert.False(IsPointInsideAnyBrush(brushes, new Vector3(0f, 0f, 56f)));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void StraightStairs_BuildsExactStepCountAndSolidOrOpenUnderside(int direction, bool solidUnderside)
    {
        var spec = new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.StraightStairs,
            Min = new Vector3(0f, 0f, 0f),
            Max = new Vector3(192f, 128f, 96f),
            StepCount = 6,
            Direction = direction,
            SolidUnderside = solidUnderside,
        };

        int id = 1;
        List<VmapBrush> brushes = VmapShapeBuilders.GenerateBrushes(spec, () => id++);
        Assert.Equal(6, brushes.Count);
        AssertAllBrushesValidClosedConvex(brushes);
        AssertNoPairwiseOverlap(brushes);

        for (int i = 0; i < brushes.Count; i++)
        {
            Assert.True(VmapWinding.TryGetBounds(brushes[i], out Vector3 lo, out Vector3 hi));
            Assert.Equal((i + 1) * 16f, hi.Z, precision: 2);
            float expectedBottom = solidUnderside ? 0f : i * 16f;
            Assert.Equal(expectedBottom, lo.Z, precision: 2);
        }
    }

    [Theory]
    [InlineData(8, 180f, false, true)]
    [InlineData(12, 360f, true, true)]
    [InlineData(16, 540f, false, false)]
    [InlineData(2, 360f, false, true)] // extreme sweep subdivides into convex wedges
    public void SpiralStairs_ValidWedgesAndOptionalCenterPillar(
        int steps, float angleDeg, bool clockwise, bool includePillar)
    {
        var spec = new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.SpiralStairs,
            Min = new Vector3(-96f, -96f, 0f),
            Max = new Vector3(96f, 96f, 192f),
            StepCount = steps,
            TotalAngleDeg = angleDeg,
            InnerRadius = 24f,
            Clockwise = clockwise,
            IncludeCenterPillar = includePillar,
            Sides = 12,
        };

        int id = 1;
        List<VmapBrush> brushes = VmapShapeBuilders.GenerateBrushes(spec, () => id++);
        Assert.True(brushes.Count >= steps + (includePillar ? 1 : 0));
        AssertAllBrushesValidClosedConvex(brushes);

        // Center point is inside the pillar iff IncludeCenterPillar is enabled.
        bool centerSolid = IsPointInsideAnyBrush(brushes, new Vector3(0f, 0f, 96f));
        Assert.Equal(includePillar, centerSolid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HollowRoom_ProducesSixNonOverlappingSlabsWithExactVolumeAndVoid(bool boundsAreInterior)
    {
        var spec = new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.HollowRoom,
            Min = new Vector3(0f, 0f, 0f),
            Max = new Vector3(256f, 192f, 160f),
            WallThickness = 16f,
            BoundsAreInterior = boundsAreInterior,
        };

        int id = 1;
        List<VmapBrush> brushes = VmapShapeBuilders.GenerateBrushes(spec, () => id++);
        Assert.Equal(6, brushes.Count);
        AssertAllBrushesValidClosedConvex(brushes);
        AssertNoPairwiseOverlap(brushes);

        (Vector3 mins, Vector3 maxs) = CombinedBounds(brushes);
        Vector3 expectedMin = boundsAreInterior ? spec.Min - new Vector3(16f) : spec.Min;
        Vector3 expectedMax = boundsAreInterior ? spec.Max + new Vector3(16f) : spec.Max;
        AssertVecApprox(expectedMin, mins);
        AssertVecApprox(expectedMax, maxs);

        Vector3 outSize = expectedMax - expectedMin;
        Vector3 inSize = outSize - new Vector3(32f);
        float expectedVol = outSize.X * outSize.Y * outSize.Z - inSize.X * inSize.Y * inSize.Z;
        Assert.Equal(expectedVol, brushes.Sum(VmapWinding.Volume), precision: 0);

        // Center of the room must be hollow air.
        Vector3 center = (expectedMin + expectedMax) * 0.5f;
        Assert.False(IsPointInsideAnyBrush(brushes, center));
    }

    // =========================================================================
    //  3. CutOpening: clean CSG wall carving + 3/4-sided frames + atomic Undo
    // =========================================================================

    [Fact]
    public void CutOpening_DoorwayCarvesWallWithThreeSidedFrameAndUndoesCleanly()
    {
        var doc = new VmapDocument();
        var session = new VmapEditSession(doc);

        // Wall running along X: 256u wide, 16u thick, 128u tall.
        var wallOp = new CreateBoxBrushOp(new Vector3(-128f, -8f, 0f), new Vector3(128f, 8f, 128f), "textures/exx/base_wall01");
        Assert.True(session.Apply(wallOp));
        int wallId = wallOp.CreatedBrushId;
        float originalWallVolume = VmapWinding.Volume(doc.FindBrush(wallId)!);
        int originalFaceCount = doc.FindBrush(wallId)!.Faces.Count;

        var doorSpec = new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.CutOpening,
            Min = new Vector3(-32f, -24f, 0f),
            Max = new Vector3(32f, 24f, 96f),
            OpeningWidth = 64f,
            OpeningHeight = 96f,
            SillHeight = 0f,
            IncludeFrame = true,
            FrameThickness = 8f,
            Direction = 0,
            FrameMaterial = "textures/exx/base_trim01",
        };

        IVmapOp? cutOp = VmapShapeBuilders.BuildPlaceShapeOp(doc, doorSpec, new[] { wallId });
        Assert.NotNull(cutOp);
        Assert.True(session.Apply(cutOp!));

        // All resulting brushes (carved wall sections + 3 frame brushes) must be valid closed convex solids.
        Assert.True(doc.Brushes.Count >= 6); // 3 carved wall pieces (left, right, lintel wall) + 3 frame brushes
        AssertAllBrushesValidClosedConvex(doc.Brushes);

        // Doorway passage is genuinely open (player center and near-floor clear).
        Assert.False(IsPointInsideAnyBrush(doc.Brushes, new Vector3(0f, 0f, 48f)));
        Assert.False(IsPointInsideAnyBrush(doc.Brushes, new Vector3(0f, 0f, 16f)));
        Assert.False(IsPointInsideAnyBrush(doc.Brushes, new Vector3(24f, 0f, 80f)));

        // Left wall, right wall, above-door wall, and doorway frame jambs/lintel are all solid.
        Assert.True(IsPointInsideAnyBrush(doc.Brushes, new Vector3(-96f, 0f, 64f)));
        Assert.True(IsPointInsideAnyBrush(doc.Brushes, new Vector3(+96f, 0f, 64f)));
        Assert.True(IsPointInsideAnyBrush(doc.Brushes, new Vector3(0f, 0f, 118f)));
        Assert.True(IsPointInsideAnyBrush(doc.Brushes, new Vector3(-36f, 0f, 48f))); // left jamb
        Assert.True(IsPointInsideAnyBrush(doc.Brushes, new Vector3(+36f, 0f, 48f))); // right jamb
        Assert.True(IsPointInsideAnyBrush(doc.Brushes, new Vector3(0f, 0f, 100f)));  // top lintel

        // 3 frame brushes carry the trim material and are flush with the 16u wall depth.
        List<VmapBrush> frameBrushes = doc.Brushes
            .Where(b => b.Faces.Any(f => f.Material == "textures/exx/base_trim01"))
            .ToList();
        Assert.Equal(3, frameBrushes.Count);
        foreach (VmapBrush fb in frameBrushes)
        {
            Assert.True(VmapWinding.TryGetBounds(fb, out Vector3 flo, out Vector3 fhi));
            Assert.Equal(-8f, flo.Y, precision: 2);
            Assert.Equal(+8f, fhi.Y, precision: 2);
        }

        // Single atomic Undo restores the exact original uncut wall!
        Assert.True(session.Undo());
        Assert.Single(doc.Brushes);
        Assert.Equal(wallId, doc.Brushes[0].Id);
        Assert.Equal(originalFaceCount, doc.Brushes[0].Faces.Count);
        Assert.Equal(originalWallVolume, VmapWinding.Volume(doc.Brushes[0]), precision: 1);
        Assert.True(IsPointInsideAnyBrush(doc.Brushes, new Vector3(0f, 0f, 48f)));

        // Redo re-applies the carved doorway cleanly.
        Assert.True(session.Redo());
        Assert.False(IsPointInsideAnyBrush(doc.Brushes, new Vector3(0f, 0f, 48f)));
        AssertAllBrushesValidClosedConvex(doc.Brushes);
    }

    [Fact]
    public void CutOpening_WindowCarvesWallWithFourSidedFrameAndPreservesSillWall()
    {
        var doc = new VmapDocument();
        var session = new VmapEditSession(doc);

        var wallOp = new CreateBoxBrushOp(new Vector3(-128f, -8f, 0f), new Vector3(128f, 8f, 160f), "textures/exx/base_wall01");
        Assert.True(session.Apply(wallOp));

        var windowSpec = new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.CutOpening,
            Min = new Vector3(-40f, -24f, 0f),
            Max = new Vector3(40f, 24f, 112f),
            OpeningWidth = 80f,
            OpeningHeight = 64f,
            SillHeight = 40f,
            IncludeFrame = true,
            FrameThickness = 8f,
            Direction = 0,
            FrameMaterial = "textures/exx/base_trim01",
        };

        // Pass targetBrushIds: null to verify automatic discovery of intersecting wall brushes.
        IVmapOp? op = VmapShapeBuilders.BuildPlaceShapeOp(doc, windowSpec, targetBrushIds: null);
        Assert.NotNull(op);
        Assert.True(session.Apply(op!));
        AssertAllBrushesValidClosedConvex(doc.Brushes);

        // Window opening [Z=40..104] is clear; wall below sill [Z=16] and above lintel [Z=140] remain solid.
        Assert.False(IsPointInsideAnyBrush(doc.Brushes, new Vector3(0f, 0f, 72f)));
        Assert.True(IsPointInsideAnyBrush(doc.Brushes, new Vector3(0f, 0f, 16f)));
        Assert.True(IsPointInsideAnyBrush(doc.Brushes, new Vector3(0f, 0f, 140f)));

        // 4 frame brushes (left, right, top lintel, bottom sill).
        int frameCount = doc.Brushes.Count(b => b.Faces.Any(f => f.Material == "textures/exx/base_trim01"));
        Assert.Equal(4, frameCount);

        // Undo restores exact single wall brush.
        Assert.True(session.Undo());
        Assert.Single(doc.Brushes);
    }

    [Fact]
    public void CutOpening_MissingAllBrushesReturnsNull()
    {
        var doc = new VmapDocument();
        var session = new VmapEditSession(doc);
        Assert.True(session.Apply(new CreateBoxBrushOp(new Vector3(500f, 500f, 0f), new Vector3(628f, 516f, 128f), "textures/exx/base_wall01")));

        var doorSpec = VmapShapeBuilders.DefaultSpecFor(EditorShapeKind.CutOpening, Vector3.Zero);
        Assert.Null(VmapShapeBuilders.BuildPlaceShapeOp(doc, doorSpec));
        Assert.Single(doc.Brushes);
    }

    // =========================================================================
    //  4. EvaluateFit player-scale thresholds
    // =========================================================================

    [Fact]
    public void EvaluateFit_StraightStairsChecksRiserTreadAndWidth()
    {
        // Walkable: 96 / 6 = 16u riser, 192 / 6 = 32u tread, 128u wide
        ShapeFitReport ok = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.StraightStairs,
            Min = Vector3.Zero,
            Max = new Vector3(192f, 128f, 96f),
            StepCount = 6,
            Direction = 0,
        });
        Assert.Equal(ShapeFitVerdict.Ok, ok.Verdict);
        Assert.Contains("Walkable", ok.Summary);

        // Too tall: 144 / 4 = 36u > 31u max step height
        ShapeFitReport tooTall = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.StraightStairs,
            Min = Vector3.Zero,
            Max = new Vector3(192f, 128f, 144f),
            StepCount = 4,
            Direction = 0,
        });
        Assert.Equal(ShapeFitVerdict.Blocked, tooTall.Verdict);
        Assert.Contains("36", tooTall.Summary);
        Assert.Contains("31", tooTall.Summary);

        // Tight tread: 60 / 6 = 10u < 16u
        ShapeFitReport tightTread = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.StraightStairs,
            Min = Vector3.Zero,
            Max = new Vector3(60f, 96f, 96f),
            StepCount = 6,
            Direction = 0,
        });
        Assert.Equal(ShapeFitVerdict.Caution, tightTread.Verdict);

        // Too narrow for 32u player
        ShapeFitReport tooNarrow = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.StraightStairs,
            Min = Vector3.Zero,
            Max = new Vector3(192f, 24f, 96f),
            StepCount = 6,
            Direction = 0,
        });
        Assert.Equal(ShapeFitVerdict.Blocked, tooNarrow.Verdict);
    }

    [Fact]
    public void EvaluateFit_RampChecksSlopeAngle45DegLimit()
    {
        // 96 / 192 => 26.6° walkable
        ShapeFitReport gentle = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.Ramp,
            Min = Vector3.Zero,
            Max = new Vector3(192f, 128f, 96f),
            Direction = 0,
        });
        Assert.Equal(ShapeFitVerdict.Ok, gentle.Verdict);
        Assert.Contains("Walkable", gentle.Summary);

        // 84 / 100 => ~40° steep caution
        ShapeFitReport steepOk = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.Ramp,
            Min = Vector3.Zero,
            Max = new Vector3(100f, 128f, 84f),
            Direction = 0,
        });
        Assert.Equal(ShapeFitVerdict.Caution, steepOk.Verdict);

        // 150 / 100 => ~56.3° blocked (> 45°)
        ShapeFitReport tooSteep = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.Ramp,
            Min = Vector3.Zero,
            Max = new Vector3(100f, 128f, 150f),
            Direction = 0,
        });
        Assert.Equal(ShapeFitVerdict.Blocked, tooSteep.Verdict);
        Assert.Contains("Too steep", tooSteep.Summary);
    }

    [Theory]
    [InlineData(EditorShapeKind.Arch)]
    [InlineData(EditorShapeKind.CutOpening)]
    public void EvaluateFit_OpeningsCheckWidthStandingAndCrouchHeight(EditorShapeKind kind)
    {
        // Narrower than 32u player -> Blocked
        ShapeFitReport narrow = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = kind,
            Min = Vector3.Zero,
            Max = new Vector3(160f, 32f, 160f),
            OpeningWidth = 24f,
            OpeningHeight = 96f,
        });
        Assert.Equal(ShapeFitVerdict.Blocked, narrow.Verdict);

        // Lower than 36u crouch -> Blocked
        ShapeFitReport blockedLow = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = kind,
            Min = Vector3.Zero,
            Max = new Vector3(160f, 32f, 160f),
            OpeningWidth = 64f,
            OpeningHeight = 28f,
        });
        Assert.Equal(ShapeFitVerdict.Blocked, blockedLow.Verdict);

        // Between 36u and 72u -> Crouch-only Caution
        ShapeFitReport crouch = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = kind,
            Min = Vector3.Zero,
            Max = new Vector3(160f, 32f, 160f),
            OpeningWidth = 64f,
            OpeningHeight = 48f,
        });
        Assert.Equal(ShapeFitVerdict.Caution, crouch.Verdict);
        Assert.Contains("Crouch", crouch.Summary);

        // >= 32u wide and >= 72u tall -> Ok
        ShapeFitReport ok = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = kind,
            Min = Vector3.Zero,
            Max = new Vector3(160f, 32f, 160f),
            OpeningWidth = 64f,
            OpeningHeight = 96f,
        });
        Assert.Equal(ShapeFitVerdict.Ok, ok.Verdict);
    }

    [Fact]
    public void EvaluateFit_HollowRoomChecksInteriorClearance()
    {
        // Cramped height (interior 48u -> crouch caution)
        ShapeFitReport lowCeil = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.HollowRoom,
            Min = Vector3.Zero,
            Max = new Vector3(160f, 160f, 80f), // interior Z = 80 - 32 = 48u
            WallThickness = 16f,
        });
        Assert.Equal(ShapeFitVerdict.Caution, lowCeil.Verdict);

        // Wall thickness eats the whole room -> Blocked
        ShapeFitReport collapsed = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.HollowRoom,
            Min = Vector3.Zero,
            Max = new Vector3(64f, 64f, 64f),
            WallThickness = 32f,
        });
        Assert.Equal(ShapeFitVerdict.Blocked, collapsed.Verdict);
    }

    [Fact]
    public void EvaluateFit_SpiralStairsChecksRiserWidthHeadroomAndTread()
    {
        ShapeFitReport ok = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.SpiralStairs,
            Min = new Vector3(-96f, -96f, 0f),
            Max = new Vector3(96f, 96f, 128f),
            StepCount = 8,
            TotalAngleDeg = 180f,
            InnerRadius = 24f,
        });
        Assert.Equal(ShapeFitVerdict.Ok, ok.Verdict);

        ShapeFitReport tooTall = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.SpiralStairs,
            Min = new Vector3(-96f, -96f, 0f),
            Max = new Vector3(96f, 96f, 180f),
            StepCount = 4, // 45u riser > 31u
            TotalAngleDeg = 180f,
            InnerRadius = 24f,
        });
        Assert.Equal(ShapeFitVerdict.Blocked, tooTall.Verdict);

        ShapeFitReport narrowPath = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.SpiralStairs,
            Min = new Vector3(-48f, -48f, 0f),
            Max = new Vector3(48f, 48f, 96f),
            StepCount = 6,
            TotalAngleDeg = 180f,
            InnerRadius = 24f, // outerR 48 - innerR 24 = 24u < 32u
        });
        Assert.Equal(ShapeFitVerdict.Blocked, narrowPath.Verdict);

        ShapeFitReport lowHeadroom = VmapShapeBuilders.EvaluateFit(new ShapeBuilderSpec
        {
            Kind = EditorShapeKind.SpiralStairs,
            Min = new Vector3(-96f, -96f, 0f),
            Max = new Vector3(96f, 96f, 60f),
            StepCount = 8,
            Turns = 1f, // 360° with only 60u rise < 72u standing headroom
            InnerRadius = 24f,
        });
        Assert.Equal(ShapeFitVerdict.Caution, lowHeadroom.Verdict);
    }

    // =========================================================================
    //  5. ShapeBuilderSession state machine, live preview, atomic commit & undo
    // =========================================================================

    [Fact]
    public void ShapeBuilderSession_StateMachineCommitAndUndoLifecycle()
    {
        var doc = new VmapDocument();
        var editSession = new VmapEditSession(doc);
        var builder = new ShapeBuilderSession();

        Assert.Equal(ShapeBuilderState.Idle, builder.State);
        Assert.False(builder.IsActive);

        // Drag footprint lifecycle
        builder.BeginFootprintDrag(EditorShapeKind.StraightStairs, new Vector3(0f, 0f, 0f), defaultHeight: 96f);
        Assert.Equal(ShapeBuilderState.DraggingFootprint, builder.State);
        int vDragStart = builder.Version;

        builder.UpdateFootprintDrag(new Vector3(192f, 128f, 0f));
        Assert.True(builder.Version > vDragStart);
        Assert.Equal(6, builder.PreviewBrushes.Count);
        Assert.Equal(6, builder.PreviewWindings.Count);
        Assert.NotEmpty(builder.PreviewEdges);
        Assert.Equal(ShapeFitVerdict.Ok, builder.FitReport.Verdict);

        builder.FinishFootprintDrag();
        Assert.Equal(ShapeBuilderState.AdjustingCard, builder.State);

        // Adjust parameters via SetSize & UpdateSpec
        builder.SetSize(256f, 128f, 96f);
        Assert.Equal(256f, builder.Spec.Size.X, precision: 2);

        // Commit produces 6 brushes in a single atomic undo step and returns session to Idle.
        Assert.True(builder.Commit(editSession, targetBrushIds: null, out IReadOnlyList<int> created));
        Assert.Equal(ShapeBuilderState.Idle, builder.State);
        Assert.False(builder.IsActive);
        Assert.Empty(builder.PreviewBrushes);
        Assert.Equal(6, created.Count);
        Assert.Equal(6, doc.Brushes.Count);
        Assert.Equal(1, editSession.HistoryPosition);

        // Single Undo removes all 6 stairs brushes cleanly!
        Assert.True(editSession.Undo());
        Assert.Empty(doc.Brushes);

        // Redo restores all 6 brushes!
        Assert.True(editSession.Redo());
        Assert.Equal(6, doc.Brushes.Count);
    }

    [Fact]
    public void CommandFinder_ExposesShapeBuilderAndAllTenShapes()
    {
        IReadOnlyList<EditorCommandEntry> catalog = EditorCommandFinderModel.DefaultCatalog;
        var commands = new HashSet<string>(catalog.Select(e => e.Command), StringComparer.OrdinalIgnoreCase);

        Assert.Contains("editor_shape", commands);
        foreach (EditorShapeKind kind in VmapShapeBuilders.AllShapes)
        {
            string expected = $"editor_shape {VmapShapeBuilders.CommandToken(kind)}";
            Assert.Contains(expected, commands);
        }
    }

    // =========================================================================
    //  Geometry verification helpers
    // =========================================================================

    private static void AssertAllBrushesValidClosedConvex(IEnumerable<VmapBrush> brushes)
    {
        foreach (VmapBrush b in brushes)
        {
            Assert.True(VmapWinding.IsClosedConvex(b), $"Brush #{b.Id} failed IsClosedConvex");
            Assert.True(VmapWinding.Volume(b) > 0.1f, $"Brush #{b.Id} has degenerate volume");

            Vector3[][] windings = VmapWinding.BuildBrushWindings(b);
            int validFaces = 0;
            foreach (Vector3[] w in windings)
            {
                if (w.Length < 3)
                    continue;
                validFaces++;
                foreach (Vector3 pt in w)
                {
                    Assert.True(float.IsFinite(pt.X) && float.IsFinite(pt.Y) && float.IsFinite(pt.Z));
                    Assert.True(MathF.Abs(pt.X) < VmapWinding.MaxWorldCoord);
                    Assert.True(MathF.Abs(pt.Y) < VmapWinding.MaxWorldCoord);
                    Assert.True(MathF.Abs(pt.Z) < VmapWinding.MaxWorldCoord);
                }
            }
            Assert.True(validFaces >= 4, $"Brush #{b.Id} yielded only {validFaces} valid face polygons");
        }
    }

    private static int CountContributingFaces(VmapBrush brush)
    {
        int count = 0;
        foreach (Vector3[] w in VmapWinding.BuildBrushWindings(brush))
            if (w.Length >= 3)
                count++;
        return count;
    }

    private static (Vector3 Mins, Vector3 Maxs) CombinedBounds(IReadOnlyList<VmapBrush> brushes)
    {
        Vector3 mins = new(float.MaxValue), maxs = new(float.MinValue);
        foreach (VmapBrush b in brushes)
        {
            Assert.True(VmapWinding.TryGetBounds(b, out Vector3 lo, out Vector3 hi));
            mins = Vector3.Min(mins, lo);
            maxs = Vector3.Max(maxs, hi);
        }
        return (mins, maxs);
    }

    private static bool IsPointInsideAnyBrush(IEnumerable<VmapBrush> brushes, Vector3 p)
    {
        foreach (VmapBrush b in brushes)
        {
            bool inside = true;
            foreach (VmapFace f in b.Faces)
            {
                if (f.Plane.Distance(p) > -1e-3f)
                {
                    inside = false;
                    break;
                }
            }
            if (inside)
                return true;
        }
        return false;
    }

    private static void AssertNoPairwiseOverlap(IReadOnlyList<VmapBrush> brushes)
    {
        var bounds = new List<(Vector3 Lo, Vector3 Hi)>(brushes.Count);
        foreach (VmapBrush b in brushes)
        {
            Assert.True(VmapWinding.TryGetBounds(b, out Vector3 lo, out Vector3 hi));
            bounds.Add((lo, hi));
        }

        const float eps = 1e-2f;
        for (int i = 0; i < bounds.Count; i++)
        {
            for (int j = i + 1; j < bounds.Count; j++)
            {
                bool overlaps = bounds[i].Lo.X < bounds[j].Hi.X - eps && bounds[i].Hi.X > bounds[j].Lo.X + eps
                    && bounds[i].Lo.Y < bounds[j].Hi.Y - eps && bounds[i].Hi.Y > bounds[j].Lo.Y + eps
                    && bounds[i].Lo.Z < bounds[j].Hi.Z - eps && bounds[i].Hi.Z > bounds[j].Lo.Z + eps;
                Assert.False(overlaps, $"Brushes {i} and {j} unexpectedly overlap.");
            }
        }
    }

    private static void AssertVecApprox(Vector3 expected, Vector3 actual, float tol = 0.05f)
    {
        Assert.InRange(MathF.Abs(expected.X - actual.X), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Y - actual.Y), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Z - actual.Z), 0f, tol);
    }
}

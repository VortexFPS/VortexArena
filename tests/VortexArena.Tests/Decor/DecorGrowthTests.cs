using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

public sealed class DecorGrowthTests
{
    [Theory]
    [InlineData("canopy_lab")]
    [InlineData("jungle_ruin")]
    public void GroundPlantsVaryTheirOffsetsAndStayOnTheFloor(string style)
    {
        var doc = new VmapDocument();
        DecorInterpreterTests.AddRoomShell(doc, Vector3.Zero, new Vector3(512, 512, 192));
        doc.Entities.Add(DecorInterpreterTests.MakePointEntity(1, "info_player_deathmatch", new(256, 256, 32)));
        var map = MapInterpreter.Interpret(doc);
        var theme = new DecorThemePack
        {
            Id = style,
            Variants = [new DecorVariantSpec { Id = "test" }],
            KitRules = [new DecorKitRule
            {
                RuleId = "margin", Kind = DecorKitRuleKind.FoliageCluster, TargetClass = DecorTargetClass.FloorMargin,
                ScaleDial = DecorDialKind.Greenery, SoftPiece = true, DensityWeight = 1,
                ProfileOrModuleId = "moss_clump", Width = 28, Spacing = 160,
            }]
        };
        DecorReviewSettings.Configure(doc, theme);
        doc.Decor.Recipe.Greenery = 1;
        var populations = new HashSet<int>();
        for (int seed = 1; seed <= 8; seed++)
        {
            doc.Decor.Recipe.Seed = seed;
            var solved = DecorSolver.Solve(doc, map, theme);
            if (seed == 1)
                Assert.Equal(solved.SolutionFingerprint, DecorSolver.Solve(doc, map, theme).SolutionFingerprint);
            foreach (var piece in solved.Pieces.Where(p => p.ProfileOrModuleId == "moss_clump"))
            {
                var mesh = piece.Mesh;
                Assert.True(mesh.ValidateGeometry(out var error), error);
                Assert.InRange(mesh.TriangleCount, 1, 1750);
                Assert.InRange(mesh.BoundsMin.Z, -.001f, .001f);
                Assert.InRange(mesh.BoundsMax.Z, 1f, 35f);
                // Each blade begins at the crown of its plant. Count the
                // distinct seated origins, independent of the blade count.
                var seated = mesh.Vertices.Where((p, i) => p.Z == 0 &&
                    mesh.Uvs[i] == new Vector2(DecorKitGeometry.LeafUvOffset, .5f)).Distinct().ToArray();
                Assert.InRange(seated.Length, 1, 5);
                populations.Add(seated.Length);
            }
        }
        Assert.True(populations.Count >= 3);
    }

    [Theory]
    [InlineData("hanging_vines")]
    [InlineData("alien_tendrils")]
    [InlineData("spider_web")]
    public void HangingGrowthFitsMeasuredWidthsAndDrops(string profile)
    {
        foreach (var size in new Vector2[] { new(27, 23), new(80, 210), new(185, 88), new(768, 256) })
        {
            var variants = new HashSet<int>();
            for (int seed = 0; seed < 32; seed++)
            {
                var mesh = DecorKitGeometry.GenerateProp(profile, Vector3.Zero, Vector3.UnitY, Vector3.UnitZ,
                    seed: seed, hangingSize: size);
                Assert.True(mesh.IsSoft && !mesh.IsEmpty);
                Assert.True(mesh.ValidateGeometry(out var error), error);
                Assert.InRange(mesh.BoundsMin.X, -size.X * .5f, -size.X * .4f);
                Assert.InRange(mesh.BoundsMax.X, size.X * .4f, size.X * .5f);
                Assert.InRange(mesh.BoundsMin.Z, -size.Y, -1);
                Assert.InRange(mesh.BoundsMax.Z, -2f, 1f);
                Assert.InRange(mesh.TriangleCount, 12, 6200);
                variants.Add(mesh.TriangleCount);
            }
            Assert.True(variants.Count >= 3);
        }
    }

    [Fact]
    public void LeavesUseContinuousBladeUVsAndDistinctLobedSilhouettes()
    {
        var origin = new Vector3(250, -512, 240);
        var size = new Vector2(236, 112);
        DecorMeshData Vines(bool split) => DecorKitGeometry.GenerateProp("hanging_vines", origin,
            Vector3.UnitY, Vector3.UnitZ, hangingSize: size, seed: 11, splitLeaves: split);
        var heart = Vines(false);
        var lobed = Vines(true);
        Assert.NotEqual(heart.ComputeGeometryHash(), lobed.ComputeGeometryHash());
        foreach (var mesh in new[] { heart, lobed })
        {
            Assert.True(mesh.ValidateGeometry(out var error), error);
            Assert.InRange(mesh.BoundsMin.Z, origin.Z - size.Y, origin.Z);
            Assert.InRange(mesh.BoundsMax.X, origin.X, origin.X + .5f * size.X);
            Assert.True(mesh.Vertices.Count <= 2 * mesh.TriangleCount);

            var tile = DecorKitGeometry.LeafUvOffset;
            bool Blade(Vector2 uv) => uv.X >= tile && uv.X <= tile + 1;
            var blades = mesh.Uvs.Where(Blade).ToList();
            Assert.Contains(new Vector2(tile, .5f), blades);
            Assert.Contains(new Vector2(tile + 1, .5f), blades);
            Assert.Contains(blades, uv => uv.Y < .1f);
            Assert.Contains(blades, uv => uv.Y > .9f);
            // The wind and vein shaders must see a single blade flag over the entire face.
            for (int k = 0; k < mesh.Indices.Count; k += 3)
            {
                bool leaf = Blade(mesh.Uvs[mesh.Indices[k]]);
                Assert.Equal(leaf, Blade(mesh.Uvs[mesh.Indices[k + 1]]));
                Assert.Equal(leaf, Blade(mesh.Uvs[mesh.Indices[k + 2]]));
            }
        }
    }

    [Fact]
    public void MatureCurtainsKeepBarkOnTheRunnerAndSeparateFromLeafFaces()
    {
        int braided = 0;
        for (int seed = 0; seed < 32; seed++)
        {
            var mesh = DecorKitGeometry.GenerateProp("hanging_vines", Vector3.Zero,
                Vector3.UnitY, Vector3.UnitZ, seed: seed, hangingSize: new(412, 248), crestClearance: 95);
            Assert.True(mesh.ValidateGeometry(out var error), error);
            Assert.InRange(mesh.TriangleCount, 180, 6200);
            bool Bark(int i) => mesh.Uvs[i].X >= DecorKitGeometry.BarkUvOffset;
            var wood = Enumerable.Range(0, mesh.Vertices.Count).Where(Bark).ToList();
            if (wood.Count == 0) continue;
            braided++;
            Assert.InRange(wood.Max(i => mesh.Vertices[i].Z), -7, 0);
            Assert.InRange(wood.Min(i => mesh.Vertices[i].Z), -248, -150);
            Assert.All(wood, i =>
            {
                Assert.InRange(mesh.Vertices[i].Y, 0, 26);
                Assert.InRange(mesh.Uvs[i].X, DecorKitGeometry.BarkUvOffset, DecorKitGeometry.BarkUvOffset + 1);
                Assert.InRange(mesh.Uvs[i].Y, 0, 1);
            });
            for (int k = 0; k < mesh.Indices.Count; k += 3)
            {
                bool woodFace = Bark(mesh.Indices[k]);
                Assert.Equal(woodFace, Bark(mesh.Indices[k + 1]));
                Assert.Equal(woodFace, Bark(mesh.Indices[k + 2]));
            }
        }
        Assert.True(braided > 24);
    }

    [Fact]
    public void OpenLedgePlantsRespectCrestClearanceAndVaryFlowering()
    {
        int flowers = 0;
        for (int seed = 0; seed < 48; seed++)
        {
            var size = new Vector2(260, 190);
            float clearance = 12 + (seed % 23);
            DecorMeshData Vines(float crest) => DecorKitGeometry.GenerateProp("hanging_vines", Vector3.Zero,
                Vector3.UnitY, Vector3.UnitZ, seed: seed, hangingSize: size, crestClearance: crest);
            var shaded = Vines(0);
            var exposed = Vines(clearance);
            Assert.True(exposed.ValidateGeometry(out var error), error);
            Assert.True(shaded.BoundsMax.Z <= 1);
            Assert.InRange(exposed.BoundsMax.Z, 5, clearance);
            Assert.InRange(exposed.BoundsMin.Z, -size.Y, -size.Y * .74f);
            Assert.InRange(exposed.TriangleCount, 100, 6200);
            if (exposed.Colors.Any(c => c.X > .65f && c.Y < .12f)) flowers++;
        }
        Assert.InRange(flowers, 1, 47);
    }

    [Theory]
    [InlineData("spore_cluster")]
    [InlineData("spore_litter")]
    [InlineData("alien_tendrils")]
    public void BroodPodsHaveSeparateWarmEmissiveFaces(string id)
    {
        for (int seed = 0; seed < 20; seed++)
        {
            var mesh = DecorKitGeometry.GenerateProp(id, Vector3.Zero, Vector3.UnitY, Vector3.UnitZ, seed:seed);
            Assert.True(mesh.ValidateGeometry(out var error), error);
            int count = 0;
            for (int k = 0; k < mesh.Indices.Count; k += 3)
            {
                bool Pod(int v) => mesh.Uvs[v].X is >= DecorKitGeometry.PodUvOffset and < DecorKitGeometry.MembraneUvOffset;
                bool glow = Pod(mesh.Indices[k]);
                for (int j = k; j < k + 3; j++)
                {
                    int v = mesh.Indices[j];
                    Assert.Equal(glow, Pod(v));
                    if (glow) Assert.True(mesh.Colors[v].X > mesh.Colors[v].Z);
                }
                if (glow) count++;
            }
            Assert.True(count >= 36);
            if (id != "alien_tendrils") continue;
            Assert.True(count < mesh.TriangleCount);
            Assert.Contains(mesh.Vertices, v => v.Y == 0);
            Assert.Contains(mesh.Uvs, uv => uv.X >= DecorKitGeometry.MembraneUvOffset);
        }
    }

    [Fact]
    public void LongVinesHaveUnevenDropsAndSupportEditorMasksAndPins()
    {
        var doc = new VmapDocument();
        DecorInterpreterTests.AddRoomShell(doc, Vector3.Zero, new Vector3(512, 512, 192));
        doc.Entities.Add(DecorInterpreterTests.MakePointEntity(1, "info_player_deathmatch", new Vector3(256, 256, 32)));
        var map = MapInterpreter.Interpret(doc);
        var theme = new DecorThemePack
        {
            Id = "growth_test",
            Variants = [new DecorVariantSpec { Id = "canopy", GreeneryBias = 2 }],
            KitRules = [new DecorKitRule
            {
                RuleId = "curtain", ProfileOrModuleId = "hanging_vines", Kind = DecorKitRuleKind.FoliageCluster,
                TargetClass = DecorTargetClass.WallHead, ScaleDial = DecorDialKind.Greenery, SoftPiece = true,
                DensityWeight = 2, Spacing = 0, Width = 1200, Height = 224,
            }],
        };
        DecorReviewSettings.Configure(doc, theme);
        var first = DecorSolver.Solve(doc, map, theme);
        var p = Assert.Single(first.Pieces, p => p.AnchorNormal.Y > .99f);
        Assert.True(p.BoundsMax.X - p.BoundsMin.X > 450);
        Assert.True(p.BoundsMin.Z >= 72);
        var drops = p.Mesh.Vertices.GroupBy(v => (int)(v.X / 72)).Select(g => g.Min(v => v.Z)).ToList();
        Assert.True(drops.Max() - drops.Min() > 22);

        // A mask that misses the centre should shorten one side of the runner.
        doc.Decor.Recipe.PaintedMasks.Add(new DecorPaintedMaskChannel
        {
            Center = p.AnchorPos + Vector3.UnitX * 144, Radius = 42, Channel = "clear", Strength = 1,
        });
        var masked = DecorSolver.Solve(doc, map, theme);
        var cut = Assert.Single(masked.Pieces, q => q.PieceId == p.PieceId);
        Assert.InRange(cut.BoundsMax.X, p.AnchorPos.X + 80, p.AnchorPos.X + 125);
        Assert.Equal(p.BoundsMin.X, cut.BoundsMin.X, 2);

        doc.Decor.Recipe.PieceOverrides.Add(new DecorPieceOverride { PieceId = p.PieceId, Pinned = true });
        var pinned = DecorSolver.Solve(doc, map, theme);
        Assert.Equal(p.Mesh.ComputeGeometryHash(),
            Assert.Single(pinned.Pieces, q => q.PieceId == p.PieceId && q.IsPinned).Mesh.ComputeGeometryHash());
    }
}

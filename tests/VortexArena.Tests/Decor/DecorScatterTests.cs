using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

public sealed class DecorScatterTests
{
    [Theory]
    [InlineData("autumn_drift")]
    [InlineData("forest_litter")]
    [InlineData("spore_litter")]
    [InlineData("workshop_spill")]
    [InlineData("rubble_fan")]
    public void FragmentsRestOnTheirFloorAndStayInsideBudget(string profile)
    {
        var origin = new Vector3(376, -256, 127);
        var counts = new HashSet<int>();
        foreach (int seed in Enumerable.Range(0, 48).Append(448))
        {
            var mesh = DecorKitGeometry.GenerateProp(profile, origin, Vector3.UnitY, Vector3.UnitZ, seed: seed);
            Assert.True(mesh.ValidateGeometry(out var error), error);
            Assert.Equal(origin.Z, mesh.BoundsMin.Z, 3);
            Assert.InRange(mesh.BoundsMax.Z, origin.Z + .1f, origin.Z + 7f);
            Assert.InRange(mesh.BoundsMin.X, origin.X - 56, origin.X);
            Assert.InRange(mesh.BoundsMax.X, origin.X, origin.X + 56);
            Assert.InRange(mesh.BoundsMin.Y, origin.Y - 11, origin.Y);
            Assert.InRange(mesh.BoundsMax.Y, origin.Y, origin.Y + 11);
            Assert.InRange(mesh.TriangleCount, 8, 550);
            counts.Add(mesh.TriangleCount);
        }
        Assert.True(counts.Count >= 3);
    }

    [Fact]
    public void SandAndGrassStayOnTheVerifiedRubbleSeat()
    {
        int tufts = 0;
        foreach (int seed in Enumerable.Range(0,128))
        {
            DecorMeshData Build(string theme) => DecorKitGeometry.GenerateProp("rubble_fan",
                Vector3.Zero,Vector3.UnitY,Vector3.UnitZ,seed:seed,fixtureTheme:theme);
            var m = Build("sun_temple");
            Assert.True(m.ValidateGeometry(out var error), error);
            Assert.Equal(0, m.BoundsMin.Z, 3);
            Assert.InRange(m.BoundsMax.Z, .1f, 7);
            Assert.InRange(m.TriangleCount, 13, 550);
            Assert.All(m.Vertices, v => Assert.True(Math.Abs(v.X) <= 56 && Math.Abs(v.Y) <= 11));
            Assert.Equal(m.Vertices, Build("salt_palace").Vertices);
            if (m.BoundsMax.Z > 5.9f) tufts++;
            Assert.NotEqual(m.Vertices[0], Build("cathedral").Vertices[0]);
        }
        Assert.InRange(tufts, 1, 127);
    }

    [Fact]
    public void NutHasSixFlatsAndOpenBore()
    {
        var mesh = DecorKitGeometry.GenerateProp("workshop_spill", Vector3.Zero, Vector3.UnitY, Vector3.UnitZ, seed: 6);
        // A hex nut starts the pile. It has four annular bands, each with six quads.
        var nut = mesh.Vertices.Take(6 * 4 * 4).Select(p => new Vector2(p.X, p.Y)).ToArray();
        var center = nut.Aggregate(Vector2.Zero, (sum, v) => sum + v) / nut.Length;
        var radii = nut.Select(v => MathF.Round((center - v).Length(), 3)).Distinct().Order().ToArray();
        Assert.Equal(3, radii.Length);
        Assert.InRange(radii[0] / radii[2], .45f, .47f);
    }

    [Fact]
    public void ContactPreservesBoresAndDoesNotLeakBetweenTiles()
    {
        var mesh = DecorKitGeometry.GenerateProp("workshop_spill", Vector3.Zero, Vector3.UnitY, Vector3.UnitZ, seed: 6);
        const int size = DecorScatterContact.Size;
        var atlas = new byte[2 * size * size];
        DecorScatterContact.Rasterize(mesh, atlas.AsSpan(size), 2 * size);
        var nut = mesh.Vertices.Take(6 * 4 * 4).ToArray();
        var center = nut.Aggregate(Vector3.Zero, (sum, v) => sum + v) / nut.Length;
        byte Sample(Vector3 position)
        {
            const float pad = DecorScatterContact.Margin;
            var uv = (position - mesh.BoundsMin + new Vector3(pad)) /
                (mesh.BoundsMax - mesh.BoundsMin + new Vector3(2 * pad));
            return atlas[size + (int)(size * uv.X) + (int)(size * uv.Y) * size * 2];
        }
        Assert.True(Sample(center) < Sample(Vector3.Lerp(center, nut[0], .72f)));
        for (int y = 0; y < size; y++)
        {
            Assert.DoesNotContain(atlas.AsSpan(2 * y * size, size + 1).ToArray(), a => a > 0);
            Assert.Equal(0, atlas[(2 * y + 2) * size - 1]);
        }
    }

    [Fact]
    public void ScatterHonorsClearanceClutterAndPerPieceEditing()
    {
        var doc = new VmapDocument();
        DecorInterpreterTests.AddRoomShell(doc, Vector3.Zero, new Vector3(512, 512, 192));
        doc.Entities.Add(DecorInterpreterTests.MakePointEntity(1, "info_player_deathmatch", new Vector3(256, 256, 32)));
        doc.Entities.Add(DecorInterpreterTests.MakePointEntity(2, "weapon_vortex", new Vector3(110, 21, 12)));
        var map = MapInterpreter.Interpret(doc);
        var theme = new DecorThemePack
        {
            Id = "scatter_test",
            Variants = [new DecorVariantSpec { Id = "autumn" }],
            KitRules = [new DecorKitRule
            {
                RuleId = "litter", Kind = DecorKitRuleKind.Prop, TargetClass = DecorTargetClass.FloorMargin,
                ScaleDial = DecorDialKind.Clutter, DensityWeight = 3, ProfileOrModuleId = "autumn_drift",
                Width = 120, Spacing = 240,
            }],
        };
        DecorReviewSettings.Configure(doc, theme);
        doc.Decor.Recipe.Clutter = 1;
        var first = DecorSolver.Solve(doc, map, theme);
        Assert.NotEmpty(first.Pieces);
        Assert.Equal(first.SolutionFingerprint, DecorSolver.Solve(doc, map, theme).SolutionFingerprint);
        var weapon = Assert.Single(map.Entities, e => e.Kind == GameplayEntityKind.Weapon);
        foreach (var piece in first.Pieces)
        {
            Assert.Equal(0, piece.BoundsMin.Z, 3);
            Assert.Equal(Vector3.UnitZ, piece.AnchorNormal);
            var near = Vector3.Clamp(weapon.Origin, piece.BoundsMin, piece.BoundsMax);
            Assert.True(Vector3.Distance(near, weapon.Origin) >= weapon.ClearanceRadius);
            Assert.True(DecorPieceAnchorId.TryParse(piece.PieceId, out var anchor));
            Assert.Equal(piece.AnchorKey, anchor.AnchorKey);
        }
        var pinned = first.Pieces[0];
        doc.Decor.Recipe.Clutter = 0;
        Assert.Empty(DecorSolver.Solve(doc, map, theme).Pieces);
        doc.Decor.Recipe.PieceOverrides.Add(new DecorPieceOverride
        {
            PieceId = pinned.PieceId, Pinned = true, SwapModuleOrPropId = "workshop_spill",
        });
        var swap = Assert.Single(DecorSolver.Solve(doc, map, theme).Pieces);
        Assert.True(swap.IsPinned && swap.IsUserSwapped);
        Assert.Equal("workshop_spill", swap.ProfileOrModuleId);
        Assert.Equal(pinned.AnchorPos, swap.AnchorPos);

        // Where a person puts it is where it stays, even without a floor beneath it.
        doc.Decor.Recipe.PieceOverrides[0].NudgeOffset = Vector3.UnitZ * 17;
        var raised = Assert.Single(DecorSolver.Solve(doc, map, theme).Pieces);
        Assert.Equal(swap.AnchorPos + Vector3.UnitZ * 17, raised.AnchorPos);
    }
}

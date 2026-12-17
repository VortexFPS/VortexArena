using System.Numerics;
using VortexArena.Decor;
using Xunit;

namespace VortexArena.Tests.Decor;

public class DecorElevationTests
{
    [Fact]
    public void LargestLandingsControlTheApronAcrossAllWallFragments()
    {
        static InterpretedSurfaceRun Slab(float z, float area) => new()
        {
            BoundsMin = new(0,0,z), BoundsMax = new(512,512,z), Class = SurfaceClass.Floor, Area = area
        };
        InterpretedSurfaceRun[] floors = [
            Slab(48, 250000), Slab(288, 92000), Slab(288, 29000), Slab(296, 18000),
            Slab(416, 113000), Slab(512, 5000), Slab(180, 16000)
        ];
        Assert.Equal(new Vector3(48,288,416), DecorElevation.Levels(48, floors));
        Assert.Equal(new Vector3(48,288,416), DecorElevation.Levels(48, floors.Reverse().ToArray()));
        Assert.Equal(new Vector3(48), DecorElevation.Levels(48, [Slab(288, 2048)]));
    }

    [Fact]
    public void PaintCoursesContinueAcrossRoomPartitionsAndIgnoreLittleLedges()
    {
        static DecorSkinBatch Slab(int room, float z, float span, float tilt = 0)
        {
            var mesh = new DecorSurfaceSkinMesh { RoomId = room };
            z += DecorSurfaceSkinBuilder.DefaultNormalOffset;
            mesh.VerticesQuake.AddRange([new(0,0,z), new(span,0,z), new(0,span,z+tilt)]);
            mesh.Indices.AddRange([0, 1, 2]);
            return new([new() { RoomId = room, SurfaceRole = SurfaceRole.Floor }], mesh, null, null, 0);
        }

        DecorSkinBatch[] floors = [
            Slab(1, 0, 720), Slab(2, 176, 260), Slab(3, 176, 260), Slab(4, 178, 320),
            Slab(1, 360, 240), Slab(3, 520, 112), Slab(4, 684, 800, 29)
        ];
        var levels = DecorElevation.PaintLevels(floors);
        Assert.Equal(new Vector3(0,176,360), levels);
        Assert.Equal(levels, DecorElevation.PaintLevels(floors.Reverse().ToArray()));
        Assert.Equal(new Vector3(176), DecorElevation.PaintLevels([floors[1]]));
        Assert.Null(DecorElevation.PaintLevels(floors[5..]));
    }

    [Theory]
    [InlineData("textures/exx/trim-vert01", DecorSupport.Post)]
    [InlineData("textures/exx/wall-pipe", DecorSupport.Pipe)]
    [InlineData("textures/exx/trim-baseboard02", DecorSupport.Sill)]
    [InlineData("textures/pipes/metal", DecorSupport.Field)]
    [InlineData("textures/exx/trim-01", DecorSupport.Field)]
    public void StructuralColourRespectsFittingsButKeepsDeckInfillsContinuous(string texture, DecorSupport expected)
    {
        DecorSolvedSurface Sample(SurfaceRole role) => new()
        {
            Finish = new DecorFinish("conduit","",Vector3.One,100,1,DecorMaterialSet.Alloy),
            OriginalMaterial = texture, SurfaceRole = role
        };
        Assert.Equal(expected, DecorElevation.Support(Sample(SurfaceRole.WallUpper)));
        Assert.Equal(DecorSupport.Field, DecorElevation.Support(Sample(SurfaceRole.Floor)));
        Assert.Equal(DecorSupport.Field, DecorElevation.Support(Sample(SurfaceRole.Ramp)));
    }

    [Fact]
    public void ContactLightSamplesOnlyTheActualTriangleAndKeepsConstantRadiance()
    {
        var skin = new DecorSurfaceSkinMesh();
        skin.VerticesQuake.AddRange([Vector3.Zero, Vector3.UnitX*280, Vector3.UnitY*280]);
        for (int i = 0; i < 3; i++)
        {
            skin.Uv2.Add(Vector2.One * 0.5f);
            skin.NormalsQuake.Add(Vector3.UnitZ);
            skin.Indices.Add(i);
        }
        byte[] light = [161,75,7,231];
        var batch = new DecorSkinBatch([], skin, new byte[4], light, 1);
        Assert.Null(DecorContactVolume.Build([]));
        var volume = Assert.IsType<DecorContactVolume>(DecorContactVolume.Build([batch]));
        byte[] Read(int x, int y)
        {
            int offset = ((2 * volume.Height + y + 2) * volume.Width + x + 2) * 4;
            return volume.Lighting[offset..(offset+4)];
        }
        Assert.Equal(light, Read(3,4));
        Assert.Equal(new byte[] {0,0,0,191}, Read(18,18));
        skin.VerticesQuake[1] *= 600;
        var big = Assert.IsType<DecorContactVolume>(DecorContactVolume.Build([batch]));
        Assert.True(big.Spacing > volume.Spacing);
        Assert.InRange(big.Lighting.Length, 4, 4 * DecorContactVolume.MaxCells);
    }
}

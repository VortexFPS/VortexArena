using System.Numerics;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

public sealed class MapLightingTests
{
    [Theory]
    [InlineData("enhanced -1")]
    [InlineData("enhanced 24 33")]
    [InlineData("enhanced 24 0 25")]
    [InlineData("enhanced 24 8 2 9")]
    [InlineData("q3map2 8 99")]
    [InlineData("unknown")]
    public void SettingsRejectInvalidBudgets(string value)
        => Assert.False(MapLighting.TryParse(value, out _));

    [Fact]
    public void ExternalPairsUseRawPageNumbersAndBilinearTexelCenters()
    {
        var bsp = new BspData
        {
            Faces = [new(0, 0, BspFaceType.Flat, 0, 3, 0, 3, 2, 0, 0)],
            Vertices = [new(default, default, default, Vector3.UnitZ, default),
                new(Vector3.UnitX, default, Vector2.UnitX, Vector3.UnitZ, default),
                new(Vector3.UnitY, default, Vector2.UnitY, Vector3.UnitZ, default)],
            Triangles = [0, 1, 2],
        };
        // Two pairs, 2x2 RGB8. Only the second pair contains light.
        byte[] pages = new byte[48];
        pages[24] = 255;
        pages[38] = 255;
        var compiled = new CompiledLight(bsp, pages);
        Assert.True(compiled.Sample(new(.25f, .25f, 0), Vector3.UnitZ, out var rgb, out var deluxe));
        Assert.Equal(Vector3.UnitX, rgb);
        Assert.Equal(new Vector3(-1, -1, 1), deluxe);
        Assert.True(compiled.Sample(new(.5f, .25f, 0), Vector3.UnitZ, out rgb, out _));
        Assert.Equal(MapEmitter.Linear(.5f), rgb.X);
        Assert.False(compiled.Sample(new(.25f, .25f, 1), Vector3.UnitZ, out _, out _));
        Assert.Throws<InvalidDataException>(() => new CompiledLight(bsp, pages[..47]));
    }

    [Fact]
    public void ZeroBudgetDoesNotTraceSecondaryRays()
    {
        Assert.True(MapLighting.TryParse("enhanced 24 0 0", out var settings));
        Assert.Equal(0, settings.Shadows);
        Assert.Equal(Vector3.Zero, DiffuseGather.Sample(new LightTrace([]), default, Vector3.UnitZ,
            settings.Rays, (_, _, _) => throw new Exception(), out var visibility));
        Assert.Equal(1, visibility);
    }

    [Fact]
    public void FirstHitBlocksIndirectTransferAndMeasuresContact()
    {
        static LightTrace.Triangle Surface(float z, int payload)
            => new(new(-5000, -5000, z), new(5000, -5000, z), new(0, 5000, z), payload);
        var far = new LightTrace([Surface(200, 1)]);
        var near = new LightTrace(Enumerable.Range(0, 32).Select(i => Surface(200 - i * 6, i == 31 ? 2 : 1)));
        static Vector3 Incident(Vector3 p, Vector3 normal, int id)
        {
            Assert.Equal(-Vector3.UnitZ, normal);
            return id == 1 ? Vector3.UnitX : Vector3.Zero;
        }
        Assert.True(DiffuseGather.Sample(far, default, Vector3.UnitZ, 16, Incident, out float open).X > .8f);
        Assert.Equal(Vector3.Zero, DiffuseGather.Sample(near, default, Vector3.UnitZ, 16, Incident, out float contact));
        Assert.InRange(contact, .2f, .65f);
        Assert.Equal(1, open);
        Assert.False(near.Blocked(default, Vector3.UnitZ, 13));
        Assert.True(near.Blocked(default, Vector3.UnitZ, 15));
        Assert.False(near.Blocked(default, Vector3.UnitX, 100));
    }

    [Fact]
    public void XonoticPointScaleNormalizesLinearColorAndClampsDistance()
    {
        var doc = new VmapDocument();
        doc.Entities.Add(new() { ClassName = "light", Fields =
            { ["origin"] = "0 0 96", ["light"] = "120", ["_color"] = "0.25 0.5 0.8" } });
        var light = Assert.Single(MapEmitter.Read(doc));
        Assert.Equal(900000, light.Photons);
        Assert.Equal(1, light.Color.Z);
        Assert.InRange(light.Color.X, .084f, .085f);
        var trace = new LightTrace([]);
        Vector3 dir = default;
        Assert.Equal(900000f / (95 * 95) / 255, light.Sample(Vector3.UnitZ, Vector3.UnitZ, trace, ref dir).Z, 5);
        Assert.Equal(900000f / (16 * 16) / 255, light.Sample(new(0, 0, 95), Vector3.UnitZ, trace, ref dir).Z, 5);
        Assert.Equal(Vector3.Zero, light.Sample(default, -Vector3.UnitZ, trace, ref dir));
    }
}

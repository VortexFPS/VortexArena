// Builds the material that draws a sky, from a finished picture or from a map's original six-sided sky.
using System;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Game.Loaders;
using VortexArena.Game.Client;
using Vec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Atmosphere;

/// <summary>A sky that is ready for the scene, and what the weather has to know about it.</summary>
/// <param name="Mirror">What puddles reflect.</param>
/// <param name="Level">Brightness from 0 (black night) to 1 (day). Clouds and fog are never brighter than their sky.</param>
/// <param name="Zenith">Linear colour overhead.</param>
/// <param name="Horizon">Linear colour near the horizon.</param>
internal sealed record SkyLook(Sky Sky, Texture Mirror, float Level, Vector3 Zenith, Vector3 Horizon) : IDisposable
{
    private SkyCube? _scene, _clouds;
    private bool _ownsMirror;

    private const float FlowSeconds = 60f;
    private static readonly StringName[] FaceNames = ["face_px", "face_nx", "face_py", "face_ny", "face_pz", "face_nz"];

    private const string Baked = "#define SKY_BAKED 1\n#define SKY_CUBE 0\n#define SKY_SIX 0";
    private const string OldCube = "#define SKY_BAKED 0\n#define SKY_CUBE 1\n#define SKY_SIX 0";
    private const string OldSix = "#define SKY_BAKED 0\n#define SKY_CUBE 0\n#define SKY_SIX 1";

    /// <summary>For a picture that is on the graphics card. The look owns it from here on.</summary>
    public static SkyLook From(SkyPicture picture)
    {
        SkyCube scene = picture.Scene.Step()!;
        SkyCube? clouds = picture.Clouds?.Step();
        AtmoValues v = picture.Values;
        SkyLight light = picture.Light;
        var m = new ShaderMaterial { Shader = AtmoShaders.Get("sky_live", Baked) };
        m.SetShaderParameter("scene", scene.Texture);
        if (clouds is not null)
        {
            m.SetShaderParameter("clouds", clouds.Texture);
            m.SetShaderParameter("has_clouds", 1f);
            m.SetShaderParameter("flow", Flow(v, light));
        }
        m.SetShaderParameter("noise", AtmoShaders.Noise);
        bool moon = v.GetChoice("sun_kind") == 1;
        m.SetShaderParameter("sun_dir", Aim(v.Get("sun_az"), v.Get("sun_el"), v.Get("sun_size")));
        m.SetShaderParameter("sun2_dir", Aim(v.Get("sun2_az"), v.Get("sun2_el"), v.Get("sun2_size")));
        m.SetShaderParameter("sun_color", moon ? Vector3.Zero : Glow(light.Sun));
        m.SetShaderParameter("sun2_color", v.Get("sun2_power") > 0f ? Glow(light.Sun2) : Vector3.Zero);
        m.SetShaderParameter("stars", new Vector2(v.Get("stars"), v.GetChoice("land") is 0 or 3 ? 1f : 0f));
        Vector3 up = G(light.Zenith), side = (G(light.HorizonSunward) + G(light.HorizonAway)) * 0.5f;
        return new SkyLook(Wrap(m), scene.Texture, LevelOf(up * 0.5f + side * 0.5f), up, side) { _scene = scene, _clouds = clouds };
    }

    /// <summary>Gives the pictures back. Only when nothing has shown this sky for a few frames.</summary>
    public void Dispose()
    {
        if (GodotObject.IsInstanceValid(Sky))
        {
            Material? mat = Sky.SkyMaterial;
            Sky.SkyMaterial = null;
            Sky.Dispose();
            if (mat is ShaderMaterial sm && GodotObject.IsInstanceValid(sm))
            {
                sm.SetShaderParameter("scene", default);
                sm.SetShaderParameter("clouds", default);
                sm.SetShaderParameter("sky_cube", default);
                for (int i = 0; i < FaceNames.Length; i++)
                    sm.SetShaderParameter(FaceNames[i], default);
                sm.Dispose();
            }
        }
        _scene?.Dispose();
        _clouds?.Dispose();
        _scene = null;
        _clouds = null;
        if (_ownsMirror)
        {
            _ownsMirror = false;
            if (GodotObject.IsInstanceValid(Mirror))
                Mirror.Dispose();
        }
    }

    /// <summary>What <see cref="From(OldSky)"/> needs of a map's own sky: its picture, and a small copy to reflect.</summary>
    internal sealed record OldSky(Cubemap? Cube, Texture2D[] Faces, Image[] Small);

    /// <summary>Reads the picture of a map's own sky back from the graphics card, on another thread: that takes
    /// longer than a frame. The result is null for a kind of sky that cannot show weather.</summary>
    public static Task<OldSky?> Read(Sky original)
    {
        if (original.SkyMaterial is not ShaderMaterial old)
            return Task.FromResult<OldSky?>(null);
        var cube = old.GetShaderParameter("sky_cube").AsGodotObject() as Cubemap;
        var sides = new Texture2D[6];
        for (int i = 0; cube is null && i < 6; i++)
        {
            if (old.GetShaderParameter(FaceNames[i]).AsGodotObject() is not Texture2D side)
                return Task.FromResult<OldSky?>(null);
            sides[i] = side;
        }
        return Task.Run<OldSky?>(() =>
        {
            var small = new Image[6];
            for (int i = 0; i < 6; i++)
            {
                if (i > 0)
                    Thread.Sleep(12);   // the drawing thread waits for each of these
                Image f = small[i] = cube?.GetLayerData(i) ?? sides[i].GetImage();
                if (f.IsCompressed())
                    f.Decompress();
                f.ClearMipmaps();
                f.Convert(Image.Format.Rgba8);
                f.Resize(32, 32, Image.Interpolation.Trilinear);
            }
            return new OldSky(cube, sides, Turn(small));
        });
    }

    /// <summary>The same picture as a map's own sky, in a material that can also show the weather.</summary>
    public static SkyLook From(OldSky old)
    {
        var m = new ShaderMaterial { Shader = AtmoShaders.Get("sky_live", old.Cube is null ? OldSix : OldCube) };
        if (old.Cube is not null)
            m.SetShaderParameter("sky_cube", old.Cube);
        for (int i = 0; old.Cube is null && i < 6; i++)
            m.SetShaderParameter(FaceNames[i], old.Faces[i]);
        m.SetShaderParameter("noise", AtmoShaders.Noise);
        Vector3 up = Mean(old.Small[2], 0, 32), side = Vector3.Zero;
        foreach (int i in (int[])[0, 1, 4, 5])
            side += Mean(old.Small[i], 6, 15) * 0.25f;
        var mirror = new Cubemap();
        mirror.CreateFromImagesKept(new Godot.Collections.Array<Image>(old.Small));
        return new SkyLook(Wrap(m), mirror, LevelOf(up * 0.5f + side * 0.5f), up, side) { _ownsMirror = true };
    }

    /// <summary>True for a sky that this class made, also one from before the last change.</summary>
    public static bool IsOurs(Sky? sky) => sky is not null && sky.ResourceName == Mark;

    private const string Mark = "atmosphere";

    private static Sky Wrap(ShaderMaterial m) => new()
    {
        ResourceName = Mark,
        SkyMaterial = m,
        // Quality renders the light of the sky once. The other modes would do it again in every frame.
        ProcessMode = Sky.ProcessModeEnum.Quality,
        RadianceSize = DisplayFramebuffer.Active ? Sky.RadianceSizeEnum.Size32 : Sky.RadianceSizeEnum.Size256,
    };

    // Clouds near the map cross the sky faster than high ones. A deck that hides behind mountains must stay put,
    // because the picture of it is cut out along their outline.
    private static Vector3 Flow(AtmoValues v, SkyLight light)
    {
        float above = light.CloudLow - light.Eye;
        if (v.Get("cloud_cover") <= 0f)
            above = 8000f;
        if (MathF.Abs(above) < 250f || v.GetChoice("land") == 1 && light.CloudLow < v.Get("relief") * 0.8f)
            return Vector3.Zero;
        float az = Mathf.DegToRad(v.Get("wind_az")), step = MathF.Min(v.Get("wind") * FlowSeconds / MathF.Abs(above), 0.45f);
        return new Vector3(MathF.Cos(az) * step, -MathF.Sin(az) * step, FlowSeconds);
    }

    public static Vector3 Direction(float az, float el)
    {
        float a = Mathf.DegToRad(az), e = Mathf.DegToRad(el);
        return new Vector3(MathF.Cos(e) * MathF.Cos(a), MathF.Sin(e), -MathF.Cos(e) * MathF.Sin(a));
    }

    private static Vector4 Aim(float az, float el, float size)
    {
        Vector3 d = Direction(az, el);
        return new Vector4(d.X, d.Y, d.Z, Mathf.DegToRad(size * 0.5f));
    }

    private static Vector3 Glow(Vec3 e)
    {
        float most = MathF.Max(e.X, MathF.Max(e.Y, e.Z));
        return most < 1e-3f ? Vector3.Zero : G(e / most * MathF.Min(most * 2f, 1f));
    }

    private static Vector3 G(Vec3 v) => new(v.X, v.Y, v.Z);

    private static float LevelOf(Vector3 c) => Mathf.Clamp((c.X * 0.2126f + c.Y * 0.7152f + c.Z * 0.0722f) / 0.3f, 0.05f, 1f);

    private static Vector3 Mean(Image image, int fromRow, int toRow)
    {
        Vector3 sum = Vector3.Zero;
        for (int y = fromRow; y < toRow; y++)
            for (int x = 0; x < 32; x++)
            {
                Color c = image.GetPixel(x, y).SrgbToLinear();
                sum += new Vector3(c.R, c.G, c.B);
            }
        return sum / (32 * (toRow - fromRow));
    }

    // The old faces are stored in the map's axes. This is original() of sky_live.glsl.inc for 32x32 pictures.
    private static Image[] Turn(Image[] old)
    {
        var turned = new Image[6];
        for (int f = 0; f < 6; f++)
        {
            Image image = Image.CreateEmpty(32, 32, false, Image.Format.Rgba8);
            (Vector3 right, Vector3 down, Vector3 fwd) = SkyBaker.Faces[f];
            for (int y = 0; y < 32; y++)
                for (int x = 0; x < 32; x++)
                {
                    Vector3 d = fwd + right * ((x + 0.5f) / 16f - 1f) + down * ((y + 0.5f) / 16f - 1f);
                    var q = new Vector3(d.X, -d.Z, d.Y);
                    float ax = MathF.Abs(q.X), ay = MathF.Abs(q.Y), az = MathF.Abs(q.Z);
                    Vector3 n = q / MathF.Max(ax, MathF.Max(ay, az));
                    (int face, float u, float v) = ax >= ay && ax >= az ? n.X > 0 ? (0, -n.Z, -n.Y) : (1, n.Z, -n.Y)
                        : ay >= az ? n.Y > 0 ? (2, n.X, n.Z) : (3, n.X, -n.Z)
                        : n.Z > 0 ? (4, n.X, -n.Y) : (5, -n.X, -n.Y);
                    image.SetPixel(x, y, old[face].GetPixel(
                        Math.Clamp((int)((u * 0.5f + 0.5f) * 32f), 0, 31), Math.Clamp((int)((v * 0.5f + 0.5f) * 32f), 0, 31)));
                }
            turned[f] = image;
        }
        return turned;
    }
}

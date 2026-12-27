// The drawn parts of the weather. Each is one draw call whose shader does all the work.
using System;
using System.Runtime.InteropServices;
using Godot;
using VortexArena.Engine.Collision;
using VortexArena.Common.Atmosphere;

namespace VortexArena.Game.Atmosphere;

/// <summary>The shelter map on the graphics card.</summary>
internal readonly record struct ShelterTextures(ImageTexture? Top, ImageTexture? Low, ImageTexture? Gap, ImageTexture? Ground, Vector4 Rect)
{
    public static ShelterTextures From(SkyExposure map)
    {
        // Half floats, because every graphics card can blend those; convert directly to IEEE-754 binary16
        // instead of allocating a full Rf Image and running Godot's slow CPU Convert(Rf -> Rh).
        float[] srcGround = map.Ground;
        byte[] groundHalf = new byte[srcGround.Length * 2];
        Span<Half> dstHalf = MemoryMarshal.Cast<byte, Half>(groundHalf.AsSpan());
        for (int i = 0; i < srcGround.Length; i++)
            dstHalf[i] = (Half)srcGround[i];

        // The highest point of each block goes in the mipmaps, for the long steps towards the wind.
        byte[] topChain = GC.AllocateUninitializedArray<byte>((map.Top.Length + map.Peaks.Length) * sizeof(float));
        Span<float> chain = MemoryMarshal.Cast<byte, float>(topChain.AsSpan());
        map.Top.CopyTo(chain);
        map.Peaks.CopyTo(chain[map.Top.Length..]);
        using Image top = Image.CreateFromData(map.Width, map.Height, map.Peaks.Length > 0, Image.Format.Rf, topChain);
        using Image gap = Image.CreateFromData(map.Width, map.Height, false, Image.Format.Rgh, MemoryMarshal.AsBytes(map.Gap.AsSpan()).ToArray());
        using Image low = Image.CreateFromData(map.Width, map.Height, false, Image.Format.R8, map.Low);
        using Image ground = Image.CreateFromData(map.GroundWidth, map.GroundHeight, false, Image.Format.Rh, groundHalf);
        return new ShelterTextures(ImageTexture.CreateFromImage(top), ImageTexture.CreateFromImage(low), ImageTexture.CreateFromImage(gap),
            ImageTexture.CreateFromImage(ground),
            new Vector4(map.Origin.X, map.Origin.Y, map.Cell, 1f));
    }

    public void Dispose()
    {
        if (Top is not null && GodotObject.IsInstanceValid(Top)) Top.Dispose();
        if (Low is not null && GodotObject.IsInstanceValid(Low)) Low.Dispose();
        if (Gap is not null && GodotObject.IsInstanceValid(Gap)) Gap.Dispose();
        if (Ground is not null && GodotObject.IsInstanceValid(Ground)) Ground.Dispose();
    }
}

/// <summary>A material that only sends the values that changed.</summary>
internal sealed class AtmoMaterial
{
    private static readonly StringName TopName = "top_map", LowName = "low_map", GapName = "gap_map", GroundName = "ground_map", RectName = "map_rect", NoiseName = "noise";

    private readonly StringName[] _names;
    private readonly Vector4[] _known;
    private readonly bool[] _wide;
    private ShelterTextures _shelter;
    private bool _all = true;

    public ShaderMaterial Material { get; } = new();

    /// <param name="names">Uniforms of type vec4, or vec3 when the name starts with "3:".</param>
    public AtmoMaterial(int priority, params string[] names)
    {
        Material.RenderPriority = priority;
        _names = new StringName[names.Length];
        _known = new Vector4[names.Length];
        _wide = new bool[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            _wide[i] = !names[i].StartsWith("3:", StringComparison.Ordinal);
            _names[i] = _wide[i] ? names[i] : names[i][2..];
        }
    }

    public void Use(Shader shader)
    {
        if (ReferenceEquals(Material.Shader, shader))
            return;
        Material.Shader = shader;
        Material.SetShaderParameter(NoiseName, AtmoShaders.Noise);
        SetShelter(_shelter);
        _all = true;
    }

    public void SetShelter(ShelterTextures s)
    {
        _shelter = s;
        if (Material.Shader is null)
            return;
        Material.SetShaderParameter(TopName, s.Top!);
        Material.SetShaderParameter(LowName, s.Low!);
        Material.SetShaderParameter(GapName, s.Gap!);
        Material.SetShaderParameter(GroundName, s.Ground!);
        Material.SetShaderParameter(RectName, s.Top is null ? new Vector4(0, 0, 8, 0) : s.Rect);
    }

    public void Set(int i, Vector4 value)
    {
        if (!_all && _known[i] == value)
            return;
        _known[i] = value;
        Material.SetShaderParameter(_names[i], _wide[i] ? value : new Vector3(value.X, value.Y, value.Z));
    }

    public void Set(int i, Vector3 v) => Set(i, new Vector4(v.X, v.Y, v.Z, 0f));

    /// <summary>All values were sent once.</summary>
    public void Sent() => _all = false;

    public void Dispose()
    {
        _shelter = default;
        if (!GodotObject.IsInstanceValid(Material))
            return;
        if (Material.Shader is not null)
        {
            Material.SetShaderParameter(TopName, default);
            Material.SetShaderParameter(LowName, default);
            Material.SetShaderParameter(GapName, default);
            Material.SetShaderParameter(GroundName, default);
        }
        Material.Dispose();
    }

    public static GeometryInstance3D Prepare(GeometryInstance3D node, string name, Material material)
    {
        node.Name = name;
        node.MaterialOverride = material;
        node.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
        node.GIMode = GeometryInstance3D.GIModeEnum.Disabled;
        node.CustomAabb = new Aabb(Vector3.One * -100000f, Vector3.One * 200000f);
        node.Visible = false;
        return node;
    }

    public static MeshInstance3D Screen(string name, Material material)
        => (MeshInstance3D)Prepare(new MeshInstance3D { Mesh = new QuadMesh { Size = new Vector2(2f, 2f) } }, name, material);
}

/// <summary>Wet ground, puddles, and the layer of snow or ash.</summary>
internal sealed class GroundPass
{
    private static readonly StringName MirrorName = "mirror";
    private readonly AtmoMaterial _m = new(-128, "ground", "3:cover_tint", "3:water_tint", "3:glow_tint", "3:sky_light", "3:slant", "3:air", "tide");
    private Texture? _mirror;

    public MeshInstance3D Node { get; }

    public GroundPass() => Node = AtmoMaterial.Screen("Ground", _m.Material);

    public void SetShelter(ShelterTextures s) => _m.SetShelter(s);

    public void Show(in WeatherFrame f, Vector3 light, bool prepare)
    {
        AtmoValues v = f.Values;
        float wet = v.Get(WeatherView.Wet), puddles = v.Get(WeatherView.Puddles), cover = v.Get(WeatherView.Cover);
        bool on = f.On && f.Quality >= 2 && (prepare || wet > 0.004f || puddles > 0.004f || cover > 0.004f);
        if (Node.Visible != on)
            Node.Visible = on;
        if (!on)
            return;
        _m.Use(AtmoShaders.Get("weather_ground", f.Quality >= 3 ? "#define HIGH 1" : "#define HIGH 0"));
        if (f.Look?.Mirror is { } mirror && !ReferenceEquals(mirror, _mirror))
            _m.Material.SetShaderParameter(MirrorName, _mirror = mirror);
        // Rings come from the drops that fall now, not from the preset alone.
        var kind = (PrecipKind)v.GetChoice(WeatherView.Fall);
        float ripples = WeatherMotion.IsDrops(kind) ? v.Get(WeatherView.Ripples) * MathF.Min(v.Get(WeatherView.Amount) * 4f, 1f) : 0f;
        Vector3 water = AtmosphereHost.Linear(v.GetColor(WeatherView.WaterTint));
        _m.Set(0, new Vector4(wet, puddles, ripples, cover));
        _m.Set(1, AtmosphereHost.Linear(v.GetColor(WeatherView.CoverTint)));
        _m.Set(2, water);
        _m.Set(3, water * (v.Get(WeatherView.Glow) * 1.6f));
        _m.Set(4, light);
        _m.Set(5, f.Ground.Slant);
        float pace = MathF.Sqrt(f.Wind.X * f.Wind.X + f.Wind.Z * f.Wind.Z);
        _m.Set(6, pace > 1f ? new Vector3(f.Wind.X / pace, f.Wind.Z / pace, MathF.Min(pace / (16f * WeatherView.UnitsPerMetre), 1.3f)) : new Vector3(1f, 0f, 0f));
        _m.Set(7, f.Ground.TideVector);
        _m.Sent();
    }

    public void Dispose()
    {
        _mirror = null;
        if (GodotObject.IsInstanceValid(_m.Material) && _m.Material.Shader is not null)
            _m.Material.SetShaderParameter(MirrorName, default);
        if (GodotObject.IsInstanceValid(Node))
        {
            Mesh? mesh = Node.Mesh;
            Node.Mesh = null;
            Node.MaterialOverride = null;
            if (mesh is not null && GodotObject.IsInstanceValid(mesh)) mesh.Dispose();
        }
        _m.Dispose();
    }
}

/// <summary>Fog that lies on the floor of the map.</summary>
internal sealed class FogPass
{
    private readonly AtmoMaterial _m = new(-126, "layer");

    public MeshInstance3D Node { get; }

    public FogPass() => Node = AtmoMaterial.Screen("GroundFog", _m.Material);

    public void SetShelter(ShelterTextures s) => _m.SetShelter(s);

    public void Show(in WeatherFrame f, float floor, bool prepare)
    {
        bool on = f.On && (prepare || f.FogLow > 0.004f);
        if (Node.Visible != on)
            Node.Visible = on;
        if (!on)
            return;
        _m.Use(AtmoShaders.Get("weather_fog", f.Quality >= 3 ? "#define MARCH 1" : "#define MARCH 0"));
        float drift = f.Quality >= 2 ? f.Values.Get(WeatherView.FogDrift) : 0f;
        _m.Set(0, new Vector4(f.FogLow, f.Values.Get(WeatherView.FogHeight), floor, drift));
        _m.Sent();
    }

    public void Dispose()
    {
        if (GodotObject.IsInstanceValid(Node))
        {
            Mesh? mesh = Node.Mesh;
            Node.Mesh = null;
            Node.MaterialOverride = null;
            if (mesh is not null && GodotObject.IsInstanceValid(mesh)) mesh.Dispose();
        }
        _m.Dispose();
    }
}

internal enum FallKind { None = -1, Rain, Snow, Hail, Ash, Ember, Dust, Leaf, Petal, Spore }

/// <summary>One box of falling pieces around the viewer.</summary>
internal sealed class FallLayer
{
    private static readonly StringName KindName = "kind", BoxName = "box", HollowName = "hollow", StepsName = "reach_steps";

    /// <param name="Speed">Metres per second downward.</param>
    /// <param name="Share">Pieces compared with rain.</param>
    /// <param name="Near">Side of the near box.</param>
    /// <param name="Lit">How much its brightness follows the daylight.</param>
    private readonly record struct Nature(float Speed, float Share, float Near, float Far, float Opacity, bool Lit);

    private static readonly Nature[] Natures =
    [
        new(WeatherMotion.RainFall, 1f, 1000f, 2500f, 0.44f, true),       // rain
        new(WeatherMotion.SnowFall, 1.5f, 1000f, 2500f, 0.92f, true),      // snow
        new(WeatherMotion.HailFall, 0.35f, 1000f, 2500f, 0.9f, true),     // hail
        new(WeatherMotion.AshFall, 1.5f, 1000f, 2500f, 0.9f, true),     // ash
        new(-1.3f, 0.35f, 1000f, 2500f, 0.95f, false), // ember
        new(0.15f, 0.12f, 1250f, 2500f, 0.8f, true),   // dust
        new(1.4f, 0.10f, 1250f, 2500f, 1f, true),      // leaf
        new(0.8f, 0.18f, 1000f, 2500f, 1f, true),      // petal
        new(0.06f, 0.22f, 1000f, 2500f, 0.8f, false),  // spore
    ];

    private readonly AtmoMaterial _m = new(1, "3:drop", "3:speed", "tint", "other");
    private readonly MultiMesh _mesh;
    private readonly int _salt;
    private FallKind _kind = FallKind.None;
    private double _fallen;
    private int _steps;

    public MultiMeshInstance3D Node { get; }

    public FallLayer(string name)
    {
        _salt = name.Length * 37 + name[0];
        _mesh = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, Mesh = new QuadMesh { Size = new Vector2(2f, 2f) } };
        Node = (MultiMeshInstance3D)AtmoMaterial.Prepare(new MultiMeshInstance3D { Multimesh = _mesh }, name, _m.Material);
    }

    public void SetShelter(ShelterTextures s) => _m.SetShelter(s);

    public void Show(in WeatherFrame f, FallKind kind, bool far, float amount, int most, Vector3 light, bool prepare = false)
    {
        bool on = f.On && kind != FallKind.None && (prepare || amount > 0.002f);
        if (Node.Visible != on)
            Node.Visible = on;
        if (!on)
            return;
        Nature n = Natures[(int)kind];
        AtmoValues v = f.Values;
        float box = far ? n.Far : n.Near, down = n.Speed * v.Get(WeatherView.Speed) * WeatherView.UnitsPerMetre;
        most = (int)(most * n.Share);
        if (_mesh.InstanceCount < most)
            _mesh.InstanceCount = most;
        _mesh.VisibleInstanceCount = Math.Clamp((int)(most * amount), 1, most);
        _m.Use(AtmoShaders.Get("weather_fall", ""));
        if (_kind != kind)
        {
            _kind = kind;
            _m.Material.SetShaderParameter(KindName, (int)kind);
            _m.Material.SetShaderParameter(BoxName, box);
            _m.Material.SetShaderParameter(HollowName, far ? 0.16f : 0f);
        }
        if (_steps != f.ReachSteps)
            _m.Material.SetShaderParameter(StepsName, _steps = f.ReachSteps);
        _fallen += down * f.Delta;
        _fallen -= Math.Floor(_fallen / (box * 8.0)) * box * 8.0;

        Vector3 tint = AtmosphereHost.Linear(v.GetColor(WeatherView.Tint));
        // A drop is a small lens that shows the sky; a flake is lit like the ground.
        Vector3 color = tint * (n.Lit ? kind == FallKind.Rain ? light * 0.85f + Vector3.One * 0.02f : light : Vector3.One);
        float opacity = n.Opacity * (kind == FallKind.Rain && v.GetChoice(WeatherView.Fall) == (int)PrecipKind.AcidRain ? 1.5f : 1f);
        _m.Set(0, new Vector3((float)_fallen, v.Get(WeatherView.Size), _salt));
        _m.Set(1, new Vector3(f.Wind.X, -down, f.Wind.Z));
        _m.Set(2, new Vector4(color.X, color.Y, color.Z, MathF.Min(opacity, 1f)));
        // Leaves differ from one another: the second colour is a yellow version of the first.
        Vector3 second = new(color.X * 0.95f, color.X * 0.55f, color.Z * 0.6f);
        _m.Set(3, new Vector4(second.X, second.Y, second.Z, v.Get(WeatherView.Mix)));
        _m.Sent();
    }

    public void Dispose()
    {
        if (GodotObject.IsInstanceValid(Node))
        {
            Node.Multimesh = null;
            Node.MaterialOverride = null;
        }
        if (GodotObject.IsInstanceValid(_mesh))
        {
            Mesh? q = _mesh.Mesh;
            _mesh.Mesh = null;
            _mesh.Dispose();
            if (q is not null && GodotObject.IsInstanceValid(q)) q.Dispose();
        }
        _m.Dispose();
    }
}

/// <summary>Splashes where drops land.</summary>
internal sealed class SplashLayer
{
    private readonly AtmoMaterial _m = new(1, "tint", "3:shape", "3:slant");
    private readonly MultiMesh _mesh;

    public MultiMeshInstance3D Node { get; }

    public SplashLayer()
    {
        _mesh = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, Mesh = new QuadMesh { Size = new Vector2(2f, 2f) } };
        Node = (MultiMeshInstance3D)AtmoMaterial.Prepare(new MultiMeshInstance3D { Multimesh = _mesh }, "Splashes", _m.Material);
    }

    public void SetShelter(ShelterTextures s) => _m.SetShelter(s);

    public void Show(in WeatherFrame f, float amount, int most, Vector3 light, bool prepare)
    {
        bool on = f.On && (prepare || amount > 0.01f) && most > 0;
        if (Node.Visible != on)
            Node.Visible = on;
        if (!on)
            return;
        if (_mesh.InstanceCount < most)
            _mesh.InstanceCount = most;
        _mesh.VisibleInstanceCount = Math.Clamp((int)(most * amount), 1, most);
        _m.Use(AtmoShaders.Get("weather_splash", ""));
        Vector3 c = AtmosphereHost.Linear(f.Values.GetColor(WeatherView.Tint)) * light;
        _m.Set(0, new Vector4(c.X, c.Y, c.Z, 0.55f));
        _m.Set(1, new Vector3(900f, MathF.Min(f.Values.Get(WeatherView.Size), 1.8f), f.ReachSteps));
        _m.Set(2, f.Ground.Slant);
        _m.Sent();
    }

    public void Dispose()
    {
        if (GodotObject.IsInstanceValid(Node))
        {
            Node.Multimesh = null;
            Node.MaterialOverride = null;
        }
        if (GodotObject.IsInstanceValid(_mesh))
        {
            Mesh? q = _mesh.Mesh;
            _mesh.Mesh = null;
            _mesh.Dispose();
            if (q is not null && GodotObject.IsInstanceValid(q)) q.Dispose();
        }
        _m.Dispose();
    }
}

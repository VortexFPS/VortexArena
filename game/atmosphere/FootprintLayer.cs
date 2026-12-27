// Footprints of all players in snow, ash, puddles and on wet ground.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Client;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Atmosphere;

/// <summary>
/// Turns footfalls into prints and draws them with one call. The prints are a small texture that is sent only on frames
/// with a new step; how far each has faded follows from a few clocks (<see cref="FootprintRing"/>).
/// </summary>
internal sealed partial class FootprintLayer : Node3D
{
    private const int Capacity = 1024, Rows = 3, Texel = 4 * sizeof(float);
    private const float Above = 18f, Below = 22f;   // how far a step may be off the floor

    private static readonly StringName PrintsName = "prints";

    private readonly AtmoMaterial _m = new(-127, "clocks", "state", "3:cover_tint", "3:sky_light", "tide");
    private readonly FootprintRing _ring = new(Capacity);
    private readonly Dictionary<int, WetSoles> _soles = [];
    private readonly List<(int Walker, Footfall Step)> _steps = [];
    private readonly byte[] _data = new byte[Capacity * Rows * Texel];
    private MultiMesh? _mesh;
    private MultiMeshInstance3D? _node;
    private Image? _image;
    private ImageTexture? _texture;
    private ShelterTextures _shelter;
    private AtmosphereHost? _host;
    private WeatherFrame _frame;
    private Vector3 _light;
    private bool _pending, _prepare;
    private int _sent = -1;

    /// <summary>True while steps can leave prints.</summary>
    public bool Active { get; private set; }

    public override void _Ready()
    {
        ProcessPriority = 91;   // after the weather of the same frame
        _mesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            Mesh = new BoxMesh { Size = Vector3.One * 2f },
            InstanceCount = Capacity,
            VisibleInstanceCount = 1,
        };
        _node = (MultiMeshInstance3D)AtmoMaterial.Prepare(new MultiMeshInstance3D { Multimesh = _mesh }, "Prints", _m.Material);
        AddChild(_node);
    }

    public void Add(int walker, in Footfall step)
    {
        if (Active && _steps.Count < 256)
            _steps.Add((walker, step));
    }

    /// <summary>The weather of this frame. The work is done in this node's own turn.</summary>
    public void Next(AtmosphereHost host, in WeatherFrame f, Vector3 light, bool prepare)
    {
        (_host, _frame, _light, _prepare, _pending) = (host, f, light, prepare, true);
        Active = f.On && f.Quality >= 2 && host.Floor is not null && Leaves(f.Values);
    }

    private static bool Leaves(AtmoValues v)
        => v.Get(WeatherView.Cover) > 0.05f || v.Get(WeatherView.Puddles) > 0.05f || v.Get(WeatherView.Wet) > 0.15f;

    public override void _Process(double delta)
    {
        if (!_pending || _node is null || _mesh is null)
            return;
        _pending = false;
        using var scope = FrameProfiler.Scope("footprints");
        if (_frame.On && _frame.Quality >= 2)
        {
            _ring.Tick(_frame.Delta, _frame.Values);
            foreach ((int walker, Footfall step) in _steps)
                Put(walker, step);
        }
        else if (_ring.Count > 0)
        {
            _ring.Clear();
            _soles.Clear();
        }
        _steps.Clear();

        bool on = _frame.Quality >= 2 && (_prepare || _ring.Any);
        if (_node.Visible != on)
            _node.Visible = on;
        if (!on)
            return;
        Send();
        _mesh.VisibleInstanceCount = Math.Max(1, _ring.Count);
        AtmoValues v = _frame.Values;
        ReadOnlySpan<float> c = _ring.Clocks;
        _m.Set(0, new Vector4(c[0], c[1], c[2], c[3]));
        _m.Set(1, new Vector4(c[4], v.Get(WeatherView.Cover), v.Get(WeatherView.Puddles), 0f));
        _m.Set(2, AtmosphereHost.Linear(v.GetColor(WeatherView.CoverTint)));
        _m.Set(3, _light);
        _m.Set(4, _frame.Ground.TideVector);
        _m.Sent();
    }

    private void Put(int walker, in Footfall step)
    {
        if (_host?.Floor is not { } floor || !floor(step.Position + new NVec3(0f, 0f, Above), step.Position - new NVec3(0f, 0f, Below), out NVec3 at, out NVec3 normal)
            || normal.Z < 0.6f)
            return;
        if (!_soles.TryGetValue(walker, out WetSoles? soles))
            _soles[walker] = soles = new WetSoles();
        SkyExposure? map = _host.Exposure;
        if (map is not null && map.IsLiquid(at.X, at.Y) && at.Z < map.TopAt(at.X, at.Y) + 2f)
        {
            soles.Soak(_frame.Seconds);
            return;
        }
        GroundSample ground = WeatherGround.At(map, at, normal, _frame.Values, _frame.Ground.Tide, _frame.Ground.Rain);
        soles.Step(_ring, ground, at, normal, step.Yaw, step.Left, step.Strength, _frame.Seconds);
    }

    private void Send()
    {
        _m.Use(AtmoShaders.Get("weather_prints", ""));
        if (_host is not null && _host.Shelter != _shelter)
            _m.SetShelter(_shelter = _host.Shelter);
        if (_sent == _ring.Version && _texture is not null)
            return;
        _sent = _ring.Version;
        Span<Vector4> texels = MemoryMarshal.Cast<byte, Vector4>(_data.AsSpan());
        ReadOnlySpan<Footprint> prints = _ring.Prints;
        for (int i = 0; i < prints.Length; i++)
        {
            ref readonly Footprint p = ref prints[i];
            texels[i] = new Vector4(p.Position.X, p.Position.Z, -p.Position.Y, p.Yaw);
            texels[Capacity + i] = new Vector4((int)p.Kind * 2 + (p.Left ? 1 : 0), p.Strength, p.Born, 0f);
            texels[Capacity * 2 + i] = new Vector4(p.Normal.X, p.Normal.Z, -p.Normal.Y, 0f);
        }
        if (_image is null || _texture is null)
        {
            _image = Image.CreateFromData(Capacity, Rows, false, Image.Format.Rgbaf, _data);
            _texture = ImageTexture.CreateFromImage(_image);
            _m.Material.SetShaderParameter(PrintsName, _texture);
            return;
        }
        _image.SetData(Capacity, Rows, false, Image.Format.Rgbaf, _data);
        _texture.Update(_image);
    }

    public override void _ExitTree()
    {
        Active = false;
        _pending = false;
        _host = null;
        _shelter = default;
        _steps.Clear();
        _soles.Clear();
        if (_node is not null && GodotObject.IsInstanceValid(_node))
        {
            _node.Multimesh = null;
            _node.MaterialOverride = null;
        }
        if (_mesh is not null && GodotObject.IsInstanceValid(_mesh))
        {
            Mesh? box = _mesh.Mesh;
            _mesh.Mesh = null;
            _mesh.Dispose();
            if (box is not null && GodotObject.IsInstanceValid(box)) box.Dispose();
        }
        _mesh = null;
        if (GodotObject.IsInstanceValid(_m.Material) && _m.Material.Shader is not null)
            _m.Material.SetShaderParameter(PrintsName, default);
        _m.Dispose();
        if (_texture is not null && GodotObject.IsInstanceValid(_texture))
            _texture.Dispose();
        _texture = null;
        if (_image is not null && GodotObject.IsInstanceValid(_image))
            _image.Dispose();
        _image = null;
    }
}

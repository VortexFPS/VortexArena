// Turns the values of a sky into pictures, on a graphics device of its own. A bake runs on a background thread
// in small tiles, so the game keeps drawing while it works.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Game.Loaders;
using Vec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Atmosphere;

/// <summary>Sizes of one bake.</summary>
/// <param name="Face">Width of a cube face of the scene.</param>
/// <param name="CloudFace">Width of a cube face of the clouds.</param>
/// <param name="Samples">Rays per side of a texel.</param>
/// <param name="LandWidth">Columns of the height map. It has half as many rows.</param>
public readonly record struct SkyBakeSize(int Face, int CloudFace, int Samples, int LandWidth)
{
    public static readonly SkyBakeSize Low = new(768, 384, 2, 4096);
    public static readonly SkyBakeSize Medium = new(2048, 1280, 2, 6144);
    public static readonly SkyBakeSize High = new(3072, 1792, 2, 8192);
}

/// <summary>What the rest of the game needs to know about a sky. Colours of the pictures are sRGB, light is linear.</summary>
public sealed record SkyLight(
    Vec3 Sun, Vec3 Sun2, Vec3 AmbientUp, Vec3 AmbientSunward, Vec3 AmbientAway, Vec3 AmbientGround,
    Vec3 Zenith, Vec3 HorizonSunward, Vec3 HorizonAway, Vec3 Ground, float Exposure, float SunSeen, float Eye, float CloudLow, float CloudHigh);

public sealed record SkyBake(Image[] Scene, Image[]? Clouds, SkyLight Light);

/// <summary>One graphics device with the generator's shaders. Create, use and dispose it on one thread.</summary>
public sealed class SkyBaker : IDisposable
{
    private const int Tile = 256;
    private static readonly string[] Parts = ["common", "setup", "air", "land", "space", "clouds", "scene", "forest", "main"];
    private static readonly Dictionary<string, RDShaderSpirV> Compiled = [];
    private static readonly Lazy<Dictionary<string, string>> Sources = new(ReadSources);

    private readonly RenderingDevice _rd;
    private readonly Rid _linear, _repeat, _heightSampler;
    private readonly Rid _noise, _env, _blank, _blankKind;
    private readonly List<Rid> _owned = [];       // freed with the device
    private readonly List<Rid> _scope = [];       // freed after each sky
    private readonly Dictionary<string, (Rid Shader, Rid Pipeline)> _pipelines = [];

    private Rid _params, _air, _height, _kind, _forest;
    private AtmoValues? _current;
    private int _currentLand;
    private string _defines = "";

    /// <summary>Null when this machine has no device for compute work (the compatibility renderer, a headless server).</summary>
    public static SkyBaker? TryCreate()
    {
        RenderingDevice? rd = RenderingServer.CreateLocalRenderingDevice();
        if (rd is null)
            return null;
        try
        {
            return new SkyBaker(rd);
        }
        catch (Exception e)
        {
            GD.PushWarning($"[Sky] The generator cannot run on this device: {e.Message}");
            rd.Free();
            return null;
        }
    }

    private SkyBaker(RenderingDevice rd)
    {
        _rd = rd;
        _linear = Sampler(true, false, false);
        _repeat = Sampler(true, true, true);
        _heightSampler = Sampler(false, true, false);
        _env = Own(_rd.StorageBufferCreate(16 * 16, new byte[16 * 16]));
        _params = default;
        _blank = Own(Texture(1, 1, 1, RenderingDevice.DataFormat.R32Sfloat));
        _blankKind = Own(Texture(1, 1, 1, RenderingDevice.DataFormat.R8G8B8A8Unorm));
        _noise = Own(Texture(128, 128, 128, RenderingDevice.DataFormat.R8G8B8A8Unorm));
        var dummy = new AtmoValues(SkySchema.Schema);
        SetValues(dummy);
        Run("NOISE", [Storage(0, _noise)], 128, 128, 128, 128, default);
    }

    // A zero total signals shader preparation. Otherwise report each completed tile.
    internal Action<string, int, int>? Progress { get; set; }
    private int _face;

    /// <summary>All pictures for the game.</summary>
    public SkyBake Bake(AtmoValues sky, SkyBakeSize size, CancellationToken cancel = default)
    {
        SkyLight light = Prepare(sky, size.LandWidth, cancel);
        int samples = _height.IsValid && size.Face >= 1024 ? Math.Max(size.Samples, 3) : size.Samples;
        Image[] scene = Cube("SCENE", size.Face, samples, cancel);
        bool clouds = sky.Get("cloud_cover") > 0f || sky.Get("cirrus") > 0f || sky.Get("aurora") > 0f;
        Image[]? cover = clouds ? Cube("CLOUD", size.CloudFace, size.Samples, cancel) : null;
        return new SkyBake(scene, cover, light);
    }

    /// <summary>One finished view of a sky, for thumbnails and review sheets.</summary>
    public (Image Image, SkyLight Light) Picture(AtmoValues sky, int width, int height, float yaw, float pitch, float fov, int samples, int landWidth,
        CancellationToken cancel = default)
    {
        SkyLight light = Prepare(sky, landWidth, cancel);
        float a = Mathf.DegToRad(yaw), e = Mathf.DegToRad(pitch);
        var fwd = new Vector3(Mathf.Cos(e) * Mathf.Cos(a), Mathf.Sin(e), -Mathf.Cos(e) * Mathf.Sin(a));
        Vector3 right = new(Mathf.Sin(a), 0, Mathf.Cos(a));
        Vector3 down = fwd.Cross(right).Normalized();
        if (down.Y > 0) down = -down;
        float half = Mathf.Tan(Mathf.DegToRad(fov) * 0.5f);
        return (Render("SCENE", width, height, right * half, down * (half * height / width), fwd, samples, true, cancel), light);
    }

    // ---- the steps ---------------------------------------------------------------------------------------------

    /// <summary>Free per-sky intermediate textures (_height, _kind, _forest, _air — up to ~272 MB at High)
    /// immediately after a non-interactive final bake so they do not sit in VRAM for the idle timeout.</summary>
    public void ReleaseScope()
    {
        foreach (Rid r in _scope)
            _rd.FreeRid(r);
        _scope.Clear();
        _air = _height = _kind = _forest = default;
        _current = null;
        _currentLand = 0;
    }

    private SkyLight Prepare(AtmoValues sky, int landWidth, CancellationToken cancel)
    {
        if (_current is null || !_current.Equals(sky) || _currentLand != landWidth)
        {
            foreach (Rid r in _scope)
                _rd.FreeRid(r);
            _scope.Clear();
            _height = _kind = _forest = default;
            SetValues(sky);
            _current = null;
            _air = Texture(256, 64, 1, RenderingDevice.DataFormat.R16G16B16A16Sfloat);
            _scope.Add(_air);
            Run("AIR", [Storage(0, _air)], 256, 64, 256, 1, default, cancel);
            if (SkyKey.HasTerrain(sky))
            {
                int w = landWidth, h = landWidth / 2;
                _height = Texture(w, h, 1, RenderingDevice.DataFormat.R32Sfloat);
                _kind = Texture(w, h, 1, RenderingDevice.DataFormat.R8G8B8A8Unorm);
                _scope.AddRange([_height, _kind]);
                // `rough` (72-128 MB at Medium/High) is only consumed by OCCLUDE — free it immediately
                // afterwards instead of holding it across FOREST, AMBIENT, 12 cube faces, and the idle window.
                Rid rough = Texture(w, h, 1, RenderingDevice.DataFormat.R8G8B8A8Unorm);
                try
                {
                    Run("HEIGHT", [Storage(0, _height), Storage(1, rough)], w, h, 1024, 1, default, cancel);
                    Run("OCCLUDE", [Sampled(0, _heightSampler, _height), Sampled(1, _heightSampler, rough), Storage(2, _kind)], w, h, 2048, 1, default, cancel);
                }
                finally
                {
                    if (rough.IsValid)
                        _rd.FreeRid(rough);
                }
                if (SkyKey.HasForest(sky))
                {
                    // Four independently scattered trees per 12 m search cell. Only needed while baking.
                    const int width = 512, slots = 4;
                    _forest = Texture(width * slots, width, 1, RenderingDevice.DataFormat.R32G32B32A32Sfloat);
                    _scope.Add(_forest);
                    Run("FOREST", [Storage(0, _forest), .. SceneInputs()], width * slots, width, 512, 1, default, cancel);
                }
            }
            Run("AMBIENT", SceneInputs(), 8, 8, 8, 1, new View(default, default, default, 1, 0.02f, false), cancel);
            _current = sky.Clone();
            _currentLand = landWidth;
        }
        byte[] bytes = _rd.BufferGetData(_env, 0, 16 * 16);
        float F(int i, int c) => BitConverter.ToSingle(bytes, (i * 4 + c) * 4);
        Vec3 V(int i) => new(F(i, 0), F(i, 1), F(i, 2));
        return new SkyLight(V(4), V(5), V(0), V(1), V(2), V(3), V(6), V(8), V(9), V(10), F(11, 0), F(11, 1), F(7, 0), F(11, 2), F(11, 3));
    }

    internal static readonly (Vector3 Right, Vector3 Down, Vector3 Fwd)[] Faces =
    [
        (new(0, 0, -1), new(0, -1, 0), new(1, 0, 0)), (new(0, 0, 1), new(0, -1, 0), new(-1, 0, 0)),
        (new(1, 0, 0), new(0, 0, 1), new(0, 1, 0)), (new(1, 0, 0), new(0, 0, -1), new(0, -1, 0)),
        (new(1, 0, 0), new(0, -1, 0), new(0, 0, 1)), (new(-1, 0, 0), new(0, -1, 0), new(0, 0, -1)),
    ];

    private Image[] Cube(string pass, int face, int samples, CancellationToken cancel)
    {
        var images = new Image[Faces.Length];
        for (_face = 0; _face < Faces.Length; _face++)
        {
            var f = Faces[_face];
            images[_face] = Render(pass, face, face, f.Right, f.Down, f.Fwd, samples, false, cancel);
        }
        return images;
    }

    private readonly record struct View(Vector3 Right, Vector3 Down, Vector3 Fwd, int Samples, float Texel, bool Finished);

    private Image Render(string pass, int w, int h, Vector3 right, Vector3 down, Vector3 fwd, int samples, bool finished, CancellationToken cancel)
    {
        Rid target = Texture(w, h, 1, RenderingDevice.DataFormat.R8G8B8A8Unorm);
        try
        {
            var view = new View(right, down, fwd, samples, 2f * right.Length() / w, finished);
            RDUniform[] inputs = pass == "SCENE" && _forest.IsValid
                ? [Storage(0, target), .. SceneInputs(), Sampled(5, _heightSampler, _forest)]
                : [Storage(0, target), .. SceneInputs()];
            Run(pass, inputs, w, h, Tile, 1, view, cancel);
            return Image.CreateFromData(w, h, false, Image.Format.Rgba8, _rd.TextureGetData(target, 0));
        }
        finally
        {
            _rd.FreeRid(target);
        }
    }

    private RDUniform[] SceneInputs() =>
    [
        Sampled(1, _linear, _air), Sampled(2, _repeat, _noise),
        Sampled(3, _heightSampler, _height.IsValid ? _height : _blank), Sampled(4, _linear, _kind.IsValid ? _kind : _blankKind),
    ];

    private void Run(string pass, RDUniform[] uniforms, int w, int h, int tile, int deep, View view, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        string pipeKey = pass == "NOISE" ? pass : pass + _defines;
        if (!_pipelines.TryGetValue(pipeKey, out (Rid Shader, Rid Pipeline) cached))
        {
            Progress?.Invoke(pass, 0, 0);
            Rid createdShader = _rd.ShaderCreateFromSpirV(Compile(pass), pass);
            if (!createdShader.IsValid)
                throw new InvalidOperationException($"The {pass} shader was refused");
            Rid createdPipeline = _rd.ComputePipelineCreate(createdShader);
            cached = (createdShader, createdPipeline);
            _pipelines[pipeKey] = cached;
        }
        Rid shader = cached.Shader;
        Rid pipeline = cached.Pipeline;
        // The last two passes read no light; the driver drops unused bindings, so only offer what the shader declares.
        Rid common = _rd.UniformSetCreateKept(new Godot.Collections.Array<RDUniform>(CommonInputs(pass)), shader, 0);
        Rid own = _rd.UniformSetCreateKept(new Godot.Collections.Array<RDUniform>(uniforms), shader, 1);
        try
        {
            byte[] push = new byte[64];
            void Put(int at, Vector3 v, float w4)
            {
                BitConverter.TryWriteBytes(push.AsSpan(at), v.X);
                BitConverter.TryWriteBytes(push.AsSpan(at + 4), v.Y);
                BitConverter.TryWriteBytes(push.AsSpan(at + 8), v.Z);
                BitConverter.TryWriteBytes(push.AsSpan(at + 12), w4);
            }
            Put(0, view.Right, view.Samples);
            Put(16, view.Down, view.Texel);
            Put(32, view.Fwd, view.Finished ? 1f : 0f);
            BitConverter.TryWriteBytes(push.AsSpan(56), w);
            BitConverter.TryWriteBytes(push.AsSpan(60), h);
            int tiles = ((w + tile - 1) / tile) * ((h + tile - 1) / tile);
            bool cube = pass is "SCENE" or "CLOUD";
            int done = cube ? _face * tiles : 0;
            int total = cube ? Faces.Length * tiles : tiles;
            for (int y = 0; y < h; y += tile)
                for (int x = 0; x < w; x += tile)
                {
                    cancel.ThrowIfCancellationRequested();
                    BitConverter.TryWriteBytes(push.AsSpan(48), x);
                    BitConverter.TryWriteBytes(push.AsSpan(52), y);
                    long list = _rd.ComputeListBegin();
                    _rd.ComputeListBindComputePipeline(list, pipeline);
                    _rd.ComputeListBindUniformSet(list, common, 0);
                    _rd.ComputeListBindUniformSet(list, own, 1);
                    _rd.ComputeListSetPushConstant(list, push, (uint)push.Length);
                    int gw = Math.Min(tile, w - x), gh = Math.Min(tile, h - y);
                    _rd.ComputeListDispatch(list, (uint)(gw + 7) / 8, (uint)(gh + 7) / 8, (uint)deep);
                    _rd.ComputeListEnd();
                    _rd.Submit();
                    _rd.Sync();
                    Progress?.Invoke(pass, ++done, total);
                }
        }
        finally
        {
            _rd.FreeRid(own);
            _rd.FreeRid(common);
        }
    }

    private RDUniform[] CommonInputs(string pass)
    {
        RDUniform values = Buffer(0, _params);
        return [values, Buffer(1, _env)];
    }

    // ---- shaders -----------------------------------------------------------------------------------------------

    private void SetValues(AtmoValues sky)
    {
        byte[] bytes = new byte[sky.Data.Length * 4];
        System.Buffer.BlockCopy(sky.Data.ToArray(), 0, bytes, 0, bytes.Length);
        if (_params.IsValid)
            _rd.FreeRid(_params);
        _params = _rd.StorageBufferCreate((uint)bytes.Length, bytes);
        _defines = Defines(sky);
    }

    private static string Defines(AtmoValues sky)
    {
        var text = new StringBuilder();
        foreach (AtmoParam p in sky.Schema.Params)
        {
            string at = p.Kind == AtmoParamKind.Color ? $"vec3(P[{p.Offset}], P[{p.Offset + 1}], P[{p.Offset + 2}])" : $"P[{p.Offset}]";
            text.Append("#define P_").Append(p.Key.ToUpperInvariant()).Append(' ').AppendLine(at);
        }
        int land = sky.GetChoice("land");
        void Flag(string name, bool on) => text.AppendLine($"#define {name} {(on ? 1 : 0)}");
        void Has(string name, string key, bool needs = true) => Flag("HAS_" + name, needs && sky.Get(key) > 0f);
        Flag("LAND_NONE", land == 0);
        Flag("LAND_TERRAIN", land == 1);
        Flag("HAS_FOREST", SkyKey.HasForest(sky));
        Flag("LAND_CITY", land == 2);
        Flag("LAND_ISLES", land == 3);
        Flag("MOON", sky.GetChoice("sun_kind") == 1);
        Has("SUN2", "sun2_power");
        Has("DUNES", "dunes", land == 1);
        Has("CRATERS", "craters", land == 1);
        Has("ISLAND", "island", land == 1);
        Has("ISLETS", "islets", land == 1);
        Has("VOLCANO", "volcano", land == 1);
        Has("SPIRES", "spires", land == 1);
        Has("LAVA", "lava", land == 1);
        Has("CRYSTALS", "crystals", land is 1 or 3);
        Has("NEBULA", "nebula");
        Has("MILKYWAY", "milkyway");
        Has("GALAXY", "galaxy");
        Has("HALO", "halo");
        Has("ASTEROIDS", "asteroids");
        Has("HOLE", "hole");
        Has("AURORA", "aurora");
        Flag("HAS_PLANETS", sky.Get("p1_type") + sky.Get("p2_type") + sky.Get("p3_type") > 0f);
        return text.ToString();
    }

    private static Dictionary<string, string> ReadSources()
    {
        var files = new Dictionary<string, string>();
        foreach (string part in Parts)
        {
            using Stream stream = typeof(SkyBaker).Assembly.GetManifestResourceStream($"atmosphere/sky_{part}.glsl.inc")
                ?? throw new InvalidDataException($"Missing sky shader part {part}");
            using var reader = new StreamReader(stream);
            files[part] = reader.ReadToEnd();
        }
        return files;
    }

    private RDShaderSpirV Compile(string pass)
    {
        string[] parts = pass switch
        {
            "NOISE" or "AIR" => ["common", "setup"],
            "HEIGHT" or "OCCLUDE" => ["common", "land"],
            _ => ["common", "inputs", "air", "land", "space", "clouds", "scene", "forest", "main"],
        };
        string key = pass == "NOISE" ? pass : pass + _defines;
        lock (Compiled)
            if (Compiled.TryGetValue(key, out RDShaderSpirV? known))
                return known;
        const string inputs = """
            layout(set = 1, binding = 1) uniform sampler2D airTable;
            layout(set = 1, binding = 2) uniform sampler3D noiseVolume;
            layout(set = 1, binding = 3) uniform sampler2D heightMap;
            layout(set = 1, binding = 4) uniform sampler2D kindMap;

            """;
        string text = string.Concat(parts.Select(p => p == "inputs" ? inputs : Sources.Value[p] + "\n"))
            .Replace("//@DEFINES@", $"#define PASS_{pass} 1\n{_defines}");
        if (System.Environment.GetEnvironmentVariable("VORTEX_SKY_DUMP") is { Length: > 0 } folder)
            File.WriteAllText(Path.Combine(folder, $"sky_{pass}.comp"), text);
        using var source = new RDShaderSource { Language = RenderingDevice.ShaderLanguage.Glsl, SourceCompute = text };
        RDShaderSpirV spirv = _rd.ShaderCompileSpirVFromSource(source);
        if (spirv.CompileErrorCompute.Length > 0)
            throw new InvalidOperationException($"{pass}: {spirv.CompileErrorCompute}");
        lock (Compiled)
        {
            if (Compiled.Count > 64)
                Compiled.Clear();
            Compiled[key] = spirv;
        }
        return spirv;
    }

    // ---- device helpers ----------------------------------------------------------------------------------------

    private Rid Own(Rid r)
    {
        _owned.Add(r);
        return r;
    }

    private Rid Sampler(bool linear, bool repeatU, bool repeatV)
    {
        RenderingDevice.SamplerFilter filter = linear ? RenderingDevice.SamplerFilter.Linear : RenderingDevice.SamplerFilter.Nearest;
        using var state = new RDSamplerState
        {
            MagFilter = filter, MinFilter = filter,
            RepeatU = repeatU ? RenderingDevice.SamplerRepeatMode.Repeat : RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = repeatV ? RenderingDevice.SamplerRepeatMode.Repeat : RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = repeatV ? RenderingDevice.SamplerRepeatMode.Repeat : RenderingDevice.SamplerRepeatMode.ClampToEdge,
        };
        return Own(_rd.SamplerCreate(state));
    }

    private Rid Texture(int w, int h, int deep, RenderingDevice.DataFormat format)
    {
        using var f = new RDTextureFormat
        {
            Width = (uint)w, Height = (uint)h, Depth = (uint)deep, Format = format,
            TextureType = deep > 1 ? RenderingDevice.TextureType.Type3D : RenderingDevice.TextureType.Type2D,
            UsageBits = RenderingDevice.TextureUsageBits.StorageBit | RenderingDevice.TextureUsageBits.SamplingBit
                | RenderingDevice.TextureUsageBits.CanCopyFromBit,
        };
        using var view = new RDTextureView();
        Rid r = _rd.TextureCreateKept(f, view);
        return r.IsValid ? r : throw new InvalidOperationException($"No room for a {w}x{h}x{deep} texture");
    }

    private static RDUniform Storage(int binding, Rid texture)
    {
        var u = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = binding };
        u.AddId(texture);
        return u;
    }

    private static RDUniform Sampled(int binding, Rid sampler, Rid texture)
    {
        var u = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = binding };
        u.AddId(sampler);
        u.AddId(texture);
        return u;
    }

    private static RDUniform Buffer(int binding, Rid buffer)
    {
        var u = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = binding };
        u.AddId(buffer);
        return u;
    }

    public void Dispose()
    {
        foreach (Rid r in _scope)
            _rd.FreeRid(r);
        foreach ((Rid shader, Rid pipeline) in _pipelines.Values)
        {
            _rd.FreeRid(pipeline);
            _rd.FreeRid(shader);
        }
        _pipelines.Clear();
        if (_params.IsValid)
            _rd.FreeRid(_params);
        foreach (Rid r in _owned)
            _rd.FreeRid(r);
        _rd.Free();
    }
}

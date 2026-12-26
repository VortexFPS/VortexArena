using System;
using Godot;

namespace VortexArena.Game.Client;

public sealed partial class NativeWeaponFx
{
    // One camera-facing ribbon batch and one curved surface batch. Allocate only when needed.
    private const int Stride = 16;
    private const int MaxLines = 4096;
    private const int MaxCaps = 16;
    private int _used, _caps;
    // A single Arc normally fits in 512 lines. Upload only that capacity until a busy frame needs more.
    private float[] _lines = new float[512 * Stride];
    private readonly float[] _surfaces = new float[MaxCaps * Stride];
    private MultiMesh? _lineMesh, _surfaceMesh;
    private MultiMeshInstance3D? _lineNode, _surfaceNode;
    private ShaderMaterial? _lineMaterial, _capMaterial;

    private const string Ribbon = """
        shader_type spatial;
        render_mode unshaded, blend_add, depth_draw_never, cull_disabled, skip_vertex_transform, fog_disabled;
        varying vec4 light_data;
        void vertex() {
            light_data = INSTANCE_CUSTOM;
            vec3 axis = MODELVIEW_MATRIX[0].xyz;
            vec3 center = MODELVIEW_MATRIX[3].xyz;
            float width = length(MODELVIEW_MATRIX[1].xyz);
            vec2 q = UV * 2.0 - 1.0;
            if (light_data.w < 0.0) {
                // Fade the near-camera bloom of a first-person muzzle while retaining the core.
                light_data.w *= smoothstep(0.04, 1.9, -center.z / width);
                width = min(width, max(0.01, -center.z * 0.29));
                VERTEX = center + vec3(q * width, 0.0);
            } else {
                vec3 side = cross(axis, center);
                side = dot(side,side) > 0.00001 ? normalize(side) : vec3(0.0,1.0,0.0);
                // A long ribbon in perspective needs a separate width at each end.
                // Limit angular size close to the eye and thin overlapping filaments.
                vec3 p = center + axis * (q.x * 0.5);
                float cap = light_data.b < 0.0 ? 0.095 : 0.034;
                width = min(width, max(0.01, -p.z * cap));
                float across = length(cross(normalize(axis), normalize(center)));
                light_data.w *= mix(0.24, 1.0, smoothstep(40.0, 255.0, -p.z));
                light_data.w *= mix(0.45, 1.0, smoothstep(0.02, 0.27, across));
                VERTEX = p + side * (q.y * width);
            }
        }
        void fragment() {
            vec2 q = UV * 2.0 - 1.0;
            float d = light_data.w < 0.0 ? dot(q,q) : q.y*q.y;
            float core = exp2(-d * 110.0);
            float halo = 0.12*exp2(-d*6.0) + 0.58*exp2(-d*30.0);
            vec3 color = abs(light_data.rgb);
            vec3 radiance = color * halo + mix(color, vec3(1.0), 0.7) * core;
            if (light_data.b < 0.0) {
                radiance = color * (0.49 * exp2(-d*8.0) + 0.51 * exp2(-d*34.0));
            } else if (light_data.w < 0.0) {
                float flare = exp2(-q.y*q.y*1600.0 - q.x*q.x*12.0);
                radiance += color * (0.38 * exp2(-d*7.0) + 0.14 * flare);
            }
            ALBEDO = radiance * abs(light_data.w);
            ALPHA = 1.0;
        }
        """;

    private const string PressureSurface = """
        shader_type spatial;
        render_mode unshaded, blend_mix, depth_draw_never, cull_disabled, fog_disabled;
        varying vec2 disk;
        varying vec2 pulse;
        void vertex() {
            disk = UV * 2.0 - 1.0;
            pulse = INSTANCE_CUSTOM.xy;
            VERTEX = vec3(-0.25 * dot(disk,disk), disk);
        }
        void fragment() {
            float r = length(disk);
            if (r > 1.0) { discard; }
            float theta = atan(disk.y,disk.x);
            float caustic = 0.07*sin(theta*8.0+30.0*pulse.x)+0.04*sin(theta*19.0-60.0*pulse.x);
            float phase = r*r*19.0 - pulse.x*49.0 + r*caustic;
            float band = pow(0.5+0.5*cos(phase),6.0);
            float ridge = pow(0.5+0.5*cos(phase*2.0),26.0);
            float spokes = pow(0.5+0.5*cos(atan(disk.y,disk.x)*36.0+pulse.x*14.0+r*1.4),22.0);
            float rim = exp(-abs(r-0.96)*58.0);
            ALBEDO = vec3(1.0,0.058,0.13)*(0.86+band*0.24+spokes*0.19)
                   + vec3(1.0,0.19,0.34)*(band*0.31+ridge*0.46+rim*2.6)
                   + vec3(1.0,0.62,0.6)*(exp(-r*r*6.0)*2.2+rim*1.5);
            ALPHA = pulse.y * (1.0-smoothstep(0.975,1.0,r));
        }
        """;

    private void Compression(in Shot s, float age)
    {
        const float flight = .15f;
        float t = MathF.Min(age / flight, 1);
        float tail = MathF.Exp(-MathF.Max(0, age - flight) * 39);
        Vector3 delta = s.End - s.Start;
        Vector3 n = delta.Normalized(), u = Side(n), tip = s.Start + delta * t;
        float radius = 8 + MathF.Min(98, delta.Length() * .115f) * MathF.Pow(t, .76f);
        float depth = MathF.Max(.01f, MathF.Min(radius, t * delta.Length() * .49f) * tail);
        Glow(s.Start, 87, Red, 2 * MathF.Exp(-age * 33));
        Illuminate(tip - n * 24, Red, 310, 2.32f * (age < flight ? 1 : tail));
        Illuminate(s.Start, Red, 205, 2 * MathF.Exp(-age * 24));
        if (tail > .01f && _caps < MaxCaps)
        {
            Pack(_surfaces, _caps++, tip, n * depth, u * radius, n.Cross(u) * radius,
                new Color(age, tail * .94f, 0), 1);
            for (int i = 0; i < 2; i++)
            {
                Vector3 center = tip - n * depth * (.75f + i * .35f);
                float r = radius * (.92f - i * .15f);
                Ring(center, n, r, 10, Red, tail * (2.25f - .51f * i));
                Ring(center, n, r, 31, Red, tail * .49f);
                Ring(center, n, r * .95f, 3, Red, tail * .75f);
            }
            Ring(tip - n * depth * .23f, n, radius * .96f, 42, Red, tail * .67f);
            Glow(tip, radius * 2.3f, Red, tail * .71f);
            Glow(tip, 52, Red, tail);
        }
        if (age >= flight)
        {
            float fade = MathF.Exp(-(age - flight) * 17);
            Illuminate(s.End - n * 32, Red, 288, 2.14f * fade);
            Glow(s.End, 186, Red, 1.6f * fade);
            for (int j = 0; j < 3; j++)
                Ring(s.End - n * 2, n, radius * (1 - fade) * (.7f + j * .2f), 5, Red, fade);
        }
    }

    // Negative blue encodes a soft volumetric halo in the shared additive shader.
    private void Haze(Vector3 a, Vector3 b, float width, Color color, float power)
    {
        color.B = -MathF.Max(.001f, color.B);
        Line(a, b, width, color, power);
    }

    private void Line(Vector3 a, Vector3 b, float width, Color color, float power)
    {
        if (_used >= MaxLines || power < .005f) return;
        Vector3 axis = b - a;
        if (axis.LengthSquared() < .0001f) return;
        Vector3 n = axis.Normalized(), u = Side(n);
        EnsureLineSpace();
        Pack(_lines, _used++, (a + b) * .5f, axis, u * width, n.Cross(u) * width, color, power);
    }

    private void Glow(Vector3 p, float radius, Color color, float power)
    {
        if (_used >= MaxLines || power < .005f || radius < .01f) return;
        EnsureLineSpace();
        Pack(_lines, _used++, p, Vector3.Right * radius, Vector3.Up * radius, Vector3.Back * radius, color, -power);
    }

    private void EnsureLineSpace()
    {
        if (_used * Stride == _lines.Length)
            Array.Resize(ref _lines, _lines.Length * 2);
    }

    private static void Pack(float[] data, int index, Vector3 p, Vector3 x, Vector3 y, Vector3 z, Color c, float w)
    {
        int i = index * Stride;
        data[i++] = x.X; data[i++] = y.X; data[i++] = z.X; data[i++] = p.X;
        data[i++] = x.Y; data[i++] = y.Y; data[i++] = z.Y; data[i++] = p.Y;
        data[i++] = x.Z; data[i++] = y.Z; data[i++] = z.Z; data[i++] = p.Z;
        data[i++] = c.R; data[i++] = c.G; data[i++] = c.B; data[i] = w;
    }

    private MultiMeshInstance3D Batch(bool cap, int capacity)
    {
        var mesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = true,
            Mesh = cap ? new QuadMesh { SubdivideWidth = 39, SubdivideDepth = 39 } : new QuadMesh(),
            InstanceCount = capacity,
            VisibleInstanceCount = 0,
        };
        ShaderMaterial material = cap
            ? _capMaterial ??= new ShaderMaterial { Shader = new Shader { Code = PressureSurface } }
            : _lineMaterial ??= new ShaderMaterial { Shader = new Shader { Code = Ribbon } };
        return new MultiMeshInstance3D
        {
            Multimesh = mesh,
            MaterialOverride = material,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-65536, -65536, -65536), new Vector3(131072, 131072, 131072)),
        };
    }

    internal void Warmup(System.Collections.Generic.List<Node3D> instances)
    {
        foreach (bool cap in new[] { false, true })
        {
            var node = Batch(cap, 1);
            node.Multimesh.SetInstanceTransform(0, Transform3D.Identity);
            node.Multimesh.SetInstanceCustomData(0, Colors.White);
            node.Multimesh.VisibleInstanceCount = 1;
            instances.Add(node);
        }
    }

    private void Flush()
    {
        Upload(ref _lineMesh, ref _lineNode, _lines, _used, false);
        Upload(ref _surfaceMesh, ref _surfaceNode, _surfaces, _caps, true);
    }

    private void Upload(ref MultiMesh? mesh, ref MultiMeshInstance3D? node, float[] buffer, int count, bool cap)
    {
        if (mesh is null)
        {
            if (count == 0) return;
            node = Batch(cap, buffer.Length / Stride);
            AddChild(node);
            mesh = node.Multimesh;
        }
        bool vis = count > 0;
        if (node is not null && node.Visible != vis)
            node.Visible = vis;
        if (mesh.InstanceCount != buffer.Length / Stride)
            mesh.InstanceCount = buffer.Length / Stride;
        if (count > 0) RenderingServer.MultimeshSetBuffer(mesh.GetRid(), buffer);
        mesh.VisibleInstanceCount = count;
    }
}

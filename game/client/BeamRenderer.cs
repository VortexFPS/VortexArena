using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Game.Loaders;
using NVec3 = System.Numerics.Vector3;
using VortexArena.Common.Presentation;

namespace VortexArena.Game.Client;

/// <summary>
/// Draws lightning arcs and steady energy beams between two world points — the Godot successor to CSQC's
/// <c>te_csqc_lightningarc</c> / <c>cl_effects_lightningarc</c> + <c>Draw_CylindricLine</c>
/// (Base/.../qcsrc/common/effects/qc/lightningarc.qc). The server emits a <c>TE_CSQC_ARC</c> temp-entity
/// (from, to) for the electro combo, Golem lightning zaps and Tesla turret arcs; the client drew nothing for
/// these in this port (the gap this fills).
///
/// An <see cref="Arc"/> reproduces the QC jagged bolt: the segment from <c>from</c> to <c>to</c> is split into
/// up to 16 sub-segments (one per <c>cl_effects_lightningarc_segmentlength</c> = 64u), each drifting off the
/// straight line by a factor that fades from <c>drift_start</c> (0.45) near the source to <c>drift_end</c>
/// (0.1) at the target, so the bolt crackles near the emitter and snaps onto the target. <see cref="Beam"/>
/// draws the straight variant (a steady rail/电 beam). Both render as a self-illuminated additive cross-ribbon
/// (two perpendicular quad strips so it reads as a glowing line from any angle, the cheap stand-in for the
/// QC view-facing cylinder), fading out over a short lifetime before self-freeing.
///
/// Coordinates: <c>from</c>/<c>to</c> arrive in Quake space (the sim convention) and convert with
/// <see cref="Coords.ToGodot"/> at the boundary, like every other render node. The jitter is computed in Quake
/// space to match the QC algorithm exactly.
/// </summary>
public partial class BeamRenderer : Node3D
{
    // QC autocvar defaults (xonotic-client.cfg). Exposed so the host can override from the cvar store.
    [Export] public float SegmentLength { get; set; } = 64f;
    [Export] public float DriftStart { get; set; } = 0.45f;
    [Export] public float DriftEnd { get; set; } = 0.1f;

    /// <summary>Default electric tint (blue-white), the Xonotic lightning look.</summary>
    private static readonly Color DefaultArcColor = new(0.6f, 0.8f, 1.0f);

    // [T65] Jitter from the beam visual stream: shared (no per-arc allocation) and reseeded by replay seeks and the
    // video capture, so an arc flickers the same way in every render of a clip.
    private static VisualRng Rng => VisualRandom.Beams;

    private Texture2D? _beamTex; // shared glow gradient (built once)
    private ArrayMesh? _unitRibbonMesh; // shared 1-unit-long cross-ribbon along +X for zero-alloc straight beams

    private sealed class PooledBeam
    {
        public MeshInstance3D Node = null!;
        public StandardMaterial3D Material = null!;
        public Color BaseColor;
        public float Age;
        public float Lifetime;
        public bool Active;
    }

    private readonly List<PooledBeam> _beamPool = new();
    private int _activePooledBeams;

    public override void _Ready() => SetProcess(false);

    public override void _Process(double delta)
    {
        if (_activePooledBeams == 0)
        {
            SetProcess(false);
            return;
        }
        float dt = ClientRenderTime.ScaleDelta((float)delta);
        int alive = 0;
        for (int i = 0; i < _beamPool.Count; i++)
        {
            PooledBeam b = _beamPool[i];
            if (!b.Active) continue;
            b.Age += dt;
            if (b.Age >= b.Lifetime)
            {
                b.Active = false;
                b.Node.Visible = false;
                continue;
            }
            float t = 1f - b.Age / b.Lifetime;
            Color c = b.BaseColor;
            b.Material.AlbedoColor = new Color(c.R, c.G, c.B, c.A * t);
            alive++;
        }
        _activePooledBeams = alive;
        if (alive == 0)
            SetProcess(false);
    }

    // =================================================================================================
    //  Public API
    // =================================================================================================

    /// <summary>
    /// Spawn a jagged lightning arc from <paramref name="fromQuake"/> to <paramref name="toQuake"/> (Quake
    /// space). The bolt lives <paramref name="lifetime"/> seconds, flickering and fading, then self-frees.
    /// Returns the created node (already in the tree), or null if the endpoints coincide.
    /// </summary>
    public Node3D? Arc(NVec3 fromQuake, NVec3 toQuake, Color? color = null, float width = 9f, float lifetime = 0.25f)
        => Spawn(BuildJaggedPath(fromQuake, toQuake), color ?? DefaultArcColor, width, lifetime, flicker: true);

    /// <summary>Spawn a straight steady beam (bullet tracer / rail / lightning trunk) between two Quake-space
    /// points using the pooled unit cross-ribbon (zero per-shot ArrayMesh/Material/Node/Tween allocations).</summary>
    public Node3D? Beam(NVec3 fromQuake, NVec3 toQuake, Color? color = null, float width = 6f, float lifetime = 0.18f)
    {
        Vector3 a = Coords.ToGodot(fromQuake);
        Vector3 b = Coords.ToGodot(toQuake);
        Vector3 seg = b - a;
        float len = seg.Length();
        if (len < 1f)
            return null;

        PooledBeam slot = AcquirePooledBeam();
        Vector3 x = seg / len;
        Vector3 upRef = Mathf.Abs(x.Dot(Vector3.Up)) > 0.99f ? Vector3.Forward : Vector3.Up;
        Vector3 z = x.Cross(upRef).Normalized();
        Vector3 y = z.Cross(x).Normalized();
        slot.Node.Transform = new Transform3D(new Basis(x * len, y * width, z * width), a);
        slot.BaseColor = DisplayFramebuffer.ForEngine(color ?? DefaultArcColor);
        slot.Material.AlbedoColor = slot.BaseColor;
        slot.Age = 0f;
        slot.Lifetime = MathF.Max(0.01f, lifetime);
        if (!slot.Active)
        {
            slot.Active = true;
            _activePooledBeams++;
        }
        slot.Node.Visible = true;
        if (!IsProcessing())
            SetProcess(true);
        return slot.Node;
    }

    /// <summary>Warmup instance sharing the exact cross-ribbon vertex layout (Vertex + TexUV, no Normal) and
    /// additive beam <see cref="StandardMaterial3D"/> so the first hitscan tracer or lightning arc never triggers
    /// a synchronous Vulkan pipeline compile mid-fight.</summary>
    public Node3D BuildWarmupInstance()
    {
        return new MeshInstance3D
        {
            Name = "warm_beam",
            Mesh = GetUnitRibbonMesh(),
            MaterialOverride = BeamMaterial(DefaultArcColor),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
    }

    private ArrayMesh GetUnitRibbonMesh()
    {
        if (_unitRibbonMesh is not null)
            return _unitRibbonMesh;
        // Two crossed quads along +X from 0..1 with width 1 centered on Y and Z (matching CylindricLine.BuildCrossRibbonMesh).
        var verts = new Vector3[]
        {
            new(0f, -0.5f, 0f), new(0f, 0.5f, 0f), new(1f, 0.5f, 0f),
            new(0f, -0.5f, 0f), new(1f, 0.5f, 0f), new(1f, -0.5f, 0f),
            new(0f, 0f, -0.5f), new(0f, 0f, 0.5f), new(1f, 0f, 0.5f),
            new(0f, 0f, -0.5f), new(1f, 0f, 0.5f), new(1f, 0f, -0.5f),
        };
        var uvs = new Vector2[]
        {
            new(0f, 0f), new(1f, 0f), new(1f, 1f),
            new(0f, 0f), new(1f, 1f), new(0f, 1f),
            new(0f, 0f), new(1f, 0f), new(1f, 1f),
            new(0f, 0f), new(1f, 1f), new(0f, 1f),
        };
        var indices = new int[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Index] = indices;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        _unitRibbonMesh = mesh;
        return mesh;
    }

    private PooledBeam AcquirePooledBeam()
    {
        for (int i = 0; i < _beamPool.Count; i++)
            if (!_beamPool[i].Active && GodotObject.IsInstanceValid(_beamPool[i].Node))
                return _beamPool[i];
        // Cap pool size (recycle oldest active slot under extreme spam).
        if (_beamPool.Count >= 96)
        {
            PooledBeam oldest = _beamPool[0];
            for (int i = 1; i < _beamPool.Count; i++)
                if (_beamPool[i].Age > oldest.Age) oldest = _beamPool[i];
            return oldest;
        }
        var mat = BeamMaterial(DefaultArcColor);
        var mi = new MeshInstance3D
        {
            Name = $"BeamPool_{_beamPool.Count}",
            Mesh = GetUnitRibbonMesh(),
            MaterialOverride = mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        AddChild(mi);
        var slot = new PooledBeam { Node = mi, Material = mat };
        _beamPool.Add(slot);
        return slot;
    }

    // =================================================================================================
    //  Jagged path (faithful port of cl_effects_lightningarc)
    // =================================================================================================

    private List<NVec3> BuildJaggedPath(NVec3 from, NVec3 to)
    {
        var pts = new List<NVec3> { from };
        float length = (to - from).Length();
        if (length < 1f)
            return pts;

        // Use at most 16 segments (QC beam-list cap).
        int steps = Math.Min(16, (int)MathF.Floor(length / MathF.Max(1f, SegmentLength)));
        if (steps < 1)
        {
            pts.Add(to);
            return pts;
        }

        float steplength = length / steps;
        NVec3 direction = NVec3.Normalize(to - from);
        NVec3 posL = from;

        if (length > SegmentLength)
        {
            for (int i = 1; i < steps; i++)
            {
                float t = (float)i / steps;
                float drift = DriftStart * (1f - t) + DriftEnd * t;
                NVec3 dirnew = SafeNormalize(direction * (1f - drift) + RandomVec() * drift);
                NVec3 pos = posL + dirnew * steplength;
                pts.Add(pos);
                posL = pos;
            }
        }
        pts.Add(to); // final segment snaps onto the target
        return pts;
    }

    private static NVec3 RandomVec()
    {
        // QC randomvec(): a vector with each component in [-1, 1].
        return new NVec3(
            (float)(Rng.NextDouble() * 2.0 - 1.0),
            (float)(Rng.NextDouble() * 2.0 - 1.0),
            (float)(Rng.NextDouble() * 2.0 - 1.0));
    }

    private static NVec3 SafeNormalize(NVec3 v)
        => v.LengthSquared() > 1e-8f ? NVec3.Normalize(v) : new NVec3(0f, 0f, 1f);

    // =================================================================================================
    //  Mesh build + lifetime
    // =================================================================================================

    /// <summary>[T76] Free every live beam/bolt now (replay ClearTransients, spec §7). Each beam is a child
    /// MeshInstance3D whose fade tween is bound to it, so freeing the node ends the tween too.</summary>
    public void Clear()
    {
        foreach (Node child in GetChildren())
            if (child is MeshInstance3D beam && !beam.IsQueuedForDeletion())
                beam.QueueFree();
    }

    private Node3D? Spawn(List<NVec3> pathQuake, Color color, float width, float lifetime, bool flicker)
    {
        if (pathQuake.Count < 2)
            return null;

        var mesh = CylindricLine.BuildCrossRibbonMesh(pathQuake, width);
        var mat = BeamMaterial(color);
        var mi = new MeshInstance3D
        {
            Name = "Beam",
            Mesh = mesh,
            MaterialOverride = mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(mi);

        AnimateAndFree(mi, mat, lifetime, flicker);
        return mi;
    }

    private StandardMaterial3D BeamMaterial(Color color)
    {
        _beamTex ??= BuildGlowTexture();
        return new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            AlbedoColor = DisplayFramebuffer.ForEngine(color),      // stored values on a display-value buffer
            AlbedoTexture = DisplayFramebuffer.ForEngine(_beamTex),
            TextureFilter = BaseMaterial3D.TextureFilterEnum.Linear,
            DisableReceiveShadows = true,
        };
    }

    /// <summary>A width gradient: opaque white core at the center (u=0.5), transparent at the edges.</summary>
    private static ImageTexture BuildGlowTexture()
    {
        const int w = 16, h = 4;
        var rgba = new byte[w * h * 4];
        for (int x = 0; x < w; x++)
        {
            float u = x / (float)(w - 1);
            float edge = 1f - MathF.Abs(u - 0.5f) * 2f; // 0 at edges, 1 at center
            edge = edge * edge;                          // sharpen the core
            byte a = (byte)Math.Clamp((int)MathF.Round(edge * 255f), 0, 255);
            for (int y = 0; y < h; y++)
            {
                int idx = (y * w + x) * 4;
                rgba[idx] = 255;
                rgba[idx + 1] = 255;
                rgba[idx + 2] = 255;
                rgba[idx + 3] = a;
            }
        }
        using var img = Image.CreateFromData(w, h, false, Image.Format.Rgba8, rgba);
        var tex = ImageTexture.CreateFromImage(img);
        DisplayFramebuffer.PreEncode(tex, img);
        return tex;
    }

    private void AnimateAndFree(MeshInstance3D mi, StandardMaterial3D mat, float lifetime, bool flicker)
    {
        SceneTree? tree = IsInsideTree() ? GetTree() : mi.GetTree();
        if (tree is null)
        {
            mi.QueueFree();
            return;
        }

        // A short tween: bolts flicker (random alpha) then fade out over the lifetime.
        Tween tween = mi.CreateTween();
        if (flicker)
        {
            int flickers = 3;
            float step = lifetime / (flickers + 1);
            for (int i = 0; i < flickers; i++)
            {
                float a = 0.6f + (float)Rng.NextDouble() * 0.4f;
                tween.TweenProperty(mat, "albedo_color:a", a, step);
            }
            tween.TweenProperty(mat, "albedo_color:a", 0f, step);
        }
        else
        {
            tween.TweenProperty(mat, "albedo_color:a", 0f, lifetime);
        }
        tween.TweenCallback(Callable.From(() => { if (GodotObject.IsInstanceValid(mi)) mi.QueueFree(); }));
    }
}

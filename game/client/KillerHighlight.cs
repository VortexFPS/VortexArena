using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Materials;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Client;

/// <summary>
/// Lights one character, held gun included, through walls: see <see cref="KillerOutlineShaderGen"/> for the
/// picture. It goes on as each mesh's <c>MaterialOverlay</c>, so the character's own materials stay untouched.
/// </summary>
internal sealed class KillerHighlight
{
    // Written every frame: keep the names as StringNames.
    internal static readonly StringName Strength = "strength";
    private static readonly StringName MorphAmount = "morph_amount";
    private static readonly StringName s_flashName = MuzzleFlashModel.NodeName;

    private sealed class Lit
    {
        public Material? Own;            // the overlay the mesh had before
        public required ShaderMaterial Wash;
        public bool Morphs;              // has materials of its own, because its frame blend is its own
        public int Pass;
    }

    private readonly Dictionary<MeshInstance3D, Lit> _lit = new();
    private readonly List<MeshInstance3D> _gone = new();
    private ShaderMaterial? _shared;
    private int _pass;

    public bool Active => _lit.Count != 0;

    internal static ShaderMaterial Pass(bool line) => new()
    {
        Shader = KillerOutlineShader.For(line),
        RenderPriority = line ? KillerOutlineShaderGen.LinePriority : KillerOutlineShaderGen.WashPriority,
    };

    /// <summary>Once a frame. No body or no strength puts everything back.</summary>
    public void Drive(Node3D? body, float strength)
    {
        _pass++;
        if (body is not null && strength > 0.001f)
        {
            _shared ??= NewPair();
            SetBoth(_shared, Strength, strength);
            Light(body, strength);
        }
        foreach (var (mesh, lit) in _lit)
            if (lit.Pass != _pass) _gone.Add(mesh);
        foreach (MeshInstance3D mesh in _gone)
        {
            Lit lit = _lit[mesh];
            if (GodotObject.IsInstanceValid(mesh) && ReferenceEquals(mesh.MaterialOverlay, lit.Wash))
                mesh.MaterialOverlay = lit.Own;
            _lit.Remove(mesh);
        }
        _gone.Clear();
    }

    private static ShaderMaterial NewPair()
    {
        ShaderMaterial wash = Pass(line: false);
        wash.NextPass = Pass(line: true);
        return wash;
    }

    private static void SetBoth(ShaderMaterial wash, StringName name, Variant value)
    {
        wash.SetShaderParameter(name, value);
        ((ShaderMaterial)wash.NextPass).SetShaderParameter(name, value);
    }

    private void Light(Node node, float strength)
    {
        if (node.Name == s_flashName) return;
        if (node is MeshInstance3D { Mesh: { } mesh } instance && mesh.GetSurfaceCount() > 0)
        {
            ShaderMaterial? morphing = Morphing(instance, mesh);
            if (!_lit.TryGetValue(instance, out Lit? lit) || lit.Morphs != morphing is not null)
            {
                Material? own = lit is null ? instance.MaterialOverlay : lit.Own;
                _lit[instance] = lit = new Lit
                {
                    Own = own,
                    Morphs = morphing is not null,
                    Wash = morphing is null ? _shared! : NewPair(),
                };
            }
            lit.Pass = _pass;
            if (morphing is not null)
            {
                SetBoth(lit.Wash, Strength, strength);
                SetBoth(lit.Wash, MorphAmount, morphing.GetShaderParameter(MorphAmount));
            }
            if (!ReferenceEquals(instance.MaterialOverlay, lit.Wash))
                instance.MaterialOverlay = lit.Wash;
        }
        int count = node.GetChildCount();
        for (int i = 0; i < count; i++) Light(node.GetChild(i), strength);
    }

    /// <summary>The material that says how far this mesh is between two frames, or null when it does not blend any.</summary>
    private static ShaderMaterial? Morphing(MeshInstance3D instance, Mesh mesh)
        => mesh is ArrayMesh array && (array.SurfaceGetFormat(0) & Mesh.ArrayFormat.FormatCustom0) != 0
            && (instance.MaterialOverride ?? instance.GetSurfaceOverrideMaterial(0) ?? mesh.SurfaceGetMaterial(0)) is ShaderMaterial shown
            && shown.GetShaderParameter(MorphAmount).VariantType != Variant.Type.Nil ? shown : null;
}

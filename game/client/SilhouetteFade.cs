using VortexArena.Formats.Materials;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Godot;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Client;

/// <summary>
/// Fades one character as a single flat shape: skin, eyes, hat, cape and the gun in its hand together, with none
/// of the layers under the surface showing. See <see cref="SilhouetteFadeShaderGen"/> for how.
///
/// <para>The skins are shared by every player who wears them, so each surface gets a duplicate of its material
/// for as long as the fade lasts, and its own material back afterwards. Whatever else replaces a material in the
/// meantime (the warpzone halves, a changed skin) is noticed on the next frame and duplicated in turn.</para>
/// </summary>
internal sealed class SilhouetteFade
{
    // Parameters are read and written every frame: keep the names as StringNames.
    private static readonly StringName MorphAmount = "morph_amount";
    private static readonly StringName AlbedoTex = "albedo_tex";
    private static readonly StringName Cutoff = "cutoff";
    private static readonly StringName CutoutAlpha = "cutout_alpha";

    private sealed class Faded
    {
        public required Material Source;
        public required Material Colour;
        public ShaderMaterial? Depth;
        public bool Morphs;
    }

    private sealed class Part
    {
        public Material?[] Original = System.Array.Empty<Material?>(); // [0] MaterialOverride, [i + 1] surface i
        public Faded?[] Now = System.Array.Empty<Faded?>();
        public Mesh? Mesh;
        public bool DrivesTransparency;
        public float OwnTransparency, ForcedTransparency = -1f;
        public int Pass;
    }

    private readonly Dictionary<MeshInstance3D, Part> _parts = new();
    private readonly List<MeshInstance3D> _gone = new();
    private readonly ConditionalWeakTable<Material, Faded> _bySource = new();
    private readonly ConditionalWeakTable<Material, Faded> _byColour = new();
    private Node3D? _body;
    private int _pass;

    /// <summary>
    /// Once a frame. <paramref name="alpha"/> of 1 (or no body) gives everything back. The body's own meshes already
    /// carry the alpha (<see cref="PlayerModel.ApplyAlpha"/>); anything else under it, such as the held gun, gets it here.
    /// </summary>
    public void Drive(Node3D? body, PlayerModel? model, float alpha)
    {
        if (alpha >= 0.999f) body = null;
        if (!ReferenceEquals(body, _body))
        {
            ReleaseAll();
            _body = body;
        }
        if (body is null)
        {
            if (_parts.Count != 0) ReleaseAll();
            return;
        }

        _pass++;
        Hold(body, model, Mathf.Clamp(1f - alpha, 0f, 1f));
        foreach (var (mesh, part) in _parts)
            if (part.Pass != _pass) _gone.Add(mesh);
        FlushGone();
    }

    private void ReleaseAll()
    {
        foreach (MeshInstance3D mesh in _parts.Keys) _gone.Add(mesh);
        FlushGone();
        _bySource.Clear(); // the next fade copies the skins as they are by then
    }

    private void FlushGone()
    {
        foreach (MeshInstance3D mesh in _gone)
            if (!GodotObject.IsInstanceValid(mesh) || Restore(mesh, _parts[mesh]))
                _parts.Remove(mesh);
        _gone.Clear();
    }

    private void Hold(Node node, PlayerModel? model, float transparency)
    {
        // The flash is additive, swaps its materials every shot and is over in a tenth of a second.
        if (node.Name == s_flashName) return;
        if (node is MeshInstance3D { Mesh: { } mesh } instance)
        {
            if (!_parts.TryGetValue(instance, out Part? part))
                _parts[instance] = part = new Part { DrivesTransparency = model is null || !model.OwnsAlphaOf(instance) };
            part.Pass = _pass;
            Dress(instance, mesh, part);
            if (part.DrivesTransparency)
            {
                float now = instance.Transparency;
                if (now != part.ForcedTransparency) part.OwnTransparency = now;
                part.ForcedTransparency = Mathf.Max(part.OwnTransparency, transparency);
                if (now != part.ForcedTransparency)
                {
                    instance.Transparency = part.ForcedTransparency;
                    part.ForcedTransparency = instance.Transparency; // as the engine stored it
                }
            }
        }
        int count = node.GetChildCount();
        for (int i = 0; i < count; i++) Hold(node.GetChild(i), model, transparency);
    }

    private static readonly StringName s_flashName = MuzzleFlashModel.NodeName;

    private void Dress(MeshInstance3D instance, Mesh mesh, Part part)
    {
        int surfaces = mesh.GetSurfaceCount();
        if (part.Now.Length != surfaces + 1 || !ReferenceEquals(part.Mesh, mesh))
        {
            // Another mesh in the same node: its surfaces have nothing to do with what was saved.
            if (part.Mesh is not null) Restore(instance, part);
            part.Original = new Material?[surfaces + 1];
            part.Now = new Faded?[surfaces + 1];
            part.Mesh = mesh;
        }

        Material? whole = instance.MaterialOverride;
        if (whole is not null)
        {
            if (Wear(part, 0, whole, whole, mesh, 0) is { } worn) instance.MaterialOverride = worn;
            return;
        }
        part.Now[0] = null;
        for (int i = 0; i < surfaces; i++)
        {
            Material? own = instance.GetSurfaceOverrideMaterial(i);
            Material? shown = own ?? mesh.SurfaceGetMaterial(i);
            if (shown is not null && Wear(part, i + 1, own, shown, mesh, i) is { } worn)
                instance.SetSurfaceOverrideMaterial(i, worn);
        }
    }

    /// <summary>The material to put on, or null when the slot already has it.</summary>
    private Material? Wear(Part part, int slot, Material? own, Material shown, Mesh mesh, int surface)
    {
        if (part.Now[slot] is { } now && ReferenceEquals(now.Colour, shown))
        {
            // The skin moves between its lit and unlit shaders with the lights around it.
            if (now.Source is ShaderMaterial skin && !ReferenceEquals(skin.Shader, ((ShaderMaterial)now.Colour).Shader))
                ((ShaderMaterial)now.Colour).Shader = skin.Shader;
            if (now.Morphs)
            {
                Variant amount = ((ShaderMaterial)now.Source).GetShaderParameter(MorphAmount);
                ((ShaderMaterial)now.Colour).SetShaderParameter(MorphAmount, amount);
                now.Depth?.SetShaderParameter(MorphAmount, amount);
            }
            return null;
        }
        // Somebody restored a duplicate it had saved while the fade was on: take the original behind it.
        if (_byColour.TryGetValue(shown, out Faded? known))
        {
            part.Original[slot] = known.Source;
            part.Now[slot] = known;
            return null;
        }
        part.Original[slot] = own;
        Faded faded = FadedOf(shown, mesh, surface);
        part.Now[slot] = faded;
        return faded.Colour;
    }

    private Faded FadedOf(Material source, Mesh mesh, int surface)
    {
        if (_bySource.TryGetValue(source, out Faded? known) && GodotObject.IsInstanceValid(known.Colour))
            return known;

        var colour = (Material)source.Duplicate();
        bool blended;
        ShaderMaterial? depth = null;
        bool morphs = false;
        if (source is BaseMaterial3D plain)
        {
            bool cutout = plain.Transparency == BaseMaterial3D.TransparencyEnum.AlphaScissor;
            blended = plain.NoDepthTest || plain.BlendMode != BaseMaterial3D.BlendModeEnum.Mix
                || plain.Transparency is BaseMaterial3D.TransparencyEnum.Alpha or BaseMaterial3D.TransparencyEnum.AlphaDepthPrePass;
            if (!blended)
            {
                depth = DepthPass(plain.CullMode switch
                {
                    BaseMaterial3D.CullModeEnum.Disabled => SilhouetteFadeShaderGen.Cull.Disabled,
                    BaseMaterial3D.CullModeEnum.Front => SilhouetteFadeShaderGen.Cull.Front,
                    _ => SilhouetteFadeShaderGen.Cull.Back,
                }, cutout);
                if (cutout)
                {
                    if (plain.AlbedoTexture is { } texture) depth.SetShaderParameter(AlbedoTex, texture);
                    depth.SetShaderParameter(Cutoff, plain.AlphaScissorThreshold);
                    depth.SetShaderParameter(CutoutAlpha, plain.AlbedoColor.A);
                }
            }
        }
        else if (source is ShaderMaterial { Shader: { } shader } custom)
        {
            string code = shader.Code;
            blended = SilhouetteFadeShaderGen.BlendsByItself(code);
            morphs = mesh is ArrayMesh array && (array.SurfaceGetFormat(surface) & Mesh.ArrayFormat.FormatCustom0) != 0
                && custom.GetShaderParameter(MorphAmount).VariantType != Variant.Type.Nil;
            if (!blended)
            {
                float cutoff = SilhouetteFadeShaderGen.CutoffOf(code);
                depth = DepthPass(SilhouetteFadeShaderGen.CullOf(code), cutoff > 0f);
                if (cutoff > 0f)
                {
                    depth.SetShaderParameter(AlbedoTex, custom.GetShaderParameter(AlbedoTex));
                    depth.SetShaderParameter(Cutoff, cutoff);
                }
            }
            if (morphs) depth?.SetShaderParameter(MorphAmount, custom.GetShaderParameter(MorphAmount));
        }
        else
        {
            blended = true;
        }

        colour.RenderPriority = blended ? SilhouetteFadeShaderGen.BlendedPriority : SilhouetteFadeShaderGen.ColourPriority;
        if (depth is not null)
        {
            // Passes the material already had (a glow, an outline) stay in the chain, on top of the skin.
            if (source.NextPass is { } next)
            {
                var after = (Material)next.Duplicate();
                after.RenderPriority = SilhouetteFadeShaderGen.BlendedPriority;
                depth.NextPass = after;
            }
            colour.NextPass = depth;
        }
        var faded = new Faded { Source = source, Colour = colour, Depth = depth, Morphs = morphs };
        _bySource.AddOrUpdate(source, faded);
        _byColour.AddOrUpdate(colour, faded);
        return faded;
    }

    internal static ShaderMaterial DepthPass(SilhouetteFadeShaderGen.Cull cull, bool cutout)
        => new() { Shader = SilhouetteFadeShader.For(cull, cutout), RenderPriority = SilhouetteFadeShaderGen.DepthPriority };

    /// <summary>Give a mesh its own materials back. False when something else is on it for the moment (the clipped
    /// half in a warpzone), which will put this fade's duplicate back when it lets go: ask again next frame.</summary>
    private static bool Restore(MeshInstance3D instance, Part part)
    {
        bool done = true;
        for (int slot = 0; slot < part.Now.Length; slot++)
        {
            if (part.Now[slot] is not { } worn) continue;
            Material? current = slot == 0 ? instance.MaterialOverride
                : slot - 1 < instance.GetSurfaceOverrideMaterialCount() ? instance.GetSurfaceOverrideMaterial(slot - 1) : null;
            if (!ReferenceEquals(current, worn.Colour))
            {
                // A duplicate of this fade's duplicate carries its priority.
                done &= current is null || current.RenderPriority is < SilhouetteFadeShaderGen.DepthPriority or > SilhouetteFadeShaderGen.BlendedPriority;
                continue;
            }
            if (slot == 0) instance.MaterialOverride = part.Original[0];
            else instance.SetSurfaceOverrideMaterial(slot - 1, part.Original[slot]);
            part.Now[slot] = null;
        }
        if (part.DrivesTransparency && part.ForcedTransparency >= 0f && instance.Transparency == part.ForcedTransparency)
            instance.Transparency = part.OwnTransparency;
        part.ForcedTransparency = -1f;
        return done;
    }
}

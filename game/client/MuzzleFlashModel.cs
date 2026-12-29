using System;
using VortexArena.Common.Presentation;
using Godot;
using VortexArena.Game.Loaders;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>One Xonotic muzzle_flash slot per held weapon, shared behavior for both perspectives.</summary>
internal sealed class MuzzleFlashModel
{
    /// <summary>Node name reserved for reused muzzle-flash meshes (excluded from player CsqcModelEffects walks).</summary>
    internal const string NodeName = "MuzzleFlash";

    /// <summary>The four discrete MD3 frames Xonotic's W_MuzzleFlash_Model displays (frame 2, 4, 6, 8).</summary>
    internal static readonly int[] SequenceFrames = { 2, 4, 6, 8 };

    public Node3D? Current { get; private set; }

    /// <summary>The scene node owned by this flash controller (including the hidden reused mesh between shots)
    /// so viewmodel material passes always skip its additive material overrides.</summary>
    internal Node3D? OwnedNode => _reusedMesh ?? Current;

    private MeshInstance3D? _reusedMesh;
    private ArrayMesh?[]? _frames;
    private bool _active;
    private bool _firstPerson;
    private bool _viewFxApplied;
    private int _step;
    private float _timer;

    public void Clear()
    {
        _active = false;
        _frames = null;
        if (_reusedMesh is not null && GodotObject.IsInstanceValid(_reusedMesh))
        {
            _reusedMesh.Visible = false;
            if (ReferenceEquals(Current, _reusedMesh))
                return;
        }
        if (Current is not null && GodotObject.IsInstanceValid(Current))
        {
            Current.Hide();
            Current.QueueFree();
        }
        Current = null;
    }

    /// <summary>Detach and free any persistent flash node (call before returning a weapon to a shared pool or tearing down).</summary>
    public void Dispose()
    {
        _active = false;
        _frames = null;
        _viewFxApplied = false;
        if (_reusedMesh is not null && GodotObject.IsInstanceValid(_reusedMesh))
        {
            _reusedMesh.Visible = false;
            if (_reusedMesh.GetParent() is { } parent && GodotObject.IsInstanceValid(parent))
                parent.RemoveChild(_reusedMesh);
            _reusedMesh.QueueFree();
        }
        if (Current is not null && !ReferenceEquals(Current, _reusedMesh) && GodotObject.IsInstanceValid(Current))
        {
            Current.Hide();
            Current.QueueFree();
        }
        _reusedMesh = null;
        Current = null;
    }

    public void Play(Node3D socket, Func<string, Node3D?>? factory, string modelPath, bool firstPerson,
        Func<string, ArrayMesh?[]?>? framesFactory = null)
    {
        if (string.IsNullOrEmpty(modelPath)) return;

        // Fast zero-alloc path: reuse one persistent MeshInstance3D cycling through the 4 shared cached
        // static MD3 frame ArrayMeshes (frames 2, 4, 6, 8) with a pure-C# timer — eliminates per-shot
        // ModelAnimator creation, 4x Vulkan vertex-buffer uploads, Tween/Callable allocations, and QueueFree.
        ArrayMesh?[]? frames = framesFactory?.Invoke(modelPath);
        if (frames is { Length: >= 4 } && frames[0] is { } frame0)
        {
            if (Current is not null && !ReferenceEquals(Current, _reusedMesh) && GodotObject.IsInstanceValid(Current))
            {
                Current.Hide();
                Current.QueueFree();
            }

            if (_reusedMesh is null || !GodotObject.IsInstanceValid(_reusedMesh) || _reusedMesh.IsQueuedForDeletion())
            {
                _reusedMesh = new MeshInstance3D
                {
                    Name = NodeName,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                };
                _viewFxApplied = false;
                socket.AddChild(_reusedMesh);
            }
            else if (_reusedMesh.GetParent() != socket)
            {
                if (_reusedMesh.GetParent() is { } oldParent && GodotObject.IsInstanceValid(oldParent))
                    oldParent.RemoveChild(_reusedMesh);
                socket.AddChild(_reusedMesh);
            }

            _reusedMesh.Position = new Vector3(5f, 0f, 0f);
            _reusedMesh.Basis = Coords.EntityBasis(new NVec3(0f, 0f, VisualRandom.Muzzle.Range(0f, 360f) /* [T65] the replayable stream: same roll in every render */), modelPath);
            _reusedMesh.Scale = Vector3.One * 0.75f;
            _reusedMesh.Mesh = frame0;
            ApplyMeshFlashMaterial(_reusedMesh, firstPerson, 0.75f);
            if (firstPerson && !_viewFxApplied)
            {
                ViewModelRenderFx.Apply(_reusedMesh);
                _viewFxApplied = true;
            }
            _reusedMesh.Visible = true;
            Current = _reusedMesh;
            _frames = frames;
            _firstPerson = firstPerson;
            _step = 0;
            _timer = 0.02f;
            _active = true;
            return;
        }

        if (factory is null) return;
        Clear();
        Node3D? flashNode = factory(modelPath);
        if (flashNode is null) return;

        // W_MuzzleFlash_Model_AttachToShotorg uses local '5 0 0' and a random Quake roll.
        // Both the attachment and the MD3 use model +X forward. A Godot Z rotation tips the
        // flash sideways instead of spinning it around the barrel.
        flashNode.Position = new Vector3(5f, 0f, 0f);
        flashNode.Basis = Coords.EntityBasis(new NVec3(0f, 0f, VisualRandom.Muzzle.Range(0f, 360f) /* [T65] the replayable stream: same roll in every render */), modelPath);
        flashNode.Scale = Vector3.One * 0.75f;

        socket.AddChild(flashNode);
        Current = flashNode;

        // QC W_MuzzleFlash_Model sets frame = 2, alpha = 0.75 and the first think at time + 0.02; each
        // W_MuzzleFlash_Model_Think then does frame += 2, scale *= 0.5, alpha -= 0.25 and re-thinks 0.05 s later,
        // removing the flash once alpha reaches 0 — three thinks, at +0.02, +0.07 and +0.12 s.
        if (flashNode is ModelAnimator seedAnim)
            seedAnim.SetRawFrame(2);
        ApplyFlashMaterialFx(flashNode, firstPerson);
        if (firstPerson) ViewModelRenderFx.Apply(flashNode);
        SetFlashAlpha(flashNode, 0.75f);

        Tween tween = flashNode.CreateTween();
        tween.SetProcessMode(Tween.TweenProcessMode.Idle);

        for (int step = 1; step <= 3; step++)
        {
            float targetScale = 0.75f * MathF.Pow(0.5f, step);
            float targetAlpha = 0.75f - step * 0.25f; // 0.50, 0.25, 0
            bool last = step >= 3;
            int targetFrame = 2 + step * 2; // 4, 6, 8 (QC: flash.frame += 2 each think)
            tween.TweenCallback(Callable.From(() =>
            {
                if (!GodotObject.IsInstanceValid(flashNode)) return;
                flashNode.Scale = Vector3.One * targetScale;
                if (flashNode is ModelAnimator flashAnim)
                {
                    flashAnim.SetRawFrame(targetFrame);
                    ApplyFlashMaterialFx(flashNode, firstPerson);
                }
                SetFlashAlpha(flashNode, targetAlpha);
                if (last)
                {
                    flashNode.QueueFree();
                    if (ReferenceEquals(Current, flashNode))
                        Current = null;
                }
            })).SetDelay(step == 1 ? 0.02f : 0.05f);
        }
    }

    /// <summary>Advance the zero-alloc flash sequence timer (steps at +0.02s, +0.07s, +0.12s matching QC).</summary>
    public void Tick(float dt)
    {
        if (!_active)
            return;
        if (_reusedMesh is null || !GodotObject.IsInstanceValid(_reusedMesh) || _frames is null)
        {
            _active = false;
            return;
        }
        _timer -= dt;
        if (_timer > 0f)
            return;

        while (_active && _timer <= 0f)
        {
            _step++;
            if (_step >= 3)
            {
                _active = false;
                _reusedMesh.Visible = false;
                if (ReferenceEquals(Current, _reusedMesh))
                    Current = null;
                return;
            }
            _timer += 0.05f;
        }

        // Apply only the final reached step for this frame (step 1: 0.375/0.50, step 2: 0.1875/0.25).
        float targetScale = _step == 1 ? 0.375f : 0.1875f;
        float targetAlpha = _step == 1 ? 0.50f : 0.25f;
        _reusedMesh.Scale = Vector3.One * targetScale;
        if (_frames[_step] is { } nextMesh)
            _reusedMesh.Mesh = nextMesh;
        ApplyMeshFlashMaterial(_reusedMesh, _firstPerson, targetAlpha);
    }

    // Cached additive unshaded materials weakly keyed by the SOURCE Material object so live gunshots reuse
    // the exact same Material + Vulkan PSO while private AssetSystems (legacy matches / private replays) never
    // have their flash materials + textures pinned across sessions.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        Material,
        System.Collections.Generic.Dictionary<(bool FirstPerson, int AlphaQ), BaseMaterial3D>> s_flashMats = new();

    internal static void InvalidateMaterialCaches() => s_flashMats.Clear();

    internal static void ForgetMaterial(Material source, System.Collections.Generic.ICollection<Resource>? into = null)
    {
        if (!s_flashMats.TryGetValue(source, out var variants))
            return;
        s_flashMats.Remove(source);
        foreach (BaseMaterial3D ov in variants.Values)
        {
            if (!GodotObject.IsInstanceValid(ov))
                continue;
            if (into is not null)
                into.Add(ov);
            else if (ov.GetReferenceCount() <= 1)
                ov.Dispose();
        }
        variants.Clear();
    }

    private static BaseMaterial3D? GetOrCreateFlashMat(Material source, bool firstPerson, float alpha)
    {
        int alphaQ = System.Math.Clamp((int)MathF.Round(alpha * 100f), 0, 100);
        var variants = s_flashMats.GetOrCreateValue(source);
        var key = (firstPerson, alphaQ);
        if (variants.TryGetValue(key, out BaseMaterial3D? cached) && GodotObject.IsInstanceValid(cached))
            return cached;

        BaseMaterial3D ov;
        if (source is BaseMaterial3D bm)
            ov = (BaseMaterial3D)bm.Duplicate();
        else if (source is ShaderMaterial sm
            && sm.GetShaderParameter(PlayerSkinShader.AlbedoUniform).AsGodotObject() is Texture2D albedo)
            ov = new StandardMaterial3D { AlbedoTexture = albedo };
        else
            return null;

        ov.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;  // EF_FULLBRIGHT
        ov.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
        ov.BlendMode = BaseMaterial3D.BlendModeEnum.Add;            // EF_ADDITIVE
        // Only viewmodel attachments bypass world depth. Walls must occlude remote shots.
        ov.NoDepthTest = firstPerson;
        Color c = ov.AlbedoColor;
        ov.AlbedoColor = new Color(c.R, c.G, c.B, alphaQ * 0.01f);
        if (variants.Count < 32)
            variants[key] = ov;
        return ov;
    }

    internal static void ApplyMeshFlashMaterial(MeshInstance3D mi, bool firstPerson, float alpha)
    {
        if (mi.Mesh is not { } mesh)
            return;
        mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
        int surfaces = mesh.GetSurfaceCount();
        for (int i = 0; i < surfaces; i++)
        {
            Material? source = mesh.SurfaceGetMaterial(i);
            if (source is not null && GetOrCreateFlashMat(source, firstPerson, alpha) is { } ov)
                mi.SetSurfaceOverrideMaterial(i, ov);
            else
                mi.SetSurfaceOverrideMaterial(i, null);
        }
    }

    /// <summary>
    /// Apply EF_ADDITIVE (blend mode additive) + EF_FULLBRIGHT (unshaded) to every surface of the flash node —
    /// faithful to Base <c>EF_ADDITIVE | EF_FULLBRIGHT</c> on the muzzle flash model entity. Walks all
    /// <see cref="MeshInstance3D"/> descendants, reusing pooled surface materials so the shared mesh is not mutated.
    /// </summary>
    internal static void ApplyFlashMaterialFx(Node node, bool firstPerson, float alpha = 0.75f)
    {
        if (node is MeshInstance3D mi)
            ApplyMeshFlashMaterial(mi, firstPerson, alpha);
        int count = node.GetChildCount();
        for (int i = 0; i < count; i++)
            ApplyFlashMaterialFx(node.GetChild(i), firstPerson, alpha);
    }

    /// <summary>
    /// Set the alpha on every surface material of the flash node (reusing cached alpha-bucketed additive materials).
    /// </summary>
    internal static void SetFlashAlpha(Node node, float alpha)
    {
        if (node is MeshInstance3D mi && mi.Mesh is { } mesh)
        {
            int surfaces = mesh.GetSurfaceCount();
            for (int i = 0; i < surfaces; i++)
            {
                if (mi.GetSurfaceOverrideMaterial(i) is BaseMaterial3D cur && mesh.SurfaceGetMaterial(i) is { } src)
                {
                    if (GetOrCreateFlashMat(src, cur.NoDepthTest, alpha) is { } ov)
                        mi.SetSurfaceOverrideMaterial(i, ov);
                }
            }
        }
        int count = node.GetChildCount();
        for (int i = 0; i < count; i++)
            SetFlashAlpha(node.GetChild(i), alpha);
    }
}

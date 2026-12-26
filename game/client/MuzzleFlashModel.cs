using VortexArena.Common.Presentation;
using Godot;
using VortexArena.Game.Loaders;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>One Xonotic muzzle_flash slot per held weapon, shared behavior for both perspectives.</summary>
internal sealed class MuzzleFlashModel
{
    public Node3D? Current { get; private set; }

    public void Clear()
    {
        if (Current is not null && GodotObject.IsInstanceValid(Current))
        {
            Current.Hide();
            Current.QueueFree();
        }
        Current = null;
    }

    public void Play(Node3D socket, Func<string, Node3D?>? factory, string modelPath, bool firstPerson)
    {
        if (factory is null || string.IsNullOrEmpty(modelPath)) return;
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
        // Every step acts on THIS flash node (captured), never on the Current field: at the Machinegun's
        // 0.1 s refire the next shot replaces the flash while this fade is still running, and a fade that read
        // the field shrank and freed the NEW flash 0.05 s after it appeared (playtest #64 — the machinegun flash
        // flickered tiny or vanished on sustained fire). Freeing a flash also stops its node-bound tween.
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
                // Advance MD3 flash frame: flash.md3=30 frames, uziflash.md3=14; SetRawFrame clamps safely.
                if (flashNode is ModelAnimator flashAnim)
                {
                    flashAnim.SetRawFrame(targetFrame);
                    // The animator can rebuild the mesh surfaces when switching frames.
                    ApplyFlashMaterialFx(flashNode, firstPerson);
                }
                SetFlashAlpha(flashNode, targetAlpha);
                if (last)
                {
                    flashNode.QueueFree();
                    if (ReferenceEquals(Current, flashNode))
                        Current = null;
                }
            })).SetDelay(step == 1 ? 0.02f : 0.05f); // SetDelay is relative to the previous step
        }
    }

    // Cached additive unshaded materials keyed by (sourceMaterialId, firstPerson, quantizedAlphaBucket) so
    // live gunshots reuse the exact same Material + Vulkan PSO instead of duplicating a StandardMaterial3D
    // on every shot and every fade step.
    private static readonly System.Collections.Generic.Dictionary<(ulong SourceId, bool FirstPerson, int AlphaQ), BaseMaterial3D> s_flashMats = new();

    private static BaseMaterial3D? GetOrCreateFlashMat(Material source, bool firstPerson, float alpha)
    {
        int alphaQ = System.Math.Clamp((int)MathF.Round(alpha * 100f), 0, 100);
        var key = (source.GetInstanceId(), firstPerson, alphaQ);
        if (s_flashMats.TryGetValue(key, out BaseMaterial3D? cached) && GodotObject.IsInstanceValid(cached))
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
        if (s_flashMats.Count < 128)
            s_flashMats[key] = ov;
        return ov;
    }

    /// <summary>
    /// Apply EF_ADDITIVE (blend mode additive) + EF_FULLBRIGHT (unshaded) to every surface of the flash node —
    /// faithful to Base <c>EF_ADDITIVE | EF_FULLBRIGHT</c> on the muzzle flash model entity. Walks all
    /// <see cref="MeshInstance3D"/> descendants, reusing pooled surface materials so the shared mesh is not mutated.
    /// </summary>
    internal static void ApplyFlashMaterialFx(Node node, bool firstPerson, float alpha = 0.75f)
    {
        if (node is MeshInstance3D mi && mi.Mesh is { } mesh)
        {
            mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
            int surfaces = mesh.GetSurfaceCount();
            for (int i = 0; i < surfaces; i++)
            {
                Material? source = mesh.SurfaceGetMaterial(i);
                if (source is null)
                    continue;
                if (GetOrCreateFlashMat(source, firstPerson, alpha) is { } ov)
                    mi.SetSurfaceOverrideMaterial(i, ov);
            }
        }
        foreach (Node child in node.GetChildren())
            ApplyFlashMaterialFx(child, firstPerson, alpha);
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
        foreach (Node child in node.GetChildren())
            SetFlashAlpha(child, alpha);
    }
}

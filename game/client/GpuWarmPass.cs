using VortexArena.Formats.Materials;
using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Client;

/// <summary>
/// The offscreen GPU pipeline warm pass (planning/PERFORMANCE_REPORT.md §1.1 Plan A2). Godot compiles a material's
/// shader + render pipeline lazily on its FIRST draw — so the first rocket / explosion / gib / projectile of a
/// match hitches while the GPU stalls compiling. This parents one hidden instance of every runtime-created
/// material family into a tiny isolated 64×64 <see cref="SubViewport"/> (its OWN <c>World3D</c>, so nothing
/// touches the main scene — no visible flash) and lets it render for a few frames, forcing those compiles up
/// front. The first real effect in play then hits a warm pipeline.
///
/// The warm instances reference the SAME cached materials/meshes real spawns use (the A1 resource caches in
/// <see cref="EffectSystem"/> / <see cref="ProjectileRenderer"/>), so a single render frame compiles the exact
/// pipelines play will need. Self-managing: it counts a few rendered frames (one to let the one-shot particles
/// emit + draw, a couple to flush) then frees itself — and with it the SubViewport and every warm instance. The
/// cached Resources survive (the live renderers hold their own references); only this pass's extra refs drop.
/// </summary>
public partial class GpuWarmPass : Node
{
    // Frames to keep the warm viewport alive: frame 1 renders all meshes/models/materials and triggers one-shot
    // particle emission; frame 2 renders emitted particles; frame 3 ensures the separate render thread finishes
    // flushing every compiled PSO before gameplay snapshot 1 starts.
    private int _framesLeft = 3;

    // [T65] Warm passes in the tree, process-wide.
    private static int s_live;

    /// <summary>[T65] True while a warm pass is rendering. A video capture waits for this before its seek.</summary>
    public static bool AnyRunning => s_live > 0;

    public override void _EnterTree() => s_live++;

    private List<Node3D> _instances = new();
    private readonly System.Threading.Tasks.TaskCompletionSource<bool> _doneTcs =
        new(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once this warm pass finishes rendering (or immediately if empty/headless).</summary>
    public System.Threading.Tasks.Task Completion => _doneTcs.Task;

    /// <summary>
    /// Build + run a warm pass under <paramref name="parent"/>. Gathers warm instances from the effect and
    /// projectile renderers and renders them offscreen for a few frames. No-op-safe when a subsystem is null or
    /// has nothing to warm (a missing particle atlas / empty catalog simply yields fewer nodes). Call once at
    /// map load, AFTER <see cref="EffectSystem.Warmup"/> / <see cref="ProjectileRenderer.WarmupTrails"/> (which
    /// populate the resource caches this renders).
    /// </summary>
    public static GpuWarmPass Run(Node parent, EffectSystem? effects, ProjectileRenderer? projectiles,
        IReadOnlyList<Node3D>? extra = null)
    {
        var pass = new GpuWarmPass { Name = "GpuWarmPass" };
        // Headless (dedicated server / CI): there is no GPU and no pipelines to warm, and the dummy renderer
        // must not be handed a SubViewport render job. Gather nothing so _Ready drops the pass immediately.
        if (DisplayServer.GetName() != "headless")
        {
            // Gather the instances before entering the tree; building them is pure CPU (uses the populated caches).
            if (effects is not null) pass._instances.AddRange(effects.BuildWarmupInstances());
            if (projectiles is not null) pass._instances.AddRange(projectiles.BuildWarmupInstances());
            // (engine-perf 2026-06-16) Caller-supplied warm instances — e.g. the map-item / pickup MD3 models the
            // host builds from the AssetLoader + item registry (NetGame.BuildItemWarmupInstances). Warmed alongside
            // the effect/projectile families so an item first-seen mid-match doesn't compile its pipeline that frame.
            // Also warm a 1-instance MultiMesh for each unique item mesh so ClientWorld.Batch's instanced item
            // draws (with their exact normal/gloss/emission/PlayerSkinShader materials & vertex layouts) never
            // compile a SURFACE pipeline on snapshot 1.
            if (extra is not null)
            {
                pass._instances.AddRange(extra);
                AddExtraMultiMeshWarmups(extra, pass._instances);
            }

            // Warm the two shared Tier 1 packed-dlight unshaded shaders during load so the first dynamic light
            // of a match never triggers a synchronous shader compile stall mid-fight.
            if (DisplayFramebuffer.Active)
                pass._instances.AddRange(BuildDlightTier1WarmupInstances());
            pass._instances.Add(FakeShadowRenderer.BuildWarmupInstance());
        }
        parent.AddChild(pass);
        return pass;
    }

    /// <summary>Append per-item MultiMesh PSO warmups, Tier-1 packed-dlight/WorldMegaBatch/skinned/MultiMesh
    /// warmups, and the fake-shadow MultiMesh warmup into a caller-managed unified <see cref="WarmNodes"/> list.</summary>
    internal static void AppendExtraMultiMeshAndTier1Warmups(
        IReadOnlyList<Node3D> itemInstances,
        List<Node3D> dst,
        bool portalGunExpected = false)
    {
        if (DisplayServer.GetName() == "headless")
            return;
        if (itemInstances is not null && itemInstances.Count > 0)
            AddExtraMultiMeshWarmups(itemInstances, dst);
        if (DisplayFramebuffer.Active)
            dst.AddRange(BuildDlightTier1WarmupInstances(portalGunExpected));
        else if (portalGunExpected)
            dst.AddRange(BuildPortalGunWarmupInstances());
        dst.Add(FakeShadowRenderer.BuildWarmupInstance());
    }

    /// <summary>Build warmup meshes for the Portal Gun's waiting-disc shader and rimmed portal window shader.
    /// Called only when the Portal Gun is expected to be usable in the match.</summary>
    internal static List<Node3D> BuildPortalGunWarmupInstances()
    {
        WorldTint.EnsureRegistered();
        var waiting = PortalDiscRenderer.BuildWarmupInstance();
        var rimMat = new ShaderMaterial { Shader = PortalRenderer.SharedPortalShaderForWarmup };
        rimMat.SetShaderParameter("gun_rim", new Vector3(1f, 0.045f, 0.012f));
        var linked = new MeshInstance3D
        {
            Name = "WarmPortalGunRimWindow",
            Mesh = new QuadMesh { Size = Vector2.One * (2 * Common.Gameplay.PortalAperture.Radius) },
            MaterialOverride = rimMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        return new List<Node3D>(2) { waiting, linked };
    }

    private static void AddExtraMultiMeshWarmups(IReadOnlyList<Node3D> extra, List<Node3D> dst)
    {
        var seen = new HashSet<(Mesh Mesh, Material? Override)>();
        var seenGhostFmt = new HashSet<(ulong Format, GeometryInstance3D.ShadowCastingSetting CastShadow)>();
        var seenFadeKey = new HashSet<(ulong Format, ulong MatKey, GeometryInstance3D.ShadowCastingSetting CastShadow)>();
        var seenDuotoneKey = new HashSet<(ulong Format, ulong MatId, GeometryInstance3D.ShadowCastingSetting CastShadow)>();
        StandardMaterial3D? ghostFlatMat = null;
        int idx = 0;
        void Walk(Node n)
        {
            if (n is MeshInstance3D mi && mi.Mesh is { } mesh && mi.Transparency <= 0.001f)
            {
                Material? ov = mi.MaterialOverride;
                int surfCount = mesh.GetSurfaceCount();
                if (ov is null && surfCount == 1)
                    ov = mi.GetSurfaceOverrideMaterial(0);
                if (seen.Add((mesh, ov)))
                {
                    var mm = new MultiMesh
                    {
                        TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                        Mesh = mesh,
                        InstanceCount = 1,
                        VisibleInstanceCount = 1,
                    };
                    mm.SetInstanceTransform(0, Transform3D.Identity);
                    dst.Add(new MultiMeshInstance3D
                    {
                        Name = $"WarmItemMM_{idx++}",
                        Multimesh = mm,
                        MaterialOverride = ov,
                        CastShadow = mi.CastShadow,
                    });
                    if (mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.Off)
                    {
                        dst.Add(new MultiMeshInstance3D
                        {
                            Name = $"WarmItemMMNoShad_{idx++}",
                            Multimesh = mm,
                            MaterialOverride = ov,
                            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                        });
                    }
                }

                // Warm per-instance ghost-flat silhouettes (ClientWorld.DriveItemGhostFx: unshaded
                // MaterialOverride + Transparency=0.55) AND translucent fade states on the ACTUAL pickup mesh
                // vertex formats (exact ArrayFormat + CastShadow + surface shader/material), eliminating the
                // mid-match cw.csqc SYNC[surface+2] compile when the first pickup becomes a respawn ghost.
                if (mesh is ArrayMesh am && surfCount > 0)
                {
                    bool needGhost = false;
                    bool needFade = false;
                    bool needDuotone = false;
                    for (int s = 0; s < surfCount; s++)
                    {
                        ulong fmt = (ulong)am.SurfaceGetFormat(s);
                        if (seenGhostFmt.Add((fmt, mi.CastShadow)))
                            needGhost = true;
                        Material? smat = ov ?? mi.GetSurfaceOverrideMaterial(s) ?? mesh.SurfaceGetMaterial(s);
                        if (smat is not null)
                        {
                            ulong matKey = smat is ShaderMaterial sm && sm.Shader is not null
                                ? sm.Shader.GetInstanceId()
                                : smat.GetInstanceId();
                            if (seenFadeKey.Add((fmt, matKey, mi.CastShadow)))
                                needFade = true;
                            if (smat is BaseMaterial3D srcStd && !srcStd.EmissionEnabled
                                && seenDuotoneKey.Add((fmt, srcStd.GetInstanceId(), mi.CastShadow)))
                                needDuotone = true;
                        }
                    }
                    if (needGhost)
                    {
                        ghostFlatMat ??= new StandardMaterial3D
                        {
                            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                            BlendMode = BaseMaterial3D.BlendModeEnum.Mix,
                            AlbedoColor = new Color(0f, 0f, 0f, 1f),
                        };
                        dst.Add(new MeshInstance3D
                        {
                            Name = $"WarmItemGhostFlat_{idx++}",
                            Mesh = mesh,
                            MaterialOverride = ghostFlatMat,
                            Transparency = 0.55f,
                            CastShadow = mi.CastShadow,
                        });
                    }
                    if (needFade)
                    {
                        var fadeMi = new MeshInstance3D
                        {
                            Name = $"WarmItemFade_{idx++}",
                            Mesh = mesh,
                            MaterialOverride = mi.MaterialOverride,
                            Transparency = 0.55f,
                            CastShadow = mi.CastShadow,
                        };
                        if (mi.MaterialOverride is null)
                        {
                            for (int s = 0; s < surfCount; s++)
                                if (mi.GetSurfaceOverrideMaterial(s) is { } sov)
                                    fadeMi.SetSurfaceOverrideMaterial(s, sov);
                        }
                        dst.Add(fadeMi);
                    }
                    if (needDuotone)
                    {
                        // Match ClientWorld.DuotoneVariant: enabling EmissionEnabled on a non-emissive
                        // BaseMaterial3D pickup surface creates a distinct StandardMaterial3D shader key.
                        var duoMi = new MeshInstance3D
                        {
                            Name = $"WarmItemDuotone_{idx++}",
                            Mesh = mesh,
                            CastShadow = mi.CastShadow,
                        };
                        var duoFadeMi = new MeshInstance3D
                        {
                            Name = $"WarmItemDuotoneFade_{idx++}",
                            Mesh = mesh,
                            Transparency = 0.55f,
                            CastShadow = mi.CastShadow,
                        };
                        for (int s = 0; s < surfCount; s++)
                        {
                            Material? smat = ov ?? mi.GetSurfaceOverrideMaterial(s) ?? mesh.SurfaceGetMaterial(s);
                            if (smat is BaseMaterial3D srcStd && !srcStd.EmissionEnabled)
                            {
                                var dup = (BaseMaterial3D)srcStd.Duplicate();
                                dup.EmissionEnabled = true;
                                dup.Emission = Colors.White;
                                dup.EmissionEnergyMultiplier = 0.35f;
                                duoMi.SetSurfaceOverrideMaterial(s, dup);
                                duoFadeMi.SetSurfaceOverrideMaterial(s, dup);
                            }
                            else if (smat is not null)
                            {
                                duoMi.SetSurfaceOverrideMaterial(s, smat);
                                duoFadeMi.SetSurfaceOverrideMaterial(s, smat);
                            }
                        }
                        dst.Add(duoMi);
                        dst.Add(duoFadeMi);
                    }
                }
            }
            int cc = n.GetChildCount();
            for (int i = 0; i < cc; i++)
                Walk(n.GetChild(i));
        }
        for (int i = 0; i < extra.Count; i++)
            Walk(extra[i]);
    }

    private static List<Node3D> BuildDlightTier1WarmupInstances(bool portalGunExpected = false)
    {
        var list = new List<Node3D>(16);
        var quad = new QuadMesh { Size = new Vector2(8f, 8f) };

        // 1. Plain unskinned world + player skin Tier-1 shaders (opaque + alpha fade + shadow-casting + no-tangent/tangent layouts).
        var worldMat = new ShaderMaterial { Shader = Loaders.LightmapShader.UnshadedShader };
        var skinMat = new ShaderMaterial { Shader = Loaders.PlayerSkinShader.UnshadedShader };
        var skinShadedMat = new ShaderMaterial { Shader = Loaders.PlayerSkinShader.Shader };
        var morphMat = new ShaderMaterial { Shader = Loaders.Md3MorphShader.Shader };
        var noTangentTri = BuildTinyModelTriangle(withTangent: false);
        var tangentTri = BuildTinyModelTriangle(withTangent: true);
        var md3MorphTri = BuildTinyMd3MorphTriangle();
        list.Add(new MeshInstance3D { Name = "WarmDlightWorld", Mesh = quad, MaterialOverride = worldMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmDlightSkin", Mesh = quad, MaterialOverride = skinMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmDlightSkinShadow", Mesh = tangentTri, MaterialOverride = skinMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmDlightSkinNoTan", Mesh = noTangentTri, MaterialOverride = skinMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmDlightSkinAlpha", Mesh = tangentTri, MaterialOverride = skinMat, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmDlightSkinAlphaShadow", Mesh = tangentTri, MaterialOverride = skinMat, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmDlightSkinNoTanAlpha", Mesh = noTangentTri, MaterialOverride = skinMat, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmDlightSkinNoTanAlphaShadow", Mesh = noTangentTri, MaterialOverride = skinMat, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmSkinShaded", Mesh = tangentTri, MaterialOverride = skinShadedMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        // GPU vertex-morph meshes (ModelAnimator.ApplyFrameGpu: CTF flags, g_strength/g_invincible 30-frame
        // powerups, animated MD3 props) carry CUSTOM0/CUSTOM1 RgbaFloat attributes; warm both opaque and
        // translucent fade/ghost states (CastShadow On and Off) on that exact layout.
        list.Add(new MeshInstance3D { Name = "WarmMd3Morph", Mesh = md3MorphTri, MaterialOverride = morphMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmMd3MorphNoShad", Mesh = md3MorphTri, MaterialOverride = morphMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmMd3MorphAlpha", Mesh = md3MorphTri, MaterialOverride = morphMat, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmMd3MorphAlphaNoShad", Mesh = md3MorphTri, MaterialOverride = morphMat, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmMd3MorphSkinUnshaded", Mesh = md3MorphTri, MaterialOverride = skinMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmMd3MorphSkinAlpha", Mesh = md3MorphTri, MaterialOverride = skinMat, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmMd3MorphSkinShaded", Mesh = md3MorphTri, MaterialOverride = skinShadedMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });

        // Warpzone-straddling clip shaders (WarpzoneModels.cs) + live portal window shader (PortalRenderer.cs):
        // warming these during load eliminates the SYNC[surface] compile hitch the first time a player or bot
        // straddles a warpzone or fires the Portal Gun mid-match.
        bool warmPortals = PortalRenderer.ActiveMapHasPortals || portalGunExpected;
        if (warmPortals)
        {
            var portalMat = new ShaderMaterial { Shader = PortalRenderer.SharedPortalShaderForWarmup };
            var fixedCamMat = new ShaderMaterial { Shader = PortalRenderer.FixedCameraShaderForWarmup };
            var warpSkinMat = new ShaderMaterial { Shader = Loaders.PlayerSkinShader.GetWarpClipShader(unshaded: true) };
            var warpMorphMat = new ShaderMaterial { Shader = Loaders.Md3MorphShader.WarpClipShader };
            list.Add(new MeshInstance3D { Name = "WarmPortalShader", Mesh = quad, MaterialOverride = portalMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            list.Add(new MeshInstance3D { Name = "WarmFixedCameraShader", Mesh = quad, MaterialOverride = fixedCamMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            list.Add(new MeshInstance3D { Name = "WarmWarpSkinTan", Mesh = tangentTri, MaterialOverride = warpSkinMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
            list.Add(new MeshInstance3D { Name = "WarmWarpSkinNoTan", Mesh = noTangentTri, MaterialOverride = warpSkinMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
            list.Add(new MeshInstance3D { Name = "WarmWarpSkinNoShad", Mesh = tangentTri, MaterialOverride = warpSkinMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            list.Add(new MeshInstance3D { Name = "WarmWarpMd3Morph", Mesh = md3MorphTri, MaterialOverride = warpMorphMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        }
        if (portalGunExpected)
            list.AddRange(BuildPortalGunWarmupInstances());

        // The depth pass under a fading third-person body (SilhouetteFade): one per culling mode and vertex layout.
        foreach (VortexArena.Formats.Materials.SilhouetteFadeShaderGen.Cull cull in new[] { VortexArena.Formats.Materials.SilhouetteFadeShaderGen.Cull.Back, VortexArena.Formats.Materials.SilhouetteFadeShaderGen.Cull.Disabled })
            foreach (bool cutout in new[] { false, true })
            {
                ShaderMaterial depth = SilhouetteFade.DepthPass(cull, cutout);
                string name = $"WarmSilhouette{cull}{(cutout ? "Cut" : "")}";
                list.Add(new MeshInstance3D { Name = name + "Tan", Mesh = tangentTri, MaterialOverride = depth, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
                list.Add(new MeshInstance3D { Name = name + "NoTan", Mesh = noTangentTri, MaterialOverride = depth, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
                list.Add(new MeshInstance3D { Name = name + "Morph", Mesh = md3MorphTri, MaterialOverride = depth, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            }

        // The light on the player who killed you (KillerHighlight).
        foreach (bool line in new[] { false, true })
        {
            ShaderMaterial pass = KillerHighlight.Pass(line);
            pass.SetShaderParameter(KillerHighlight.Strength, 0.01f);
            string name = line ? "WarmKillerLine" : "WarmKillerWash";
            list.Add(new MeshInstance3D { Name = name + "Tan", Mesh = tangentTri, MaterialOverride = pass, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            list.Add(new MeshInstance3D { Name = name + "NoTan", Mesh = noTangentTri, MaterialOverride = pass, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            list.Add(new MeshInstance3D { Name = name + "Morph", Mesh = md3MorphTri, MaterialOverride = pass, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        }

        // 1b. CsqcModelEffects + ghost-item flat material variants (including CastShadow=On and GPU Md3Morph
        //     layout used by 30-frame Strength/Invincible respawn ghosts) + ClientWorld.DuotoneVariant /
        //     AssetSystem.BuildPlainMaterial / WireCompanions variants (matching LinearWithMipmapsAnisotropic,
        //     RoughnessTexture Grayscale _gloss, EmissionTexture Add _glow, MetallicTexture Grayscale _reflect,
        //     and ShaderCompiler AlphaScissor/Alpha/CullDisabled) + MuzzleFlash additive textures.
        // Do not synchronously Dispose() warm1x1 after CreateFromImage under thread_model=2.
        Image warm1x1 = Image.CreateFromData(1, 1, false, Image.Format.Rgba8, new byte[] { 255, 255, 255, 255 });
        ImageTexture warmTex = ImageTexture.CreateFromImage(warm1x1);
        const BaseMaterial3D.TextureFilterEnum aniso = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic;
        var flatGhost = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, BlendMode = BaseMaterial3D.BlendModeEnum.Mix };
        var stdAdd = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, BlendMode = BaseMaterial3D.BlendModeEnum.Add, CullMode = BaseMaterial3D.CullModeEnum.Disabled, DisableReceiveShadows = true };
        var stdAddTex = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, BlendMode = BaseMaterial3D.BlendModeEnum.Add, AlbedoTexture = warmTex, TextureFilter = aniso };
        var stdAddTexNoDepth = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, BlendMode = BaseMaterial3D.BlendModeEnum.Add, NoDepthTest = true, AlbedoTexture = warmTex, TextureFilter = aniso };
        var stdNoDepth = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true };
        var stdEmission = new StandardMaterial3D { EmissionEnabled = true, Emission = new Color(0.5f, 0.5f, 0.5f), EmissionEnergyMultiplier = 1f };
        var stdNormEmiss = new StandardMaterial3D { NormalEnabled = true, EmissionEnabled = true, Emission = new Color(0.5f, 0.5f, 0.5f), EmissionEnergyMultiplier = 1f };
        var stdPlain = new StandardMaterial3D();
        var stdPlainNorm = new StandardMaterial3D { NormalEnabled = true };
        var stdTexPlain = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso };
        var stdTexNorm = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, NormalEnabled = true, NormalTexture = warmTex };
        var stdTexGloss = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, RoughnessTexture = warmTex, RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Roughness = 1.0f };
        var stdTexNormGloss = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, NormalEnabled = true, NormalTexture = warmTex, RoughnessTexture = warmTex, RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Roughness = 1.0f };
        var stdTexEmiss = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, EmissionEnabled = true, Emission = new Color(0.5f, 0.5f, 0.5f), EmissionEnergyMultiplier = 0.35f };
        var stdTexEmissMap = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, EmissionEnabled = true, Emission = Colors.Black, EmissionTexture = warmTex, EmissionEnergyMultiplier = 1f };
        var stdTexGlossEmiss = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, RoughnessTexture = warmTex, RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Roughness = 1.0f, EmissionEnabled = true, Emission = new Color(0.5f, 0.5f, 0.5f), EmissionEnergyMultiplier = 0.35f };
        var stdTexGlossEmissMap = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, RoughnessTexture = warmTex, RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Roughness = 1.0f, EmissionEnabled = true, Emission = Colors.Black, EmissionTexture = warmTex, EmissionEnergyMultiplier = 1f };
        var stdTexNormEmiss = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, NormalEnabled = true, NormalTexture = warmTex, EmissionEnabled = true, Emission = new Color(0.5f, 0.5f, 0.5f), EmissionEnergyMultiplier = 0.35f };
        var stdTexNormEmissMap = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, NormalEnabled = true, NormalTexture = warmTex, EmissionEnabled = true, Emission = Colors.Black, EmissionTexture = warmTex, EmissionEnergyMultiplier = 1f };
        var stdTexNormGlossEmiss = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, NormalEnabled = true, NormalTexture = warmTex, RoughnessTexture = warmTex, RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Roughness = 1.0f, EmissionEnabled = true, Emission = new Color(0.5f, 0.5f, 0.5f), EmissionEnergyMultiplier = 0.35f };
        var stdTexNormGlossEmissMap = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, NormalEnabled = true, NormalTexture = warmTex, RoughnessTexture = warmTex, RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Roughness = 1.0f, EmissionEnabled = true, Emission = Colors.Black, EmissionTexture = warmTex, EmissionEnergyMultiplier = 1f };
        var stdTexReflect = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, MetallicTexture = warmTex, MetallicTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Metallic = 1.0f, MetallicSpecular = 0.8f, Roughness = 0.25f };
        var stdTexNormReflect = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, NormalEnabled = true, NormalTexture = warmTex, MetallicTexture = warmTex, MetallicTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Metallic = 1.0f, MetallicSpecular = 0.8f, Roughness = 0.25f };
        var stdTexNormReflectEmissMap = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, NormalEnabled = true, NormalTexture = warmTex, EmissionEnabled = true, Emission = Colors.Black, EmissionTexture = warmTex, EmissionEnergyMultiplier = 1f, MetallicTexture = warmTex, MetallicTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Metallic = 1.0f, MetallicSpecular = 0.8f, Roughness = 0.25f };
        var stdTexFullReflect = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, NormalEnabled = true, NormalTexture = warmTex, RoughnessTexture = warmTex, RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Roughness = 1.0f, EmissionEnabled = true, Emission = Colors.Black, EmissionTexture = warmTex, MetallicTexture = warmTex, MetallicTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Metallic = 1.0f, MetallicSpecular = 0.8f };
        var stdTexFullReflectEmiss = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, NormalEnabled = true, NormalTexture = warmTex, RoughnessTexture = warmTex, RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Roughness = 1.0f, EmissionEnabled = true, Emission = new Color(0.5f, 0.5f, 0.5f), EmissionEnergyMultiplier = 0.35f, MetallicTexture = warmTex, MetallicTextureChannel = BaseMaterial3D.TextureChannel.Grayscale, Metallic = 1.0f, MetallicSpecular = 0.8f };
        var stdTexAlphaScissor = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor, AlphaScissorThreshold = 0.5f, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        var stdTexAlpha = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        var stdTexUnshaded = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded };
        var stdTexUnshadedNoCull = new StandardMaterial3D { AlbedoTexture = warmTex, TextureFilter = aniso, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        list.Add(new MeshInstance3D { Name = "WarmDefaultUntextured", Mesh = noTangentTri, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmDefaultUntexturedNoShad", Mesh = noTangentTri, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmFlatGhostOpaque", Mesh = noTangentTri, MaterialOverride = flatGhost, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmFlatGhostOpaqueShadow", Mesh = noTangentTri, MaterialOverride = flatGhost, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmFlatGhostAlpha", Mesh = noTangentTri, MaterialOverride = flatGhost, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmFlatGhostAlphaShadow", Mesh = noTangentTri, MaterialOverride = flatGhost, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmFlatGhostTanAlpha", Mesh = tangentTri, MaterialOverride = flatGhost, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmFlatGhostTanAlphaShadow", Mesh = tangentTri, MaterialOverride = flatGhost, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmFlatGhostMorphOpaque", Mesh = md3MorphTri, MaterialOverride = flatGhost, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmFlatGhostMorphAlpha", Mesh = md3MorphTri, MaterialOverride = flatGhost, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmFlatGhostMorphAlphaNoShad", Mesh = md3MorphTri, MaterialOverride = flatGhost, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdAdd", Mesh = noTangentTri, MaterialOverride = stdAdd, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdAddTex", Mesh = noTangentTri, MaterialOverride = stdAddTex, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdAddTexNoDepth", Mesh = noTangentTri, MaterialOverride = stdAddTexNoDepth, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmCylindricLine", Mesh = quad, MaterialOverride = stdAdd, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdNoDepth", Mesh = noTangentTri, MaterialOverride = stdNoDepth, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdEmission", Mesh = noTangentTri, MaterialOverride = stdEmission, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdEmissionAlpha", Mesh = noTangentTri, MaterialOverride = stdEmission, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdEmissionAlphaNoShad", Mesh = noTangentTri, MaterialOverride = stdEmission, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdNormEmission", Mesh = tangentTri, MaterialOverride = stdNormEmiss, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdNormEmissionAlpha", Mesh = tangentTri, MaterialOverride = stdNormEmiss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdNormEmissionAlphaNoShad", Mesh = tangentTri, MaterialOverride = stdNormEmiss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        // Plain & textured StandardMaterial3D pickup/prop/duotone/despawn transparency variants
        // (ClientWorld.DriveCsqcModelHooks SetTreeTransparency + DuotoneVariant + deferred ModelAnimator):
        list.Add(new MeshInstance3D { Name = "WarmStdPlainAlpha", Mesh = noTangentTri, MaterialOverride = stdPlain, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdPlainAlphaNoShad", Mesh = noTangentTri, MaterialOverride = stdPlain, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdPlainNormAlpha", Mesh = tangentTri, MaterialOverride = stdPlainNorm, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdPlainNormAlphaNoShad", Mesh = tangentTri, MaterialOverride = stdPlainNorm, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexPlain", Mesh = noTangentTri, MaterialOverride = stdTexPlain, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexPlainAlpha", Mesh = noTangentTri, MaterialOverride = stdTexPlain, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexPlainAlphaNoShad", Mesh = noTangentTri, MaterialOverride = stdTexPlain, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexPlainMorph", Mesh = md3MorphTri, MaterialOverride = stdTexPlain, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexPlainMorphAlpha", Mesh = md3MorphTri, MaterialOverride = stdTexPlain, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNorm", Mesh = tangentTri, MaterialOverride = stdTexNorm, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormAlpha", Mesh = tangentTri, MaterialOverride = stdTexNorm, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormAlphaNoShad", Mesh = tangentTri, MaterialOverride = stdTexNorm, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexEmiss", Mesh = noTangentTri, MaterialOverride = stdTexEmiss, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexEmissAlpha", Mesh = noTangentTri, MaterialOverride = stdTexEmiss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexEmissAlphaNoShad", Mesh = noTangentTri, MaterialOverride = stdTexEmiss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexEmissMap", Mesh = noTangentTri, MaterialOverride = stdTexEmissMap, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexEmissMapAlpha", Mesh = noTangentTri, MaterialOverride = stdTexEmissMap, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexEmissMapAlphaNoShad", Mesh = noTangentTri, MaterialOverride = stdTexEmissMap, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexGlossEmiss", Mesh = noTangentTri, MaterialOverride = stdTexGlossEmiss, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexGlossEmissAlpha", Mesh = noTangentTri, MaterialOverride = stdTexGlossEmiss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexGlossEmissMap", Mesh = noTangentTri, MaterialOverride = stdTexGlossEmissMap, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexGlossEmissMapAlpha", Mesh = noTangentTri, MaterialOverride = stdTexGlossEmissMap, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormEmiss", Mesh = tangentTri, MaterialOverride = stdTexNormEmiss, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormEmissAlpha", Mesh = tangentTri, MaterialOverride = stdTexNormEmiss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormEmissAlphaNoShad", Mesh = tangentTri, MaterialOverride = stdTexNormEmiss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormEmissMap", Mesh = tangentTri, MaterialOverride = stdTexNormEmissMap, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormEmissMapAlpha", Mesh = tangentTri, MaterialOverride = stdTexNormEmissMap, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormEmissMapAlphaNoShad", Mesh = tangentTri, MaterialOverride = stdTexNormEmissMap, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexGloss", Mesh = noTangentTri, MaterialOverride = stdTexGloss, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexGlossAlpha", Mesh = noTangentTri, MaterialOverride = stdTexGloss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormGloss", Mesh = tangentTri, MaterialOverride = stdTexNormGloss, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormGlossAlpha", Mesh = tangentTri, MaterialOverride = stdTexNormGloss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormGlossAlphaNoShad", Mesh = tangentTri, MaterialOverride = stdTexNormGloss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormGlossEmiss", Mesh = tangentTri, MaterialOverride = stdTexNormGlossEmiss, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormGlossEmissAlpha", Mesh = tangentTri, MaterialOverride = stdTexNormGlossEmiss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormGlossEmissAlphaNoShad", Mesh = tangentTri, MaterialOverride = stdTexNormGlossEmiss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormGlossEmissMap", Mesh = tangentTri, MaterialOverride = stdTexNormGlossEmissMap, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormGlossEmissMapAlpha", Mesh = tangentTri, MaterialOverride = stdTexNormGlossEmissMap, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormGlossEmissMapAlphaNoShad", Mesh = tangentTri, MaterialOverride = stdTexNormGlossEmissMap, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexReflect", Mesh = noTangentTri, MaterialOverride = stdTexReflect, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexReflectAlpha", Mesh = noTangentTri, MaterialOverride = stdTexReflect, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormReflect", Mesh = tangentTri, MaterialOverride = stdTexNormReflect, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormReflectAlpha", Mesh = tangentTri, MaterialOverride = stdTexNormReflect, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormReflectEmissMap", Mesh = tangentTri, MaterialOverride = stdTexNormReflectEmissMap, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexNormReflectEmissMapAlpha", Mesh = tangentTri, MaterialOverride = stdTexNormReflectEmissMap, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexFullReflect", Mesh = tangentTri, MaterialOverride = stdTexFullReflect, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexFullReflectAlpha", Mesh = tangentTri, MaterialOverride = stdTexFullReflect, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexFullReflectAlphaNoShad", Mesh = tangentTri, MaterialOverride = stdTexFullReflect, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexFullReflectEmiss", Mesh = tangentTri, MaterialOverride = stdTexFullReflectEmiss, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexFullReflectEmissAlpha", Mesh = tangentTri, MaterialOverride = stdTexFullReflectEmiss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexAlphaScissor", Mesh = noTangentTri, MaterialOverride = stdTexAlphaScissor, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexAlphaScissorFade", Mesh = noTangentTri, MaterialOverride = stdTexAlphaScissor, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdTexAlpha", Mesh = noTangentTri, MaterialOverride = stdTexAlpha, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexUnshaded", Mesh = noTangentTri, MaterialOverride = stdTexUnshaded, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexUnshadedFade", Mesh = noTangentTri, MaterialOverride = stdTexUnshaded, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexUnshadedNoCull", Mesh = noTangentTri, MaterialOverride = stdTexUnshadedNoCull, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdTexUnshadedNoCullFade", Mesh = noTangentTri, MaterialOverride = stdTexUnshadedNoCull, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });

        // 2. Skinned PlayerSkinShader PSO variants (tangent + no-tangent, opaque + transparent fade,
        //    shadow on & off, unshaded + shaded, plus double-sided alpha-scissor hair like pyriahair) —
        //    Vulkan keys skinning + tangent vertex attributes separately, so warming real 1-bone Skeleton3D
        //    meshes prevents synchronous SURFACE compiles on first sight or corpse/spawn-shield fade.
        var skelMeshNoTan = BuildTinySkinnedTriangle(withTangent: false);
        var skelMeshTan = BuildTinySkinnedTriangle(withTangent: true);
        var skelHairMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor,
            AlphaScissorThreshold = 0.5f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
        };
        var skelHairBlendMat = new StandardMaterial3D
        {
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            NormalEnabled = true,
        };
        var skel = new Skeleton3D { Name = "WarmDlightSkel" };
        skel.AddBone("root");
        skel.SetBoneRest(0, Transform3D.Identity);
        Skin skin = skel.CreateSkinFromRestTransforms();
        void AddSkinnedWarm(string name, ArrayMesh mesh, Material mat, float transparency, GeometryInstance3D.ShadowCastingSetting shadow)
        {
            var mi = new MeshInstance3D
            {
                Name = name,
                Mesh = mesh,
                Skin = skin,
                MaterialOverride = mat,
                Transparency = transparency,
                CastShadow = shadow,
            };
            skel.AddChild(mi);
            mi.Skeleton = mi.GetPathTo(skel);
        }
        AddSkinnedWarm("WarmSkinnedTanOpaque", skelMeshTan, skinMat, 0f, GeometryInstance3D.ShadowCastingSetting.On);
        AddSkinnedWarm("WarmSkinnedTanNoShadow", skelMeshTan, skinMat, 0f, GeometryInstance3D.ShadowCastingSetting.Off);
        AddSkinnedWarm("WarmSkinnedTanAlpha", skelMeshTan, skinMat, 0.5f, GeometryInstance3D.ShadowCastingSetting.Off);
        AddSkinnedWarm("WarmSkinnedTanAlphaShadow", skelMeshTan, skinMat, 0.5f, GeometryInstance3D.ShadowCastingSetting.On);
        AddSkinnedWarm("WarmSkinnedTanShaded", skelMeshTan, skinShadedMat, 0f, GeometryInstance3D.ShadowCastingSetting.On);
        AddSkinnedWarm("WarmSkinnedOpaque", skelMeshNoTan, skinMat, 0f, GeometryInstance3D.ShadowCastingSetting.On);
        AddSkinnedWarm("WarmSkinnedAlpha", skelMeshNoTan, skinMat, 0.5f, GeometryInstance3D.ShadowCastingSetting.Off);
        AddSkinnedWarm("WarmSkinnedAlphaShadow", skelMeshNoTan, skinMat, 0.5f, GeometryInstance3D.ShadowCastingSetting.On);
        // Player Forge characters have shaders of their own: three kinds of cover.
        bool forge = Loaders.ForgeSkinShader.Installed();
        if (forge)
            foreach (Shader shader in Loaders.PlayerSkinShader.ForgeShaders(clip: false))
            {
                var forgeMat = new ShaderMaterial { Shader = shader };
                AddSkinnedWarm("WarmForge", skelMeshTan, forgeMat, 0f, GeometryInstance3D.ShadowCastingSetting.On);
                AddSkinnedWarm("WarmForgeNoShad", skelMeshTan, forgeMat, 0f, GeometryInstance3D.ShadowCastingSetting.Off);
                AddSkinnedWarm("WarmForgeAlpha", skelMeshTan, forgeMat, 0.5f, GeometryInstance3D.ShadowCastingSetting.Off);
                AddSkinnedWarm("WarmForgeAlphaShadow", skelMeshTan, forgeMat, 0.5f, GeometryInstance3D.ShadowCastingSetting.On);
            }
        AddSkinnedWarm("WarmSkinnedHairOpaque", skelMeshNoTan, skelHairMat, 0f, GeometryInstance3D.ShadowCastingSetting.On);
        AddSkinnedWarm("WarmSkinnedHairAlpha", skelMeshNoTan, skelHairMat, 0.5f, GeometryInstance3D.ShadowCastingSetting.On);
        AddSkinnedWarm("WarmSkinnedHairAlphaNoShad", skelMeshNoTan, skelHairMat, 0.5f, GeometryInstance3D.ShadowCastingSetting.Off);
        AddSkinnedWarm("WarmSkinnedHairBlend", skelMeshNoTan, skelHairBlendMat, 0f, GeometryInstance3D.ShadowCastingSetting.On);
        AddSkinnedWarm("WarmSkinnedHairBlendAlpha", skelMeshNoTan, skelHairBlendMat, 0.5f, GeometryInstance3D.ShadowCastingSetting.On);
        AddSkinnedWarm("WarmSkinnedHairBlendTan", skelMeshTan, skelHairBlendMat, 0f, GeometryInstance3D.ShadowCastingSetting.On);
        AddSkinnedWarm("WarmSkinnedHairBlendTanAlpha", skelMeshTan, skelHairBlendMat, 0.5f, GeometryInstance3D.ShadowCastingSetting.On);
        AddSkinnedWarm("WarmSkinnedFlatGhostTan", skelMeshTan, flatGhost, 0.55f, GeometryInstance3D.ShadowCastingSetting.Off);
        AddSkinnedWarm("WarmSkinnedFlatGhostNoTan", skelMeshNoTan, flatGhost, 0.55f, GeometryInstance3D.ShadowCastingSetting.Off);
        if (warmPortals)
        {
            var warpSkinMat = new ShaderMaterial { Shader = Loaders.PlayerSkinShader.GetWarpClipShader(unshaded: true) };
            AddSkinnedWarm("WarmWarpSkinnedTan", skelMeshTan, warpSkinMat, 0f, GeometryInstance3D.ShadowCastingSetting.On);
            AddSkinnedWarm("WarmWarpSkinnedTanNoShad", skelMeshTan, warpSkinMat, 0f, GeometryInstance3D.ShadowCastingSetting.Off);
            AddSkinnedWarm("WarmWarpSkinnedTanAlpha", skelMeshTan, warpSkinMat, 0.5f, GeometryInstance3D.ShadowCastingSetting.Off);
            if (forge)
                foreach (Shader shader in Loaders.PlayerSkinShader.ForgeShaders(clip: true))
                    AddSkinnedWarm("WarmWarpForge", skelMeshTan, new ShaderMaterial { Shader = shader }, 0f, GeometryInstance3D.ShadowCastingSetting.On);
            AddSkinnedWarm("WarmWarpSkinnedNoTan", skelMeshNoTan, warpSkinMat, 0f, GeometryInstance3D.ShadowCastingSetting.On);
        }
        list.Add(skel);

        // 3. MultiMesh instanced PSO variants (ClientWorld.Batch + Legacy StaticModelBatch + ShellCasings/Gibs
        //    fading MultiMesh with UseColors=true) — instanced draws compile distinct Vulkan pipelines for each
        //    vertex layout, instance-color flag, and shadow-casting setting.
        var stdOpaque = new StandardMaterial3D();
        var stdAlpha = new StandardMaterial3D { Transparency = BaseMaterial3D.TransparencyEnum.Alpha };
        var stdAlphaVertexColor = new StandardMaterial3D
        {
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            VertexColorUseAsAlbedo = true,
        };
        list.Add(BuildTinyMultiMesh("WarmMM_Skin", quad, skinMat, GeometryInstance3D.ShadowCastingSetting.Off));
        list.Add(BuildTinyMultiMesh("WarmMM_SkinTanShadow", tangentTri, skinMat, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_SkinNoTanShadow", noTangentTri, skinMat, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdOpaque", quad, stdOpaque, GeometryInstance3D.ShadowCastingSetting.Off));
        list.Add(BuildTinyMultiMesh("WarmMM_StdShadow", tangentTri, stdOpaque, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdNoTanShadow", noTangentTri, stdOpaque, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdEmissShadow", noTangentTri, stdEmission, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdNormEmissShadow", tangentTri, stdNormEmiss, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdEmissOff", noTangentTri, stdEmission, GeometryInstance3D.ShadowCastingSetting.Off));
        list.Add(BuildTinyMultiMesh("WarmMM_StdNormEmissOff", tangentTri, stdNormEmiss, GeometryInstance3D.ShadowCastingSetting.Off));
        // Textured StandardMaterial3D MultiMesh variants (ClientWorld.Batch + DuotoneVariant weapon pickups/props).
        list.Add(BuildTinyMultiMesh("WarmMM_StdTexPlain", noTangentTri, stdTexPlain, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdTexNorm", tangentTri, stdTexNorm, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdTexEmiss", noTangentTri, stdTexEmiss, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdTexNormEmiss", tangentTri, stdTexNormEmiss, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdTexNormGloss", tangentTri, stdTexNormGloss, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdTexNormGlossEmiss", tangentTri, stdTexNormGlossEmiss, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdTexNormGlossEmissMap", tangentTri, stdTexNormGlossEmissMap, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdTexFullReflect", tangentTri, stdTexFullReflect, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdTexAlphaScissor", noTangentTri, stdTexAlphaScissor, GeometryInstance3D.ShadowCastingSetting.On));
        list.Add(BuildTinyMultiMesh("WarmMM_StdTexUnshaded", noTangentTri, stdTexUnshaded, GeometryInstance3D.ShadowCastingSetting.Off));
        list.Add(BuildTinyMultiMesh("WarmMM_StdAlpha", quad, stdAlpha, GeometryInstance3D.ShadowCastingSetting.Off));
        list.Add(BuildTinyMultiMesh("WarmMM_StdAlphaColorTan", tangentTri, stdAlphaVertexColor, GeometryInstance3D.ShadowCastingSetting.Off, useColors: true));
        list.Add(BuildTinyMultiMesh("WarmMM_StdAlphaColorNoTan", noTangentTri, stdAlphaVertexColor, GeometryInstance3D.ShadowCastingSetting.Off, useColors: true));
        if (ShellCasings.GetWarmupFadeShader(Loaders.PlayerSkinShader.Shader) is { } casingFadeSh)
        {
            var casingFadeMat = new ShaderMaterial { Shader = casingFadeSh };
            list.Add(BuildTinyMultiMesh("WarmMM_CasingFadeTan", tangentTri, casingFadeMat, GeometryInstance3D.ShadowCastingSetting.Off, useColors: true));
            list.Add(BuildTinyMultiMesh("WarmMM_CasingFadeNoTan", noTangentTri, casingFadeMat, GeometryInstance3D.ShadowCastingSetting.Off, useColors: true));
        }

        // 3c. Per-instance CSQC item ghost silhouette (unshaded StandardMaterial3D + MeshInstance3D.Transparency),
        //     duotone weapon-pickup emission variants, and fading skin-shader MeshInstance3Ds so the first
        //     picked-up ghost item or weapon pickup in live combat never triggers cw.csqc SYNC[surface+2].
        var ghostFlatMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            BlendMode = BaseMaterial3D.BlendModeEnum.Mix,
            AlbedoColor = new Color(0f, 0f, 0f, 1f),
        };
        list.Add(new MeshInstance3D { Name = "WarmCsqcGhostFlatTan", Mesh = tangentTri, MaterialOverride = ghostFlatMat, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmCsqcGhostFlatNoTan", Mesh = noTangentTri, MaterialOverride = ghostFlatMat, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmCsqcGhostFlatTanOff", Mesh = tangentTri, MaterialOverride = ghostFlatMat, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmCsqcGhostFlatNoTanOff", Mesh = noTangentTri, MaterialOverride = ghostFlatMat, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmMd3MorphGhostFlat", Mesh = md3MorphTri, MaterialOverride = ghostFlatMat, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmCsqcDuotoneEmitTan", Mesh = tangentTri, MaterialOverride = stdTexNormEmiss, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmCsqcDuotoneEmitNoTan", Mesh = noTangentTri, MaterialOverride = stdTexEmiss, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmCsqcDuotoneFadeTan", Mesh = tangentTri, MaterialOverride = stdTexNormEmiss, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmCsqcDuotoneFadeNoTan", Mesh = noTangentTri, MaterialOverride = stdTexEmiss, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        var fadeSkinMat = new ShaderMaterial { Shader = Loaders.PlayerSkinShader.Shader };
        list.Add(new MeshInstance3D { Name = "WarmCsqcSkinFadeTan", Mesh = tangentTri, MaterialOverride = fadeSkinMat, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmCsqcSkinFadeNoTan", Mesh = noTangentTri, MaterialOverride = fadeSkinMat, Transparency = 0.5f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });

        // 4. Every map-registered Tier-1 shader (WorldMegaBatch Texture2DArray buckets + LightmapShader variants)
        //    on a 1-triangle mesh carrying the matching world vertex layout (pos + norm + tangent + uv + uv2 + color,
        //    plus CUSTOM0/CUSTOM1 RgbaFloat for WorldMegaBatch so Vulkan compiles the exact live vertex-input PSO).
        var uniqueShaders = new List<Shader>(16);
        DpDynamicLightBuffer.CollectUniqueDlightShaders(uniqueShaders);
        ArrayMesh? worldTri = null;
        ArrayMesh? megaWorldTri = null;
        var warmedShaders = new HashSet<Shader>();
        if (uniqueShaders.Count > 0)
        {
            worldTri = BuildTinyWorldTriangle();
            megaWorldTri = BuildTinyMegaWorldTriangle();
            for (int i = 0; i < uniqueShaders.Count; i++)
            {
                Shader sh = uniqueShaders[i];
                if (ReferenceEquals(sh, Loaders.LightmapShader.UnshadedShader)
                    || ReferenceEquals(sh, Loaders.PlayerSkinShader.UnshadedShader))
                    continue;
                warmedShaders.Add(sh);
                ArrayMesh tri = Loaders.WorldMegaBatch.IsMegaBatchShader(sh) ? megaWorldTri : worldTri;
                list.Add(new MeshInstance3D
                {
                    Name = $"WarmTrackedTier1_{i}",
                    Mesh = tri,
                    MaterialOverride = new ShaderMaterial { Shader = sh },
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                });
            }
        }

        // 5. All unique non-MegaBatch world cell materials (glass, waterfall, scrolling glows, alpha-tested foliage,
        //    vertex-lit / Q3-stage shaders): PVS-culled cells never render at spawn, so without warming their unique
        //    materials up front the first corner turned onto a glass/water/foliage cell triggers sync PSO compiles.
        var cells = ShadowSettings.WorldCells();
        var seenStdMat = new HashSet<ulong>();
        int cellWarmIdx = 0;
        for (int ci = 0; ci < cells.Count; ci++)
        {
            if (cells[ci] is not MeshInstance3D { Mesh: ArrayMesh cellMesh } cellMi)
                continue;
            int sc = cellMesh.GetSurfaceCount();
            for (int s = 0; s < sc; s++)
            {
                Material? mat = cellMesh.SurfaceGetMaterial(s);
                if (mat is null) continue;
                if (mat is ShaderMaterial sm)
                {
                    Shader? sh = sm.Shader;
                    if (sh is null || !warmedShaders.Add(sh)) continue;
                    worldTri ??= BuildTinyWorldTriangle();
                    megaWorldTri ??= BuildTinyMegaWorldTriangle();
                    ArrayMesh tri = Loaders.WorldMegaBatch.IsMegaBatchShader(sh) ? megaWorldTri : worldTri;
                    list.Add(new MeshInstance3D
                    {
                        Name = $"WarmWorldCellSh_{cellWarmIdx++}",
                        Mesh = tri,
                        MaterialOverride = sm,
                        CastShadow = cellMi.CastShadow,
                    });
                }
                else if (mat is BaseMaterial3D && seenStdMat.Add(mat.GetInstanceId()))
                {
                    worldTri ??= BuildTinyWorldTriangle();
                    list.Add(new MeshInstance3D
                    {
                        Name = $"WarmWorldCellStd_{cellWarmIdx++}",
                        Mesh = worldTri,
                        MaterialOverride = mat,
                        CastShadow = cellMi.CastShadow,
                    });
                }
            }
        }
        // 5b. Consolidated BspPvsIndexWorld stream materials (removed from ShadowSettings.WorldCells during map load):
        //     warm every unique ShaderMaterial and BaseMaterial3D so neither main nor WaterReflection compiles them mid-match.
        if (VortexArena.Game.WorldPvsCuller.Instance is { } pvsCuller)
        {
            var streamMats = new List<(Material Mat, GeometryInstance3D.ShadowCastingSetting CastShadow)>(32);
            pvsCuller.CollectIndexWorldMaterials(streamMats);
            for (int si = 0; si < streamMats.Count; si++)
            {
                (Material mat, GeometryInstance3D.ShadowCastingSetting castShad) = streamMats[si];
                if (mat is ShaderMaterial sm)
                {
                    Shader? sh = sm.Shader;
                    if (sh is null || !warmedShaders.Add(sh)) continue;
                    worldTri ??= BuildTinyWorldTriangle();
                    megaWorldTri ??= BuildTinyMegaWorldTriangle();
                    ArrayMesh tri = Loaders.WorldMegaBatch.IsMegaBatchShader(sh) ? megaWorldTri : worldTri;
                    list.Add(new MeshInstance3D
                    {
                        Name = $"WarmWorldPvsSh_{cellWarmIdx++}",
                        Mesh = tri,
                        MaterialOverride = sm,
                        CastShadow = castShad,
                    });
                }
                else if (mat is BaseMaterial3D && seenStdMat.Add(mat.GetInstanceId()))
                {
                    worldTri ??= BuildTinyWorldTriangle();
                    list.Add(new MeshInstance3D
                    {
                        Name = $"WarmWorldPvsStd_{cellWarmIdx++}",
                        Mesh = worldTri,
                        MaterialOverride = mat,
                        CastShadow = castShad,
                    });
                }
            }
        }
        return list;
    }

    internal static ArrayMesh BuildWorldTriangleForWarmup() => BuildTinyWorldTriangle();

    private static ArrayMesh BuildTinyMd3MorphTriangle()
    {
        var mesh = new ArrayMesh();
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new[] { new Vector3(0, 0, 0), new Vector3(4, 0, 0), new Vector3(0, 4, 0) };
        arrays[(int)Mesh.ArrayType.Normal] = new[] { Vector3.Back, Vector3.Back, Vector3.Back };
        arrays[(int)Mesh.ArrayType.TexUV] = new[] { Vector2.Zero, Vector2.Right, Vector2.Down };
        arrays[(int)Mesh.ArrayType.Index] = new[] { 0, 1, 2 };
        arrays[(int)Mesh.ArrayType.Custom0] = new float[] { 0, 0, 0, 0, 4, 0, 0, 0, 0, 4, 0, 0 };
        arrays[(int)Mesh.ArrayType.Custom1] = new float[] { 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0 };
        const uint customFmt =
            ((uint)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift)
            | (uint)Mesh.ArrayFormat.FormatCustom0
            | ((uint)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift)
            | (uint)Mesh.ArrayFormat.FormatCustom1;
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays, (Mesh.ArrayFormat)customFmt);
        return mesh;
    }

    private static MultiMeshInstance3D BuildTinyMultiMesh(string name, Mesh mesh, Material mat,
        GeometryInstance3D.ShadowCastingSetting castShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        bool useColors = false)
    {
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = useColors,
            Mesh = mesh,
            InstanceCount = 1,
            VisibleInstanceCount = 1,
        };
        mm.SetInstanceTransform(0, Transform3D.Identity);
        if (useColors)
            mm.SetInstanceColor(0, new Color(1f, 1f, 1f, 0.5f));
        return new MultiMeshInstance3D
        {
            Name = name,
            Multimesh = mm,
            MaterialOverride = mat,
            CastShadow = castShadow,
        };
    }

    private static readonly Vector2[] s_warmPolyPts = { new(0, 0), new(2, 0), new(1, 2) };
    private static readonly Vector2[] s_warmPolyUvs = { new(0, 0), new(1, 0), new(0.5f, 1) };
    private static readonly int[] s_warmTriIdx = { 0, 1, 2 };
    private static readonly Vector2[] s_warmLinePts = { new(0, 0), new(2, 2) };

    private sealed partial class CanvasWarmPrimitives : Control
    {
        private readonly Texture2D _tex;
        private readonly Color _col;
        private readonly Color[] _triCols;

        public CanvasWarmPrimitives(Texture2D tex, Color col)
        {
            _tex = tex;
            _col = col;
            _triCols = new[] { col, col, col };
        }

        public override void _Draw()
        {
            DrawColoredPolygon(s_warmPolyPts, _col);
            DrawColoredPolygon(s_warmPolyPts, _col, s_warmPolyUvs, _tex);
            // Indexed per-vertex-colored triangle array (matches WaypointSpriteLayer._Draw's arrow batch)
            // plus stroked DrawRect/DrawPolyline/DrawMultiline/antialiased variants and rounded StyleBoxFlat
            // so HUD panels, Scoreboard, WelcomeOverlay, and waypoints never hit canvas+1 mid-match.
            RenderingServer.CanvasItemAddTriangleArray(GetCanvasItem(), s_warmTriIdx, s_warmPolyPts, _triCols);
            DrawLine(Vector2.Zero, new Vector2(2, 2), _col, 1f);
            DrawLine(Vector2.Zero, new Vector2(2, 2), _col, 1f, antialiased: true);
            DrawMultiline(s_warmLinePts, _col, -1f);
            DrawPolyline(s_warmPolyPts, _col, 2f);
            DrawPolyline(s_warmPolyPts, _col, 2f, antialiased: true);
            DrawRect(new Rect2(0, 0, 2, 2), _col);
            DrawRect(new Rect2(0, 0, 4, 4), _col, filled: false, width: 2f);
            DrawStyleBox(s_warmAaBox ??= MakeWarmAaStyleBox(_col), new Rect2(0, 0, 4, 4));
        }

        private static StyleBoxFlat? s_warmAaBox;
        private static StyleBoxFlat MakeWarmAaStyleBox(Color col)
        {
            var sb = new StyleBoxFlat
            {
                BgColor = col,
                BorderColor = col,
                AntiAliasing = true,
                BorderWidthLeft = 1,
                BorderWidthRight = 1,
                BorderWidthTop = 1,
                BorderWidthBottom = 1,
            };
            sb.SetCornerRadiusAll(2);
            return sb;
        }
    }

    private static ArrayMesh BuildTinyModelTriangle(bool withTangent)
    {
        var mesh = new ArrayMesh();
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new[] { new Vector3(0, 0, 0), new Vector3(4, 0, 0), new Vector3(0, 4, 0) };
        arrays[(int)Mesh.ArrayType.Normal] = new[] { Vector3.Back, Vector3.Back, Vector3.Back };
        if (withTangent)
            arrays[(int)Mesh.ArrayType.Tangent] = new float[] { 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1 };
        arrays[(int)Mesh.ArrayType.TexUV] = new[] { Vector2.Zero, Vector2.Right, Vector2.Down };
        arrays[(int)Mesh.ArrayType.Index] = new[] { 0, 1, 2 };
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private static ArrayMesh BuildTinySkinnedTriangle(bool withTangent)
    {
        var mesh = new ArrayMesh();
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new[] { new Vector3(0, 0, 0), new Vector3(4, 0, 0), new Vector3(0, 4, 0) };
        arrays[(int)Mesh.ArrayType.Normal] = new[] { Vector3.Back, Vector3.Back, Vector3.Back };
        if (withTangent)
            arrays[(int)Mesh.ArrayType.Tangent] = new float[] { 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1 };
        arrays[(int)Mesh.ArrayType.TexUV] = new[] { Vector2.Zero, Vector2.Right, Vector2.Down };
        arrays[(int)Mesh.ArrayType.Bones] = new int[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        arrays[(int)Mesh.ArrayType.Weights] = new float[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 };
        arrays[(int)Mesh.ArrayType.Index] = new[] { 0, 1, 2 };
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private static ArrayMesh BuildTinyWorldTriangle()
    {
        var mesh = new ArrayMesh();
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new[] { new Vector3(0, 0, 0), new Vector3(4, 0, 0), new Vector3(0, 4, 0) };
        arrays[(int)Mesh.ArrayType.Normal] = new[] { Vector3.Back, Vector3.Back, Vector3.Back };
        arrays[(int)Mesh.ArrayType.Tangent] = new float[] { 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1 };
        arrays[(int)Mesh.ArrayType.TexUV] = new[] { Vector2.Zero, Vector2.Right, Vector2.Down };
        arrays[(int)Mesh.ArrayType.TexUV2] = new[] { Vector2.Zero, Vector2.Right, Vector2.Down };
        arrays[(int)Mesh.ArrayType.Color] = new[] { Colors.White, Colors.White, Colors.White };
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private static ArrayMesh BuildTinyMegaWorldTriangle()
    {
        var mesh = new ArrayMesh();
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new[] { new Vector3(0, 0, 0), new Vector3(4, 0, 0), new Vector3(0, 4, 0) };
        arrays[(int)Mesh.ArrayType.Normal] = new[] { Vector3.Back, Vector3.Back, Vector3.Back };
        arrays[(int)Mesh.ArrayType.Tangent] = new float[] { 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1 };
        arrays[(int)Mesh.ArrayType.TexUV] = new[] { Vector2.Zero, Vector2.Right, Vector2.Down };
        arrays[(int)Mesh.ArrayType.TexUV2] = new[] { Vector2.Zero, Vector2.Right, Vector2.Down };
        arrays[(int)Mesh.ArrayType.Color] = new[] { Colors.White, Colors.White, Colors.White };
        arrays[(int)Mesh.ArrayType.Custom0] = new float[] { 0, -1, -1, -1, 0, -1, -1, -1, 0, -1, -1, -1 };
        arrays[(int)Mesh.ArrayType.Custom1] = new float[] { 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0 };
        Mesh.ArrayFormat flags = (Mesh.ArrayFormat)((int)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift)
                               | (Mesh.ArrayFormat)((int)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift);
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays, flags);
        return mesh;
    }

    /// <summary>
    /// (engine-perf 2026-06-16) Return <paramref name="node"/> with a per-instance ALPHA-transparent surface
    /// override on each MeshInstance3D surface, so rendering it offscreen compiles the alpha-blend pipeline
    /// variant. Gibs + casings flip their (shared) material to <see cref="BaseMaterial3D.TransparencyEnum.Alpha"/>
    /// during their final-second fade-out (ModelGibs/ShellCasings ApplyAlpha) — a DISTINCT Vulkan PSO from the
    /// opaque first-draw, otherwise compiled mid-match on the FIRST fade (~7s after the first death; confirmed as
    /// the residual surface compile by fade-timed live captures). The alpha is cloned onto a surface OVERRIDE so
    /// the shared opaque material the live mesh draws with is never mutated. For warm instances only (then freed).
    /// </summary>
    public static Node3D AlphaWarm(Node3D node)
    {
        ApplyAlphaOverride(node);
        return node;
    }

    private static void ApplyAlphaOverride(Node node)
    {
        if (node is MeshInstance3D mi && mi.Mesh is { } mesh)
        {
            for (int s = 0; s < mesh.GetSurfaceCount(); s++)
            {
                if (mesh.SurfaceGetMaterial(s) is StandardMaterial3D mat)
                {
                    var clone = (StandardMaterial3D)mat.Duplicate();
                    clone.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
                    mi.SetSurfaceOverrideMaterial(s, clone);   // per-instance — the shared mesh material is untouched
                }
            }
        }
        foreach (Node child in node.GetChildren())
            ApplyAlphaOverride(child);
    }

    /// <summary>
    /// (§12.6) Warm arbitrary already-built nodes by rendering them offscreen for a few frames, then invoke
    /// <paramref name="onDone"/> (which owns their lifetime — the pass does NOT free them; they're removed
    /// from the warm viewport first). Used by the idle model warmer: a built-then-immediately-freed model
    /// never rendered, so its material variants' pipelines never compiled — and the FIRST player wearing
    /// that model on screen paid the compile (`pipe +N` mid-fight). Headless: onDone runs immediately.
    /// </summary>
    public static GpuWarmPass WarmNodes(
        Node parent,
        List<Node3D> nodes,
        Action onDone,
        bool warmEditorPostProcess = false,
        bool warmCanvas2D = false,
        bool warmWelcomeUi = false,
        bool allowLiveSceneMutation = true,
        int maxNodesPerFrame = 0)
    {
        var pass = new GpuWarmPass
        {
            Name = "GpuWarmNodes",
            _onDone = onDone,
            _returnInstances = true,
            _warmEditorPostProcess = warmEditorPostProcess,
            _warmCanvas2D = warmCanvas2D,
            _warmWelcomeUi = warmWelcomeUi,
            _allowLiveSceneMutation = allowLiveSceneMutation,
            _maxNodesPerFrame = Math.Max(0, maxNodesPerFrame),
        };
        if (DisplayServer.GetName() != "headless")
            pass._instances.AddRange(nodes);
        parent.AddChild(pass);
        return pass;
    }

    /// <summary>Dedicated unused render layer bit (layer 18 = bit 17) isolating editor world/decor warmup nodes
    /// inside <c>WarmViewportEditorPostFx</c> and <c>WarmViewportEditorPortal</c> so match weapons/players/effects
    /// do not multiply across 3 Enhanced shadow light states × 4 viewports at editor boot (avoids colliding with
    /// <see cref="ViewModelRenderFx.RenderLayerBit"/> on bit 18 and <c>PortalSurfaceLayerBit</c> on bit 19).</summary>
    internal const uint EditorPostFxWarmLayerBit = 1u << 17;

    /// <summary>Recursively tag editor world/decor warmup nodes so Enhanced PostFx/Portal warm viewports
    /// compile ONLY those shaders instead of the full playtest weapon/player/effect set.</summary>
    internal static void TagEditorPostFxWarmNodes(IEnumerable<Node3D> nodes)
    {
        static void Tag(Node n)
        {
            if (n is VisualInstance3D vi)
                vi.Layers |= EditorPostFxWarmLayerBit;
            int cc = n.GetChildCount();
            for (int i = 0; i < cc; i++)
                Tag(n.GetChild(i));
        }
        foreach (Node3D n in nodes)
            if (GodotObject.IsInstanceValid(n))
                Tag(n);
    }

    private Action? _onDone;
    private bool _returnInstances;
    private bool _warmEditorPostProcess;
    private bool _warmCanvas2D;
    private bool _warmWelcomeUi;
    private bool _allowLiveSceneMutation = true;
    private int _maxNodesPerFrame;
    private int _attachedCount;
    private Node3D? _warmRoot;
    private bool _doneFired;
    private SubViewport? _warmMainVp;
    private SubViewport? _warmedLiveWaterVp;

    private void CompleteOnce(bool detachInstances)
    {
        if (_doneFired)
            return;
        _doneFired = true;
        if (_warmedLiveWaterVp is not null)
        {
            if (GodotObject.IsInstanceValid(_warmedLiveWaterVp))
                _warmedLiveWaterVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
            _warmedLiveWaterVp = null;
        }
        if (_silencedSceneSun is not null)
        {
            if (GodotObject.IsInstanceValid(_silencedSceneSun))
            {
                _silencedSceneSun.LightEnergy = _savedSceneSunEnergy;
                _silencedSceneSun.ShadowEnabled = _savedSceneSunShadow;
            }
            _silencedSceneSun = null;
        }
        if (_returnInstances)
        {
            if (detachInstances)
            {
                foreach (Node3D n in _instances)
                    if (GodotObject.IsInstanceValid(n) && n.GetParent() is { } p)
                    {
                        if (n is PlayerModel pm) pm.PreserveOnExitTree = true;
                        p.RemoveChild(n);
                        if (n is PlayerModel pm2) pm2.PreserveOnExitTree = false;
                    }
            }
            _onDone?.Invoke();
        }
        _doneTcs.TrySetResult(true);
    }

    public override void _ExitTree()
    {
        s_live--; // [T65]
        // Guard against early teardown while a caller (e.g. RunUnifiedGpuWarmAsync) awaits _onDone.
        CompleteOnce(detachInstances: false);
    }

    public override void _Ready()
    {
        // Nothing to warm (no atlas mounted / headless) — drop immediately. A WarmNodes caller still gets
        // its completion callback (it owns the nodes' lifetime).
        if (_instances.Count == 0)
        {
            _doneFired = true;
            _onDone?.Invoke();
            _doneTcs.TrySetResult(true);
            QueueFree();
            return;
        }

        Viewport? mainVp = GetViewport();
        int mainPosShadowAtlas = mainVp?.PositionalShadowAtlasSize ?? 1024;
        var vp = new SubViewport
        {
            Name = "WarmViewport",
            Size = new Vector2I(64, 64),
            PositionalShadowAtlasSize = (ShadowSettings.WorldCasts || _warmEditorPostProcess)
                ? (mainPosShadowAtlas > 0 ? mainPosShadowAtlas : 1024)
                : 0,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
        };
        _warmMainVp = vp;
        // (engine-perf 2026-06-15) The Vulkan graphics-pipeline key includes the MULTISAMPLE state AND the enabled
        // render-feature set (glow, Sky ambient) AND the directional shadow/PSSM mode. Warming in an isolated empty
        // OwnWorld3D therefore compiled the WRONG variant — the live first-draw recompiled the glow+PSSM SURFACE
        // variant mid-match (the residual 105-137ms hitches, confirmed via the split RenderingInfo counters to be
        // SURFACE compiles). Fix: SHARE the live World3D so the warm pass inherits the in-match WorldEnvironment +
        // the Sun's EXACT config (a hand-built generic light regressed before — wrong PSSM split variant; sharing the
        // live world makes the warmed variant byte-identical by construction), and match the main viewport's
        // MSAA/AA/scaling (also part of the key — docs: differing MSAA levels across viewports cause stutter).
        if (mainVp is not null)
        {
            vp.World3D = mainVp.World3D;        // inherit the live WorldEnvironment + Sun → the SURFACE-variant fix
            vp.Msaa3D = mainVp.Msaa3D;
            vp.ScreenSpaceAA = mainVp.ScreenSpaceAA;
            vp.UseTaa = mainVp.UseTaa;
            vp.UseDebanding = mainVp.UseDebanding;
            vp.Scaling3DMode = mainVp.Scaling3DMode;
        }
        else
        {
            vp.OwnWorld3D = true;               // headless / no main viewport: isolated fallback
        }
        AddChild(vp);

        // Because we now SHARE the live World3D, the warm instances live in the same 3D scenario as the gameplay
        // camera. Park the whole warm scene FAR outside any playable area (Quake maps span well under this) so the
        // live camera never sees it — no on-screen flash — while the warm camera (in this SubViewport) still renders
        // it. The Sun is directional (positionless) + glow/ambient are global, so the compiled variant is identical
        // wherever the instances sit; only the cull-from-the-live-view matters.
        var root = new Node3D { Name = "WarmRoot", Position = new Vector3(1_000_000f, 1_000_000f, 1_000_000f) };
        vp.AddChild(root);
        _warmRoot = root;

        var cam = new Camera3D { Name = "WarmCam", Position = new Vector3(0f, 20f, 140f), Current = true };
        root.AddChild(cam);
        cam.LookAt(root.GlobalPosition, Vector3.Up);

        // Park warm instances in front of the camera. Behind a loading screen (_maxNodesPerFrame == 0) all
        // attach on frame 1; during live sessions (_maxNodesPerFrame > 0), attach a small batch per frame so
        // dozens of heavy Vulkan PSO compiles never stall the main/render thread for seconds at a time.
        int initialBatch = _maxNodesPerFrame > 0
            ? Math.Min(_maxNodesPerFrame, _instances.Count)
            : _instances.Count;
        AttachWarmBatch(root, 0, initialBatch);
        _attachedCount = initialBatch;

        // When the map has WaterReflection SubViewports, warm through the ACTUAL pooled WaterReflection_0
        // SubViewport (created by WaterRenderer.PrepareForGpuWarm) for the 3 warm frames so the compiled Vulkan
        // renderpass/framebuffer/MSAA/color-format/shader pipeline key is 100% byte-identical to live water
        // reflections (eliminating mid-match pipe=34/uber=17 hitches when water first enters view).
        if (mainVp is not null && WaterRenderer.ActiveMapHasPlanes)
        {
            if (_allowLiveSceneMutation
                && WaterRenderer.ActiveWarmRenderer is { } wr
                && wr.TryGetPrimaryWarmViewport(out SubViewport waterVp, out Camera3D waterCam))
            {
                waterCam.CullMask = cam.CullMask & ~(VortexArena.Formats.Materials.DpSurfaceShaderGen.WaterRenderSkipBit | ViewModelRenderFx.RenderLayerBit);
                waterCam.Position = root.Position + new Vector3(0f, 20f, 140f);
                waterCam.LookAt(root.Position, Vector3.Up);
                waterVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Always;
                _warmedLiveWaterVp = waterVp;
            }
            else
            {
                var vpNoMsaa = new SubViewport
                {
                    Name = "WarmViewportNoMsaa",
                    Size = new Vector2I(32, 32),
                    World3D = mainVp.World3D,
                    Msaa3D = Viewport.Msaa.Disabled,
                    ScreenSpaceAA = Viewport.ScreenSpaceAAEnum.Disabled,
                    UseTaa = false,
                    UseDebanding = false,
                    Scaling3DMode = Viewport.Scaling3DModeEnum.Bilinear,
                    AnisotropicFilteringLevel = mainVp.AnisotropicFilteringLevel,
                    PositionalShadowAtlasSize = 0,
                    UseOcclusionCulling = false,
                    RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
                };
                AddChild(vpNoMsaa);
                var cam2 = new Camera3D
                {
                    Name = "WarmCamNoMsaa",
                    Position = root.Position + new Vector3(0f, 20f, 140f),
                    Current = true,
                };
                vpNoMsaa.AddChild(cam2);
                cam2.LookAt(root.Position, Vector3.Up);
            }
        }

        // Warm stock 2D canvas shaders and blend modes DIRECTLY on the main viewport's swapchain render pass
        // (B8G8R8A8_UNORM on Vulkan Linux, which does NOT share pipeline keys with an R8G8B8A8 SubViewport).
        // ONLY runs when explicitly requested by the initial load-time warm pass while the loading screen covers
        // the viewport (_warmCanvas2D). Zero RGB (0, 0, 0, 1/255) ensures RadarPanel's MinimapMul (1 - rgb = 1)
        // and MinimapAdd (+ rgb = +0) are exact framebuffer no-ops even if uncovered, and the layer is freed
        // automatically when GpuWarmPass finishes before gameplay starts.
        if (mainVp is not null && _warmCanvas2D && DisplayServer.GetName() != "headless")
        {
            var layer2d = new CanvasLayer { Name = "WarmCanvas2DMainVp", Layer = -128 };
            AddChild(layer2d);

            var tinyImg = Image.CreateEmpty(2, 2, false, Image.Format.Rgba8);
            tinyImg.Fill(Colors.White);
            var tinyTex = ImageTexture.CreateFromImage(tinyImg);
            var zeroRgbGhost = new Color(0f, 0f, 0f, 0.004f);

            // MenuTextSnap: warm untextured rect, textured quad, 9-patch, and Label (bitmap + MSDF font) variants.
            layer2d.AddChild(new ColorRect { Size = new Vector2(2, 2), Color = zeroRgbGhost, Material = Menu.MenuTextSnap.Material, MouseFilter = Control.MouseFilterEnum.Ignore });
            layer2d.AddChild(new TextureRect { Size = new Vector2(2, 2), Texture = tinyTex, Modulate = zeroRgbGhost, Material = Menu.MenuTextSnap.Material, MouseFilter = Control.MouseFilterEnum.Ignore });
            layer2d.AddChild(new NinePatchRect { Size = new Vector2(4, 4), Texture = tinyTex, Modulate = zeroRgbGhost, Material = Menu.MenuTextSnap.Material, MouseFilter = Control.MouseFilterEnum.Ignore });
            var snapLabel = new Label { Text = "A", Size = new Vector2(8, 8), Modulate = zeroRgbGhost, Material = Menu.MenuTextSnap.Material, MouseFilter = Control.MouseFilterEnum.Ignore };
            if (_warmWelcomeUi && Menu.MenuSkin.TitleFont is { } tf)
                snapLabel.AddThemeFontOverride("font", tf);
            else if (Hud.HudPanel.HudFont is { } hf)
                snapLabel.AddThemeFontOverride("font", hf);
            layer2d.AddChild(snapLabel);

            // Also warm default-material Label (without MenuTextSnap custom shader) using HudFont/TitleFont
            // so stock text/MSDF/outline canvas pipelines never compile on first HUD/scoreboard/welcome draw.
            var plainLabel = new Label { Text = "A", Size = new Vector2(8, 8), Modulate = zeroRgbGhost, MouseFilter = Control.MouseFilterEnum.Ignore };
            if (Hud.HudPanel.HudFont is { } hfPlain)
                plainLabel.AddThemeFontOverride("font", hfPlain);
            layer2d.AddChild(plainLabel);
            if (_warmWelcomeUi && Menu.MenuSkin.TitleFont is { } tfPlain)
            {
                var titlePlainLabel = new Label { Text = "A", Size = new Vector2(8, 8), Modulate = zeroRgbGhost, MouseFilter = Control.MouseFilterEnum.Ignore };
                titlePlainLabel.AddThemeFontOverride("font", tfPlain);
                layer2d.AddChild(titlePlainLabel);
            }

            // HUD default-material TextureRect (used by ReticleOverlay for Vortex/generic zoom scopes and
            // ViewEffects for gfx/blood) + PremultAlpha/Additive CanvasItemMaterials + RadarPanel Mul/Add shaders.
            // Also bind each preloaded zoom reticle texture onto a 2x2 zero-RGB ghost TextureRect so its
            // swapchain 2D textured-quad PSO and sampler descriptor set are hot before the first zoom click.
            layer2d.AddChild(new TextureRect
            {
                Size = new Vector2(2, 2),
                Texture = tinyTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                Modulate = zeroRgbGhost,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            });
            if (Hud.TextureCache.VfsResolver is not null)
            {
                foreach (string reticlePath in Common.Gameplay.ReticleCatalog.CollectReticleTexturePaths())
                {
                    if (Hud.TextureCache.Get(reticlePath) is { } rTex)
                    {
                        layer2d.AddChild(new TextureRect
                        {
                            Size = new Vector2(2, 2),
                            Texture = rTex,
                            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                            StretchMode = TextureRect.StretchModeEnum.Scale,
                            Modulate = zeroRgbGhost,
                            MouseFilter = Control.MouseFilterEnum.Ignore,
                        });
                    }
                }
            }
            var premultMat = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.PremultAlpha };
            var addMat = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add };
            layer2d.AddChild(new TextureRect { Size = new Vector2(2, 2), Texture = tinyTex, Modulate = zeroRgbGhost, Material = premultMat, MouseFilter = Control.MouseFilterEnum.Ignore });
            layer2d.AddChild(new TextureRect { Size = new Vector2(2, 2), Texture = tinyTex, Modulate = zeroRgbGhost, Material = addMat, MouseFilter = Control.MouseFilterEnum.Ignore });
            layer2d.AddChild(new TextureRect { Size = new Vector2(2, 2), Texture = tinyTex, Modulate = zeroRgbGhost, Material = Hud.RadarPanel.SharedMinimapMulMaterialForWarmup, MouseFilter = Control.MouseFilterEnum.Ignore });
            layer2d.AddChild(new TextureRect { Size = new Vector2(2, 2), Texture = tinyTex, Modulate = zeroRgbGhost, Material = Hud.RadarPanel.SharedMinimapAddMaterialForWarmup, MouseFilter = Control.MouseFilterEnum.Ignore });
            // Also warm 2D polygon + line canvas pipelines (CrosshairPanel additive stat rings + radar/HUD lines)
            // directly on the swapchain render pass so the first weapon stat ring never triggers canvas+1 mid-match.
            layer2d.AddChild(new CanvasWarmPrimitives(tinyTex, zeroRgbGhost) { Size = new Vector2(4, 4), MouseFilter = Control.MouseFilterEnum.Ignore });
            layer2d.AddChild(new CanvasWarmPrimitives(tinyTex, zeroRgbGhost) { Size = new Vector2(4, 4), Material = addMat, MouseFilter = Control.MouseFilterEnum.Ignore });
            // The damage edge effect, with the screen copy it samples, so the first hit of a match compiles nothing.
            if (DamageEdgeOverlay.WarmupMaterial() is { } edgeMat)
                layer2d.AddChild(new ColorRect { Size = new Vector2(2, 2), Material = edgeMat, MouseFilter = Control.MouseFilterEnum.Ignore });
        }

        // In editor sessions, switching to Enhanced lighting / Decorate themes toggles TonemapMode=Filmic,
        // SsrEnabled=true, FogEnabled=true, GlowEnabled=true, Parallel4Splits+BlendSplits directional shadows,
        // and soft-filtered shadowed OmniLight3Ds (EnhancedShadows.Local with LightSize > 0), which otherwise
        // compiles 8+ Vulkan shadow/post-process specialization pipelines synchronously mid-session (~800 ms stall).
        // Warm those exact light + shadow + post-process configurations behind the loading screen; both temporary
        // lights live under WarmRoot and are freed automatically when GpuWarmPass finishes on frame 3.
        if (mainVp is not null && _warmEditorPostProcess)
        {
            // Forward+ Clustered keeps omni lights in a cluster SSBO (0 extra pipelines when toggling omni alone);
            // only directional shadow state changes the shader specialization, so 4 frames suffice:
            // frames 1-2 = dir+omni across all warm viewports; frame 3 = no-dir-sun on PostFx/Portal; frame 4 = done.
            _framesLeft = 4;
            _silencedSceneSun = _allowLiveSceneMutation
                ? GetParent()?.GetParent()?.GetNodeOrNull<DirectionalLight3D>("Sun")
                : null;
            if (_silencedSceneSun is not null && GodotObject.IsInstanceValid(_silencedSceneSun))
            {
                _savedSceneSunEnergy = _silencedSceneSun.LightEnergy;
                _savedSceneSunShadow = _silencedSceneSun.ShadowEnabled;
            }
            else
            {
                _silencedSceneSun = null;
            }
            // Match EnhancedShadows.Local (LightSize > 0, ShadowBlur = 1.15, DistanceFadeEnabled) and
            // EnhancedShadows.Sun (Parallel4Splits + BlendSplits). Warm all 3 Forward+ light states behind
            // the loading screen: frame 1 (dir+omni), frame 2 (omni-only, Enhanced with shadowed omnis),
            // and frame 3 (zero shadow lights, Enhanced with 0 shadowed omnis / C_nolights).
            _warmEditorOmni = new OmniLight3D
            {
                Name = "WarmEditorEnhancedOmni",
                Position = new Vector3(0f, 30f, 60f),
                OmniRange = 512f,
                LightEnergy = 0.5f,
                LightCullMask = EditorPostFxWarmLayerBit,
                ShadowEnabled = true,
                ShadowBias = 0.07f,
                ShadowNormalBias = 1.6f,
                ShadowBlur = 1.15f,
                LightSize = 4f,
                DistanceFadeEnabled = true,
                DistanceFadeBegin = 1800f,
                DistanceFadeShadow = 1800f,
                DistanceFadeLength = 384f,
            };
            root.AddChild(_warmEditorOmni);
            _warmEditorSun = new DirectionalLight3D
            {
                Name = "WarmEditorEnhancedSun",
                LightEnergy = 0.01f,
                LightCullMask = EditorPostFxWarmLayerBit,
                ShadowEnabled = true,
                DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel4Splits,
                DirectionalShadowBlendSplits = true,
                ShadowBlur = 1.18f,
            };
            root.AddChild(_warmEditorSun);

            var vpPost = new SubViewport
            {
                Name = "WarmViewportEditorPostFx",
                Size = new Vector2I(32, 32),
                World3D = mainVp.World3D,
                Msaa3D = mainVp.Msaa3D,
                ScreenSpaceAA = mainVp.ScreenSpaceAA,
                UseTaa = mainVp.UseTaa,
                UseDebanding = mainVp.UseDebanding,
                Scaling3DMode = mainVp.Scaling3DMode,
                PositionalShadowAtlasSize = mainPosShadowAtlas > 0 ? mainPosShadowAtlas : 1024,
                UseOcclusionCulling = false,
                RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            };
            AddChild(vpPost);
            Godot.Environment? liveEnv = mainVp.World3D?.Environment;
            var postEnv = new Godot.Environment
            {
                BackgroundMode = liveEnv?.Sky is not null ? Godot.Environment.BGMode.Sky : Godot.Environment.BGMode.ClearColor,
                Sky = liveEnv?.Sky,
                TonemapMode = Godot.Environment.ToneMapper.Filmic,
                GlowEnabled = true,
                SsrEnabled = true,
                SsaoEnabled = false,
                FogEnabled = true,
                FogDensity = 0.0002f,
            };
            var postCam = new Camera3D
            {
                Name = "WarmCamEditorPostFx",
                Position = root.Position + new Vector3(0f, 20f, 140f),
                Environment = postEnv,
                CullMask = EditorPostFxWarmLayerBit,
                Current = true,
            };
            vpPost.AddChild(postCam);
            postCam.LookAt(root.Position, Vector3.Up);

            // Also warm the PositionalShadowAtlasSize=0 viewport state used by PortalView_* SubViewports
            // when live warpzone portals render the Enhanced world alongside mainVp.
            if (PortalRenderer.ActiveMapHasPortals)
            {
                var vpPortal = new SubViewport
                {
                    Name = "WarmViewportEditorPortal",
                    Size = new Vector2I(32, 32),
                    World3D = mainVp.World3D,
                    Msaa3D = mainVp.Msaa3D,
                    ScreenSpaceAA = mainVp.ScreenSpaceAA,
                    UseTaa = mainVp.UseTaa,
                    UseDebanding = mainVp.UseDebanding,
                    Scaling3DMode = mainVp.Scaling3DMode,
                    PositionalShadowAtlasSize = 0,
                    UseOcclusionCulling = false,
                    RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
                };
                AddChild(vpPortal);
                var portalCam = new Camera3D
                {
                    Name = "WarmCamEditorPortal",
                    Position = root.Position + new Vector3(0f, 20f, 140f),
                    CullMask = EditorPostFxWarmLayerBit,
                    Current = true,
                };
                vpPortal.AddChild(portalCam);
                portalCam.LookAt(root.Position, Vector3.Up);
            }
        }
    }

    private DirectionalLight3D? _warmEditorSun;
    private OmniLight3D? _warmEditorOmni;
    private DirectionalLight3D? _silencedSceneSun;
    private float _savedSceneSunEnergy;
    private bool _savedSceneSunShadow;

    private void AttachWarmBatch(Node3D root, int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            Node3D n = _instances[i];
            if (GodotObject.IsInstanceValid(n))
            {
                root.AddChild(n);
                if (n is PlayerModel pm)
                    pm.RebindDirectSkinning();
            }
        }
    }

    public override void _Process(double delta)
    {
        if (_attachedCount < _instances.Count)
        {
            if (_warmRoot is not null && GodotObject.IsInstanceValid(_warmRoot))
            {
                int nextEnd = Math.Min(_instances.Count, _attachedCount + _maxNodesPerFrame);
                AttachWarmBatch(_warmRoot, _attachedCount, nextEnd);
                _attachedCount = nextEnd;
            }
            else
            {
                _attachedCount = _instances.Count;
            }
            return;
        }
        if (--_framesLeft > 0)
        {
            if (_framesLeft == 2 && _warmEditorPostProcess)
            {
                // Main and water viewports have completed 2 full warm frames; stop re-rendering them while
                // PostFx/Portal warm the no-directional-sun specialization on the tagged editor world/decor layer.
                if (_warmMainVp is not null && GodotObject.IsInstanceValid(_warmMainVp))
                    _warmMainVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
                if (_warmedLiveWaterVp is not null && GodotObject.IsInstanceValid(_warmedLiveWaterVp))
                    _warmedLiveWaterVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
                if (_warmEditorSun is not null && GodotObject.IsInstanceValid(_warmEditorSun))
                {
                    _warmEditorSun.ShadowEnabled = false;
                    _warmEditorSun.LightEnergy = 0f;
                }
                if (_silencedSceneSun is not null && GodotObject.IsInstanceValid(_silencedSceneSun))
                {
                    _silencedSceneSun.ShadowEnabled = false;
                    _silencedSceneSun.LightEnergy = 0f;
                }
            }
            return;
        }
        VortexArena.Common.Diagnostics.Prof.Event($"warm: GPU warm pass done ({_instances.Count} instances)");
        CompleteOnce(detachInstances: true);
        QueueFree(); // frees the SubViewport + camera (and, in the classic mode, every warm instance)
    }
}

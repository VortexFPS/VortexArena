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
        int idx = 0;
        void Walk(Node n)
        {
            if (n is MeshInstance3D mi && mi.Mesh is { } mesh)
            {
                Material? ov = mi.MaterialOverride;
                if (ov is null && mesh.GetSurfaceCount() == 1)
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

        // 1b. CsqcModelEffects + ghost-item flat material variants (including CastShadow=On and GPU Md3Morph
        //     layout used by 30-frame Strength/Invincible respawn ghosts) + ClientWorld.DuotoneVariant emission
        //     variants (opaque + expiring fade) + untextured MD3 default material (ViewEntityRenderer.BuildInto).
        var flatGhost = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, BlendMode = BaseMaterial3D.BlendModeEnum.Mix };
        var stdAdd = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, BlendMode = BaseMaterial3D.BlendModeEnum.Add, CullMode = BaseMaterial3D.CullModeEnum.Disabled, DisableReceiveShadows = true };
        var stdNoDepth = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true };
        var stdEmission = new StandardMaterial3D { EmissionEnabled = true, Emission = new Color(0.5f, 0.5f, 0.5f), EmissionEnergyMultiplier = 1f };
        var stdNormEmiss = new StandardMaterial3D { NormalEnabled = true, EmissionEnabled = true, Emission = new Color(0.5f, 0.5f, 0.5f), EmissionEnergyMultiplier = 1f };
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
        list.Add(new MeshInstance3D { Name = "WarmCylindricLine", Mesh = quad, MaterialOverride = stdAdd, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdNoDepth", Mesh = noTangentTri, MaterialOverride = stdNoDepth, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        list.Add(new MeshInstance3D { Name = "WarmStdEmission", Mesh = noTangentTri, MaterialOverride = stdEmission, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdEmissionAlpha", Mesh = noTangentTri, MaterialOverride = stdEmission, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdNormEmission", Mesh = tangentTri, MaterialOverride = stdNormEmiss, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });
        list.Add(new MeshInstance3D { Name = "WarmStdNormEmissionAlpha", Mesh = tangentTri, MaterialOverride = stdNormEmiss, Transparency = 0.55f, CastShadow = GeometryInstance3D.ShadowCastingSetting.On });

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

        // 3. MultiMesh instanced PSO variants (ClientWorld.Batch + Legacy StaticModelBatch) — instanced draws
        //    compile distinct Vulkan pipelines for each vertex layout and shadow-casting setting.
        var stdOpaque = new StandardMaterial3D();
        var stdAlpha = new StandardMaterial3D { Transparency = BaseMaterial3D.TransparencyEnum.Alpha };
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
        list.Add(BuildTinyMultiMesh("WarmMM_StdAlpha", quad, stdAlpha, GeometryInstance3D.ShadowCastingSetting.Off));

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
        GeometryInstance3D.ShadowCastingSetting castShadow = GeometryInstance3D.ShadowCastingSetting.Off)
    {
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            Mesh = mesh,
            InstanceCount = 1,
            VisibleInstanceCount = 1,
        };
        mm.SetInstanceTransform(0, Transform3D.Identity);
        return new MultiMeshInstance3D
        {
            Name = name,
            Multimesh = mm,
            MaterialOverride = mat,
            CastShadow = castShadow,
        };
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
    public static GpuWarmPass WarmNodes(Node parent, List<Node3D> nodes, Action onDone, bool warmEditorPostProcess = false)
    {
        var pass = new GpuWarmPass
        {
            Name = "GpuWarmNodes",
            _onDone = onDone,
            _returnInstances = true,
            _warmEditorPostProcess = warmEditorPostProcess,
        };
        if (DisplayServer.GetName() != "headless")
            pass._instances.AddRange(nodes);
        parent.AddChild(pass);
        return pass;
    }

    private Action? _onDone;
    private bool _returnInstances;
    private bool _warmEditorPostProcess;
    private bool _doneFired;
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

        var cam = new Camera3D { Name = "WarmCam", Position = new Vector3(0f, 20f, 140f), Current = true };
        root.AddChild(cam);
        cam.LookAt(root.GlobalPosition, Vector3.Up);

        // Park every warm instance in front of the camera. One render frame compiles each referenced pipeline;
        // the one-shot particles (Explosiveness near 1) emit + draw within the first couple of frames.
        foreach (Node3D n in _instances)
            if (GodotObject.IsInstanceValid(n))
            {
                root.AddChild(n);
                if (n is PlayerModel pm)
                    pm.RebindDirectSkinning();
            }

        // When the map has WaterReflection SubViewports, warm through the ACTUAL pooled WaterReflection_0
        // SubViewport (created by WaterRenderer.PrepareForGpuWarm) for the 3 warm frames so the compiled Vulkan
        // renderpass/framebuffer/MSAA/color-format/shader pipeline key is 100% byte-identical to live water
        // reflections (eliminating mid-match pipe=34/uber=17 hitches when water first enters view).
        if (mainVp is not null && WaterRenderer.ActiveMapHasPlanes)
        {
            if (WaterRenderer.ActiveWarmRenderer is { } wr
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

        // In editor sessions, switching to Enhanced lighting / Decorate themes toggles TonemapMode=Filmic,
        // SsrEnabled=true, FogEnabled=true, GlowEnabled=true, Parallel4Splits+BlendSplits directional shadows,
        // and soft-filtered shadowed OmniLight3Ds (EnhancedShadows.Local with LightSize > 0), which otherwise
        // compiles 8+ Vulkan shadow/post-process specialization pipelines synchronously mid-session (~800 ms stall).
        // Warm those exact light + shadow + post-process configurations behind the loading screen; both temporary
        // lights live under WarmRoot and are freed automatically when GpuWarmPass finishes on frame 3.
        if (mainVp is not null && _warmEditorPostProcess)
        {
            _framesLeft = 5;
            _silencedSceneSun = GetParent()?.GetParent()?.GetNodeOrNull<DirectionalLight3D>("Sun");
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

    public override void _Process(double delta)
    {
        if (--_framesLeft > 0)
        {
            if (_framesLeft == 3 && _warmEditorPostProcess)
            {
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
            else if (_framesLeft == 2 && _warmEditorPostProcess)
            {
                if (_warmEditorOmni is not null && GodotObject.IsInstanceValid(_warmEditorOmni))
                {
                    _warmEditorOmni.ShadowEnabled = false;
                    _warmEditorOmni.LightEnergy = 0f;
                    _warmEditorOmni.Visible = false;
                }
            }
            return;
        }
        VortexArena.Common.Diagnostics.Prof.Event($"warm: GPU warm pass done ({_instances.Count} instances)");
        CompleteOnce(detachInstances: true);
        QueueFree(); // frees the SubViewport + camera (and, in the classic mode, every warm instance)
    }
}

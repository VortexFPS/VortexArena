using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Engine.Particles;
using VortexArena.Formats.Materials;
using VortexArena.Game.Loaders;
using VortexArena.Game.Menu;

namespace VortexArena.Game.Client;

/// <summary>
/// DarkPlaces' reflective and refractive water (<c>r_water 1</c>; gl_rmain.c R_Water_*), for the native game and
/// for legacy mode: the pass behind a Quake 3 shader's <c>dp_water</c> line.
///
/// <para><b>What DarkPlaces does.</b> For every visible plane of water it renders the scene twice at a reduced
/// size (<c>r_water_resolutionmultiplier</c>): mirrored in the plane (the reflection) and clipped to the far
/// side of it (the refraction). The surface then shows <c>mix(refraction * refractcolor, reflection *
/// reflectcolor, Fresnel)</c>, both looked up at a screen position shifted by the normal map, with the ordinary
/// material drawn over it at the shader's water alpha. With <c>r_water 0</c> - Xonotic's default below the
/// "high" preset; its menu calls the setting "Reflections" - none of that exists and the surface is the
/// ordinary blended material, which is what <see cref="Loaders.DpSurfaceShader"/> draws.</para>
///
/// <para><b>What this does.</b> The refraction is the frame already drawn behind the surface (the engine's
/// screen texture): no second render. The reflection is one render per plane from the eye mirrored in the
/// plane, into a texture of the view's size times <c>r_water_resolutionmultiplier</c>. This engine's cameras
/// have no oblique clip plane, so the reflection camera looks straight along the plane's normal with its near
/// plane ON the water plane (pulled back by <c>r_water_clippingplanebias</c>) and an off-centre frustum that
/// covers the visible part of the water; the surface's shader finds its texel by projecting its own world
/// position with that camera's matrix. Geometry under the water is therefore clipped exactly.</para>
///
/// <para><b>Cost is bounded:</b> nothing is rendered unless <c>r_water</c> is on AND a water plane faces the
/// eye inside the view; at most <see cref="MaxRendered"/> planes are rendered in a frame (the nearest; DarkPlaces
/// allows 16); the others, and every plane while the pass is off, are the plain material.</para>
///
/// <para><b>What differs from DarkPlaces:</b> the reflection's texels are spread over the visible water rather
/// than over the screen, so a distant shore is sharper and the water at one's feet softer than there; the
/// reflection's distortion uses screen derivatives. A foreground depth check protects refraction at silhouettes.
/// The local player's own body is not in a reflection
/// (the native client does not draw it at all); water on a brush model (a moving pool) keeps the plain look.</para>
/// </summary>
public sealed partial class WaterRenderer : Node
{
    /// <summary>How many planes are rendered in one frame at most.</summary>
    public const int MaxRendered = 2;

    /// <summary>Number of reflection planes rendered on the most recent frame (diagnostics).</summary>
    public static int ActiveRenderedPlanes { get; private set; }

    /// <summary>True when the current map has at least one registered <c>dp_water</c> reflection plane.</summary>
    public static bool ActiveMapHasPlanes { get; private set; }

    /// <summary>Active Quake-space water reflection camera poses registered this frame so particle culling
    /// never drops particles visible in water reflections.</summary>
    internal static readonly List<ParticleView> ActiveWaterViewsQuake = new();

    /// <summary>Live renderer whose pooled <c>WaterReflection_0</c> SubViewport should be warmed directly inside
    /// <see cref="GpuWarmPass"/> so the compiled Vulkan renderpass + attachment + MSAA pipeline key is 100%
    /// identical to live water reflections.</summary>
    internal static WaterRenderer? ActiveWarmRenderer { get; private set; }

    internal bool TryGetPrimaryWarmViewport(out SubViewport vp, out Camera3D cam)
    {
        if (_slots[0] is { } slot && GodotObject.IsInstanceValid(slot.Viewport) && GodotObject.IsInstanceValid(slot.Camera))
        {
            vp = slot.Viewport;
            cam = slot.Camera;
            return true;
        }
        vp = null!;
        cam = null!;
        return false;
    }

    private static readonly StringName ParamWaterOn = "water_on";
    private static readonly StringName ParamWaterDistort = "water_distort";
    private static readonly StringName ParamReflectionTex = "reflection_tex";
    private static readonly StringName ParamReflectionVp = "reflection_vp";

    /// <summary>Where the pass reads its cvars; the shared client store by default, a legacy session's own
    /// (Xonotic's client program forces r_water on levels with warpzones there).</summary>
    public Func<string, float, float>? CvarSource { get; set; }

    // ---- the materials of dp_water shaders (filled by DpSurfaceShader as levels load) -------------------------

    private sealed class WaterMaterial
    {
        public WeakReference<ShaderMaterial> Material = null!;
        public Shader Plain = null!, Water = null!;
        public DpWater Def = null!;
        /// <summary>A copy this pass made for one plane (each plane has its own reflection).</summary>
        public bool PlaneOwned;
    }

    private static readonly List<WaterMaterial> s_materials = new();

    /// <summary>Called for every material built from a <c>dp_water</c> shader (any thread).</summary>
    public static void Register(ShaderMaterial material, Shader plain, Shader water, DpWater def)
    {
        lock (s_materials)
            s_materials.Add(new WaterMaterial { Material = new WeakReference<ShaderMaterial>(material), Plain = plain, Water = water, Def = def });
    }

    private static WaterMaterial? Find(Material? material)
    {
        if (material is not ShaderMaterial shaded) return null;
        lock (s_materials)
        {
            for (int i = s_materials.Count - 1; i >= 0; i--)
            {
                if (!s_materials[i].Material.TryGetTarget(out ShaderMaterial? known)) { s_materials.RemoveAt(i); continue; }
                if (ReferenceEquals(known, shaded)) return s_materials[i];
            }
        }
        return null;
    }

    // ---- the planes of the level in view ----------------------------------------------------------------------

    private sealed class ViewportSlot
    {
        public SubViewport Viewport = null!;
        public Camera3D Camera = null!;
        public ViewportTexture Texture = null!;
        public bool Rendering;
    }

    private sealed class Plane
    {
        public Vector3 Normal;       // unit, towards the side the water is seen from
        public float Dist;           // dot(Normal, p) on the plane
        public Aabb Bounds;
        public readonly List<(ShaderMaterial Material, WaterMaterial Source)> Materials = new();
        public float Distance;
        public ViewportTexture? LastBoundTex;
        public bool LastWaterOn;
        public float LastRefract = float.NaN;
        public float LastReflect = float.NaN;
        public Projection LastMatrix;
        public bool HasMatrix;
    }

    private readonly List<Plane> _planes = new();
    private readonly ViewportSlot?[] _slots = new ViewportSlot?[MaxRendered];
    private int _scannedGeneration = -1, _seenGeneration = -1;
    private bool _applied;

    private int _wCvarVer = int.MinValue;
    private ulong _lastTickFrame = ulong.MaxValue;
    private bool _cvWaterOn;
    private float _cvResMul = 0.5f, _cvRefract = DpWaterModel.XonoticRefractDistort, _cvReflect = DpWaterModel.DefaultReflectDistort, _cvBias = 1f;

    public override void _ExitTree()
    {
        _lastTickFrame = ulong.MaxValue;
        ActiveRenderedPlanes = 0;
        ActiveMapHasPlanes = false;
        ActiveWaterViewsQuake.Clear();
        if (ReferenceEquals(ActiveWarmRenderer, this))
            ActiveWarmRenderer = null;

        // Unbind SubViewport reflection textures from plane materials and shrink/disable pooled SubViewports so
        // their render targets release immediately on match exit rather than waiting for GC finalizers.
        for (int pi = 0; pi < _planes.Count; pi++)
        {
            Plane plane = _planes[pi];
            plane.LastBoundTex = null;
            for (int mi = 0; mi < plane.Materials.Count; mi++)
            {
                ShaderMaterial mat = plane.Materials[mi].Material;
                if (GodotObject.IsInstanceValid(mat))
                    mat.SetShaderParameter(ParamReflectionTex, default);
            }
            plane.Materials.Clear();
        }
        _planes.Clear();
        _applied = false;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i] is not { } slot)
                continue;
            _slots[i] = null;
            slot.Rendering = false;
            if (GodotObject.IsInstanceValid(slot.Viewport))
            {
                PictureSettings.Unfollow(slot.Viewport);
                slot.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
                slot.Viewport.Size = Vector2I.Zero;
            }
        }
        lock (s_materials)
            s_materials.RemoveAll(m => !m.Material.TryGetTarget(out ShaderMaterial? sm) || !GodotObject.IsInstanceValid(sm));
    }

    /// <summary>Run the world-cell water scan, swap <c>dp_water</c> shaders, pre-create the pooled reflection
    /// viewports, and append 1-triangle warmup meshes into <paramref name="warmTargets"/> BEFORE
    /// <see cref="GpuWarmPass"/> runs. Eliminates lazy mid-match SubViewport allocations and <c>dp_water</c>
    /// pipeline compiles.</summary>
    public void PrepareForGpuWarm(Viewport? mainViewport, List<Node3D> warmTargets)
    {
        _wCvarVer = MenuState.Cvars.ChangeVersion;
        _cvWaterOn = DisplayFramebuffer.Active && Cvar("r_water", 0f) != 0f;
        _cvResMul = Cvar("r_water_resolutionmultiplier", 0.5f);
        _cvRefract = Cvar("r_water_refractdistort", DpWaterModel.XonoticRefractDistort);
        _cvReflect = Cvar("r_water_reflectdistort", DpWaterModel.DefaultReflectDistort);
        _cvBias = MathF.Max(0f, Cvar("r_water_clippingplanebias", 1f));

        int generation = ShadowSettings.WorldCellGeneration;
        if (generation != _scannedGeneration)
        {
            Scan();
            _seenGeneration = generation;
        }
        ActiveMapHasPlanes = _planes.Count > 0;
        if (!_cvWaterOn || _planes.Count == 0)
            return;

        ActiveWarmRenderer = this;

        _applied = true;
        Vector2 view = mainViewport is not null ? mainViewport.GetVisibleRect().Size : new Vector2(1280f, 720f);
        (int width, int height) = DpWaterModel.TextureSize((int)view.X, (int)view.Y, _cvResMul);
        Vector2I size = new(width, height);
        int slotCount = Math.Min(MaxRendered, _planes.Count);
        if (mainViewport is not null)
            for (int s = 0; s < slotCount; s++)
                EnsureSlot(s, size, mainViewport);

        ViewportTexture? fallbackTex = _slots[0]?.Texture;
        var warmedShaders = new HashSet<Shader>();
        ArrayMesh? tri = null;

        for (int pi = 0; pi < _planes.Count; pi++)
        {
            Plane plane = _planes[pi];
            ViewportTexture? initTex = pi < slotCount ? _slots[pi]?.Texture : fallbackTex;
            foreach ((ShaderMaterial material, WaterMaterial source) in plane.Materials)
            {
                material.Shader = source.Water;
                if (initTex is not null)
                {
                    material.SetShaderParameter(ParamReflectionTex, initTex);
                    plane.LastBoundTex = initTex;
                }
                if (warmedShaders.Add(source.Water))
                {
                    tri ??= GpuWarmPass.BuildWorldTriangleForWarmup();
                    warmTargets.Add(new MeshInstance3D
                    {
                        Name = $"WarmWater_{warmedShaders.Count}",
                        Mesh = tri,
                        MaterialOverride = material,
                        CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    });
                }
            }
        }
    }

    private ViewportSlot EnsureSlot(int index, Vector2I size, Viewport mainViewport)
    {
        ViewportSlot? slot = _slots[index];
        if (slot is not null && GodotObject.IsInstanceValid(slot.Viewport))
            return slot;
        var vp = new SubViewport
        {
            Name = $"WaterReflection_{index}",
            Size = size,
            World3D = mainViewport.World3D,
            Msaa3D = Viewport.Msaa.Disabled,
            // Distorted water reflections don't benefit from post-AA/TAA/debanding; skipping them avoids
            // secondary full-screen post-process passes on every water reflection every frame.
            ScreenSpaceAA = Viewport.ScreenSpaceAAEnum.Disabled,
            UseTaa = false,
            UseDebanding = false,
            Scaling3DMode = Viewport.Scaling3DModeEnum.Bilinear,
            AnisotropicFilteringLevel = mainViewport.AnisotropicFilteringLevel,
            PositionalShadowAtlasSize = 0, // reflections never need a 2048/4096 secondary shadow atlas
            UseOcclusionCulling = false,   // the camera sits under the water, inside the level's solid
            GuiDisableInput = true,
            AudioListenerEnable2D = false,
            AudioListenerEnable3D = false,
            PhysicsObjectPicking = false,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled,
        };
        var cam = new Camera3D { Name = "WaterCamera", Current = true };
        vp.AddChild(cam);
        AddChild(vp);
        PictureSettings.Follow(vp, samples: false); // drawn small and rippled: never multisampled
        slot = new ViewportSlot
        {
            Viewport = vp,
            Camera = cam,
            Texture = vp.GetTexture(),
            Rendering = false,
        };
        _slots[index] = slot;
        return slot;
    }

    private void StopAllSlots()
    {
        for (int i = 0; i < _slots.Length; i++)
            if (_slots[i] is { } slot)
                StopSlot(slot);
        ActiveRenderedPlanes = 0;
        ActiveWaterViewsQuake.Clear();
    }

    private static void StopSlot(ViewportSlot slot)
    {
        if (!slot.Rendering) return;
        slot.Rendering = false;
        if (GodotObject.IsInstanceValid(slot.Viewport))
            slot.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
    }

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        ulong frame = Godot.Engine.GetProcessFrames();
        if (_lastTickFrame == frame)
            return;
        _lastTickFrame = frame;
        ActiveWaterViewsQuake.Clear();
        int cver = MenuState.Cvars.ChangeVersion;
        if (cver == 0 || cver != _wCvarVer)
        {
            _wCvarVer = cver;
            _cvWaterOn = DisplayFramebuffer.Active && Cvar("r_water", 0f) != 0f;
            _cvResMul = Cvar("r_water_resolutionmultiplier", 0.5f);
            _cvRefract = Cvar("r_water_refractdistort", DpWaterModel.XonoticRefractDistort);
            _cvReflect = Cvar("r_water_reflectdistort", DpWaterModel.DefaultReflectDistort);
            _cvBias = MathF.Max(0f, Cvar("r_water_clippingplanebias", 1f));
        }

        // The pass needs a buffer of display values: the scene behind the surface is read as it is.
        bool on = _cvWaterOn;
        if (!on && !_applied) return;

        using var _prof = FrameProfiler.Scope("water");

        // A level's cells arrive over several frames: the scan waits for a frame in which none was added.
        int generation = ShadowSettings.WorldCellGeneration;
        if (generation != _scannedGeneration && generation == _seenGeneration) Scan();
        _seenGeneration = generation;
        if (_planes.Count == 0) { _applied = on; return; }

        if (on != _applied)
        {
            _applied = on;
            foreach (Plane plane in _planes)
            {
                foreach ((ShaderMaterial material, WaterMaterial source) in plane.Materials)
                    material.Shader = on ? source.Water : source.Plain;
                plane.LastWaterOn = false;
            }
            if (!on) StopAllSlots();
        }
        if (!on) return;

        Viewport? mainViewport = GetViewport();
        Camera3D? eye = mainViewport?.GetCamera3D();
        if (mainViewport is null || eye is null || !GodotObject.IsInstanceValid(eye) || !CameraFrustumCache.Ensure(eye)) return;

        Vector2 view = mainViewport.GetVisibleRect().Size;
        (int width, int height) = DpWaterModel.TextureSize((int)view.X, (int)view.Y, _cvResMul);
        Vector2I size = new(width, height);
        float refract = _cvRefract;
        float reflect = _cvReflect;
        float bias = _cvBias;

        Vector3 origin = CameraFrustumCache.CameraTransform.Origin;

        // Which planes face the eye inside the view and touch a PVS-visible cluster, nearest first.
        WorldPvsCuller? pvs = WorldPvsCuller.Instance;
        int candidates = 0;
        foreach (Plane plane in _planes)
        {
            float above = plane.Normal.Dot(origin) - plane.Dist;
            plane.Distance = float.MaxValue;
            if (above > bias + 0.5f && !CameraFrustumCache.BoxOutsideGodot(plane.Bounds))
            {
                bool pvsVisible = true;
                if (pvs is not null && pvs.CullActive)
                {
                    Vector3 gMin = plane.Bounds.Position, gMax = plane.Bounds.End;
                    const float PvsPad = 32f;
                    pvsVisible = pvs.BoxVisibleFromMainView(
                        new System.Numerics.Vector3(gMin.X - PvsPad, -gMax.Z - PvsPad, gMin.Y - PvsPad),
                        new System.Numerics.Vector3(gMax.X + PvsPad, -gMin.Z + PvsPad, gMax.Y + PvsPad));
                }
                if (pvsVisible)
                {
                    plane.Distance = DistanceTo(plane.Bounds, origin);
                    candidates++;
                }
            }
        }
        if (candidates > 1) _planes.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));

        int rendered = 0;
        foreach (Plane plane in _planes)
        {
            ViewportSlot? activeSlot = null;
            bool render = plane.Distance < float.MaxValue && rendered < MaxRendered
                && Aim(plane, rendered, eye, origin, bias, size, mainViewport, out activeSlot);
            if (render) rendered++;

            if (render)
            {
                ViewportTexture tex = activeSlot!.Texture;
                bool texChanged = !ReferenceEquals(plane.LastBoundTex, tex);
                bool onChanged = !plane.LastWaterOn;
                bool distortChanged = plane.LastRefract != refract || plane.LastReflect != reflect;
                bool matrixChanged = !plane.HasMatrix || plane.LastMatrix != _matrix;
                plane.LastBoundTex = tex;
                plane.LastWaterOn = true;
                plane.LastRefract = refract;
                plane.LastReflect = reflect;
                plane.LastMatrix = _matrix;
                plane.HasMatrix = true;
                foreach ((ShaderMaterial material, WaterMaterial source) in plane.Materials)
                {
                    if (onChanged) material.SetShaderParameter(ParamWaterOn, 1f);
                    if (distortChanged || onChanged)
                    {
                        (float refractScale, float reflectScale) = DpWaterModel.Distort(refract, reflect, source.Def.RefractFactor, source.Def.ReflectFactor);
                        material.SetShaderParameter(ParamWaterDistort, new Vector2(refractScale, reflectScale));
                    }
                    if (texChanged) material.SetShaderParameter(ParamReflectionTex, tex);
                    if (matrixChanged || onChanged) material.SetShaderParameter(ParamReflectionVp, _matrix);
                }
            }
            else if (plane.LastWaterOn)
            {
                plane.LastWaterOn = false;
                foreach ((ShaderMaterial material, WaterMaterial _) in plane.Materials)
                    material.SetShaderParameter(ParamWaterOn, 0f);
            }
        }
        for (int s = rendered; s < _slots.Length; s++)
            if (_slots[s] is { } unused)
                StopSlot(unused);
        ActiveRenderedPlanes = rendered;
    }

    private Projection _matrix;

    // Points a pooled reflection slot's camera: from the mirrored eye, along the normal, near plane on the
    // water, with an off-centre frustum covering the visible part of the water. Returns false (clean fallback
    // to plain water) when nothing is visible or when extreme grazing angles produce a degenerate frustum
    // that would trip Godot's RenderingLightCuller::prepare_camera plane-intersection check.
    private bool Aim(Plane plane, int slotIndex, Camera3D eye, Vector3 origin, float bias, Vector2I size, Viewport mainViewport, out ViewportSlot? activeSlot)
    {
        activeSlot = null;
        System.Numerics.Vector3 mirrored = DpWaterModel.MirrorPoint(new System.Numerics.Vector3(origin.X, origin.Y, origin.Z),
            new System.Numerics.Vector3(plane.Normal.X, plane.Normal.Y, plane.Normal.Z), plane.Dist);
        Vector3 from = new(mirrored.X, mirrored.Y, mirrored.Z);
        float height = plane.Dist - plane.Normal.Dot(from);            // the mirrored eye's distance to the plane
        float near = height - bias;                                    // R_SetupView: the clip plane, moved back by the bias
        if (near < 0.5f || !float.IsFinite(near)) return false;

        // An orthonormal frame with -Z along the normal (a camera looks down its -Z axis).
        Vector3 z = -plane.Normal;
        Vector3 x = MathF.Abs(plane.Normal.Y) > 0.9f ? Vector3.Right : Vector3.Up.Cross(z).Normalized();
        x = (x - z * x.Dot(z)).Normalized();
        Vector3 y = z.Cross(x);

        // The water's bounds, flattened onto the plane and cut by the view: what the reflection has to cover.
        Vector3 centre = plane.Bounds.GetCenter();
        centre -= plane.Normal * (plane.Normal.Dot(centre) - plane.Dist);
        Vector3 extent = plane.Bounds.Size * 0.5f;
        float halfX = MathF.Abs(x.X) * extent.X + MathF.Abs(x.Y) * extent.Y + MathF.Abs(x.Z) * extent.Z;
        float halfY = MathF.Abs(y.X) * extent.X + MathF.Abs(y.Y) * extent.Y + MathF.Abs(y.Z) * extent.Z;
        _polygon.Clear();
        _polygon.Add(centre - x * halfX - y * halfY);
        _polygon.Add(centre + x * halfX - y * halfY);
        _polygon.Add(centre + x * halfX + y * halfY);
        _polygon.Add(centre - x * halfX + y * halfY);
        for (int pi = 0; pi < 6; pi++)
        {
            CameraFrustumCache.GetGodotPlane(pi, out Vector3 pn, out float pd);
            ClipOutward(_polygon, _scratch, pn, pd);
            (_polygon, _scratch) = (_scratch, _polygon);
            if (_polygon.Count < 3) return false;
        }
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        foreach (Vector3 point in _polygon)
        {
            Vector3 d = point - from;
            float px = d.Dot(x), py = d.Dot(y);
            minX = MathF.Min(minX, px); maxX = MathF.Max(maxX, px);
            minY = MathF.Min(minY, py); maxY = MathF.Max(maxY, py);
        }
        // A margin for the distortion's reach, then the window at the near plane (similar triangles).
        float margin = 0.04f * MathF.Max(maxX - minX, maxY - minY) + 8f;
        minX -= margin; maxX += margin; minY -= margin; maxY += margin;
        float scale = near / height;
        float windowWidth = (maxX - minX) * scale, windowHeight = (maxY - minY) * scale;
        if (!float.IsFinite(windowWidth) || !float.IsFinite(windowHeight) || windowWidth < 0.05f || windowHeight < 0.05f)
            return false;
        float aspect = size.X / (float)size.Y;
        if (windowWidth / windowHeight > aspect) windowHeight = windowWidth / aspect; else windowWidth = windowHeight * aspect;
        Vector2 offset = new((minX + maxX) * 0.5f * scale, (minY + maxY) * 0.5f * scale);

        // Guard against extreme grazing angles / off-axis slopes where left/right or top/bottom frustum planes
        // become nearly parallel and fail Godot's RenderingLightCuller::prepare_camera Plane::intersect_3 check.
        float halfW = windowWidth * 0.5f;
        float halfH = windowHeight * 0.5f;
        float maxSlopeX = (MathF.Abs(offset.X) + halfW) / near;
        float maxSlopeY = (MathF.Abs(offset.Y) + halfH) / near;
        if (!float.IsFinite(maxSlopeX) || !float.IsFinite(maxSlopeY) || maxSlopeX > 32f || maxSlopeY > 32f)
            return false;

        float far = MathF.Min(MathF.Max(eye.Far, near + 16f), MathF.Max(16384f, near * 2048f));
        Transform3D camXform = new(new Basis(x, y, z), from);
        Projection proj = Projection.CreateFrustum(
            offset.X - halfW, offset.X + halfW,
            offset.Y - halfH, offset.Y + halfH,
            near, far);
        if (!HasValidFrustumCorners(proj, camXform))
            return false;

        ViewportSlot slot = EnsureSlot(slotIndex, size, mainViewport);
        if (slot.Viewport.Size != size) slot.Viewport.Size = size;
        Camera3D camera = slot.Camera;
        // A water render draws neither water (its shader tests the bit) nor the first-person weapon.
        camera.CullMask = eye.CullMask & ~(DpSurfaceShaderGen.WaterRenderSkipBit | ViewModelRenderFx.RenderLayerBit);
        camera.KeepAspect = Camera3D.KeepAspectEnum.Height;
        camera.SetFrustum(windowHeight, offset, near, far);
        camera.GlobalTransform = camXform;
        _matrix = proj * new Projection(camXform.AffineInverse());
        CameraFrustumCache.AddSecondaryFrustumFromProjection(in proj, in camXform);
        System.Numerics.Vector3 qWaterFwd = Coords.ToQuake(-camXform.Basis.Z);
        float qWaterFwdLen = qWaterFwd.Length();
        if (qWaterFwdLen > 1e-6f)
            ActiveWaterViewsQuake.Add(new ParticleView(Coords.ToQuake(camXform.Origin), qWaterFwd / qWaterFwdLen));
        if (!slot.Rendering)
        {
            slot.Rendering = true;
            if (Net.CameraTrace.Active)
                GD.Print($"[water] reflection slot {slotIndex} {size} at {plane.Bounds.GetCenter()}");
            slot.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Always;
        }
        activeSlot = slot;
        return true;
    }

    private static bool HasValidFrustumCorners(in Projection proj, in Transform3D camXform)
    {
        Godot.Plane pNear = proj.GetProjectionPlane(Projection.Planes.Near);
        Godot.Plane pFar = proj.GetProjectionPlane(Projection.Planes.Far);
        Godot.Plane pLeft = proj.GetProjectionPlane(Projection.Planes.Left);
        Godot.Plane pRight = proj.GetProjectionPlane(Projection.Planes.Right);
        Godot.Plane pTop = proj.GetProjectionPlane(Projection.Planes.Top);
        Godot.Plane pBottom = proj.GetProjectionPlane(Projection.Planes.Bottom);
        if (pNear.Normal.LengthSquared() < 1e-6f || pFar.Normal.LengthSquared() < 1e-6f
            || pLeft.Normal.LengthSquared() < 1e-6f || pRight.Normal.LengthSquared() < 1e-6f
            || pTop.Normal.LengthSquared() < 1e-6f || pBottom.Normal.LengthSquared() < 1e-6f)
            return false;
        pNear = camXform * pNear; pFar = camXform * pFar;
        pLeft = camXform * pLeft; pRight = camXform * pRight;
        pTop = camXform * pTop; pBottom = camXform * pBottom;
        return pNear.Intersect3(pLeft, pTop).HasValue
            && pNear.Intersect3(pLeft, pBottom).HasValue
            && pNear.Intersect3(pRight, pTop).HasValue
            && pNear.Intersect3(pRight, pBottom).HasValue
            && pFar.Intersect3(pLeft, pTop).HasValue
            && pFar.Intersect3(pLeft, pBottom).HasValue
            && pFar.Intersect3(pRight, pTop).HasValue
            && pFar.Intersect3(pRight, pBottom).HasValue;
    }

    private List<Vector3> _polygon = new(12), _scratch = new(12);

    // Sutherland-Hodgman against one outward-facing plane (dot(normal, p) - dist <= 0 is inside).
    private static void ClipOutward(List<Vector3> polygon, List<Vector3> result, Vector3 normal, float dist)
    {
        result.Clear();
        for (int i = 0; i < polygon.Count; i++)
        {
            Vector3 a = polygon[i], b = polygon[(i + 1) % polygon.Count];
            float da = normal.Dot(a) - dist, db = normal.Dot(b) - dist;
            if (da <= 0f) result.Add(a);
            if ((da < 0f && db > 0f) || (da > 0f && db < 0f)) result.Add(a + (b - a) * (da / (da - db)));
        }
    }

    private static bool InView(Aabb bounds, Godot.Collections.Array<Godot.Plane> frustum, Vector3 inside)
    {
        foreach (Godot.Plane side in frustum)
        {
            bool keepNegative = side.DistanceTo(inside) <= 0f;
            bool any = false;
            for (int i = 0; i < 8 && !any; i++)
            {
                float d = side.DistanceTo(bounds.GetEndpoint(i));
                any = keepNegative ? d <= 0f : d >= 0f;
            }
            if (!any) return false;
        }
        return true;
    }

    private static float DistanceTo(Aabb bounds, Vector3 point)
    {
        Vector3 nearest = point.Clamp(bounds.Position, bounds.End);
        return nearest.DistanceTo(point);
    }

    // ---- finding the water of a level: once per level, from the cell meshes the map loader built -------------

    private void Scan()
    {
        _scannedGeneration = ShadowSettings.WorldCellGeneration;
        StopAllSlots();
        _planes.Clear();
        _applied = false;
        ActiveMapHasPlanes = false;

        foreach (GeometryInstance3D cell in ShadowSettings.WorldCells())
        {
            if (cell is not MeshInstance3D { Mesh: ArrayMesh mesh }) continue;
            for (int surface = 0, count = mesh.GetSurfaceCount(); surface < count; surface++)
            {
                WaterMaterial? source = Find(mesh.SurfaceGetMaterial(surface));
                if (source is null) continue;
                Godot.Collections.Array arrays = mesh.SurfaceGetArrays(surface);
                Vector3[] vertices = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                Vector3[] normals = arrays[(int)Mesh.ArrayType.Normal].AsVector3Array();
                if (vertices.Length == 0 || normals.Length != vertices.Length) continue;
                // R_Water_AddWaterPlane: the normal is the sum of the vertex normals, the distance that of the
                // bounds' centre.
                Vector3 sum = Vector3.Zero;
                Aabb bounds = new(vertices[0], Vector3.Zero);
                for (int i = 0; i < vertices.Length; i++) { sum += normals[i]; bounds = bounds.Expand(vertices[i]); }
                if (sum.LengthSquared() < 1e-6f) continue;
                Vector3 normal = sum.Normalized();
                float dist = normal.Dot(bounds.GetCenter());
                Plane? found = null;
                foreach (Plane known in _planes)
                {
                    if (!DpWaterModel.SamePlane(new System.Numerics.Vector3(normal.X, normal.Y, normal.Z), dist,
                            new System.Numerics.Vector3(known.Normal.X, known.Normal.Y, known.Normal.Z), known.Dist)) continue;
                    found = known;
                    break;
                }
                if (found is null)
                {
                    if (_planes.Count >= DpWaterModel.MaxPlanes) continue;   // the surface keeps the plain material
                    found = new Plane { Normal = normal, Dist = dist, Bounds = bounds };
                    _planes.Add(found);
                }
                else found.Bounds = found.Bounds.Merge(bounds);
                // One material per plane: each plane has its own reflection. A surface an earlier scan already
                // gave a plane's copy keeps that copy.
                ShaderMaterial current = (ShaderMaterial)mesh.SurfaceGetMaterial(surface);
                if (source.PlaneOwned)
                {
                    bool listed = false;
                    foreach ((ShaderMaterial material, WaterMaterial _) in found.Materials) listed |= ReferenceEquals(material, current);
                    if (!listed) { current.Shader = source.Plain; found.Materials.Add((current, source)); }
                    continue;
                }
                ShaderMaterial? own = null;
                foreach ((ShaderMaterial material, WaterMaterial from) in found.Materials)
                    if (ReferenceEquals(from.Def, source.Def) && ReferenceEquals(from.Water, source.Water)) { own = material; break; }
                if (own is null)
                {
                    // Duplicate only copies uniforms declared by the plain shader. Replay the full
                    // binding list, including the live pass's Fresnel, alpha and tint parameters.
                    own = AssetSystem.CloneShaderMaterialFast(current, source.Plain);
                    WaterMaterial copy = new() { Material = new WeakReference<ShaderMaterial>(own), Plain = source.Plain, Water = source.Water, Def = source.Def, PlaneOwned = true };
                    lock (s_materials) s_materials.Add(copy);
                    found.Materials.Add((own, copy));
                }
                mesh.SurfaceSetMaterial(surface, own);
            }
        }
        ActiveMapHasPlanes = _planes.Count > 0;
    }

    private float Cvar(string name, float fallback)
    {
        if (CvarSource is { } source) return source(name, fallback);
        string s = MenuState.Cvars.GetString(name);
        return string.IsNullOrWhiteSpace(s) ? fallback : MenuState.Cvars.GetFloat(name);
    }
}

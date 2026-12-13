using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;  // WarpzoneTrace, WarpzoneManager, Warpzone, WarpzoneTransform
using VortexArena.Common.Services;  // Api
using NVec3 = System.Numerics.Vector3;
// Coords (Quake<->Godot axis swap) lives in the parent VortexArena.Game namespace — reachable implicitly.

namespace VortexArena.Game.Client;

/// <summary>
/// The client-side warpzone PORTAL render — the C# stand-in for DarkPlaces' engine <c>r_water</c> portal pass
/// (Base renders <c>dpcamera</c> surfaces with a <c>setcamera_transform</c> callback + a true oblique clip at
/// the exit plane; Godot has neither, so we use a <see cref="SubViewport"/> per portal window).
///
/// <para><b>Technique: window-anchored PERSPECTIVE camera + projective UV sampling.</b> Per frame the portal
/// camera sits at the WARP-TRANSFORMED main-camera eye (correct parallax) with its orientation FIXED along the
/// exit plane's normal, and a symmetric perspective cone sized to cover the window:</para>
/// <list type="bullet">
///   <item>because the view axis IS the plane normal, <c>near = planeDist + 1/256</c> clips the plane-coincident
///   wall face (warpzone surfaces are painted on solid walls) and everything nearer — the oblique-equivalent
///   clip, without <c>Camera3D.SetFrustum</c>: Godot's FRUSTUM projection never rendered small-AABB instances
///   (items/players) here and its light culler rejected the matrices outright ("prepare_camera" spam);</item>
///   <item>the window is an off-center subrect of the image — the quad maps each fragment's in-plane position
///   through the exit projection (<c>wz_off/wz_dist/wz_tan</c> uniforms), no screen-UV coupling at all;</item>
///   <item>the render target stays SQUARE and only re-sizes on the (rare) adaptive-resolution bucket change:
///   frequent SubViewport resizes while its texture is bound in a live material corrupt the renderer
///   ("uninitialized RID" storm → BLIT_PASS segfault, observed live).</item>
/// </list>
///
/// <para>Windows come from <see cref="MapLoader.BuildPortalSurfaces"/> (only true <c>dpcamera</c> shaders; the
/// pocket decor — backdrop/rims — is layered off portal cameras, and all portal windows live on
/// <see cref="PortalSurfaceLayerBit"/> which portal cameras exclude: no portal-in-portal feedback, a distant
/// portal seen through a portal shows its authored backdrop, DP's no-recursion fallback). Each window matches a
/// linked <see cref="Warpzone"/> in <see cref="WarpzoneTrace.AmbientManager"/> by plane coincidence.</para>
///
/// <para><b>Listen-host only</b> (the zone transforms live in <see cref="WarpzoneTrace.AmbientManager"/>, which
/// a pure remote/dedicated-server client does not have — networking them is a follow-up). When the manager is
/// absent, or a surface matches no zone, the surface keeps the dark-mirror placeholder (no regression). Gated by
/// <c>cl_portal_render</c> (default 1). A window is only re-rendered while its surface is on screen
/// (<see cref="VisibleOnScreenNotifier3D"/>) AND the main camera is on the FRONT side of its plane.</para>
///
/// <para><b>Debug</b>: <c>sv_warpzone_trace 1</c> logs a 1Hz gate/pose line per portal; <c>wz_portal_dump 1</c>
/// additionally saves each portal texture + the main view to <c>screenshots/portal-debug/</c>;
/// <c>wz_portal_force 1</c> bypasses the visibility gates for scripted runs.</para>
/// </summary>
public partial class PortalRenderer : Node3D
{
    private readonly List<(MeshInstance3D Surface, VortexArena.Common.Framework.Entity Brush)> _brushSurfaces = new();
    private const int MaxPortals = 6; // cap the per-frame extra scene renders

    // Cached shader-param names — hoisted out of the per-frame portal drive so the implicit string→StringName
    // conversion (godot#105750, analyzer XG0002) doesn't allocate a StringName every frame per portal.
    private static readonly StringName ParamPortalTex = "portal_tex";
    private static readonly StringName ParamWzCenter = "wz_center";
    private static readonly StringName ParamWzRight = "wz_right";
    private static readonly StringName ParamWzUp = "wz_up";
    private static readonly StringName ParamWzOff = "wz_off";
    private static readonly StringName ParamWzDist = "wz_dist";
    private static readonly StringName ParamWzTan = "wz_tan";
    private static readonly StringName ParamWzUvTest = "wz_uvtest";

    /// <summary>Render layer 20 — portal window quads live here (exclusively) so portal cameras can
    /// exclude them (no portal-in-portal feedback). The pocket DECOR nodes join the same layer. The main
    /// camera's default cull mask includes layer 20, so everything stays visible to the player.</summary>
    private const uint PortalSurfaceLayerBit = 1u << 19;

    /// <summary>Active exit-side viewpoints (Quake). Linked windows contribute a point 8qu beyond the
    /// exit plane and fixed cameras contribute their target origin. The PVS cullers (<see cref="WorldPvsCuller"/> / ClientWorld's entity cull) UNION
    /// these with the main camera's cluster: they hide nodes via <c>Visible=false</c>, which applies to EVERY
    /// viewport sharing the World3D — without the union the exit room's cells are hidden for the portal camera
    /// (the main camera can't see them) and the portal renders black. Anything visible THROUGH the window is
    /// covered by the window-point cluster (every through-window sightline crosses the window plane).
    /// Rebuilt every frame by the live renderer; empty when no portal is rendering (menus, remote clients).</summary>
    public static readonly List<NVec3> ActiveExitViewsQuake = new();

    private sealed class Portal
    {
        public MeshInstance3D Surface = null!;
        public Warpzone? Zone;                // live server/static zone ref so moving/reconnected portals stay in sync
        public WarpzoneTransform Transform;
        public Transform3D LastSurfaceXform;  // detect moving portal surface mesh transforms
        public Vector3 LocalOriginG;          // initial wz_origin in Surface-local Godot coords
        public Func<WarpzoneCamera.Pose?>? FixedCamera;
        public uint OriginalLayers;
        public SubViewport Viewport = null!;
        public Camera3D Cam = null!;
        public ShaderMaterial Material = null!;
        public VisibleOnScreenNotifier3D Notifier = null!;
        public NVec3 InOriginQ, InForwardQ;   // the matched zone's IN plane (Quake) — the facing gate
        public NVec3 EntryCenterQ, InRightQ, InUpQ; // the window mesh center & in-plane axes (Quake)
        public NVec3 ExitCenterQ;             // the window center mapped onto the EXIT plane (Quake)
        public NVec3 OutFwdQ, OutRightQ, OutUpQ; // the exit plane basis (Quake) — the fixed camera orientation
        public float HalfR, HalfU;            // window half-extents along OutRight/OutUp (world units)
        public NVec3 ExitViewQuake;           // exit window center +8qu out — the PVS-union viewpoint
        public Basis ExitBasisG;              // precomputed Godot camera basis (fixed per portal)
        public float NextGrowOk;              // adaptive-resolution grow cooldown (wall seconds)
        public float NextShrinkOk;            // adaptive-resolution shrink cooldown (wall seconds)
        public bool SizeInitialized;          // first visible frame snaps immediately to target size
    }

    private readonly List<Portal> _portals = new();
    private Camera3D? _mainCamera;
    private bool _built;
    private float _lastTrace = -1f;   // 1Hz gate-trace clock (sv_warpzone_trace)
    private bool _warpzoneOffLogged;  // one-shot: r_warpzone 0 froze the views

    /// <summary>wz_portal_scan (debug, one-shot): list every MeshInstance3D in the tree whose world AABB
    /// intersects the first portal's window region — identifies WHICH node actually draws there.</summary>
    private bool _scanned;
    private void ScanWindowRegion(Portal p)
    {
        if (_scanned) return;
        _scanned = true;
        Vector3 c = Coords.ToGodot(p.InOriginQ);
        var probe = new Aabb(c - new Vector3(70, 70, 70), new Vector3(140, 140, 140));
        var stack = new Stack<Node>();
        stack.Push(GetTree().Root);
        while (stack.Count > 0)
        {
            Node n = stack.Pop();
            foreach (Node ch in n.GetChildren()) stack.Push(ch);
            if (n is MeshInstance3D mi && GodotObject.IsInstanceValid(mi))
            {
                Aabb world = mi.GlobalTransform * mi.GetAabb();
                if (!world.Intersects(probe)) continue;
                string mat = mi.MaterialOverride is not null ? mi.MaterialOverride.GetType().Name + "(override)"
                    : (mi.Mesh is not null && mi.Mesh.GetSurfaceCount() > 0 && mi.Mesh.SurfaceGetMaterial(0) is { } m0
                        ? m0.GetType().Name : "none");
            GD.Print($"[portal-scan] '{mi.GetPath()}' visible={mi.IsVisibleInTree()} layers={mi.Layers:X} "
                    + $"aabb={world.Position}+{world.Size} mat={mat}");
            }
        }
    }

    /// <summary>wz_portal_dump: save this portal's viewport image (+ the main view once per sweep) to
    /// screenshots/portal-debug/ — always-latest filenames, no accumulation — and log the portal camera's pose
    /// so the exit-camera's actual view can be inspected offline.</summary>
    private void DumpDebugImages(Portal p)
    {
        try
        {
            string dir = ProjectSettings.GlobalizePath("res://screenshots/portal-debug");
            System.IO.Directory.CreateDirectory(dir);
            int idx = _portals.IndexOf(p);
            p.Viewport.GetTexture().GetImage().SavePng($"{dir}/portal{idx}.png");
            int lookAt = (int)Api.Cvars.GetFloat("wz_portal_lookat");
            int selected = Mathf.Clamp(lookAt - (lookAt >= 11 ? 11 : 1), 0, _portals.Count - 1);
            if (idx == selected && GetViewport() is { } mv)
                mv.GetTexture().GetImage().SavePng($"{dir}/main.png");
            long objs = RenderingServer.ViewportGetRenderInfo(p.Viewport.GetViewportRid(),
                RenderingServer.ViewportRenderInfoType.Visible, RenderingServer.ViewportRenderInfo.ObjectsInFrame);
            long mainObjs = GetViewport() is { } mv2 ? RenderingServer.ViewportGetRenderInfo(mv2.GetViewportRid(),
                RenderingServer.ViewportRenderInfoType.Visible, RenderingServer.ViewportRenderInfo.ObjectsInFrame) : -1;
            GD.Print($"[portal] dump portal{idx}: camG={p.Cam.GlobalPosition} near={p.Cam.Near:F2} "
                + $"size={p.Viewport.Size} halfR={p.HalfR:F0} halfU={p.HalfU:F0} exitC={p.ExitCenterQ} "
                + $"objs={objs} mainObjs={mainObjs}");

            // Entity probe: every MeshInstance3D under the "Render" node (ClientWorld — all runtime entities)
            // within 400qu of this portal's exit center — visibility flags + whether the portal camera's
            // frustum SHOULD contain it. Identifies why entities don't show through portals.
            if (GetParent() is Node ng && ng.GetNodeOrNull("Render") is Node3D render)
            {
                Vector3 exitG = Coords.ToGodot(p.ExitCenterQ);
                var st = new Stack<Node>();
                st.Push(render);
                while (st.Count > 0)
                {
                    Node n = st.Pop();
                    foreach (Node ch in n.GetChildren()) st.Push(ch);
                    if (n is not MeshInstance3D mi || !GodotObject.IsInstanceValid(mi)) continue;
                    if (mi.GlobalPosition.DistanceTo(exitG) > 400f) continue;
                    Vector3 local = p.Cam.GlobalBasis.Inverse() * (mi.GlobalPosition - p.Cam.GlobalPosition);
                    GD.Print($"[portal-ent] '{mi.GetPath()}' vis={mi.IsVisibleInTree()} layers={mi.Layers:X} "
                        + $"pos={mi.GlobalPosition} camLocal={local} near={p.Cam.Near:F1}");
                }
            }
        }
        catch (System.Exception e)
        {
            GD.Print($"[portal] dump failed: {e.Message}");
        }
    }

    // Keep each feed bound to its own material while sharing compiled shader code.
    // Both shaders sample the SubViewport texture RAW (no `source_color`) and route it through `dp_fb`:
    // the portal SubViewport shares the main World3D/WorldEnvironment, so under `r_darkplaces_colour 1`
    // (`dp_framebuffer = 1`) its resolved output already holds display values (canceling `linear_to_srgb`
    // via InverseOutputTable) and must be written straight into the main display-value buffer; under
    // `r_darkplaces_colour 0` (`dp_framebuffer = 0`) the output is sRGB-encoded and `dp_fb` decodes it
    // back to linear light. Using `: source_color` always decoded the texture even when `dp_framebuffer = 1`,
    // applying an unwanted sRGB-to-linear darkening curve across every portal plane.
    private static Shader? _sharedPortalShader;
    private static Shader SharedPortalShader => _sharedPortalShader ??= new Shader { Code = PortalShader };

    private static Shader? _fixedCameraShader;
    private static Shader FixedCameraShader => _fixedCameraShader ??= new Shader { Code = FixedCameraShaderCode };

    private const string FixedCameraShaderCode =
        "shader_type spatial;\n" +
        "render_mode unshaded, depth_draw_opaque;\n" +
        "uniform sampler2D portal_tex : filter_linear, repeat_disable;\n" +
        DisplayFramebuffer.ShaderFunctions +
        "void fragment() { ALBEDO = dp_fb(texture(portal_tex, UV).rgb); }\n";

    private const string PortalShader =
        "shader_type spatial;\n" +
        "render_mode unshaded, cull_disabled, depth_draw_opaque;\n" +
        "uniform sampler2D portal_tex : filter_linear, repeat_disable;\n" +
        "uniform vec3 wz_center;\n" +   // entry window center (Godot world)
        "uniform vec3 wz_right;\n" +    // entry plane right (unit, Godot world)
        "uniform vec3 wz_up;\n" +       // entry plane up (unit, Godot world)
        "uniform vec2 wz_off;\n" +      // exit-cam lateral offset of the window center (right, up)
        "uniform float wz_dist;\n" +    // exit-cam perpendicular distance to the exit plane
        "uniform vec2 wz_tan;\n" +      // tan(halfFovX), tan(halfFovY) of the exit camera
        "uniform float wz_uvtest = 0.0;\n" +   // debug: paint the computed UV as color (red=u, green=v)
        "varying vec3 wpos;\n" +
        DisplayFramebuffer.ShaderFunctions +
        // Extend the coplanar surface very slightly under the rim. Expanding all vertices
        // around the same center keeps shared edges coincident, including BSP T-junctions.
        "void vertex() {\n" +
        "    wpos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;\n" +
        "    wpos = wz_center + (wpos - wz_center) * 1.002;\n" +
        "    POSITION = PROJECTION_MATRIX * VIEW_MATRIX * vec4(wpos, 1.0);\n" +
        "}\n" +
        "void fragment() {\n" +
        "    vec3 d = wpos - wz_center;\n" +
        "    float a = dot(d, wz_right);\n" +
        "    float b = dot(d, wz_up);\n" +
        "    vec2 ndc = vec2(wz_off.x - a, wz_off.y + b) / (wz_dist * wz_tan);\n" +
        "    vec2 uv = vec2(0.5 + 0.5 * ndc.x, 0.5 - 0.5 * ndc.y);\n" +
        "    if (wz_uvtest > 1.5) { ALBEDO = vec3(1.0, 0.0, 1.0); }\n" +           // 2 = solid magenta (which-quad probe)
        "    else if (wz_uvtest > 0.5) { ALBEDO = vec3(uv, 0.0); } else {\n" +      // 1 = paint UVs
        "    vec2 border = 0.5 / vec2(textureSize(portal_tex, 0));\n" +
        "    ALBEDO = dp_fb(texture(portal_tex, clamp(uv, border, 1.0 - border)).rgb); }\n" +
        "}\n";

    /// <summary>
    /// Point the renderer at a DIFFERENT world root and rebuild from scratch.
    ///
    /// <see cref="Setup"/> deliberately builds once and latches, because on the normal path the map root lives
    /// as long as the map does. The editor breaks that assumption: it swaps the compiled world out for one
    /// regenerated from the document, and again on every geometry edit, so the portals built against the old
    /// root are attached to nodes that are now hidden or freed — the warpzone stops rendering and shows its
    /// flat placeholder shader instead.
    /// </summary>
    public void Rebind(Node3D mapRoot, Camera3D mainCamera, WarpzoneManager? mapZones = null,
        Func<int, WarpzoneCamera.Pose?>? remoteCameraPose = null)
    {
        foreach (Portal p in _portals)
        {
            // The window keeps its placeholder look rather than a material pointing at a freed viewport.
            if (GodotObject.IsInstanceValid(p.Surface))
            {
                p.Surface.MaterialOverride = null;
                p.Surface.Layers = p.OriginalLayers;
            }
            if (GodotObject.IsInstanceValid(p.Notifier))
                p.Notifier.QueueFree();
            if (GodotObject.IsInstanceValid(p.Viewport))
                p.Viewport.QueueFree();
        }
        _portals.Clear();
        foreach (var (surface, _) in _brushSurfaces)
            if (GodotObject.IsInstanceValid(surface)) surface.Transform = Transform3D.Identity;
        _brushSurfaces.Clear();
        ActiveExitViewsQuake.Clear();
        _built = false;
        _scanned = false;
        Setup(mapRoot, mainCamera, mapZones, remoteCameraPose);
    }

    /// <summary>Wire the renderer: the map root (whose "Portals" child holds the window meshes) and the live
    /// first-person camera. Builds the per-portal SubViewports once; safe to call when there are no portals.</summary>
    public void Setup(Node3D mapRoot, Camera3D mainCamera, WarpzoneManager? mapZones = null,
        Func<int, WarpzoneCamera.Pose?>? remoteCameraPose = null)
    {
        _mainCamera = mainCamera;
        if (_built || mapRoot is null || mainCamera is null)
            return;
        _built = true;

        if (DisplayServer.GetName() == "headless" || Api.Services is null || !PortalRenderEnabled())
            return; // disabled → portal surfaces keep their placeholder material

        WarpzoneManager? zones = mapZones ?? WarpzoneTrace.AmbientManager;

        Node? portalsRoot = mapRoot.GetNodeOrNull("Portals");
        if (portalsRoot is null)
            return; // map has no warpzone surfaces

        Viewport? mainVp = GetViewport();

        foreach (Node child in portalsRoot.GetChildren())
        {
            if (child is not MeshInstance3D surface)
                continue;
            // Warpzone pocket DECOR (the authored backdrop + rims, see MapLoader.BuildPortalSurfaces): visible
            // to the player as authored, EXCLUDED from every portal camera (they sit inside the pocket volume
            // the frustum's near plane grazes).
            Warpzone? owner = null;
            if (zones is not null && surface.HasMeta("wz_brush"))
            {
                string model = surface.GetMeta("wz_brush").AsString();
                foreach (var zone in zones.Zones)
                {
                    if (zone.Owner is not null || zone.Trigger is not { } brush || brush.Model != model) continue;
                    owner = zone;
                    _brushSurfaces.Add((surface, brush));
                    break;
                }
            }
            if (surface.HasMeta("wz_decor"))
            {
                surface.Layers = PortalSurfaceLayerBit;
                continue;
            }
            if (!surface.HasMeta("wz_origin"))
                continue;
            if (_portals.Count >= MaxPortals)
            {
                GD.Print($"[PortalRenderer] portal cap {MaxPortals} reached — remaining surfaces keep the placeholder");
                break;
            }

            // Surface plane in QUAKE space (stored raw in the Vector3 metas by MapLoader).
            Vector3 og = (Vector3)surface.GetMeta("wz_origin");
            NVec3 surfOrigin = new(og.X, og.Y, og.Z);
            Vector3 ng = (Vector3)surface.GetMeta("wz_normal");
            NVec3 surfNormal = new(ng.X, ng.Y, ng.Z);

            Func<WarpzoneCamera.Pose?>? fixedCamera = null;
            Warpzone? matchedZone = null;
            WarpzoneTransform t = default;
            if (surface.HasMeta("wz_camera_model"))
            {
                int model = surface.GetMeta("wz_camera_model").AsInt32();
                if (remoteCameraPose is not null)
                    fixedCamera = () => remoteCameraPose(model);
                else if (zones is not null)
                {
                    string modelName = "*" + model;
                    foreach (WarpzoneCamera camera in zones.Cameras)
                    {
                        if (camera.Surface.IsFreed || camera.Surface.Model != modelName)
                            continue;
                        fixedCamera = () => camera.Surface.IsFreed ? null : camera.View;
                        break;
                    }
                }
                if (fixedCamera is null)
                    continue;
            }
            else if (owner is not null)
            {
                matchedZone = owner;
                t = owner.Transform;
            }
            else if (zones is null || !TryMatchZone(zones, surfOrigin, surfNormal, out matchedZone, out t))
                continue;

            // The window rectangle on the EXIT plane: warp the entry mesh's corners through the zone and
            // measure their spread along the exit plane's in-plane basis. (A rotation preserves extents, so
            // these also serve the entry-side shader mapping.)
            NVec3 exitCenter = t.Valid ? t.TransformOrigin(surfOrigin) : default;
            Aabb local = surface.GetAabb();
            float halfR = 1f, halfU = 1f;
            for (int i = 0; t.Valid && i < 8; i++)
            {
                Vector3 cornerG = surface.GlobalTransform * local.GetEndpoint(i);
                NVec3 cQ = t.TransformOrigin(Coords.ToQuake(cornerG)) - exitCenter;
                halfR = Mathf.Max(halfR, Mathf.Abs(NVec3.Dot(cQ, t.OutRight)));
                halfU = Mathf.Max(halfU, Mathf.Abs(NVec3.Dot(cQ, t.OutUp)));
            }

            // Linked windows start at a modest size and snap to exact frustum-matched buckets on the first
            // visible frame. Fixed monitors map a viewport with the main view's aspect through brush UVs.
            var size = new Vector2I(512, 512);
            if (fixedCamera is not null && mainVp is not null)
            {
                Vector2 screen = mainVp.GetVisibleRect().Size;
                size.X = Mathf.RoundToInt(size.Y * screen.Aspect());
            }

            var vp = new SubViewport
            {
                Name = $"PortalView_{_portals.Count}",
                Size = size,
                RenderTargetUpdateMode = fixedCamera is null && t.Valid
                    ? SubViewport.UpdateMode.Always
                    : SubViewport.UpdateMode.Disabled,
                // The portal camera hugs the exit plane from behind: occlusion culling would cull the whole
                // room whenever a config enables it (the camera is inside the wall volume). The frustum clip
                // does the real work.
                UseOcclusionCulling = false,
            };
            if (mainVp is not null)
            {
                vp.World3D = mainVp.World3D;     // share the live scene (map, players, effects, sun)
                // (draws 2026-08-02) MSAA inherit is now a cvar: a portal texture sampled through a
                // projective UV gains little from 4x MSAA and pays 4x the fragment/resolve cost — AND a
                // differing portal MSAA level is a new PSO family the warm pass must cover, so the DEFAULT
                // stays inherit (parity). `cl_portal_msaa 0` renders portals MSAA-off for the cheap path.
                bool inheritMsaa = ReadClientFloat("cl_portal_msaa", 1f) != 0f;
                vp.Msaa3D = inheritMsaa ? mainVp.Msaa3D : Viewport.Msaa.Disabled;
                vp.ScreenSpaceAA = mainVp.ScreenSpaceAA;
                vp.UseDebanding = mainVp.UseDebanding;
                vp.AnisotropicFilteringLevel = mainVp.AnisotropicFilteringLevel;
            }
            else
            {
                vp.OwnWorld3D = true;
            }
            AddChild(vp);

            // Fixed orientation: perpendicular to the exit plane, looking INTO the exit room. Basis columns =
            // (right, up, -forward) in Godot space. KeepHeight ensures camTanX == camTanY * aspect.
            var basis = t.Valid
                ? new Basis(Coords.ToGodot(t.OutRight), Coords.ToGodot(t.OutUp), -Coords.ToGodot(t.OutForward))
                : Basis.Identity;
            var cam = new Camera3D
            {
                Name = "PortalCam",
                Current = true,
                KeepAspect = Camera3D.KeepAspectEnum.Height,
                // Exclude the portal surfaces themselves (no portal-in-portal feedback) AND the first-person
                // viewmodel layer: DP hides RENDER_VIEWMODEL entities in every reflection/refraction sub-view
                // (gl_rmain.c R_View_UpdateEntityVisible renderimask), and the gun's short-depth-range remap
                // would otherwise smear it across the whole portal image whenever a portal shows your position.
                CullMask = mainCamera.CullMask & ~(PortalSurfaceLayerBit | ViewModelRenderFx.RenderLayerBit),
            };
            vp.AddChild(cam);
            if (t.Valid)
                cam.GlobalBasis = basis;

            // Ensure global shader parameters (including dp_framebuffer used by DisplayFramebuffer.ShaderFunctions)
            // are registered before compiling the shared portal shaders.
            WorldTint.EnsureRegistered();

            // One shared Shader program for every portal (the code is a constant) — each portal's MATERIAL
            // stays its own (it carries that portal's viewport texture + plane params). Previously each of the
            // up-to-6 portals compiled an identical program with its own PSO family.
            var mat = new ShaderMaterial { Shader = fixedCamera is null ? SharedPortalShader : FixedCameraShader };
            mat.SetShaderParameter(ParamPortalTex, vp.GetTexture());
            if (fixedCamera is null && t.Valid)
            {
                mat.SetShaderParameter(ParamWzCenter, Coords.ToGodot(surfOrigin));
                mat.SetShaderParameter(ParamWzRight, Coords.ToGodot(t.InRight));
                mat.SetShaderParameter(ParamWzUp, Coords.ToGodot(t.InUp));
            }
            if ((fixedCamera is null && t.Valid) || (fixedCamera is not null && fixedCamera() is not null))
                surface.MaterialOverride = mat;
            uint originalLayers = surface.Layers;
            surface.Layers = PortalSurfaceLayerBit;

            // On-screen gate: only re-render the exit view while the window itself is visible to the main
            // camera. The window mesh is a FLAT quad — grow the notifier box so the culling test never sees a
            // degenerate AABB.
            var notifier = new VisibleOnScreenNotifier3D { Aabb = local.Grow(0.5f) };
            surface.AddChild(notifier);

            _portals.Add(new Portal
            {
                Surface = surface, Zone = matchedZone, Transform = t,
                LastSurfaceXform = surface.GlobalTransform,
                LocalOriginG = surface.GlobalTransform.AffineInverse() * Coords.ToGodot(surfOrigin),
                FixedCamera = fixedCamera, OriginalLayers = originalLayers,
                Viewport = vp, Cam = cam,
                Material = mat, Notifier = notifier,
                InOriginQ = t.Valid ? t.InOrigin : surfOrigin, InForwardQ = t.Valid ? t.InForward : surfNormal,
                EntryCenterQ = surfOrigin, InRightQ = t.InRight, InUpQ = t.InUp,
                ExitCenterQ = exitCenter, OutFwdQ = t.OutForward, OutRightQ = t.OutRight, OutUpQ = t.OutUp,
                HalfR = halfR, HalfU = halfU, ExitBasisG = basis,
                ExitViewQuake = t.OutOrigin + t.OutForward * 8f, // just inside the exit room's airspace
            });
        }

        if (_portals.Count > 0)
            GD.Print($"[PortalRenderer] {_portals.Count} live portal(s)");
    }

    private static float ReadClientFloat(string name, float fallback)
    {
        string ms = Menu.MenuState.Cvars.GetString(name);
        if (!string.IsNullOrWhiteSpace(ms))
            return Menu.MenuState.Cvars.GetFloat(name);
        if (Api.Services is not null)
        {
            string s = Api.Cvars.GetString(name);
            if (!string.IsNullOrWhiteSpace(s))
                return Api.Cvars.GetFloat(name);
        }
        return fallback;
    }

    /// <summary><c>cl_portal_render</c> — default ON (unset/empty enables it); explicit <c>0</c> falls back to the
    /// dark-mirror placeholder.</summary>
    private static bool PortalRenderEnabled() => ReadClientFloat("cl_portal_render", 1f) != 0f;

    /// <summary><c>cl_portal_resolution</c> — scale on the adaptive portal render resolution (default/unset 1.0;
    /// 0.5 = half detail for weak GPUs, 2 = supersample). Clamped to a sane range.</summary>
    private static float PortalResolutionScale()
    {
        // r_water_resolutionmultiplier is deliberately NOT read here. It is Base's "resolution of
        // reflections/refractions", and this renderer draws warpzones, not reflections - borrowing it would
        // re-create exactly the conflation the r_warpzone split just undid. Warpzone view resolution is
        // cl_portal_resolution, above.
        return Mathf.Clamp(ReadClientFloat("cl_portal_resolution", 1f), 0.25f, 2f);
    }

    public override void _ExitTree()
    {
        // Drop the published exit viewpoints with the renderer (a stale entry would feed the NEXT map's PVS
        // cullers clusters from the WRONG tree).
        ActiveExitViewsQuake.Clear();
    }

    public override void _Process(double delta)
    {
        // (P4 2026-07-03) Named profiler scope: the _Process side of the portal drive (gates, frustum math,
        // adaptive resize). The exit-view renders themselves land in rcpu/gpu — a hitch here with rcpu/gpu
        // spiking while portals are on screen still points at this pass. Registered in
        // FrameProfiler.TopLevelNodeScopes so it leaves proc:other.
        using var _ = FrameProfiler.Scope("portal.render");

        // Rebuilt every frame: only portals that actually render this frame contribute a PVS-union viewpoint.
        ActiveExitViewsQuake.Clear();
        if (_portals.Count == 0 || _mainCamera is null)
            return;

        // r_warpzone controls the linked portal and fixed camera passes. Unmatched surfaces never
        // reach this loop.
        //
        // This used to be gated on r_water, which was wrong twice over: it conflated two different features,
        // and r_water in DP means reflections/refractions - a pass this port does not have. Turning off
        // "Reflections" therefore killed warpzones, which is the opposite of what anyone wanted. They are
        // separate cvars now. 0 freezes the portal viewports rather than blacking them: the surfaces keep
        // their last rendered image, which is the cheapest honest reading of "stop spending GPU on this".
        // Read from the SHARED menu/console store, NOT the Api.Cvars gameplay facade. In a networked match
        // Api.Cvars is the listen SERVER's private store and the shared->server bridge only mirrors cvars the
        // server already has, so a client-only cvar like this one never arrives there and would read as unset
        // forever. (Same reasoning WorldTint documents; caught here by r_warpzone 0 doing nothing.)
        {
            string rw = Menu.MenuState.Cvars.GetString("r_warpzone");
            if (!string.IsNullOrWhiteSpace(rw) && Menu.MenuState.Cvars.GetFloat("r_warpzone") == 0f)
            {
                foreach (Portal frozen in _portals)
                    if (frozen.Viewport.RenderTargetUpdateMode != SubViewport.UpdateMode.Disabled)
                        frozen.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
                if (!_warpzoneOffLogged)
                {
                    _warpzoneOffLogged = true;
                    GD.Print($"[PortalRenderer] r_warpzone 0 - froze {_portals.Count} warpzone view(s).");
                }
                return;
            }
        }

        Camera3D main = _mainCamera;
        // NetGame.UpdateCamera has already posed the camera this frame (parent _Process runs before this
        // child's), so there is no lag.
        NVec3 camPosQ = Coords.ToQuake(main.GlobalPosition);

        // 1Hz gate trace (sv_warpzone_trace); wz_portal_force bypasses the gates for scripted debug runs;
        // wz_portal_dump saves the portal + main images on each trace tick.
        bool trace = false;
        if (Api.Services is not null && Api.Cvars.GetFloat("sv_warpzone_trace") != 0f)
        {
            float nowS = Time.GetTicksMsec() * 0.001f;
            if (nowS - _lastTrace >= 1f) { _lastTrace = nowS; trace = true; }
        }
        bool force = Api.Services is not null && Api.Cvars.GetFloat("wz_portal_force") != 0f;
        bool dump = trace && Api.Services is not null && Api.Cvars.GetFloat("wz_portal_dump") != 0f;

        // wz_portal_lookat N (debug): park the MAIN camera head-on in front of the Nth portal's window every
        // frame (after NetGame posed it), so scripted dump runs capture the on-quad result deterministically.
        // N >= 11: park INSIDE portal (N-10)'s EXIT room on the same sightline the portal camera uses — the
        // apples-to-apples entity-visibility comparison (main.png direct vs portalN.png through the seam).
        float lookat = Api.Services is not null ? Api.Cvars.GetFloat("wz_portal_lookat") : 0f;
        if (_portals.Count > 0 && lookat != 0f)
        {
            bool exitSide = lookat >= 11f;
            Portal t0 = _portals[Mathf.Clamp((int)lookat - (exitSide ? 11 : 1), 0, _portals.Count - 1)];
            NVec3 eye = exitSide
                ? t0.ExitCenterQ + t0.OutFwdQ * 4f
                : t0.InOriginQ + t0.InForwardQ * 90f + new NVec3(0f, 0f, 8f);
            NVec3 fwd = exitSide ? t0.OutFwdQ : -t0.InForwardQ;
            NVec3 up = new(0f, 0f, 1f);
            NVec3 right = NVec3.Normalize(NVec3.Cross(fwd, up));
            main.GlobalBasis = new Basis(Coords.ToGodot(right), Coords.ToGodot(up), -Coords.ToGodot(fwd));
            main.GlobalPosition = Coords.ToGodot(eye);
            camPosQ = eye;
        }

        foreach (var (surface, brush) in _brushSurfaces)
        {
            // The baked mesh already contains its BSP coordinates. Apply only
            // the live entity's translation and rotation, never its centroid.
            var pose = new Transform3D(Coords.EntityBasis(brush.Angles, brush.Model), Coords.ToGodot(brush.Origin));
            if (surface.Transform != pose) surface.Transform = pose;
        }

        foreach (Portal p in _portals)
        {
            if (p.FixedCamera is null && p.Zone is { } liveZone)
            {
                if (!liveZone.Linked || !liveZone.Transform.Valid)
                {
                    if (p.Viewport.RenderTargetUpdateMode != SubViewport.UpdateMode.Disabled)
                        p.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
                    if (p.Surface.MaterialOverride is not null)
                        p.Surface.MaterialOverride = null;
                    continue;
                }
                if (p.Surface.MaterialOverride != p.Material)
                    p.Surface.MaterialOverride = p.Material;
                SyncPortalFromZone(p, liveZone);
            }

            // Render gate: the window must be on screen AND the main camera on the FRONT side of the IN plane
            // (from behind you see the window's back face with whatever the texture last held; once the eye
            // actually crosses, WarpzoneFixView owns the whole screen). Disabled viewports keep their last
            // texture — a one-frame-stale image on re-entry, imperceptible.
            bool facing = NVec3.Dot(camPosQ - p.InOriginQ, p.InForwardQ) > 0f;
            // Notifiers report last frame. Never miss the first near-plane frame of a crossing.
            bool onScreen = p.Notifier.IsOnScreen() || (p.FixedCamera is null
                && NVec3.DistanceSquared(camPosQ, p.InOriginQ) <= p.HalfR * p.HalfR + p.HalfU * p.HalfU + 1024f);
            var fixedView = p.FixedCamera?.Invoke();
            bool hasView = p.FixedCamera is null || fixedView is not null;
            bool visible = hasView && ((facing && onScreen) || force);
            if (p.FixedCamera is not null && (p.Surface.MaterialOverride is not null) != hasView)
                p.Surface.MaterialOverride = hasView ? p.Material : null;

            // (draws 2026-08-02) `cl_portal_update_interval N` renders each visible portal every Nth frame
            // (phase-staggered by portal index so two portals never stack on one frame); a held frame keeps
            // the last texture — the same imperceptible-staleness contract the off-screen gate already relies
            // on. Default 1 = every frame (parity). The measured full-rate cost was ~1.4 ms p50 + ~2x draws
            // whenever a portal is visible (perf-campaign 07-06), so 2 halves the steady portal tax.
            if (visible && !force)
            {
                int interval = (int)ReadClientFloat("cl_portal_update_interval", 1f);
                if (interval > 1 && NVec3.Dot(camPosQ - p.InOriginQ, p.InForwardQ) > 16f
                    && (Godot.Engine.GetProcessFrames() + (ulong)_portals.IndexOf(p)) % (ulong)interval != 0)
                    visible = false; // hold last texture this frame
            }

            // Gate the write: RenderTargetUpdateMode is a RenderingServer call per assignment, and this loop
            // used to re-assert it for every portal every frame even when nothing changed.
            SubViewport.UpdateMode wantMode = visible ? SubViewport.UpdateMode.Always : SubViewport.UpdateMode.Disabled;
            if (p.Viewport.RenderTargetUpdateMode != wantMode)
                p.Viewport.RenderTargetUpdateMode = wantMode;
            if (trace)
            {
                GD.Print($"[portal] '{p.Surface.Name}' facing={facing} onScreen={onScreen} -> {(visible ? "RENDER" : "off")}"
                    + $" near={p.Cam.Near:F2} size={p.Viewport.Size} camQ={camPosQ} inO={p.InOriginQ} inF={p.InForwardQ}");
                // debug: paint the quad's computed UVs (1 → red=u, green=v; 2 → solid magenta) instead of the
                // texture. Read per frame — a Setup-time read can precede the cvar-store bridge sync.
                float uvtest = Api.Services is not null ? Api.Cvars.GetFloat("wz_portal_uvtest") : 0f;
                if (p.FixedCamera is null)
                    p.Material.SetShaderParameter(ParamWzUvTest, uvtest);
                if (uvtest != 0f)
                    GD.Print($"[portal] uvtest={uvtest} applied to '{p.Surface.Name}' mat={p.Surface.MaterialOverride == p.Material}");
            }
            if (dump && visible)
            {
                DumpDebugImages(p);
                ScanWindowRegion(_portals[0]);
            }
            if (!visible)
                continue;

            if (fixedView is { } pose)
            {
                // The target supplies the pose. The BSP face's UVs place the fixed image on the monitor.
                Common.Math.QMath.AngleVectors(pose.Angles, out var fwd, out var right, out var up);
                p.Cam.GlobalTransform = new Transform3D(
                    new Basis(Coords.ToGodot(right), Coords.ToGodot(up), -Coords.ToGodot(fwd)),
                    Coords.ToGodot(pose.Origin));
                p.Cam.SetPerspective(main.Fov, main.Near, main.Far);
                ActiveExitViewsQuake.Add(pose.Origin);
                continue;
            }

            ActiveExitViewsQuake.Add(p.ExitViewQuake); // PVS-union viewpoint for the cullers (see the field doc)

            // Clip the entry portal quad against the main camera's frustum, then compute the tightest
            // plane-aligned perspective cone covering the visible polygon and the exact viewport dimensions
            // required for 1:1 native screen sharpness (accounting for off-axis frustum expansion and aspect).
            Vector2 screenSize = GetViewport() is { } mvp
                ? mvp.GetVisibleRect().Size * Mathf.Max(mvp.Scaling3DScale, 0.25f)
                : new Vector2(1280f, 720f);
            Basis mainBasis = main.GlobalBasis;
            WarpzoneProjection.Result proj = WarpzoneProjection.Compute(new WarpzoneProjection.Input(
                CamPos: camPosQ,
                CamRight: Coords.ToQuake(mainBasis.X),
                CamUp: Coords.ToQuake(mainBasis.Y),
                CamForward: Coords.ToQuake(-mainBasis.Z),
                MainFovDeg: main.Fov,
                KeepWidth: main.KeepAspect == Camera3D.KeepAspectEnum.Width,
                MainNear: main.Near,
                ScreenWidth: screenSize.X,
                ScreenHeight: screenSize.Y,
                EntryCenter: p.EntryCenterQ,
                InRight: p.InRightQ,
                InUp: p.InUpQ,
                HalfRight: p.HalfR,
                HalfUp: p.HalfU,
                Transform: p.Transform,
                ExitCenter: p.ExitCenterQ,
                ResolutionScale: PortalResolutionScale(),
                ForceVisible: force));

            if (!proj.Visible)
            {
                p.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
                continue;
            }

            // (draws 2026-08-02) `cl_portal_min_px`: below this projected on-screen size the portal is not
            // worth a scene render at all — freeze it on its last texture (0 = off, parity).
            float minPx = ReadClientFloat("cl_portal_min_px", 0f);
            if (!force && minPx > 0f && proj.ProjectedScreenPx < minPx)
            {
                if (p.Viewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Always)
                    p.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
                continue;
            }

            // Adaptive discrete-bucket resize with asymmetric hysteresis: snap immediately on first view,
            // grow promptly as the viewer approaches or pans obliquely, and shrink lazily so strafing near
            // a bucket boundary never causes rapid SubViewport reallocations.
            Vector2I curSize = p.Viewport.Size;
            float nowR = Time.GetTicksMsec() * 0.001f;
            if (WarpzoneProjection.ShouldResize(
                    curSize.X, curSize.Y, proj.TargetWidth, proj.TargetHeight,
                    proj.WantWidth, proj.WantHeight, nowR,
                    ref p.NextGrowOk, ref p.NextShrinkOk, ref p.SizeInitialized,
                    out int nextW, out int nextH))
            {
                curSize = new Vector2I(nextW, nextH);
                p.Viewport.Size = curSize;
                // Re-bind the render-target texture after the reallocation so the material never samples
                // a stale RID.
                p.Material.SetShaderParameter(ParamPortalTex, p.Viewport.GetTexture());
            }

            // Match the camera FOV and shader `wz_tan` to the ACTUAL current viewport aspect so the
            // projective mapping stays geometrically exact even during shrink hysteresis.
            var (camTanX, camTanY, fovYDeg) = WarpzoneProjection.CameraTangents(
                proj.ReqTanX, proj.ReqTanY, curSize.X, curSize.Y);

            p.Cam.GlobalBasis = p.ExitBasisG;
            p.Cam.GlobalPosition = Coords.ToGodot(proj.PortalCamPos);
            p.Cam.SetPerspective(fovYDeg, proj.PlaneDist + 0.00390625f, main.Far);

            // Feed the projective mapping (see PortalShader): the window subrect of the exit image.
            p.Material.SetShaderParameter(ParamWzOff, new Vector2(proj.OffsetX, proj.OffsetY));
            p.Material.SetShaderParameter(ParamWzDist, proj.PlaneDist);
            p.Material.SetShaderParameter(ParamWzTan, new Vector2(camTanX, camTanY));
        }
    }

    /// <summary>Refresh cached plane, exit basis, aperture extents, and shader uniforms when a moving or
    /// reconnected warpzone changes its transform or surface mesh pose.</summary>
    private static void SyncPortalFromZone(Portal p, Warpzone wz)
    {
        WarpzoneTransform t = wz.Transform;
        Transform3D xform = p.Surface.GlobalTransform;
        if (t.Matches(p.Transform) && xform == p.LastSurfaceXform)
            return;

        NVec3 entryCenter = Coords.ToQuake(xform * p.LocalOriginG);
        NVec3 exitCenter = t.TransformOrigin(entryCenter);
        Aabb local = p.Surface.GetAabb();
        float halfR = 1f, halfU = 1f;
        for (int i = 0; i < 8; i++)
        {
            Vector3 cornerG = xform * local.GetEndpoint(i);
            NVec3 cQ = t.TransformOrigin(Coords.ToQuake(cornerG)) - exitCenter;
            halfR = Mathf.Max(halfR, Mathf.Abs(NVec3.Dot(cQ, t.OutRight)));
            halfU = Mathf.Max(halfU, Mathf.Abs(NVec3.Dot(cQ, t.OutUp)));
        }

        p.Transform = t;
        p.LastSurfaceXform = xform;
        p.InOriginQ = t.InOrigin;
        p.InForwardQ = t.InForward;
        p.EntryCenterQ = entryCenter;
        p.InRightQ = t.InRight;
        p.InUpQ = t.InUp;
        p.ExitCenterQ = exitCenter;
        p.OutFwdQ = t.OutForward;
        p.OutRightQ = t.OutRight;
        p.OutUpQ = t.OutUp;
        p.HalfR = halfR;
        p.HalfU = halfU;
        p.ExitBasisG = new Basis(
            Coords.ToGodot(t.OutRight), Coords.ToGodot(t.OutUp), -Coords.ToGodot(t.OutForward));
        p.ExitViewQuake = t.OutOrigin + t.OutForward * 8f;

        p.Material.SetShaderParameter(ParamWzCenter, Coords.ToGodot(entryCenter));
        p.Material.SetShaderParameter(ParamWzRight, Coords.ToGodot(t.InRight));
        p.Material.SetShaderParameter(ParamWzUp, Coords.ToGodot(t.InUp));
    }

    /// <summary>Match a portal surface to the linked warpzone whose IN plane it is: the zone's IN origin must lie
    /// (near) the surface plane with an aligned normal — nearest such zone within a distance bound. Returns that
    /// zone and its IN→OUT transform — the warp a portal camera applies to the main view.</summary>
    private static bool TryMatchZone(WarpzoneManager zones, NVec3 surfOrigin, NVec3 surfNormal, out Warpzone? bestZone, out WarpzoneTransform best)
    {
        bestZone = null;
        best = default;
        float bestDist = 96f * 96f; // within 96 units of the surface centroid
        bool found = false;
        NVec3 sn = surfNormal.LengthSquared() > 1e-9f ? NVec3.Normalize(surfNormal) : surfNormal;
        foreach (Warpzone wz in zones.Zones)
        {
            if (wz.Owner is not null)
                continue;
            NVec3 inOrigin = wz.Transform.Valid ? wz.Transform.InOrigin : wz.InOrigin;
            NVec3 inFwd = wz.Transform.Valid ? wz.Transform.InForward : Common.Math.QMath.Forward(wz.InAngles);
            float align = System.MathF.Abs(NVec3.Dot(sn, inFwd.LengthSquared() > 1e-9f ? NVec3.Normalize(inFwd) : inFwd));
            if (align < 0.7f)
                continue; // not the same plane orientation
            // The zone's IN plane must be (near-)coplanar with the surface — an offset parallel face (the zone
            // box's backdrop) is decor, not the window.
            if (System.MathF.Abs(NVec3.Dot(inOrigin - surfOrigin, sn)) > 8f)
                continue;
            float d = (inOrigin - surfOrigin).LengthSquared();
            if (d < bestDist)
            {
                bestDist = d;
                bestZone = wz;
                best = wz.Transform;
                found = true;
            }
        }
        return found;
    }
}

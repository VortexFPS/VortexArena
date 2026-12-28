using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Formats.Materials;
using VortexArena.Common.Gameplay;  // WarpzoneTrace, WarpzoneManager, Warpzone, WarpzoneTransform
using VortexArena.Common.Services;  // Api
using VortexArena.Engine.Particles; // ParticleView
using NVec3 = System.Numerics.Vector3;
// Coords (Quake<->Godot axis swap) lives in the parent VortexArena.Game namespace — reachable implicitly.

namespace VortexArena.Game.Client;

/// <summary>
/// Linked windows render the transformed eye into a shared-world SubViewport.
/// Outside the pocket the exit normal is the camera axis, so its near plane
/// clips geometry behind the exit. Inside, match the player's view rays and
/// sample at screen coordinates, including when only a corner remains visible.
/// The window and its backdrop are excluded in both cases. Monitors use their own camera.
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
    private static readonly StringName ParamMatchView = "wz_match_view";
    private static readonly StringName ParamRipple = "wz_ripple";
    private static readonly StringName ParamHalfSize = "wz_half_size";
    private static readonly StringName ParamWzTan = "wz_tan";
    private static readonly StringName ParamWzUvTest = "wz_uvtest";
    private static readonly StringName ParamWzFade = "wz_fade";
    private static readonly StringName ParamFilmic = "wz_filmic";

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

    /// <summary>Active portal/monitor camera poses (Quake origin + unit forward) rendered this frame.
    /// Consumed by the particle renderer so explosions, trails, and sparks seen through a warpzone are
    /// never culled or faded out by the main camera's near plane or draw distance.</summary>
    public static readonly List<ParticleView> ActivePortalViewsQuake = new();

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
        public NVec3 InOriginQ, InForwardQ;   // the matched zone's IN plane (Quake) — the facing gate
        public NVec3 EntryCenterQ, InRightQ, InUpQ; // the window mesh center & in-plane axes (Quake)
        public NVec3 ExitCenterQ;             // the window center mapped onto the EXIT plane (Quake)
        public NVec3 OutFwdQ, OutRightQ, OutUpQ; // the exit plane basis (Quake) — the fixed camera orientation
        public float HalfR, HalfU;            // window half-extents along OutRight/OutUp (world units)
        public NVec3 ExitViewQuake;           // exit window center +8qu out — the PVS-union viewpoint
        public bool Filmic;                   // the material takes the filmic curve off the far view (wz_filmic)
        public NVec3 QuakeMin, QuakeMax;      // conservative padded Quake AABB for PVS gate
        public Aabb WorldAabb;                // Godot-space AABB for pure-C# main-camera frustum gate
        public float FadeStart, FadeEnd;      // authored warpzone_fadestart / warpzone_fadeend (0 = never fade)
        public float LastFade = 1f;           // cached wz_fade uniform to avoid redundant shader writes
        public bool LastMatchView;
        public float LastDist = float.NaN;
        public float LastRipple = float.NaN;
        public Vector2 LastOff = new(float.NaN, float.NaN);
        public Vector2 LastTan = new(float.NaN, float.NaN);
        public Basis ExitBasisG;              // precomputed Godot camera basis (fixed per portal)
        public float Refraction;
        public float NextGrowOk;              // adaptive-resolution grow cooldown (wall seconds)
        public float NextShrinkOk;            // adaptive-resolution shrink cooldown (wall seconds)
        public bool SizeInitialized;          // first visible frame snaps immediately to target size
    }

    private readonly List<Portal> _portals = new();
    private Camera3D? _mainCamera;
    private bool _built;
    private float _lastTrace = -1f;   // 1Hz gate-trace clock (sv_warpzone_trace)
    private bool _warpzoneOffLogged;  // one-shot: r_warpzone 0 froze the views

    // Cached client cvars refreshed only on MenuState.Cvars.ChangeVersion (eliminates ~9 cvar reads/portal/frame).
    private int _prCvarVer = int.MinValue;
    private bool _cvRWarpzoneOff;
    private bool _cvWarpzoneFade = true;
    private float _cvResScale = 1f;
    private int _cvUpdateInterval = 1;
    private float _cvMinPx;
    private float _cvRefractDistort = DpWaterModel.XonoticRefractDistort;

    private void RefreshPortalCvars()
    {
        int ver = Menu.MenuState.Cvars.ChangeVersion;
        if (ver != 0 && ver == _prCvarVer)
            return;
        _prCvarVer = ver;
        string rw = Menu.MenuState.Cvars.GetString("r_warpzone");
        _cvRWarpzoneOff = !string.IsNullOrWhiteSpace(rw) && Menu.MenuState.Cvars.GetFloat("r_warpzone") == 0f;
        _cvWarpzoneFade = ReadClientFloat("cl_warpzone_fade", 1f) != 0f;
        _cvResScale = PortalResolutionScale();
        _cvUpdateInterval = (int)ReadClientFloat("cl_portal_update_interval", 1f);
        _cvMinPx = ReadClientFloat("cl_portal_min_px", 0f);
        _cvRefractDistort = ReadClientFloat("r_water_refractdistort", DpWaterModel.XonoticRefractDistort);
    }

    /// <summary>wz_portal_scan (debug, one-shot): list every MeshInstance3D in the tree whose world AABB
    /// intersects the first portal's window region — identifies WHICH node actually draws there.</summary>
    private bool _scanned;
    private int _tour;                // wz_portal_lookat -1: the window being visited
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
            int lookAt = (int)ReadClientFloat("wz_portal_lookat", 0f);
            bool touring = lookAt < 0;
            int selected = touring ? _tour : Mathf.Clamp(lookAt - (lookAt >= 11 ? 11 : 1), 0, _portals.Count - 1);
            if (idx == selected && GetViewport() is { } mv)
                mv.GetTexture().GetImage().SavePng($"{dir}/{(touring ? $"main{idx}" : "main")}.png");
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
    internal static Shader SharedPortalShaderForWarmup => SharedPortalShader;
    public static bool ActiveMapHasPortals { get; private set; }

    private static Shader? _fixedCameraShader;
    private static Shader FixedCameraShader => _fixedCameraShader ??= new Shader
    {
        Code = VortexArena.Common.Presentation.CaptureShaderTime.Apply(FixedCameraShaderCode), // [T65]
    };
    internal static Shader FixedCameraShaderForWarmup => FixedCameraShader;

    // The far view comes out of its own viewport finished, and that viewport shares this environment. When the
    // environment bends brightness (a decorated map asks for the filmic curve), the window would be bent a
    // second time and look washed out: a tone of 0.18 is shown as 0.31, and as 0.49 after two passes. So take
    // the curve off here and let the main view put it back. This is the exact inverse of Godot's filmic curve
    // at white 1 and exposure 1; the straight curve of every other map needs nothing.
    private const string ViewShaderFunctions =
        DisplayFramebuffer.ShaderFunctions +
        "uniform bool wz_filmic = false;\n" +
        "vec3 wz_shown(vec3 display) {\n" +
        "    vec3 c = dp_fb(display);\n" +
        "    if (!wz_filmic) { return c; }\n" +
        "    vec3 y = c * 0.578355 + 0.0333333;\n" +
        "    vec3 qa = 0.88 * (1.0 - y);\n" +
        "    vec3 qb = 0.6 * (0.1 - y);\n" +
        "    vec3 qc = 0.2 * (0.01 - 0.3 * y);\n" +
        "    return max(vec3(0.0), (sqrt(max(vec3(0.0), qb * qb - 4.0 * qa * qc)) - qb) / (2.0 * qa));\n" +
        "}\n";

    private const string FixedCameraShaderCode =
        "shader_type spatial;\n" +
        "render_mode unshaded, depth_draw_opaque;\n" +
        "uniform sampler2D portal_tex : filter_linear, repeat_disable;\n" +
        ViewShaderFunctions +
        "void fragment() { ALBEDO = wz_shown(texture(portal_tex, UV).rgb); }\n";

    // fog_disabled: the far view is drawn from where the eye would stand behind the window, so its fog already
    // counts the whole distance. (A camera's screen is an object in the room and keeps the room's fog.)
    private const string PortalShader =
        "shader_type spatial;\n" +
        "render_mode unshaded, cull_disabled, depth_draw_opaque, fog_disabled;\n" +
        "uniform sampler2D portal_tex : filter_linear, repeat_disable;\n" +
        "uniform vec3 gun_rim = vec3(0.0);\n" +
        "uniform bool wz_match_view = false;\n" +
        "uniform sampler2D wz_normal_map : hint_normal, filter_linear_mipmap, repeat_enable;\n" +
        "global uniform float dp_time;\n" +
        "uniform vec2 wz_scroll;\n" +
        "uniform float wz_ripple = 0.0;\n" +
        "uniform vec2 wz_half_size;\n" +
        "uniform vec3 wz_center;\n" +   // entry window center (Godot world)
        "uniform vec3 wz_right;\n" +    // entry plane right (unit, Godot world)
        "uniform vec3 wz_up;\n" +       // entry plane up (unit, Godot world)
        "uniform vec2 wz_off;\n" +      // exit-cam lateral offset of the window center (right, up)
        "uniform float wz_dist;\n" +    // exit-cam perpendicular distance to the exit plane
        "uniform vec2 wz_tan;\n" +      // tan(halfFovX), tan(halfFovY) of the exit camera
        "uniform float wz_uvtest = 0.0;\n" +   // debug: paint the computed UV as color (red=u, green=v)
        "uniform float wz_fade = 1.0;\n" +     // authored warpzone_fadestart/fadeend visibility factor (1=full, 0=faded)
        DpWaterModel.SafeDistortion +
        "varying vec3 wpos;\n" +
        ViewShaderFunctions +
        // Extend the coplanar surface very slightly under the rim. Expanding all vertices
        // around the same center keeps shared edges coincident, including BSP T-junctions.
        "void vertex() {\n" +
        "    wpos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;\n" +
        "    wpos = wz_center + (wpos - wz_center) * 1.002;\n" +
        "    POSITION = PROJECTION_MATRIX * VIEW_MATRIX * vec4(wpos, 1.0);\n" +
        "}\n" +
        "void fragment() {\n" +
        "    float radius = length(UV * 2.0 - 1.0);\n" +
        "    if (gun_rim.x > 0.0 && radius > 1.0) discard;\n" +
        "    vec3 d = wpos - wz_center;\n" +
        "    float a = dot(d, wz_right);\n" +
        "    float b = dot(d, wz_up);\n" +
        "    vec2 ndc = vec2(wz_off.x - a, wz_off.y + b) / max(vec2(1e-6), wz_dist * wz_tan);\n" +
        "    vec2 uv = vec2(0.5 + 0.5 * ndc.x, 0.5 - 0.5 * ndc.y);\n" +
        "    if (wz_match_view) { uv = SCREEN_UV; }\n" +
        "    if (wz_uvtest > 1.5) { ALBEDO = vec3(1.0, 0.0, 1.0); }\n" +           // 2 = solid magenta (which-quad probe)
        "    else if (wz_uvtest > 0.5) { ALBEDO = vec3(uv, 0.0); } else if (wz_fade <= 0.001) {\n" +
        "        ALBEDO = wz_shown(vec3(0.015, 0.02, 0.03));\n" +
        "    } else {\n" +      // 1 = paint UVs
        // Move only the lookup. Taper it to zero at the actual aperture and
        // through the eye crossing, so the silhouette and aim stay continuous.
        "    vec2 shift = vec2(0.0);\n" +
        "    if (wz_ripple != 0.0) {\n" +
        "        vec2 wave = texture(wz_normal_map, UV + wz_scroll * dp_time).rg * 2.0 - 1.0;\n" +
        "        vec2 edge = wz_half_size - abs(vec2(a, b));\n" +
        "        wave *= vec2(1.0, -1.0) * wz_ripple * smoothstep(0.0, 6.0, min(edge.x, edge.y)) * smoothstep(0.0, 24.0, wz_dist);\n" +
        "        shift = dFdx(uv) * wave.x * VIEWPORT_SIZE.x + dFdy(uv) * wave.y * VIEWPORT_SIZE.y;\n" +
        "    }\n" +
        "    ALBEDO = wz_shown(texture(portal_tex, dp_distort(uv, shift, vec2(textureSize(portal_tex, 0)))).rgb);\n" +
        "    if (wz_fade < 0.999) { ALBEDO = mix(wz_shown(vec3(0.015, 0.02, 0.03)), ALBEDO, wz_fade); } }\n" +
        "    if (gun_rim.x > 0.0) {\n" +
        "        float edge = smoothstep(0.905, 0.97, radius);\n" +
        "        ALBEDO = mix(ALBEDO, gun_rim * 1.7, edge) + vec3(0.6) * exp(-abs(radius - 0.96) * 100.0);\n" +
        "    }\n" +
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
            ReleasePortalResources(p, queueFreeViewport: true);
        }
        _portals.Clear();
        foreach (var disc in _discs.Values) disc.QueueFree();
        _discs.Clear();
        _gunManager = null;
        _gunsEnabled = false;
        foreach (var (surface, _) in _brushSurfaces)
            if (GodotObject.IsInstanceValid(surface)) surface.Transform = Transform3D.Identity;
        _brushSurfaces.Clear();
        ActiveExitViewsQuake.Clear();
        ActivePortalViewsQuake.Clear();
        ActiveMapHasPortals = false;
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

        // A caller that hands over its zones (legacy mode) needs no native game services.
        if (DisplayServer.GetName() == "headless" || (Api.Services is null && mapZones is null) || !PortalRenderEnabled())
            return; // disabled → portal surfaces keep their placeholder material

        _gunsEnabled = true;
        WarpzoneManager? zones = mapZones ?? WarpzoneTrace.AmbientManager;

        Node? portalsRoot = mapRoot.GetNodeOrNull("Portals");
        if (portalsRoot is null)
            return; // map has no warpzone surfaces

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
            {
                GD.Print($"[PortalRenderer] window '{surface.Name}' at {surfOrigin} facing {surfNormal} belongs to no warpzone"
                    + (zones is null ? " (the map has none)" : ": " + string.Join(", ",
                        System.Linq.Enumerable.Select(zones.Zones, z => $"{z.InOrigin} facing {Common.Math.QMath.Forward(z.InAngles)}"))));
                continue;
            }

            AddWindow(surface, matchedZone, t, surfOrigin, surfNormal, fixedCamera);
        }

        ActiveMapHasPortals = _portals.Count > 0;
        if (_portals.Count > 0)
            GD.Print($"[PortalRenderer] {_portals.Count} live portal(s)");
    }

    private void AddWindow(MeshInstance3D surface, Warpzone? matchedZone, WarpzoneTransform t,
        NVec3 surfOrigin, NVec3 surfNormal, Func<WarpzoneCamera.Pose?>? fixedCamera)
    {
        var mainCamera = _mainCamera!;
        Viewport? mainVp = GetViewport();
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

        // Allocate both sides at the crossing size before the player can
        // see the return view in the corner of a frame. Fixed-camera monitors cap at min(512, screenHeight)
        // so small viewports never supersample a monitor texture 14x larger than the display itself.
        var size = new Vector2I(512, 512);
        if (mainVp is not null)
        {
            Vector2 screen = mainVp.GetVisibleRect().Size;
            if (matchedZone?.IsGunPortal == true)
                size = new Vector2I(256, 256); // grow on first visible frame
            else if (fixedCamera is null)
                size = CrossingSize(screen * Mathf.Max(mainVp.Scaling3DScale, 0.25f));
            else
            {
                int h = Math.Clamp(Mathf.RoundToInt(screen.Y * Mathf.Max(mainVp.Scaling3DScale, 0.25f)), 64, 512);
                size = new Vector2I(Math.Max(64, Mathf.RoundToInt(h * screen.Aspect())), h);
            }
        }

        var vp = new SubViewport
        {
            Name = $"PortalView_{_portals.Count}",
            Size = size,
            PositionalShadowAtlasSize = ShadowSettings.WorldCasts ? 1024 : 0,
            RenderTargetUpdateMode = fixedCamera is null && t.Valid
                ? SubViewport.UpdateMode.Always
                : SubViewport.UpdateMode.Disabled,
            // The portal camera hugs the exit plane from behind: occlusion culling would cull the whole
            // room whenever a config enables it (the camera is inside the wall volume). The frustum clip
            // does the real work.
            UseOcclusionCulling = false,
            GuiDisableInput = true,
            AudioListenerEnable2D = false,
            AudioListenerEnable3D = false,
            PhysicsObjectPicking = false,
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
            PictureSettings.Follow(vp, samples: inheritMsaa);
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
        if (matchedZone?.IsGunPortal == true)
            mat.SetShaderParameter("gun_rim", PortalDiscRenderer.Tint(matchedZone));
        if (fixedCamera is null && surface.HasMeta("wz_normal_map"))
        {
            mat.SetShaderParameter("wz_normal_map", surface.GetMeta("wz_normal_map"));
            mat.SetShaderParameter("wz_scroll", surface.GetMeta("wz_scroll"));
        }
        if (fixedCamera is null && t.Valid)
        {
            mat.SetShaderParameter(ParamHalfSize, new Vector2(halfR, halfU));
            mat.SetShaderParameter(ParamWzCenter, Coords.ToGodot(surfOrigin));
            mat.SetShaderParameter(ParamWzRight, Coords.ToGodot(t.InRight));
            mat.SetShaderParameter(ParamWzUp, Coords.ToGodot(t.InUp));
        }
        if ((fixedCamera is null && t.Valid) || (fixedCamera is not null && fixedCamera() is not null))
            surface.MaterialOverride = mat;
        uint originalLayers = surface.Layers;
        surface.Layers = PortalSurfaceLayerBit;

        Aabb worldAabb = surface.GlobalTransform * local;
        Vector3 gMin = worldAabb.Position, gMax = worldAabb.End;
        const float PvsPad = 32f;
        NVec3 quakeMin = new(gMin.X - PvsPad, -gMax.Z - PvsPad, gMin.Y - PvsPad);
        NVec3 quakeMax = new(gMax.X + PvsPad, -gMin.Z + PvsPad, gMax.Y + PvsPad);
        float fadeStart = surface.HasMeta("wz_fadestart") ? surface.GetMeta("wz_fadestart").AsSingle()
            : (matchedZone?.Trigger?.WarpzoneFadeStart ?? 0f);
        float fadeEnd = surface.HasMeta("wz_fadeend") ? surface.GetMeta("wz_fadeend").AsSingle()
            : (matchedZone?.Trigger?.WarpzoneFadeEnd ?? 0f);

        _portals.Add(new Portal
        {
            Surface = surface, Zone = matchedZone, Transform = t,
            LastSurfaceXform = surface.GlobalTransform,
            LocalOriginG = surface.GlobalTransform.AffineInverse() * Coords.ToGodot(surfOrigin),
            FixedCamera = fixedCamera, OriginalLayers = originalLayers,
            Viewport = vp, Cam = cam,
            Material = mat,
            Refraction = surface.HasMeta("wz_refract") ? surface.GetMeta("wz_refract").AsSingle() : 0f,
            InOriginQ = t.Valid ? t.InOrigin : surfOrigin, InForwardQ = t.Valid ? t.InForward : surfNormal,
            EntryCenterQ = surfOrigin, InRightQ = t.InRight, InUpQ = t.InUp,
            ExitCenterQ = exitCenter, OutFwdQ = t.OutForward, OutRightQ = t.OutRight, OutUpQ = t.OutUp,
            HalfR = halfR, HalfU = halfU, ExitBasisG = basis,
            ExitViewQuake = t.OutOrigin + t.OutForward * 8f, // just inside the exit room's airspace
            QuakeMin = quakeMin, QuakeMax = quakeMax,
            WorldAabb = worldAabb.Grow(0.5f),
            FadeStart = fadeStart, FadeEnd = fadeEnd,
        });
    }

    private bool _gunsEnabled;
    private WarpzoneManager? _gunManager;
    private readonly Dictionary<Warpzone, MeshInstance3D> _discs = new();
    private readonly List<(float Distance, Warpzone Zone)> _candidates = new();

    // Use the ordered client state even on a threaded listen server. Never enumerate
    // the simulation thread's changing portal list from the render thread.
    private void SyncGunWindows(WarpzoneManager manager, Camera3D camera)
    {
        if (_gunManager != manager)
        {
            foreach (var (zone, oldDisc) in _discs)
            {
                if (manager.Zones.Contains(zone)) continue;
                oldDisc.QueueFree();
                _discs.Remove(zone);
            }
            _gunManager = manager;
            foreach (var zone in manager.Zones)
            {
                if (!zone.IsGunPortal || _discs.ContainsKey(zone)) continue;
                var disc = PortalDiscRenderer.Create(zone);
                disc.Layers = PortalSurfaceLayerBit;
                AddChild(disc);
                _discs.Add(zone, disc);
            }
        }
        if (_discs.Count == 0 && (_portals.Count == 0 || _portals[^1].Zone?.IsGunPortal != true)) return;
        _candidates.Clear();
        var eye = Coords.ToQuake(camera.GlobalPosition);
        foreach (var (zone, disc) in _discs)
        {
            var pose = PortalDiscRenderer.Pose(zone);
            if (disc.GlobalTransform != pose) disc.GlobalTransform = pose;
            if (!zone.Linked) continue;
            float distance = NVec3.DistanceSquared(eye, zone.InOrigin);
            if (NVec3.Dot(eye - zone.InOrigin, zone.Transform.InForward) <= 0) distance += 1e12f;
            _candidates.Add((distance, zone));
        }
        // Keep a bounded number of live views, with room for a pair even on
        // maps that already use every authored window. Other ends keep their rim.
        int authored = 0;
        foreach (var portal in _portals)
            if (portal.Zone?.IsGunPortal != true) authored++;
        int budget = System.Math.Max(2, MaxPortals - authored);
        if (_candidates.Count > budget)
        {
            _candidates.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
            _candidates.RemoveRange(budget, _candidates.Count - budget);
        }
        for (int i = _portals.Count - 1; i >= authored; i--)
        {
            Portal p = _portals[i];
            int match = -1;
            for (int j = 0; j < _candidates.Count; j++)
                if (_candidates[j].Zone == p.Zone) { match = j; break; }
            if (match >= 0)
            {
                _candidates.RemoveAt(match);
                continue;
            }
            p.Surface.MaterialOverride = null;
            ReleasePortalResources(p, queueFreeViewport: true);
            _portals.RemoveAt(i);
        }
        foreach (var (_, zone) in _candidates)
            AddWindow(_discs[zone], zone, zone.Transform, zone.InOrigin, zone.Transform.InForward, null);
        ActiveMapHasPortals = _portals.Count != 0;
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

    private static Vector2I CrossingSize(Vector2 screen)
    {
        var (w, h) = WarpzoneProjection.ViewSize(screen.X, screen.Y, PortalResolutionScale());
        return new Vector2I(w, h);
    }

    private static void Resize(Portal portal, Vector2I size)
    {
        if (portal.Viewport.Size == size) return;
        portal.Viewport.Size = size;
        portal.Material.SetShaderParameter(ParamPortalTex, portal.Viewport.GetTexture());
    }

    private static void ReleasePortalResources(Portal p, bool queueFreeViewport)
    {
        if (GodotObject.IsInstanceValid(p.Material))
            p.Material.SetShaderParameter(ParamPortalTex, default);
        if (GodotObject.IsInstanceValid(p.Viewport))
        {
            PictureSettings.Unfollow(p.Viewport);
            p.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
            p.Viewport.Size = Vector2I.Zero;
            if (queueFreeViewport)
                p.Viewport.QueueFree();
        }
    }

    public override void _ExitTree()
    {
        // Drop the published exit viewpoints with the renderer (a stale entry would feed the NEXT map's PVS
        // cullers clusters from the WRONG tree), and disable/shrink every portal SubViewport render target.
        for (int i = 0; i < _portals.Count; i++)
            ReleasePortalResources(_portals[i], queueFreeViewport: false);
        _portals.Clear();
        _brushSurfaces.Clear();
        _discs.Clear();
        _candidates.Clear();
        _gunManager = null;
        _mainCamera = null;
        ActiveExitViewsQuake.Clear();
        ActivePortalViewsQuake.Clear();
        ActiveMapHasPortals = false;
    }

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta, WarpzoneManager? gunManager = null)
    {
        // (P4 2026-07-03) Named profiler scope: the _Process side of the portal drive (gates, frustum math,
        // adaptive resize). The exit-view renders themselves land in rcpu/gpu — a hitch here with rcpu/gpu
        // spiking while portals are on screen still points at this pass. Registered in
        // FrameProfiler.TopLevelNodeScopes so it leaves proc:other.
        using var _ = FrameProfiler.Scope("portal.render");

        // Rebuilt every frame: only portals that actually render this frame contribute a PVS-union viewpoint.
        ActiveExitViewsQuake.Clear();
        ActivePortalViewsQuake.Clear();
        CameraFrustumCache.ClearSecondaryFrustums();
        if (_gunsEnabled && gunManager is not null && _mainCamera is not null)
            SyncGunWindows(gunManager, _mainCamera);
        if (_portals.Count == 0 || _mainCamera is null)
            return;

        RefreshPortalCvars();

        // r_warpzone controls the linked portal and fixed camera passes. Unmatched surfaces never
        // reach this loop.
        if (_cvRWarpzoneOff)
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

        Camera3D main = _mainCamera;
        // NetGame.UpdateCamera has already posed the camera this frame (parent _Process runs before this
        // child's), so there is no lag.
        NVec3 camPosQ = Coords.ToQuake(main.GlobalPosition);

        // 1Hz gate trace (sv_warpzone_trace); wz_portal_force bypasses the gates for scripted debug runs;
        // wz_portal_dump saves the portal + main images on each trace tick.
        bool trace = false;
        if (ReadClientFloat("sv_warpzone_trace", 0f) != 0f)
        {
            float nowS = (float)VisualClock.Seconds;
            if (nowS - _lastTrace >= 1f) { _lastTrace = nowS; trace = true; }
        }
        bool force = ReadClientFloat("wz_portal_force", 0f) != 0f;
        bool dump = trace && ReadClientFloat("wz_portal_dump", 0f) != 0f;

        // wz_portal_lookat N (debug): park the MAIN camera head-on in front of the Nth portal's window every
        // frame (after NetGame posed it), so scripted dump runs capture the on-quad result deterministically.
        // N >= 11: park INSIDE portal (N-10)'s EXIT room on the same sightline the portal camera uses — the
        // apples-to-apples entity-visibility comparison (main.png direct vs portalN.png through the seam).
        // -1: visit every window in turn, one per dump, saving mainN.png beside portalN.png.
        float lookat = ReadClientFloat("wz_portal_lookat", 0f);
        if (lookat < 0f)
            lookat = _tour + 1;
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

        bool hasFrustum = CameraFrustumCache.Ensure(main);
        bool useFade = !force && _cvWarpzoneFade;
        int wantShadowAtlas = ShadowSettings.WorldCasts ? 1024 : 0;
        bool filmic = (main.Environment ?? main.GetWorld3D()?.Environment)?.TonemapMode
            == Godot.Environment.ToneMapper.Filmic;
        Vector2 screenSize = GetViewport() is { } mvp
            ? mvp.GetVisibleRect().Size * Mathf.Max(mvp.Scaling3DScale, 0.25f)
            : new Vector2(1280f, 720f);
        Basis mainBasis = main.GlobalBasis;
        float resScale = _cvResScale;
        int updateInterval = _cvUpdateInterval;
        float minPx = _cvMinPx;
        float refractDistort = _cvRefractDistort;
        ulong processFrame = Godot.Engine.GetProcessFrames();
        float nowSec = (float)VisualClock.Seconds;

        for (int pi = 0; pi < _portals.Count; pi++)
        {
            Portal p = _portals[pi];
            if (p.Viewport.PositionalShadowAtlasSize != wantShadowAtlas)
                p.Viewport.PositionalShadowAtlasSize = wantShadowAtlas;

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

            // Authored warpzone_fadestart / warpzone_fadeend (DarkPlaces WarpZone_Fade_PreDraw): on huge open
            // maps like space-elevator (fade 800..1200) and geoplanetary (1400..1600), distant portals fade cleanly
            // to opaque and skip their entire SubViewport render + PVS exit-room union.
            float wzFade = 1f;
            bool fadedOut = false;
            if (useFade && p.FixedCamera is null && p.FadeEnd > 0f)
            {
                float dist = DistanceToPortalQuad(camPosQ, p);
                if (dist >= p.FadeEnd)
                {
                    wzFade = 0f;
                    fadedOut = true;
                }
                else if (dist > p.FadeStart && p.FadeEnd > p.FadeStart)
                {
                    wzFade = Mathf.Clamp((p.FadeEnd - dist) / (p.FadeEnd - p.FadeStart), 0f, 1f);
                }
            }
            if (p.Filmic != filmic)
            {
                p.Filmic = filmic;
                p.Material.SetShaderParameter(ParamFilmic, filmic);
            }
            if (p.FixedCamera is null && MathF.Abs(wzFade - p.LastFade) > 0.002f)
            {
                p.LastFade = wzFade;
                p.Material.SetShaderParameter(ParamWzFade, wzFade);
            }

            // Pure-C# main-camera frustum check.
            bool facing = !fadedOut && NVec3.Dot(camPosQ - p.InOriginQ, p.InForwardQ) > 0f;
            bool nearPortal = p.FixedCamera is null
                && NVec3.DistanceSquared(camPosQ, p.EntryCenterQ) <= p.HalfR * p.HalfR + p.HalfU * p.HalfU + 128f * 128f;
            bool onScreen = nearPortal || !hasFrustum || !CameraFrustumCache.BoxOutsideGodot(p.WorldAabb);
            bool pvsVisible = !facing || !onScreen
                || (WorldPvsCuller.Instance?.BoxVisibleFromMainView(p.QuakeMin, p.QuakeMax) ?? true);
            var fixedView = p.FixedCamera?.Invoke();
            bool hasView = p.FixedCamera is null || fixedView is not null;
            bool visible = !fadedOut && hasView && ((facing && onScreen && pvsVisible) || force);
            if (p.FixedCamera is not null && (p.Surface.MaterialOverride is not null) != hasView)
                p.Surface.MaterialOverride = hasView ? p.Material : null;

            if (visible && !force && updateInterval > 1
                && NVec3.Dot(camPosQ - p.InOriginQ, p.InForwardQ) > 64f
                && (processFrame + (ulong)pi) % (ulong)updateInterval != 0)
            {
                visible = false; // hold last texture this frame
            }

            SubViewport.UpdateMode wantMode = visible ? SubViewport.UpdateMode.Always : SubViewport.UpdateMode.Disabled;
            if (p.Viewport.RenderTargetUpdateMode != wantMode)
                p.Viewport.RenderTargetUpdateMode = wantMode;
            if (trace)
            {
                GD.Print($"[portal] '{p.Surface.Name}' facing={facing} onScreen={onScreen} -> {(visible ? "RENDER" : "off")}"
                    + $" refract={p.Refraction} near={p.Cam.Near:F2} size={p.Viewport.Size} camQ={camPosQ} inO={p.InOriginQ} inF={p.InForwardQ}");
                // debug: paint the quad's computed UVs (1 → red=u, green=v; 2 → solid magenta) instead of the
                // texture. Read per frame — a Setup-time read can precede the cvar-store bridge sync.
                float uvtest = ReadClientFloat("wz_portal_uvtest", 0f);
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
                Common.Math.QMath.AngleVectors(pose.Angles, out var fwd, out var right, out var up);
                p.Cam.GlobalTransform = new Transform3D(
                    new Basis(Coords.ToGodot(right), Coords.ToGodot(up), -Coords.ToGodot(fwd)),
                    Coords.ToGodot(pose.Origin));
                p.Cam.SetPerspective(main.Fov, main.Near, main.Far);
                CameraFrustumCache.AddSecondaryFrustum(p.Cam, p.Viewport.Size);
                ActiveExitViewsQuake.Add(pose.Origin);
                float fwdLen = fwd.Length();
                if (fwdLen > 1e-6f)
                    ActivePortalViewsQuake.Add(new ParticleView(pose.Origin, fwd / fwdLen));
                continue;
            }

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
                ResolutionScale: resScale,
                ForceVisible: force));

            if (!proj.Visible)
            {
                p.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
                continue;
            }

            if (!force && proj.PlaneDist > 64f && minPx > 0f && proj.ProjectedScreenPx < minPx)
            {
                if (p.Viewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Always)
                    p.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
                continue;
            }

            ActiveExitViewsQuake.Add(p.ExitViewQuake);
            // Gun windows have solid backing, no recessed map pocket. Always
            // clip exactly at the exit plane to hide the wall behind the window.
            bool matchView = proj.MatchedNear > 0f && p.Zone?.IsGunPortal != true;
            if (p.LastMatchView != matchView || float.IsNaN(p.LastDist))
            {
                p.LastMatchView = matchView;
                p.Material.SetShaderParameter(ParamMatchView, matchView);
            }
            if (p.LastDist != proj.PlaneDist)
            {
                p.LastDist = proj.PlaneDist;
                p.Material.SetShaderParameter(ParamWzDist, proj.PlaneDist);
            }
            if (p.Refraction != 0f)
            {
                float wantRipple = p.Refraction * refractDistort;
                if (p.LastRipple != wantRipple)
                {
                    p.LastRipple = wantRipple;
                    p.Material.SetShaderParameter(ParamRipple, wantRipple);
                }
            }

            if (matchView)
            {
                Vector2I size = CrossingSize(screenSize);
                Resize(p, size);
                if (proj.PlaneDist > 16f && p.Zone?.Partner is { } partner)
                    foreach (var other in _portals)
                        if (other.Zone == partner && NVec3.Dot(camPosQ - other.InOriginQ, other.InForwardQ) < 0f
                            && other.Viewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled)
                            Resize(other, size);
                var t = p.Transform;
                Vector3 Through(Vector3 axis) => Coords.ToGodot(t.Rotate(Coords.ToQuake(axis)));
                p.Cam.GlobalTransform = new Transform3D(
                    new Basis(Through(mainBasis.X), Through(mainBasis.Y), Through(mainBasis.Z)),
                    Coords.ToGodot(proj.PortalCamPos));
                p.Cam.KeepAspect = main.KeepAspect;
                p.Cam.SetPerspective(main.Fov, proj.MatchedNear, main.Far);
                CameraFrustumCache.AddSecondaryFrustum(p.Cam, size);
                NVec3 portalFwd = t.Rotate(Coords.ToQuake(-mainBasis.Z));
                float portalFwdLen = portalFwd.Length();
                if (portalFwdLen > 1e-6f)
                    ActivePortalViewsQuake.Add(new ParticleView(proj.PortalCamPos, portalFwd / portalFwdLen));
                p.NextShrinkOk = (float)VisualClock.Seconds + 0.75f;
                p.SizeInitialized = true;
                continue;
            }
            p.Cam.KeepAspect = Camera3D.KeepAspectEnum.Height;

            Vector2I curSize = p.Viewport.Size;
            float nowR = (float)VisualClock.Seconds;
            if (WarpzoneProjection.ShouldResize(
                    curSize.X, curSize.Y, proj.TargetWidth, proj.TargetHeight,
                    proj.WantWidth, proj.WantHeight, nowR,
                    ref p.NextGrowOk, ref p.NextShrinkOk, ref p.SizeInitialized,
                    out int nextW, out int nextH))
            {
                curSize = new Vector2I(nextW, nextH);
                Resize(p, curSize);
            }

            var (camTanX, camTanY, fovYDeg) = WarpzoneProjection.CameraTangents(
                proj.ReqTanX, proj.ReqTanY, curSize.X, curSize.Y);

            float portalNear = proj.PlaneDist + 0.00390625f;
            float portalFar = MathF.Max(main.Far, portalNear + 16f);
            Vector3 camOriginG = Coords.ToGodot(proj.PortalCamPos);
            Transform3D camXform = new(p.ExitBasisG, camOriginG);
            p.Cam.GlobalTransform = camXform;

            bool useOffAxis = proj.FrustumCenterX != 0f || proj.FrustumCenterY != 0f;
            float effCenterX = proj.FrustumCenterX;
            float effCenterY = proj.FrustumCenterY;
            if (useOffAxis)
            {
                float scaleNear = portalNear / proj.PlaneDist;
                Vector2 fOffset = new(effCenterX * scaleNear, effCenterY * scaleNear);
                float halfW = portalNear * camTanX;
                float halfH = portalNear * camTanY;
                float maxSlopeX = (MathF.Abs(fOffset.X) + halfW) / portalNear;
                float maxSlopeY = (MathF.Abs(fOffset.Y) + halfH) / portalNear;
                if (float.IsFinite(maxSlopeX) && float.IsFinite(maxSlopeY) && maxSlopeX <= 30f && maxSlopeY <= 30f)
                {
                    Projection fProj = Projection.CreateFrustum(
                        fOffset.X - halfW, fOffset.X + halfW,
                        fOffset.Y - halfH, fOffset.Y + halfH,
                        portalNear, portalFar);
                    p.Cam.SetFrustum(halfH * 2f, fOffset, portalNear, portalFar);
                    CameraFrustumCache.AddSecondaryFrustumFromProjection(in fProj, in camXform);
                }
                else
                {
                    // Grazing angle safety fallback: widen symmetric frustum to cover [center ± half].
                    effCenterX = 0f;
                    effCenterY = 0f;
                    float symTanX = (MathF.Abs(proj.FrustumCenterX) / proj.PlaneDist) + proj.ReqTanX;
                    float symTanY = (MathF.Abs(proj.FrustumCenterY) / proj.PlaneDist) + proj.ReqTanY;
                    (camTanX, camTanY, fovYDeg) = WarpzoneProjection.CameraTangents(symTanX, symTanY, curSize.X, curSize.Y);
                    p.Cam.SetPerspective(fovYDeg, portalNear, portalFar);
                    CameraFrustumCache.AddSecondaryFrustum(p.Cam, curSize);
                }
            }
            else
            {
                p.Cam.SetPerspective(fovYDeg, portalNear, portalFar);
                CameraFrustumCache.AddSecondaryFrustum(p.Cam, curSize);
            }
            float outFwdLen = p.OutFwdQ.Length();
            if (outFwdLen > 1e-6f)
                ActivePortalViewsQuake.Add(new ParticleView(proj.PortalCamPos, p.OutFwdQ / outFwdLen));

            Vector2 wantOff = new(proj.OffsetX - effCenterX, proj.OffsetY - effCenterY);
            if (p.LastOff != wantOff)
            {
                p.LastOff = wantOff;
                p.Material.SetShaderParameter(ParamWzOff, wantOff);
            }
            Vector2 wantTan = new(camTanX, camTanY);
            if (p.LastTan != wantTan)
            {
                p.LastTan = wantTan;
                p.Material.SetShaderParameter(ParamWzTan, wantTan);
            }
        }
        if (dump)
            _tour = (_tour + 1) % _portals.Count;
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
        p.WorldAabb = (xform * local).Grow(0.5f);
        Vector3 gMin = p.WorldAabb.Position, gMax = p.WorldAabb.End;
        const float PvsPad = 32f;
        p.QuakeMin = new NVec3(gMin.X - PvsPad, -gMax.Z - PvsPad, gMin.Y - PvsPad);
        p.QuakeMax = new NVec3(gMax.X + PvsPad, -gMin.Z + PvsPad, gMax.Y + PvsPad);
        p.ExitBasisG = new Basis(
            Coords.ToGodot(t.OutRight), Coords.ToGodot(t.OutUp), -Coords.ToGodot(t.OutForward));
        p.ExitViewQuake = t.OutOrigin + t.OutForward * 8f;

        p.Material.SetShaderParameter(ParamHalfSize, new Vector2(halfR, halfU));
        p.Material.SetShaderParameter(ParamWzCenter, Coords.ToGodot(entryCenter));
        p.Material.SetShaderParameter(ParamWzRight, Coords.ToGodot(t.InRight));
        p.Material.SetShaderParameter(ParamWzUp, Coords.ToGodot(t.InUp));
    }

    private static float DistanceToPortalQuad(NVec3 camPosQ, Portal p)
    {
        NVec3 rel = camPosQ - p.EntryCenterQ;
        float dr = System.Math.Clamp(NVec3.Dot(rel, p.InRightQ), -p.HalfR, p.HalfR);
        float du = System.Math.Clamp(NVec3.Dot(rel, p.InUpQ), -p.HalfU, p.HalfU);
        NVec3 closest = p.EntryCenterQ + p.InRightQ * dr + p.InUpQ * du;
        return NVec3.Distance(camPosQ, closest);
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
            if (wz.IsGunPortal || wz.Owner is not null)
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

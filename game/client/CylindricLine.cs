// The single reusable Draw_CylindricLine primitive (the CSQC qcsrc/client/view.qc Draw_CylindricLine successor).
//
// This is pure presentation — no networking, no entity-feed reads, no stats. It is the cheap view-facing-cylinder
// stand-in (two perpendicular textured quads forming a "+"-section cross-ribbon) shared identically by every
// beam/rope/line renderer in the port: LaserRenderer (Draw_Laser), HookRopeRenderer (Draw_GrapplingHook),
// PortoTrajectoryPreview (Porto_Draw) and BeamRenderer. Those four had four byte-for-byte copies of the same
// cross-ribbon technique; this consolidates it.
//
// Two flavours, lifted verbatim from the originals:
//   * The in-place-updatable <see cref="Segment"/> pool — a long-lived Node3D per drawn line, oriented +X along
//     the segment with a stable basis and scaled to (length, width) each frame. Matches LaserRenderer.UpdateBeam,
//     HookRopeRenderer.UpdateRope and PortoTrajectoryPreview.UpdateSegment exactly.
//   * The static multi-point <see cref="BuildCrossRibbonMesh"/> spawn-and-free ArrayMesh builder, lifted verbatim
//     from BeamRenderer.BuildCrossRibbon — one mesh for a whole multi-point path.
//
// All Quake-space endpoints are converted via Coords.ToGodot. A Quake unit ≈ a render unit at this scale, so the
// width passed in is in Quake units, the same convention every caller already used.

using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Game.Loaders;
using NVec3 = System.Numerics.Vector3;
using GVec3 = Godot.Vector3;

namespace VortexArena.Game.Client;

/// <summary>The single reusable Draw_CylindricLine primitive: a <see cref="Node3D"/> owning a pool of
/// in-place-updatable cross-ribbon <see cref="Segment"/>s, plus the static multi-point <see cref="BuildCrossRibbonMesh"/>
/// path-mesh builder. Pure presentation (no networking) — the cheap view-facing-cylinder stand-in shared by every
/// beam/rope/line renderer (LaserRenderer/HookRopeRenderer/PortoTrajectoryPreview/BeamRenderer).</summary>
public sealed partial class CylindricLine : Node3D
{
    /// <summary>The unit quad every ribbon instances (centered at the origin, lies in the XY plane). One copy is
    /// shared across all segments and renderers — used by <see cref="Segment.UpdateFacing"/>.</summary>
    private static readonly QuadMesh SharedQuad = new() { Size = new Vector2(1f, 1f) };

    /// <summary>Two perpendicular unit quads (XY and XZ planes) baked into ONE shared ArrayMesh so every
    /// cross-ribbon beam/laser/rope renders in 1 draw call instead of 2 with bit-exact geometry and UVs.</summary>
    private static ArrayMesh? s_sharedCrossQuad;
    private static ArrayMesh SharedCrossQuad => s_sharedCrossQuad ??= BuildSharedCrossQuad();

    private static ArrayMesh BuildSharedCrossQuad()
    {
        // Quad 1 (XY plane, matching Godot QuadMesh(1,1)) + Quad 2 (XZ plane, matching QuadMesh rotated +90 deg X).
        var verts = new GVec3[]
        {
            new(-0.5f,  0.5f,  0f), new( 0.5f,  0.5f,  0f), new( 0.5f, -0.5f,  0f), new(-0.5f, -0.5f,  0f),
            new(-0.5f,  0f,  0.5f), new( 0.5f,  0f,  0.5f), new( 0.5f,  0f, -0.5f), new(-0.5f,  0f, -0.5f),
        };
        var norms = new GVec3[]
        {
            GVec3.Back, GVec3.Back, GVec3.Back, GVec3.Back,
            GVec3.Down, GVec3.Down, GVec3.Down, GVec3.Down,
        };
        var uvs = new Vector2[]
        {
            new(0f, 0f), new(1f, 0f), new(1f, 1f), new(0f, 1f),
            new(0f, 0f), new(1f, 0f), new(1f, 1f), new(0f, 1f),
        };
        var indices = new int[]
        {
            0, 1, 2, 0, 2, 3,
            4, 5, 6, 4, 6, 7,
        };
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        arrays[(int)Mesh.ArrayType.Normal] = norms;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Index] = indices;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    /// <summary>The free-list of parked segments owned by this node (created lazily under <c>AddChild</c>).</summary>
    private readonly List<Segment> _segments = new();
    private int _acquired;

    /// <summary>
    /// One long-lived cross-ribbon line: two perpendicular unit quads parked at local +0.5 X (so the
    /// <see cref="Root"/> sits at the segment START), crossed 90° about X, oriented +X along the line and scaled
    /// to (length, width) each frame. The byte-for-byte shared technique from LaserRenderer.UpdateBeam,
    /// HookRopeRenderer.UpdateRope and PortoTrajectoryPreview.UpdateSegment.
    /// </summary>
    public sealed class Segment
    {
        public Node3D Root = null!;              // positioned at the segment START, +X aimed at the end
        public MeshInstance3D RibbonA = null!;   // single-draw cross-ribbon (or single quad for UpdateFacing)
        public MeshInstance3D RibbonB = null!;   // parked/hidden legacy node (kept non-null for API compatibility)
        public StandardMaterial3D Material = null!;

        // Change-gating state so static visible lasers only push Uv1Offset (1 native call instead of 15).
        private bool _visible = true;
        private bool _usingCrossMesh = true;
        private bool _hasUpdateCache;
        private NVec3 _lastFrom, _lastTo;
        private float _lastWidth;
        private Color _lastRgba;
        private BaseMaterial3D.BlendModeEnum _lastBlend = BaseMaterial3D.BlendModeEnum.Add;
        private float _lastLen = 1f;
        private bool _hasTexCache;
        private Texture2D? _lastTex;
        private bool _lastScrollTiled;
        private float _lastTile = float.NaN;
        private float _lastScrollU = float.NaN;
        private BaseMaterial3D.TextureFilterEnum _lastFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmaps;
        private bool _lastRepeat = true;

        /// <summary>Orient and scale the ribbon from Quake-space endpoints. Hides the root if the segment is
        /// shorter than one render unit (mirrors the <c>len &lt; 1</c> guard in all three originals).</summary>
        public void Update(NVec3 fromQuake, NVec3 toQuake, float widthQuake, Color rgba,
            BaseMaterial3D.BlendModeEnum blend = BaseMaterial3D.BlendModeEnum.Add)
        {
            if (_visible && _hasUpdateCache && _usingCrossMesh
                && fromQuake == _lastFrom && toQuake == _lastTo
                && widthQuake == _lastWidth && rgba == _lastRgba && blend == _lastBlend)
            {
                return;
            }

            GVec3 a = Coords.ToGodot(fromQuake);
            GVec3 b = Coords.ToGodot(toQuake);
            GVec3 seg = b - a;
            float len = seg.Length();
            if (len < 1f)
            {
                Hide();
                return;
            }

            if (!_visible)
            {
                Root.Visible = true;
                _visible = true;
            }
            if (!_usingCrossMesh)
            {
                RibbonA.Mesh = SharedCrossQuad;
                _usingCrossMesh = true;
            }
            if (!_hasUpdateCache || fromQuake != _lastFrom || toQuake != _lastTo)
            {
                Root.Position = a;
                // +X along the line (the stable-basis trick from LaserRenderer/ProjectileRenderer.OrientToVelocity).
                GVec3 x = seg / len;
                GVec3 upRef = Mathf.Abs(x.Dot(GVec3.Up)) > 0.99f ? GVec3.Forward : GVec3.Up;
                GVec3 z = x.Cross(upRef).Normalized();
                GVec3 y = z.Cross(x).Normalized();
                Root.Basis = new Basis(x, y, z);
            }
            if (!_hasUpdateCache || len != _lastLen || widthQuake != _lastWidth)
            {
                RibbonA.Scale = new GVec3(len, widthQuake, widthQuake);
                _lastLen = len;
            }
            if (!_hasUpdateCache || blend != _lastBlend)
            {
                Material.BlendMode = blend;
                _lastBlend = blend;
            }
            if (!_hasUpdateCache || rgba != _lastRgba)
            {
                Material.AlbedoColor = DisplayFramebuffer.ForEngine(rgba);   // stored values on a display-value buffer
                _lastRgba = rgba;
            }
            _lastFrom = fromQuake;
            _lastTo = toQuake;
            _lastWidth = widthQuake;
            _hasUpdateCache = true;
        }

        /// <summary>
        /// Exact QC <c>Draw_CylindricLine(from, to, thickness, texture, aspect, shift, rgb, alpha, drawflag,
        /// vieworg)</c> (lib/draw.qh): ONE quad, <paramref name="widthQuake"/> wide, turned about the line to face
        /// <paramref name="viewOrgQuake"/> (thickdir = normalize(cross(axis, vieworg - from))), with U running from
        /// <paramref name="uShift"/> at <paramref name="fromQuake"/> to <c>shift + aspect*len/thickness</c> at
        /// <paramref name="toQuake"/> (so the texture repeats every thickness/aspect units) and V across the width.
        /// The cross quad is hidden. Hides the segment when it is shorter than one unit, like <see cref="Update"/>.
        /// </summary>
        public void UpdateFacing(NVec3 fromQuake, NVec3 toQuake, float widthQuake, NVec3 viewOrgQuake,
            Texture2D? tex, float aspect, float uShift, Color rgba, BaseMaterial3D.BlendModeEnum blend)
        {
            GVec3 a = Coords.ToGodot(fromQuake);
            GVec3 b = Coords.ToGodot(toQuake);
            GVec3 seg = b - a;
            float len = seg.Length();
            if (len < 1f)
            {
                Hide();
                return;
            }

            if (!_visible)
            {
                Root.Visible = true;
                _visible = true;
            }
            if (_usingCrossMesh)
            {
                RibbonA.Mesh = SharedQuad;
                _usingCrossMesh = false;
            }
            _hasUpdateCache = false;
            _hasTexCache = false;
            Root.Position = a;
            GVec3 x = seg / len;
            // Coords.ToGodot is a proper rotation, so the cross product carries over unchanged.
            GVec3 y = x.Cross(Coords.ToGodot(viewOrgQuake) - a);
            if (y.LengthSquared() < 1e-8f) // viewer exactly on the line: any perpendicular will do
                y = x.Cross(Mathf.Abs(x.Dot(GVec3.Up)) > 0.99f ? GVec3.Forward : GVec3.Up);
            y = y.Normalized();
            GVec3 z = x.Cross(y);
            Root.Basis = new Basis(x, y, z);
            RibbonA.Scale = new GVec3(len, widthQuake, 1f);
            _lastLen = len;
            _lastWidth = widthQuake;

            Material.BlendMode = blend;
            Material.AlbedoColor = DisplayFramebuffer.ForEngine(rgba);
            Material.AlbedoTexture = DisplayFramebuffer.ForEngine(tex);
            Material.TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmaps;
            Material.TextureRepeat = true;
            float lengthTex = widthQuake > 0f ? aspect * len / widthQuake : 1f;
            Material.Uv1Scale = new GVec3(lengthTex, 1f, 1f);
            Material.Uv1Offset = new GVec3(uShift, 0f, 0f);
        }

        /// <summary>Apply (or clear) a scrolling beam texture, folding LaserRenderer.ApplyBeamTexture and its
        /// per-frame Uv1Scale/Uv1Offset scroll. The texture is tiled along the beam (U) proportional to
        /// length/width so texels stay ~square, then scrolled by <paramref name="scrollU"/>.</summary>
        public void SetTexture(Texture2D? tex, bool scrollTiled = false, float scrollU = 0f)
        {
            if (!_hasTexCache || !ReferenceEquals(tex, _lastTex))
            {
                Material.AlbedoTexture = DisplayFramebuffer.ForEngine(tex);
                _lastTex = tex;
            }
            if (tex is null)
            {
                _hasTexCache = true;
                return;
            }

            if (!_hasTexCache || _lastFilter != BaseMaterial3D.TextureFilterEnum.Linear)
            {
                Material.TextureFilter = BaseMaterial3D.TextureFilterEnum.Linear;
                _lastFilter = BaseMaterial3D.TextureFilterEnum.Linear;
            }
            if (!_hasTexCache || !_lastRepeat)
            {
                Material.TextureRepeat = true;
                _lastRepeat = true;
            }
            if (scrollTiled)
            {
                float tile = _lastWidth > 0f ? MathF.Max(1f, _lastLen / _lastWidth) : 1f;
                if (!_hasTexCache || !_lastScrollTiled || tile != _lastTile)
                {
                    Material.Uv1Scale = new GVec3(tile, 1f, 1f);
                    _lastTile = tile;
                }
                if (!_hasTexCache || !_lastScrollTiled || scrollU != _lastScrollU)
                {
                    Material.Uv1Offset = new GVec3(-scrollU, 0f, 0f);
                    _lastScrollU = scrollU;
                }
            }
            else if (!_hasTexCache || _lastScrollTiled)
            {
                Material.Uv1Scale = new GVec3(1f, 1f, 1f);
                Material.Uv1Offset = GVec3.Zero;
                _lastTile = 1f;
                _lastScrollU = 0f;
            }
            _lastScrollTiled = scrollTiled;
            _hasTexCache = true;
        }

        /// <summary>Park the segment (hide it without freeing) — for the free-list / per-frame "unused this frame".</summary>
        public void Hide()
        {
            if (!_visible)
                return;
            _visible = false;
            if (GodotObject.IsInstanceValid(Root))
                Root.Visible = false;
        }

        /// <summary>Permanently release the segment's scene-tree node.</summary>
        public void Free()
        {
            _visible = false;
            if (GodotObject.IsInstanceValid(Root))
                Root.QueueFree();
        }
    }

    // =================================================================================================
    //  Segment pool
    // =================================================================================================

    /// <summary>Return a parked, ready-to-<see cref="Segment.Update"/> segment from the free-list, creating a new
    /// one (added as a child of this node) if the pool is exhausted. Mirrors PortoTrajectoryPreview.EnsureSegments
    /// + BuildSegment, collapsed into an acquire-on-demand call.</summary>
    public Segment AcquireSegment()
    {
        if (_acquired < _segments.Count)
            return _segments[_acquired++];

        Segment s = BuildSegment();
        _segments.Add(s);
        _acquired++;
        return s;
    }

    /// <summary>Reset the acquire cursor and park every segment — call once at the top of a per-frame rebuild that
    /// uses <see cref="AcquireSegment"/>, so unused segments are hidden and reused next frame.</summary>
    public void ReleaseAll()
    {
        _acquired = 0;
        foreach (Segment s in _segments)
            s.Hide();
    }

    private Segment BuildSegment()
    {
        var root = new Node3D { Name = $"cylindricline#{_segments.Count}" };
        var mat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            DisableReceiveShadows = true,
        };
        // Cross-ribbon baked into ONE shared ArrayMesh (1 draw call instead of 2) parked at +0.5 X so the root
        // sits at the line START. RibbonB is kept hidden for API compatibility with callers/tests.
        var ribbonA = new MeshInstance3D { Mesh = SharedCrossQuad, MaterialOverride = mat, Position = new GVec3(0.5f, 0f, 0f) };
        var ribbonB = new MeshInstance3D { Mesh = SharedQuad, MaterialOverride = mat, Position = new GVec3(0.5f, 0f, 0f), Visible = false };
        ribbonB.RotationDegrees = new GVec3(90f, 0f, 0f);
        root.AddChild(ribbonA);
        root.AddChild(ribbonB);
        AddChild(root);
        return new Segment { Root = root, RibbonA = ribbonA, RibbonB = ribbonB, Material = mat };
    }

    // =================================================================================================
    //  Static multi-point path mesh (lifted verbatim from BeamRenderer.BuildCrossRibbon)
    // =================================================================================================

    /// <summary>
    /// Build a "+"-section ribbon ArrayMesh along a multi-point path: per segment, two camera-independent quads on
    /// perpendicular side axes, so the line glows from any viewpoint (the cheap stand-in for a view-facing cylinder).
    /// UVs run [0..1] across the width (the glow gradient) and along the length. The spawn-and-free variant — one
    /// mesh for the whole path, lifted verbatim from BeamRenderer.BuildCrossRibbon.
    /// </summary>
    public static ArrayMesh BuildCrossRibbonMesh(IReadOnlyList<NVec3> pathQuake, float widthQuake)
    {
        var verts = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();
        float half = widthQuake * 0.5f;

        for (int i = 0; i < pathQuake.Count - 1; i++)
        {
            Vector3 a = Coords.ToGodot(pathQuake[i]);
            Vector3 b = Coords.ToGodot(pathQuake[i + 1]);
            Vector3 seg = b - a;
            if (seg.LengthSquared() < 1e-6f)
                continue;
            Vector3 dir = seg.Normalized();

            // Two side axes perpendicular to the segment (and to each other) → a cross cross-section.
            Vector3 side1 = dir.Cross(Vector3.Up);
            if (side1.LengthSquared() < 1e-4f) side1 = dir.Cross(Vector3.Right);
            side1 = side1.Normalized() * half;
            Vector3 side2 = dir.Cross(side1).Normalized() * half;

            AddQuad(verts, uvs, indices, a, b, side1);
            AddQuad(verts, uvs, indices, a, b, side2);
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV] = uvs.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();

        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private static void AddQuad(List<Vector3> verts, List<Vector2> uvs, List<int> indices,
        Vector3 a, Vector3 b, Vector3 side)
    {
        int baseIdx = verts.Count;
        verts.Add(a - side); uvs.Add(new Vector2(0f, 0f));
        verts.Add(a + side); uvs.Add(new Vector2(1f, 0f));
        verts.Add(b + side); uvs.Add(new Vector2(1f, 1f));
        verts.Add(b - side); uvs.Add(new Vector2(0f, 1f));
        // two triangles (double-sided handled by the material's cull-disabled)
        indices.Add(baseIdx + 0); indices.Add(baseIdx + 1); indices.Add(baseIdx + 2);
        indices.Add(baseIdx + 0); indices.Add(baseIdx + 2); indices.Add(baseIdx + 3);
    }
}

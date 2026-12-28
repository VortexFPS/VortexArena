using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// Cheap projected shadows under models — the port of DarkPlaces' <c>r_shadows</c>, here called
/// <c>r_fakeshadows</c> (<b>F5</b>).
///
/// <para><b>Why the rename.</b> DP's cvar is <c>r_shadows</c>, which reads like the master shadow switch and
/// is not one: it controls a completely separate, much cheaper feature that draws a model's shadow onto the
/// world without any shadow map, and explicitly does <i>not</i> affect rtlights. Calling it
/// <c>r_fakeshadows</c> says what it is. The DP tunables keep their meanings under matching names
/// (<c>_darken</c> = <c>r_shadows_darken</c> 0.5, <c>_throwdistance</c> = <c>r_shadows_throwdistance</c> 500).</para>
///
/// <para><b>What it does.</b> For each model that should be grounded, trace from its origin along the throw
/// direction, and drop a soft dark ellipse on whatever it hits. DP's version projects the model's real
/// silhouette; this projects a blob. That is a deliberate downgrade: the silhouette version needs a render
/// pass per caster, and the entire point of this feature is to be the cheapest possible way to stop players
/// and items looking like they are hovering. On a fast arena shooter at 1/2 ms a frame, a blob that is in the
/// right place, the right size and the right darkness reads as a shadow.</para>
///
/// <para><b>Modes</b>, mirroring DP: <c>1</c> throws along the model's own light direction — here the baked
/// light direction from the map's light grid, which is exactly what DP means by "the model lighting" and
/// which <see cref="ModelLighting"/> already has. <c>2</c> throws straight down
/// (DP's <c>r_shadows_throwdirection</c> default <c>0 0 -1</c>), which is steadier in a map whose grid
/// direction swings between cells. <c>0</c> is off, and is DP's default too.</para>
///
/// <para><b>Cost.</b> One world trace and one transform per visible caster per frame, plus one alpha-blended
/// quad each. Casters are capped (<see cref="MaxShadows"/>) and ranked by distance, so a crowded map degrades
/// by dropping the furthest blobs rather than by getting slower.</para>
/// </summary>
public sealed partial class FakeShadowRenderer : Node3D
{
    /// <summary>Hard cap on simultaneous blobs. Beyond this the nearest N win.</summary>
    private const int MaxShadows = 24;

    /// <summary>Blob radius as a multiple of the caster's bounding radius.</summary>
    private const float RadiusScale = 1.15f;

    /// <summary>Lift off the surface, to stay out of z-fighting with the floor.</summary>
    private const float SurfaceOffset = 1.5f;

    private MultiMeshInstance3D? _mmNode;
    private MultiMesh? _mm;
    private Rid _mmRid;
    private readonly float[] _mmBuffer = new float[MaxShadows * 16]; // 12 transform + 4 color per instance
    private ulong _mmLastHash;
    private int _mmLastCount = -1;
    private QuadMesh? _quad;

    // A struct: one was allocated per caster per frame while this was a class (the 330 KB/s the allocator
    // census charged to this scope).
    private struct Caster
    {
        public int Index;
        public NVec3 Origin;
        public NVec3 EntityOrigin;
        public float Radius;
        public float Height;
        public float Dist;
        public float Rank;
    }

    /// <summary>
    /// How much this caster blob is worth drawing. Nearest-first is the obvious ordering and the wrong one:
    /// in first person the nearest caster is almost always YOU, and the next few are whatever you are
    /// standing among - so a nearest-first cap spends the entire budget on blobs directly under the camera,
    /// where the weapon and the HUD cover them, while every item you can actually SEE goes ungrounded.
    /// Ranking by "in front of me, and close" fixes that: behind-camera casters sink down the list and only
    /// get a blob when the budget is not otherwise spent.
    /// </summary>
    private static float RankOf(NVec3 origin, NVec3 eye, NVec3 fwd)
    {
        NVec3 to = origin - eye;
        float dist = to.Length();
        if (dist < 1f)
            return 1000f;                              // you: always worth one blob
        float facing = NVec3.Dot(to / dist, fwd);      // 1 = dead ahead, -1 = behind
        float infront = MathF.Max(0.05f, (facing + 1f) * 0.5f);
        return infront * 4096f / MathF.Max(64f, dist);
    }

    private readonly List<Caster> _casters = new();

    private int _fsCvarVer = int.MinValue;
    private int _cvMode;
    private float _cvThrowDist = 500f, _cvDarken = 0.5f, _cvSize = 1f, _cvGhostItems = 0.45f;
    private bool _anyVisible;
    private float _lastSimTime = float.NaN;
    private NVec3 _lastEye;
    private NVec3 _lastFwd;
    private bool _lastFrustumReady;
    private ulong _lastFrustumSig;
    private bool _pendingEntityRefresh;
    private long _nextRevalidateAt;

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        int cver = VortexArena.Game.Menu.MenuState.Cvars.ChangeVersion;
        if (cver == 0 || cver != _fsCvarVer)
        {
            _fsCvarVer = cver;
            int m = (int)Cvar("r_fakeshadows", 0f);
            if (DisplayFramebuffer.Active && Cvar("r_shadows", 0f) > 0f && Cvar("r_shadow_shadowmapping", 1f) != 0f)
                m = 0;
            _cvMode = m;
            _cvThrowDist = MathF.Max(1f, Cvar("r_fakeshadows_throwdistance", 500f));
            _cvDarken = Math.Clamp(Cvar("r_fakeshadows_darken", 0.5f), 0f, 1f);
            _cvSize = MathF.Max(0.05f, Cvar("r_fakeshadows_size", 1f));
            _cvGhostItems = Math.Clamp(Cvar("cl_ghost_items", 0.45f), 0f, 1f);
            _lastSimTime = float.NaN;
        }

        int mode = _cvMode;
        if (mode <= 0 || Api.Services is null)
        {
            if (_anyVisible) { HideAll(); _anyVisible = false; }
            return;
        }

        using var _prof = FrameProfiler.Scope("fakeshadows");

        NVec3 eye, fwd;
        if (CameraFrustumCache.Valid)
        {
            Transform3D camXf = CameraFrustumCache.CameraTransform;
            eye = Coords.ToQuake(camXf.Origin);
            fwd = Coords.ToQuake(-camXf.Basis.Z);
        }
        else
        {
            Camera3D? cam = GetViewport()?.GetCamera3D();
            if (cam is null || !GodotObject.IsInstanceValid(cam))
            {
                if (_anyVisible) { HideAll(); _anyVisible = false; }
                return;
            }
            eye = Coords.ToQuake(cam.GlobalPosition);
            // -Z is Godot forward; Coords maps a DIRECTION the same way it maps a position.
            fwd = Coords.ToQuake(-cam.GlobalTransform.Basis.Z);
        }

        // FakeShadowRenderer sources caster positions from the 64 Hz server entity store (Api.Entities).
        // On render frames between sim ticks where the active frustums (main pose/projection + portals/water)
        // have not changed and no drop is due for revalidation, the MultiMesh output is bit-for-bit identical.
        float simTime = Api.Services.Clock.Time;
        // [T65] The drop cache's lifetime runs on the capture clock under video capture (which frame re-traces a
        // shadow must not depend on render speed).
        long now = VortexArena.Common.Presentation.PresentationDeterminism.Active
            ? (long)(VisualClock.Seconds * System.Diagnostics.Stopwatch.Frequency) // capture-audit: ticks scale for the capture clock (VisualClock) under capture
            : System.Diagnostics.Stopwatch.GetTimestamp(); // capture-audit: live play only: the drop cache clock
        bool frustumReady = CameraFrustumCache.Valid;
        ulong frustumSig = frustumReady ? CameraFrustumCache.ActiveFrustumsSignature : 0UL;
        if (simTime == _lastSimTime
            && !_pendingEntityRefresh
            && frustumReady == _lastFrustumReady
            && frustumSig == _lastFrustumSig
            && NVec3.DistanceSquared(eye, _lastEye) < 64f
            && NVec3.Dot(fwd, _lastFwd) > 0.999f
            && now < _nextRevalidateAt)
        {
            return;
        }
        float throwDist = _cvThrowDist;
        // When the listen server ticks on a worker thread, EntityAreaGrid.EntitiesInBox is single-threaded
        // (shared _queryId/_queryTag/_cells). TryEnter avoids BOTH racing the worker AND blocking the render
        // thread: if the view/frustum did not change, keep last frame's MultiMesh and retry next frame; if the
        // frustum DID change (zoom-out, rotation, or portal reveal), re-rank and re-cull the already-saved
        // _casters against the current view immediately while keeping _pendingEntityRefresh armed until the
        // gate is acquired.
        bool frustumChanged = frustumReady != _lastFrustumReady || frustumSig != _lastFrustumSig;
        bool refreshedCasters = true;
        bool holdsGate = false;
        object? gate = EntityReadGate;
        if (gate is not null)
        {
            if (!System.Threading.Monitor.TryEnter(gate))
            {
                _pendingEntityRefresh = true;
                if (!frustumChanged)
                    return;
                refreshedCasters = false;
                RerankCasters(eye, fwd);
            }
            else
            {
                holdsGate = true;
            }
        }

        int used = 0;
        ulong hash = 14695981039346656037UL;
        try
        {
            if (refreshedCasters)
                CollectCasters(eye, fwd, throwDist);

            if (refreshedCasters)
            {
                _pendingEntityRefresh = false;
                _lastSimTime = simTime;
                _lastEye = eye;
                _lastFwd = fwd;
                _nextRevalidateAt = now + (DropLifetime / 16);
            }
            _lastFrustumReady = frustumReady;
            _lastFrustumSig = frustumSig;
            float darken = _cvDarken;
            float sizeScale = _cvSize;

            if (!ReferenceEquals(_lastGrid, Grid))
            {
                _lastGrid = Grid;
                _drops.Clear();
            }

            // Use Api.Trace (which includes Solid.Bsp moving brushes like func_plat/func_door/func_train)
            // whenever we hold the sim gate or no gate is needed; fall back to gate-free WorldTrace only
            // on a contended frustum-change frame so we never stall the render thread.
            bool canTraceMovingBrushes = holdsGate || gate is null;
            ITraceService? tracer = canTraceMovingBrushes ? (Api.Services?.Trace ?? WorldTrace) : (WorldTrace ?? Api.Services?.Trace);
            if (tracer is not null)
            {
                for (int ci = 0; ci < _casters.Count; ci++)
                {
                    if (used >= MaxShadows)
                        break;
                    Caster c = _casters[ci];

                    // Trace from just inside the caster's feet so a model standing ON the floor still hits it.
                    // Cached by (caster index, origin, start, mode, throwDist) so stationary pickups skip BOTH the
                    // BSP lightgrid sample (ThrowDirection) AND the ground trace on every 64 Hz tick.
                    NVec3 start = c.Origin + new NVec3(0f, 0f, MathF.Max(2f, c.Height * 0.25f));

                    // Skip casters whose conservative shadow bounding sphere (trace start + max throw + surface
                    // offset + max quad half-diagonal sqrt(2) * 1.6 * RadiusScale * sizeScale * Radius) lies strictly
                    // outside every active camera frustum (main + portals + water reflections) so off-screen pickups
                    // pay zero lightgrid samples or ground traces without ever clipping visible edge shadows.
                    float maxQuadCornerDist = (1.4142136f * 1.6f * RadiusScale) * sizeScale * c.Radius;
                    if (frustumReady && CameraFrustumCache.SphereOutsideAllActiveGodot(
                        Coords.ToGodot(start), throwDist + SurfaceOffset + maxQuadCornerDist))
                        continue;
                    Drop drop = DropFor(tracer, canTraceMovingBrushes, c.Index, mode, c.Origin, start, throwDist, simTime, now);
                    if (!drop.Valid || drop.Fraction >= 1f)
                        continue;   // nothing valid under it within throw distance — no shadow over void/sky/pits

                    // Fade with throw distance, the way a real penumbra washes out: a player mid-jump casts a
                    // fainter, larger blob than one standing on the floor.
                    float travelled = throwDist * drop.Fraction;
                    float fade = 1f - Math.Clamp(travelled / throwDist, 0f, 1f);
                    float alpha = darken * fade;
                    if (alpha <= 0.01f)
                        continue;

                    PlaceOnSurface(used++, drop.End, drop.Normal,
                        c.Radius * RadiusScale * sizeScale * (1f + (1f - fade) * 0.6f), alpha, ref hash);
                }
            }
        }
        finally
        {
            if (holdsGate)
                System.Threading.Monitor.Exit(gate!);
        }

        FlushMultiMesh(used, hash);
    }

    // =================================================================================================
    //  What does not change is not done again (perf 2026-11-19)
    // =================================================================================================
    // Most casters are pickups, and a pickup does not move: its blob was nevertheless traced against the map
    // and its quad re-placed (a transform, an instance uniform and a visibility write, each a call into the
    // engine) on every frame - 9% of the main thread's managed time in a sampled capture for a picture that
    // had not changed. A drop is now traced once per (start, direction, distance) and re-checked a couple of
    // times a second in case a door moved under it; a pool slot is written only when its value differs.

    private struct Drop
    {
        public int Mode;
        public NVec3 CasterOrigin, Start, Dir, End, Normal;
        public float ThrowDist, Fraction, SimTime;
        public bool Valid, HitEntity;
        public long At;
    }

    private readonly Dictionary<int, Drop> _drops = new();
    private VortexArena.Formats.Bsp.LightGridData? _lastGrid;
    private static readonly long DropLifetime = System.Diagnostics.Stopwatch.Frequency / 2; // capture-audit: a duration constant (ticks per half second), not a read

    /// <summary>Optional gate-free static-world tracer (from <c>CollisionWorld.ShareForThread()</c>) so
    /// <see cref="MoveFilter.WorldOnly"/> ground drops never contend with the server sim's <c>ConcurrencyGate</c>.
    /// Falls back to <c>Api.Trace</c> when unset.</summary>
    public ITraceService? WorldTrace { get; set; }

    /// <summary>Optional simulation lock protecting <c>Api.Entities.FindInRadius</c> on threaded listen servers.
    /// Acquired via non-blocking <see cref="System.Threading.Monitor.TryEnter(object)"/> so shadow collection
    /// never races <c>EntityAreaGrid</c> and never stalls a render frame.</summary>
    public object? EntityReadGate { get; set; }

    /// <summary>Flush cached ground-drop traces after the world collision geometry changes (e.g. editor playtest
    /// rebuild or block-chunk edit) so shadows immediately conform to the new surfaces.</summary>
    public void InvalidateCache()
    {
        _drops.Clear();
        _lastSimTime = float.NaN;
        _lastFrustumReady = false;
        _lastFrustumSig = 0UL;
        _pendingEntityRefresh = false;
        _nextRevalidateAt = 0;
    }

    private Drop DropFor(
        ITraceService tracer, bool cacheable, int index, int mode, NVec3 casterOrigin, NVec3 start,
        float throwDist, float simTime, long now)
    {
        if (_drops.TryGetValue(index, out Drop d) && d.Mode == mode && d.CasterOrigin == casterOrigin
            && d.Start == start && d.ThrowDist == throwDist
            && (d.HitEntity ? d.SimTime == simTime : now - d.At < DropLifetime))
            return d;
        NVec3 dir = ThrowDirection(mode, casterOrigin);
        VortexArena.Engine.Collision.FakeShadowTrace.DropResult hit =
            VortexArena.Engine.Collision.FakeShadowTrace.TraceDrop(tracer, start, dir, throwDist);
        // Spread the re-checks out: without the offset every pickup on the map would re-trace on one frame.
        long jitter = (index & 15) * (DropLifetime / 16);
        d = new Drop
        {
            Mode = mode,
            CasterOrigin = casterOrigin,
            Start = start,
            Dir = dir,
            ThrowDist = throwDist,
            Valid = hit.Valid,
            Fraction = hit.Valid ? hit.Fraction : 1f,
            End = hit.EndPos,
            Normal = hit.PlaneNormal,
            HitEntity = hit.HitEntity,
            SimTime = simTime,
            At = now - jitter,
        };
        if (cacheable)
        {
            if (_drops.Count > 1024) _drops.Clear();   // entity numbers come and go; never grow without bound
            _drops[index] = d;
        }
        return d;
    }

    // =================================================================================================
    //  Casters
    // =================================================================================================

    /// <summary>
    /// Collect what should cast, nearest first. Players and pickups are the two classes that read as
    /// "hovering" without a ground shadow; brush entities and gibs are deliberately excluded - a gib blob is
    /// noise, and a moving platform blob would be wrong the moment it is not over floor.
    ///
    /// <para>Sourced from a radius query rather than a classname scan: it is spatially bounded (so a big map
    /// costs no more than a small one) and it naturally drops everything too far away to be worth a blob.</para>
    /// </summary>
    private void CollectCasters(NVec3 eye, NVec3 fwd, float throwDist)
    {
        _casters.Clear();
        bool drawUnavailableAsGhost = _cvGhostItems > 0.001f;
        if (Api.Entities is null)
            return;
        float radius = MathF.Max(1024f, throwDist * 4f);
        Api.Entities.FindInRadius(eye, radius, _scratch);
        foreach (Entity e in _scratch)
        {
            if (e is null || !VortexArena.Engine.Collision.FakeShadowTrace.IsValidCaster(e, drawUnavailableAsGhost))
                continue;
            NVec3 size = e.Maxs - e.Mins;
            _casters.Add(new Caster
            {
                Index = e.Index,
                Origin = e.Origin + new NVec3(0f, 0f, e.Mins.Z),
                EntityOrigin = e.Origin,
                Radius = MathF.Max(4f, MathF.Max(size.X, size.Y) * 0.5f),
                Height = size.Z,
                Dist = NVec3.Distance(e.Origin, eye),
                Rank = RankOf(e.Origin, eye, fwd),
            });
        }
        _casters.Sort(static (a, b) => b.Rank.CompareTo(a.Rank));
    }

    private void RerankCasters(NVec3 eye, NVec3 fwd)
    {
        for (int i = 0; i < _casters.Count; i++)
        {
            Caster c = _casters[i];
            c.Dist = NVec3.Distance(c.EntityOrigin, eye);
            c.Rank = RankOf(c.EntityOrigin, eye, fwd);
            _casters[i] = c;
        }
        _casters.Sort(static (a, b) => b.Rank.CompareTo(a.Rank));
    }

    private readonly List<Entity> _scratch = new();

    /// <summary>Players and pickups ground; everything else does not (see CollectCasters).</summary>
    internal static bool IsCaster(string? cn)
        => VortexArena.Engine.Collision.FakeShadowTrace.IsCasterClass(cn);

    /// <summary>
    /// The throw direction for a caster, in Quake axes. Mode 2 is straight down (DP
    /// <c>r_shadows_throwdirection</c> default <c>0 0 -1</c>). Mode 1 throws AWAY from the map baked light
    /// direction - DP "use the model lighting", and the light grid is exactly where this port keeps that. A
    /// cell with no baked direction (or no grid at all) falls back to down rather than to nothing, and a
    /// direction that would throw the shadow UPWARD is rejected for the same reason.
    /// </summary>
    private NVec3 ThrowDirection(int mode, NVec3 at)
    {
        NVec3 down = new(0f, 0f, -1f);
        if (mode >= 2 || Grid is null)
            return down;
        Grid.Sample(at, out _, out _, out NVec3 dir);
        if (dir.LengthSquared() < 0.25f)
            return down;
        NVec3 thrown = -NVec3.Normalize(dir);
        return thrown.Z > -0.15f ? down : thrown;
    }

    /// <summary>The map light grid, for mode 1 throw direction. Null = mode 1 behaves as mode 2.</summary>
    public VortexArena.Formats.Bsp.LightGridData? Grid { get; set; }

    // =================================================================================================
    //  Single-draw-call MultiMesh batch (up to 24 blobs -> 1 draw call, hash-gated GPU upload)
    // =================================================================================================

    private void EnsureMultiMesh()
    {
        if (_mmNode is not null && GodotObject.IsInstanceValid(_mmNode))
            return;
        _mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = SharedQuad(),
            InstanceCount = MaxShadows,
            VisibleInstanceCount = 0,
        };
        _mmRid = _mm.GetRid();
        _mmNode = new MultiMeshInstance3D
        {
            Name = "fakeshadow_batch",
            Multimesh = _mm,
            MaterialOverride = SharedMaterial(),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Layers = 1u | VortexArena.Formats.Materials.DpSurfaceShaderGen.WaterRenderSkipBit,
            CustomAabb = new Aabb(new Vector3(-32768f, -32768f, -32768f), new Vector3(65536f, 65536f, 65536f)),
            Visible = false,
        };
        AddChild(_mmNode);
        _mmLastCount = 0;
        _mmLastHash = 0;
    }

    private static ulong MixF(ulong h, float f) => (h ^ (ulong)(uint)BitConverter.SingleToInt32Bits(f)) * 1099511628211UL;

    /// <summary>Pack blob <paramref name="index"/> flat on the hit surface into the MultiMesh buffer.</summary>
    private void PlaceOnSurface(int index, NVec3 hit, NVec3 normal, float radius, float alpha, ref ulong hash)
    {
        Vector3 n = Coords.ToGodot(normal).Normalized();
        if (n.LengthSquared() < 0.5f)
            n = Vector3.Up;

        Vector3 pos = Coords.ToGodot(hit) + n * SurfaceOffset;
        // A quad's own normal is +Z, so build a basis whose Z is the surface normal.
        Vector3 up = MathF.Abs(n.Dot(Vector3.Up)) > 0.99f ? Vector3.Forward : Vector3.Up;
        Vector3 x = up.Cross(n).Normalized();
        Vector3 y = n.Cross(x).Normalized();
        Basis b = new Basis(x * radius, y * radius, n);

        int o = index * 16;
        _mmBuffer[o + 0] = b.Row0.X; _mmBuffer[o + 1] = b.Row0.Y; _mmBuffer[o + 2] = b.Row0.Z; _mmBuffer[o + 3] = pos.X;
        _mmBuffer[o + 4] = b.Row1.X; _mmBuffer[o + 5] = b.Row1.Y; _mmBuffer[o + 6] = b.Row1.Z; _mmBuffer[o + 7] = pos.Y;
        _mmBuffer[o + 8] = b.Row2.X; _mmBuffer[o + 9] = b.Row2.Y; _mmBuffer[o + 10] = b.Row2.Z; _mmBuffer[o + 11] = pos.Z;
        _mmBuffer[o + 12] = 0f; _mmBuffer[o + 13] = 0f; _mmBuffer[o + 14] = 0f; _mmBuffer[o + 15] = alpha;

        hash = MixF(hash, pos.X);
        hash = MixF(hash, pos.Y);
        hash = MixF(hash, pos.Z);
        hash = MixF(hash, radius);
        hash = MixF(hash, alpha);
    }

    private void FlushMultiMesh(int used, ulong hash)
    {
        if (used <= 0)
        {
            if (_anyVisible) HideAll();
            return;
        }
        EnsureMultiMesh();
        _anyVisible = true;
        if (!_mmNode!.Visible)
            _mmNode.Visible = true;
        if (used != _mmLastCount || hash != _mmLastHash)
        {
            RenderingServer.MultimeshSetBuffer(_mmRid, _mmBuffer);
            if (used != _mmLastCount)
                RenderingServer.MultimeshSetVisibleInstances(_mmRid, used);
            _mmLastCount = used;
            _mmLastHash = hash;
        }
    }

    private QuadMesh SharedQuad() => _quad ??= new QuadMesh { Size = new Vector2(2f, 2f) };

    private static Shader? _shader;
    private static ImageTexture? _blobTex;
    private ShaderMaterial? _sharedMat;

    /// <summary>Pre-compile the fake-shadow blob shader off the main load path.</summary>
    internal static void PrimeShader()
    {
        Shader s = _shader ??= new Shader { Code = BlobShaderCode }; // capture-shader-time: BlobShaderCode reads no TIME builtin
        using var mat = new ShaderMaterial { Shader = s };
        mat.SetShaderParameter("blob_tex", default);
    }

    /// <summary>Build a 1-instance MultiMeshInstance3D carrying the exact fake-shadow shader + UseColors layout
    /// so <see cref="GpuWarmPass"/> compiles its Vulkan PSO during load.</summary>
    public static MultiMeshInstance3D BuildWarmupInstance()
    {
        _shader ??= new Shader { Code = BlobShaderCode }; // capture-shader-time: BlobShaderCode reads no TIME builtin
        var mat = new ShaderMaterial { Shader = _shader };
        mat.SetShaderParameter("blob_tex", BlobTexture());
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = new QuadMesh { Size = new Vector2(2f, 2f) },
            InstanceCount = 1,
            VisibleInstanceCount = 1,
        };
        mm.SetInstanceTransform(0, Transform3D.Identity);
        mm.SetInstanceColor(0, new Color(0f, 0f, 0f, 0.5f));
        return new MultiMeshInstance3D
        {
            Name = "WarmFakeShadowMM",
            Multimesh = mm,
            MaterialOverride = mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
    }

    /// <summary>
    /// The blob material: a radial alpha falloff, alpha-blended, unshaded, depth-TEST on but depth-WRITE off
    /// so overlapping blobs do not punch holes in each other. Reads per-instance opacity from MultiMesh COLOR.a.
    /// </summary>
    private ShaderMaterial SharedMaterial()
    {
        if (_sharedMat is not null)
            return _sharedMat;
        _shader ??= new Shader { Code = BlobShaderCode }; // capture-shader-time: BlobShaderCode reads no TIME builtin
        var mat = new ShaderMaterial { Shader = _shader };
        mat.SetShaderParameter("blob_tex", BlobTexture());
        return _sharedMat = mat;
    }

    private const string BlobShaderCode = @"// VortexArena fake-shadow blob (r_fakeshadows). Generated in C#.
shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never, blend_mix;
uniform sampler2D blob_tex : hint_default_white, filter_linear;
void fragment() {
    ALBEDO = vec3(0.0);
    ALPHA = texture(blob_tex, UV).a * COLOR.a;
}
";

    /// <summary>
    /// A 64×64 radial gradient: opaque white at the centre falling to transparent at the rim, with a
    /// smoothstep so the edge does not band. Generated rather than shipped so there is no asset to lose.
    /// </summary>
    private static ImageTexture BlobTexture()
    {
        if (_blobTex is not null)
            return _blobTex;
        const int n = 64;
        var rgba = new byte[n * n * 4];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float dx = (x + 0.5f) / n * 2f - 1f;
                float dy = (y + 0.5f) / n * 2f - 1f;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                float a = Math.Clamp(1f - d, 0f, 1f);
                a = a * a * (3f - 2f * a);   // smoothstep
                int idx = (y * n + x) * 4;
                rgba[idx] = 255;
                rgba[idx + 1] = 255;
                rgba[idx + 2] = 255;
                rgba[idx + 3] = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
            }
        using var img = Image.CreateFromData(n, n, false, Image.Format.Rgba8, rgba);
        return _blobTex = ImageTexture.CreateFromImage(img);
    }

    private void HideAll()
    {
        _anyVisible = false;
        if (_mmNode is not null && GodotObject.IsInstanceValid(_mmNode))
        {
            if (_mmLastCount != 0)
            {
                RenderingServer.MultimeshSetVisibleInstances(_mmRid, 0);
                _mmLastCount = 0;
            }
            if (_mmNode.Visible)
                _mmNode.Visible = false;
        }
    }

    private static float Cvar(string name, float fallback)
    {
        string s = Menu.MenuState.Cvars.GetString(name);
        return string.IsNullOrWhiteSpace(s) ? fallback : Menu.MenuState.Cvars.GetFloat(name);
    }
}

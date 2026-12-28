// Port of the CSQC half of qcsrc/common/mapobjects/misc/laser.qc (Draw_Laser, laser.qc:291-340):
// the persistent client renderer for misc_laser beams.
//
// Per visible laser it keeps ONE long-lived cross-ribbon mesh (two perpendicular textured quads — the
// cheap stand-in for QC Draw_CylindricLine, same technique as BeamRenderer but UPDATED IN PLACE instead
// of spawning/freeing a node per frame) plus ONE persistent OmniLight3D for the QC adddynamiclight at the
// hit point. End-point particles (__pointparticles(cnt, endpos, normal, drawframetime*1000)) are emitted
// EVERY frame at count = frametime*1000 through EffectSystem.Spawn, exactly as Draw_Laser does, so the
// per-second particle rate is frame-independent and matches DP's.
//
// Like TriggerTouch.Predict*Ambient / MusicPlayer, this scans the AMBIENT entity facade
// (Api.Entities.FindByClass("misc_laser")) — so it lights up on the listen-server and demo paths, where
// Api.Services is the live server world. A pure --connect client has no facade (and no BSP) yet, so it
// stays idle there: the established seam, not a silent gap.
//
// The beam texture's sliding texcoord (Draw_Laser's time*3) IS animated via the material's per-frame
// Uv1Offset (tiled along the beam so it flows). End effects (particles + dlight) are gated on a real
// surface hit, suppressed on SKY *or* NOIMPACT faces exactly as Draw_Laser:333 does.
// Known approximation vs Draw_Laser: the client-side trace runs at the SERVER tick origin (no
// InterpolateOrigin — lasers are static on all shipped maps).

using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>Persistent misc_laser beam renderer (the Draw_Laser successor). Hosted by <see cref="ClientWorld"/>.</summary>
public partial class LaserRenderer : Node3D
{
    /// <summary>End-point particle effects route through the shared effect system (throttled).</summary>
    public EffectSystem? Effects { get; set; }

    /// <summary>Host texture loader (AssetSystem.LoadTexture) for particles/laserbeam.tga. Late-bindable.</summary>
    public Func<string, Texture2D?>? TextureLoader { get; set; }

    /// <summary>Shared cross-ribbon line primitive (the Draw_CylindricLine successor), injected by <see cref="ClientWorld"/>.</summary>
    public CylindricLine? Lines { get; set; }

    private const float RescanInterval = 2f;     // facade re-scan cadence (lasers can spawn via target_spawn)
    private const int Q3SurfaceFlagSky = 0x4;    // Q3SURFACEFLAG_SKY
    private const int Q3SurfaceFlagNoImpact = 0x1; // Q3SURFACEFLAG_NOIMPACT (laser.qc:333 gate)
    private const float TexScrollRate = 3f;      // Draw_Laser texcoord = time*3 (the scrolling beam)

    private sealed class BeamNode
    {
        public Entity Entity = null!;
        public Node3D Root = null!;              // hosts the end-light (segment lives in the shared CylindricLine)
        public CylindricLine.Segment Segment = null!; // the cross-ribbon beam, leased from the shared primitive
        public OmniLight3D Light = null!;

        // Conservative cached beam+dlight visibility bounds (recomputed whenever start/target/range changes).
        public bool HasCachedBounds;
        public NVec3 CachedStart;
        public NVec3 CachedTarget;
        public float CachedOmniRange;
        public NVec3 CachedQuakeMin;
        public NVec3 CachedQuakeMax;
        public Aabb CachedGodotAabb;

        // Change-gating state for the endpoint OmniLight3D.
        public bool LightVisible;
        public bool HasLightProps;
        public Vector3 LastLightPos;
        public float LastLightRange;
        public Color LastLightColor;
        public float LastLightEnergy;
    }

    private readonly Dictionary<Entity, BeamNode> _beams = new();
    private float _rescanIn;
    private Texture2D? _beamTex;
    private bool _beamTexTried;

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        // No server world (pure --connect client) or no shared line primitive wired yet => stay idle,
        // the same established seam as the other ambient-facade renderers.
        if (Api.Services is null || Lines is null)
            return;

        using var _prof = FrameProfiler.Scope("clientmisc");

        _rescanIn -= (float)delta;
        if (_rescanIn <= 0f)
        {
            Rescan();
            _rescanIn = RescanInterval;
        }

        float dtAnim = ClientRenderTime.ScaleDelta((float)delta);
        float now = ClientRenderTime.Clock > 0f ? ClientRenderTime.Clock : Api.Clock.Time;
        foreach (BeamNode b in _beams.Values)
            UpdateBeam(b, now, dtAnim);
    }

    // =================================================================================================
    //  Facade scan / node lifecycle
    // =================================================================================================

    private void Rescan()
    {
        foreach (Entity e in Api.Entities.FindByClass("misc_laser"))
        {
            if (e.IsFreed || _beams.ContainsKey(e))
                continue;
            _beams[e] = BuildBeam(e);
        }

        // Drop freed lasers (killtarget can remove them).
        List<Entity>? dead = null;
        foreach (var kv in _beams)
            if (kv.Key.IsFreed)
                (dead ??= new List<Entity>()).Add(kv.Key);
        if (dead is not null)
        {
            foreach (Entity e in dead)
            {
                BeamNode b = _beams[e];
                b.Segment.Free();
                if (GodotObject.IsInstanceValid(b.Root))
                    b.Root.QueueFree();
                _beams.Remove(e);
            }
        }
    }

    private void SetLightVisible(BeamNode b, bool visible)
    {
        if (b.LightVisible == visible)
            return;
        b.LightVisible = visible;
        LightBudget.SetOwnerVisible(b.Light, visible);
    }

    private BeamNode BuildBeam(Entity e)
    {
        var root = new Node3D { Name = $"laser#{e.Index}" };

        // The cross-ribbon beam is now a leased segment of the shared CylindricLine primitive (the
        // Draw_CylindricLine successor) instead of a hand-rolled pair of crossed QuadMesh ribbons. The
        // segment owns its own mesh/material/transform; we just feed it endpoints + texture per frame.
        EnsureBeamTexture();
        CylindricLine.Segment seg = Lines!.AcquireSegment();
        seg.Hide();

        // The QC dlight at the hit point (adddynamiclight(endpos+normal, modelscale-based radius, color*5)).
        var light = new OmniLight3D
        {
            Name = "endlight",
            Visible = false,
            OmniRange = 50f,
            ShadowEnabled = false,
        };
        // (N6) The laser endpoint light is persistent and re-aimed per frame; register once here.
        LightBudget.Register(light, LightBudget.Role.Dynamic);
        root.AddChild(light);

        AddChild(root);
        return new BeamNode { Entity = e, Root = root, Segment = seg, Light = light };
    }

    private void EnsureBeamTexture()
    {
        if (_beamTexTried)
            return;
        _beamTexTried = true;
        _beamTex = TextureLoader?.Invoke("particles/laserbeam")
                   ?? TextureLoader?.Invoke("particles/laserbeam.tga");
    }

    // =================================================================================================
    //  Per-frame beam update (Draw_Laser)
    // =================================================================================================

    private void UpdateBeam(BeamNode b, float now, float dtAnim)
    {
        Entity e = b.Entity;
        if (e.IsFreed || !GodotObject.IsInstanceValid(b.Root))
            return;

        // skip if ACTIVE_NOT (laser.qc:293)
        if (e.Active != MapMover.ActiveActive)
        {
            b.Segment.Hide();
            SetLightVisible(b, false);
            return;
        }

        // QC wire decode: client beam width = 2 * server .scale; scale 0 draws no beam (laser.qc:322,369).
        float width = 2f * e.ScaleFactor;
        if (width <= 0f)
        {
            b.Segment.Hide();
            SetLightVisible(b, false);
            return;
        }

        bool finite = (e.SpawnFlags & Laser.Finite) != 0;
        bool noTrace = (e.SpawnFlags & Laser.NoTrace) != 0;

        // --- endpoint (mirrors Draw_Laser:296-321, reading the shared server entity) ---
        NVec3 start = e.Origin;
        NVec3 target;
        if (e.Enemy is { } enemy && !enemy.IsFreed)
        {
            target = finite
                ? enemy.Origin
                : start + QMath.Normalize(enemy.Origin - start) * Laser.BeamMaxLength;
        }
        else if (finite)
        {
            b.Segment.Hide(); // FINITE with no resolved endpoint: nothing to draw yet
            SetLightVisible(b, false);
            return;
        }
        else
        {
            target = start + QMath.Forward(e.MAngle) * Laser.BeamMaxLength;
        }

        float omniRange = (e.BeamColor != NVec3.Zero && e.ModelScale > 0f)
            ? Mathf.Clamp(50f * e.ModelScale, 1f, 512f)
            : 0f;

        // Compute conservative visibility bounds (beam segment + endpoint dlight radius) once whenever
        // start/target/omniRange changes. Use world-only trace for the unblocked max extent so an entity
        // briefly cutting the beam never shrinks the cached bounds below the real wall hit point.
        if (!b.HasCachedBounds || start != b.CachedStart || target != b.CachedTarget || omniRange != b.CachedOmniRange)
        {
            NVec3 maxEnd = target;
            if (!noTrace)
            {
                TraceResult worldTr = Api.Trace.Trace(start, NVec3.Zero, NVec3.Zero, target, MoveFilter.NoMonsters, e);
                maxEnd = worldTr.EndPos;
                bool worldSky = (worldTr.DpHitQ3SurfaceFlags & Q3SurfaceFlagSky) != 0;
                if (!finite && worldSky)
                    maxEnd = start + QMath.Normalize(target - start) * Laser.BeamMaxWorldSize;
            }
            float pad = MathF.Max(width + 16f, omniRange + 32f);
            NVec3 qMin = NVec3.Min(start, maxEnd) - new NVec3(pad);
            NVec3 qMax = NVec3.Max(start, maxEnd) + new NVec3(pad);
            Vector3 gA = Coords.ToGodot(start);
            Vector3 gB = Coords.ToGodot(maxEnd);
            Vector3 gMin = new Vector3(MathF.Min(gA.X, gB.X) - pad, MathF.Min(gA.Y, gB.Y) - pad, MathF.Min(gA.Z, gB.Z) - pad);
            Vector3 gMax = new Vector3(MathF.Max(gA.X, gB.X) + pad, MathF.Max(gA.Y, gB.Y) + pad, MathF.Max(gA.Z, gB.Z) + pad);

            b.CachedStart = start;
            b.CachedTarget = target;
            b.CachedOmniRange = omniRange;
            b.CachedQuakeMin = qMin;
            b.CachedQuakeMax = qMax;
            b.CachedGodotAabb = new Aabb(gMin, gMax - gMin);
            b.HasCachedBounds = true;
        }

        // Conservative PVS + multi-viewport frustum cull BEFORE per-frame entity trace, Godot interop,
        // OmniLight3D registration, or off-screen impact particle spawning.
        bool pvsHidden = WaterRenderer.ActiveRenderedPlanes == 0
            && WorldPvsCuller.Instance is { CullActive: true } pvs
            && !pvs.BoxVisibleFromAnyView(b.CachedQuakeMin, b.CachedQuakeMax);
        bool frustumHidden = !pvsHidden
            && CameraFrustumCache.Valid
            && CameraFrustumCache.BoxOutsideAllActiveGodot(in b.CachedGodotAabb, pad: 32f);
        if (pvsHidden || frustumHidden)
        {
            b.Segment.Hide();
            SetLightVisible(b, false);
            return;
        }

        NVec3 end = target;
        NVec3 hitNormal = default;
        bool hitSurface = false;
        if (!noTrace)
        {
            TraceResult tr = Api.Trace.Trace(start, NVec3.Zero, NVec3.Zero, target, MoveFilter.Normal, e);
            end = tr.EndPos;
            hitNormal = tr.PlaneNormal;
            bool sky = (tr.DpHitQ3SurfaceFlags & Q3SurfaceFlagSky) != 0;
            if (!finite && sky)
                end = start + QMath.Normalize(target - start) * Laser.BeamMaxWorldSize; // beyond the sky
            // Draw_Laser:333 suppresses BOTH the end particles and the dlight on SKY *or* NOIMPACT faces.
            bool noImpact = (tr.DpHitQ3SurfaceFlags & Q3SurfaceFlagNoImpact) != 0;
            hitSurface = tr.Fraction < 1f && !sky && !noImpact;
        }

        if ((end - start).LengthSquared() < 1f)
        {
            b.Segment.Hide();
            SetLightVisible(b, false);
            return;
        }

        // --- color/blend (laser.qc:324-331): alpha key set => normal blend at .alpha, else additive 0.5 ---
        var color = new Color(e.BeamColor.X, e.BeamColor.Y, e.BeamColor.Z);
        Color rgba;
        BaseMaterial3D.BlendModeEnum blend;
        if (e.AlphaKey > 0f)
        {
            blend = BaseMaterial3D.BlendModeEnum.Mix;
            rgba = new Color(color, Mathf.Clamp(e.AlphaKey, 0f, 1f));
        }
        else
        {
            blend = BaseMaterial3D.BlendModeEnum.Add;
            rgba = new Color(color, 0.5f);
        }

        // The shared cross-ribbon segment takes Quake-space endpoints + width directly and builds its own
        // basis-aligned mesh; change-gated inside Segment so static lasers only scroll Uv1Offset.
        b.Segment.Update(start, end, width, rgba, blend);
        // Sliding texcoord (Draw_Laser: time*3); the segment tiles + scrolls U so the beam visibly flows.
        b.Segment.SetTexture(_beamTex, scrollTiled: true, scrollU: now * TexScrollRate);

        // --- end effects on a real surface hit (laser.qc:333-339) ---
        if (hitSurface)
        {
            // dlight: radius 50*modelscale (the QC wire decode base), color beam_color*5 (clamped to a hue+energy).
            if (omniRange > 0f)
            {
                SetLightVisible(b, true);
                Vector3 lightPos = Coords.ToGodot(end + hitNormal * 1f);
                float maxc = MathF.Max(1f, MathF.Max(color.R, MathF.Max(color.G, color.B)) * 5f);
                Color lightColor = new Color(color.R * 5f / maxc, color.G * 5f / maxc, color.B * 5f / maxc);
                float lightEnergy = MathF.Min(4f, maxc);

                if (!b.HasLightProps || lightPos != b.LastLightPos)
                {
                    b.Light.Position = b.Root.ToLocal(lightPos);
                    b.LastLightPos = lightPos;
                }
                if (!b.HasLightProps || omniRange != b.LastLightRange)
                {
                    b.Light.OmniRange = omniRange;
                    b.LastLightRange = omniRange;
                }
                if (!b.HasLightProps || lightColor != b.LastLightColor)
                {
                    b.Light.LightColor = lightColor;
                    b.LastLightColor = lightColor;
                }
                if (!b.HasLightProps || lightEnergy != b.LastLightEnergy)
                {
                    b.Light.LightEnergy = lightEnergy;
                    b.LastLightEnergy = lightEnergy;
                }
                b.HasLightProps = true;
            }
            else
            {
                SetLightVisible(b, false);
            }

            // particles: Draw_Laser spawns the cnt-effect burst EVERY frame at count = drawframetime*1000
            // (laser.qc:336), so the per-second emission rate is frame-independent. Emit per-frame here too,
            // scaling the count by the real frame delta (drawframetime) exactly as DP does; the int floor of
            // small per-frame counts is fine (EffectSystem sums them across frames, matching DP's accumulation).
            if (!string.IsNullOrEmpty(e.LaserEndEffect) && Effects is not null && dtAnim > 0f)
            {
                int count = (int)(dtAnim * 1000f);
                if (count > 0)
                    Effects.Spawn(e.LaserEndEffect, end, hitNormal, count);
            }
        }
        else
        {
            SetLightVisible(b, false);
        }
    }
}

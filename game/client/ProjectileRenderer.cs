using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using NVec3 = System.Numerics.Vector3;
using PType = VortexArena.Game.Client.ProjectileCatalog.ProjectileType;
using BodyFamily = VortexArena.Game.Client.ProjectileCatalog.BodyFamily;

namespace VortexArena.Game.Client;

/// <summary>
/// Renders networked projectile entities — the Godot successor to CSQC's <c>CSQCProjectile</c> /
/// <c>Projectile_Draw</c> path (qcsrc/client/weapons/projectile.qc). The server spawns rockets, grenades,
/// plasma, blaster/electro/crylink bolts etc. as plain <see cref="Entity"/> objects with a model, origin
/// and velocity; this turns each into a per-entity visual (a <see cref="MeshInstance3D"/> body or a glowing
/// <see cref="Sprite3D"/> for bolts) that follows the entity, oriented to its velocity.
///
/// The per-projectile <b>trail, model scale, spin and looping fly sound</b> come from
/// <see cref="ProjectileCatalog"/> — the faithful port of the <c>ENT_CLIENT_PROJECTILE</c> HANDLE table, so a
/// rocket smokes and rolls (EFFECT_TR_ROCKET + z-spin 720 + <c>rocket_fly</c> loop), electro draws a blue
/// plasma trail, crylink purple shards, the fireball is particle-only fire, the hagar rocket is scaled to
/// 0.75, etc., rather than one generic exhaust for everything.
///
/// It owns nothing about gameplay: <see cref="OnSpawn"/>/<see cref="OnUpdate"/>/<see cref="OnRemove"/> are
/// driven by <see cref="ClientWorld"/> from the entity stream, and <see cref="Process"/> interpolates each
/// live visual toward its entity's current origin every frame. Origins/velocities are Quake-space and
/// converted at the boundary with <see cref="Coords"/>.
/// </summary>
public partial class ProjectileRenderer : Node3D
{
    /// <summary>The Godot visual bound to one projectile entity.</summary>
    public sealed class Visual
    {
        public required Entity Entity;
        public required Node3D Root;          // follows the entity each frame
        public Node3D? Body;                  // the mesh/sprite that spins/tumbles (child of Root)
        public List<GpuParticles3D> Trails = new(); // continuous exhaust/glow layers (empty for trailless kinds)
        public OmniLight3D? Light;            // dynamic point light (rockets/plasma/fireball)
        public VortexArena.Game.Audio.DpLoopEmitter? DpLoop; // pooled DarkPlaces looping fly sound (null when none)
        public bool Poolable;                 // true when safe to recycle on OnRemove (no legacy GpuParticles3D trails)
        public PType Type;
        public Vector3 SpinDegPerSec;         // local tumble/roll rate (QC avelocity / Projectile_Draw rot)
        public Vector3 LastPos;               // for velocity-from-motion when Entity.Velocity is unset
        public ProjectilePredictor Predictor; // CSQC Projectile_Draw: snap-to-server + local velocity extrapolation
        public string? SegmentTrail;          // faithful per-segment trail effect (DP CL_ParticleTrail); null = legacy emitters
        public float FadeAlpha = 1f;
        public NVec3 TrailPos;                // Quake-space tail of the last emitted trail segment
        public NVec3 MuzzleOffset;            // still drawn this far from its true place (ThirdPersonMuzzle)
        public float MuzzleBlend, Age;
        internal IEntityPresence? Presence;   // cached presence adapter reused across pooled projectile spawns
        internal string? CachedClassName;
        internal string? CachedModel;
        internal string? CachedNetName;
        internal int CachedEffects;
        internal int CachedTeam;
        internal bool CachedBouncing;
    }

    private readonly Dictionary<int, Visual> _visuals = new();
    private readonly Dictionary<PType, Stack<Visual>> _pool = new();
    private readonly List<(GpuParticles3D Trail, float Remaining)> _tails = new();
    private static readonly List<GpuParticles3D> s_emptyTrails = new(0);
    private float _trailScale = 1f;
    private const int MaxPooledPerType = 48;

    /// <summary>Reused per-frame iteration buffer so <see cref="Process"/> never allocates a snapshot list.</summary>
    private readonly List<Visual> _iterBuffer = new();

    /// <summary>Soft round glow sprite texture — identical for every energy bolt, so built once and shared.</summary>
    private static ImageTexture? _glowTexture;

    /// <summary>Dependency: the effect system, used when a projectile is removed/explodes (optional).</summary>
    public EffectSystem? Effects { get; set; }

    /// <summary>When true, projectiles cast a small dynamic light. Off saves a lot of light updates.</summary>
    [Export] public bool DynamicLights { get; set; } = true;

    /// <summary>When true, attach a looping fly sound to projectiles that have one (rocket/electro/fireball/…).</summary>
    [Export] public bool LoopSounds { get; set; } = true;

    /// <summary>
    /// When true (default), each projectile is moved by the CSQC client-side predictor — it snaps to the latest
    /// authoritative origin and extrapolates locally by velocity between snapshots, so a fired bolt leaves the
    /// muzzle at full speed with no interpolation delay or ease-in. When false, fall back to the old behaviour
    /// (exponentially ease the node toward the networked origin), kept for A/B feel-testing. Live-driven from
    /// <c>cl_projectile_prediction</c> by <see cref="ClientWorld"/>.
    /// </summary>
    public bool Predict { get; set; } = true;
    public WarpzoneManager? MapWarpzones { get; set; }

    /// <summary>The barrel a new projectile leaves, when its shooter is the player on screen seen from outside.</summary>
    public Func<Entity, NVec3?>? ShotMuzzle { get; set; }

    private void StartAtMuzzle(Visual v, Entity entity)
    {
        v.Age = 0f;
        v.MuzzleOffset = ShotMuzzle?.Invoke(entity) is { } muzzle
            ? ThirdPersonMuzzle.ProjectileOffset(muzzle, entity.Origin) : NVec3.Zero;
        if (v.MuzzleOffset == NVec3.Zero) return;
        v.MuzzleBlend = ThirdPersonMuzzle.BlendTime(v.MuzzleOffset, entity.Velocity.Length());
        v.TrailPos = entity.Origin + v.MuzzleOffset;
        v.LastPos = Coords.ToGodot(v.TrailPos);
        v.Root.Position = v.LastPos;
        // Without prediction the picture eases from LastPos to the true place on its own.
        if (!Predict) v.MuzzleOffset = NVec3.Zero;
    }

    /// <summary>
    /// Resolves a QC sound sample path (e.g. "weapons/rocket_fly") to a Godot audio resource path. Host-set
    /// (VFS-backed); defaults to the <c>res://sound/&lt;sample&gt;.ogg</c> convention. A null/blank result
    /// silences the loop (graceful miss while the audio import is pending).
    /// </summary>
    public Func<string, string?>? SoundResolver { get; set; }

    /// <summary>Loads a sample straight to an <see cref="AudioStream"/> from the mounted VFS (host-set to
    /// <c>AssetLoader.LoadSound</c>). Tried before the <see cref="SoundResolver"/> <c>res://</c> fallback.</summary>
    public Func<string, AudioStream?>? AudioLoader { get; set; }
    /// <summary>The asset loader's own LoadSound delegate (not a wrapper around it): what the DarkPlaces mixer path finds the sample bank through.</summary>
    public Func<string, AudioStream?>? DpAudioLoader { get; set; }

    /// <summary>
    /// Builds a fully-textured render node for a model VFS path (host-set to <c>AssetLoader.LoadModel</c>), used
    /// to draw a projectile with its REAL model — the QC <c>setmodel(MDL_PROJECTILE_*)</c> — instead of the
    /// procedural <see cref="ProjectileCatalog.BodyFamily"/> mesh. So a rocket draws models/rocket.md3 (the
    /// <c>RL</c> body plus the additive <c>RocketThrust</c> flame cone) and a grenade draws grenademodel.md3.
    /// Null (or a null return / missing content) falls back to the procedural body — keeps headless tests and
    /// asset-less runs working.
    /// </summary>
    public Func<string, Node3D?>? ModelFactory { get; set; }

    // =================================================================================================
    //  Lifecycle hooks (driven by ClientWorld)
    // =================================================================================================

    /// <summary>Begin rendering a projectile entity. Idempotent: re-spawning the same index updates in place.</summary>
    public Visual? OnSpawn(Entity entity)
    {
        if (entity is null)
            return null;
        if (_visuals.TryGetValue(entity.Index, out Visual? existing))
        {
            existing.Entity = entity;
            return existing;
        }

        PType type = ProjectileCatalog.Classify(entity);
        ProjectileCatalog.Desc desc = ProjectileCatalog.DescOf(type);
        Vector3 startPos = Coords.ToGodot(entity.Origin);

        // Fast-path: recycle a pooled Visual of the same projectile type (0 Node3D/Model/OmniLight3D/QueueFree
        // churn during combat bursts!).
        if (type != PType.RocketMinstaLaser && _pool.TryGetValue(type, out Stack<Visual>? stack) && stack.Count > 0)
        {
            Visual? recycled = null;
            while (stack.Count > 0)
            {
                Visual cand = stack.Pop();
                if (GodotObject.IsInstanceValid(cand.Root))
                {
                    recycled = cand;
                    break;
                }
            }
            if (recycled is not null)
            {
                recycled.Entity = entity;
                recycled.Type = type;
                recycled.CachedClassName = entity.ClassName;
                recycled.CachedModel = entity.Model;
                recycled.CachedNetName = entity.NetName;
                recycled.CachedEffects = entity.Effects;
                recycled.CachedTeam = (int)entity.Team;
                recycled.CachedBouncing = entity.CsqcProjectileBouncing;
                recycled.SpinDegPerSec = desc.SpinDegPerSec;
                recycled.LastPos = startPos;
                recycled.TrailPos = entity.Origin;
                recycled.Predictor.Spawn(entity.Origin, entity.Velocity);
                recycled.Root.Position = startPos;
                StartAtMuzzle(recycled, entity);
                if (recycled.Body is not null && GodotObject.IsInstanceValid(recycled.Body))
                {
                    recycled.Body.Rotation = Vector3.Zero;
                    recycled.Body.Scale = desc.ModelScale is > 0f and not 1f ? Vector3.One * desc.ModelScale : Vector3.One;
                }
                ApplyCrylinkAlpha(recycled, 1f);
                recycled.Root.Visible = true;
                OrientToVelocity(recycled.Root, entity, null, type);
                // The pool is per type. Preserve the trail light's effectinfo hue from BuildLight.
                if (recycled.Light is not null && GodotObject.IsInstanceValid(recycled.Light))
                    LightBudget.SetOwnerVisible(recycled.Light, true);
                if (recycled.DpLoop is not null && GodotObject.IsInstanceValid(recycled.DpLoop))
                    recycled.DpLoop.StartLoop();
                _visuals[entity.Index] = recycled;
                recycled.Presence ??= new ProjectilePresence(recycled.Root);
                if (entity.Presence is null or ProjectilePresence)
                    entity.Presence = recycled.Presence;
                return recycled;
            }
        }

        var root = new Node3D { Name = $"proj#{entity.Index}_{type}" };

        // The real model (rocket.md3 / grenademodel.md3) when the host wired a factory and the content is
        // present, else the procedural fallback body. The model is authored Quake-forward (+X), so after the
        // loader's Coords.ToGodot it faces Godot -Z — the same axis OrientToVelocity aims the root down, and the
        // same axis ApplySpin rolls about. No extra orientation fix-up needed (the capsule's 90° tilt is not).
        Node3D body = BuildModelBody(desc) ?? BuildBody(desc);
        if (desc.ModelScale is > 0f and not 1f)
            body.Scale = Vector3.One * desc.ModelScale;
        root.AddChild(body);

        // QC Projectile_Draw tints the PROJECTILE_ROCKETMINSTA_LASER body to the firer's team palette
        // (projectile.qc:504-506: colormod = colormapPaletteColor(colormap & 0x0F) when colormap > 0). The bolt
        // networks the owner's team in Colormap → ClientEntityView puts it on Entity.Team; apply the team color to
        // the body (the real elaser model's meshes via the skin colormod, or the procedural glow sprite's modulate).
        if (type == PType.RocketMinstaLaser)
            ApplyTeamColormod(body, (int)entity.Team);

        // Trail. Preferred: the FAITHFUL per-segment path (DP CL_ParticleTrail) — each frame the follow loop
        // feeds the flight segment to the faithful sim, whose trailspacing stepping + shared accumulator
        // reproduce DP's exact trail density (the electro plasma line is one particle every 2qu — a rate-based
        // GPU emitter can't make that). Falls back to the legacy continuous GpuParticles emitters in
        // all-modern mode (cl_particles_modern 2) or when the effect isn't in the catalog.
        List<GpuParticles3D> trails;
        string? segmentTrail = null;
        if (!string.IsNullOrEmpty(desc.TrailEffect) && Effects?.UseFaithfulTrails == true)
        {
            segmentTrail = desc.TrailEffect;
            trails = s_emptyTrails;
        }
        else
        {
            trails = BuildTrails(desc, Coords.ToGodot(entity.Velocity));
            foreach (GpuParticles3D tr in trails)
            {
                tr.SpeedScale = _trailScale;
                root.AddChild(tr);
            }
        }

        OmniLight3D? light = (DynamicLights && desc.HasLight) ? BuildLight(desc) : null;
        // (N6) Projectile glows are the most numerous transient light in a firefight, so they go under the
        // budget like the effect flashes. Registration is a no-op outside a match (no LightBudget node).
        LightBudget.Register(light, LightBudget.Role.Dynamic);
        if (light is not null) root.AddChild(light);

        Vector3 startPos2 = startPos;
        root.Position = startPos2;

        AddChild(root);

        // Seed the client-side predictor from the spawn snapshot (Quake-space origin+velocity) so the very
        // first rendered frame is already at full speed (CSQC Projectile_ReceiveEntity sets origin+velocity).
        var predictor = new ProjectilePredictor();
        predictor.Spawn(entity.Origin, entity.Velocity);
        // Orient after entering the tree (LookAt works on the global transform).
        OrientToVelocity(root, entity, null, type);

        // Looping fly sound (QC loopsound): rocket/electro/fireball/seeker/vehicle rockets.
        VortexArena.Game.Audio.DpLoopEmitter? dpLoop = null;
        bool nonDpAudioAttached = false;
        if (LoopSounds && !string.IsNullOrEmpty(desc.LoopSound))
            dpLoop = AttachLoopSound(root, desc.LoopSound!, out nonDpAudioAttached);

        var visual = new Visual
        {
            Entity = entity,
            Root = root,
            Body = body,
            Trails = trails,
            Light = light,
            DpLoop = dpLoop,
            Poolable = trails.Count == 0 && !nonDpAudioAttached && type != PType.RocketMinstaLaser,
            Type = type,
            SpinDegPerSec = desc.SpinDegPerSec,
            LastPos = startPos2,
            Predictor = predictor,
            SegmentTrail = segmentTrail,
            TrailPos = entity.Origin,
            CachedClassName = entity.ClassName,
            CachedModel = entity.Model,
            CachedNetName = entity.NetName,
            CachedEffects = entity.Effects,
            CachedTeam = (int)entity.Team,
            CachedBouncing = entity.CsqcProjectileBouncing,
        };
        _visuals[entity.Index] = visual;
        StartAtMuzzle(visual, entity);

        // Bind as the entity's presence link so the sim can find its node (mirrors EntityNode.Bind).
        var presence = new ProjectilePresence(visual.Root);
        visual.Presence = presence;
        if (entity.Presence is null or ProjectilePresence)
            entity.Presence = presence;
        return visual;
    }

    /// <summary>Pull one projectile's current origin/velocity onto its visual (called per network update).</summary>
    public void OnUpdate(Entity entity)
    {
        if (entity is null || !_visuals.TryGetValue(entity.Index, out Visual? v))
            return;
        v.Entity = entity; // _Process does the actual transform follow (smooth interpolation)

        // Skip reclassification completely when none of the classifier's inputs (or RocketMinsta team tint) changed.
        bool modelChanged = !string.Equals(v.CachedModel, entity.Model, StringComparison.Ordinal);
        if (string.Equals(v.CachedClassName, entity.ClassName, StringComparison.Ordinal)
            && !modelChanged
            && string.Equals(v.CachedNetName, entity.NetName, StringComparison.Ordinal)
            && v.CachedBouncing == entity.CsqcProjectileBouncing
            && (v.Type is not (PType.PortoRed or PType.PortoBlue) || v.CachedEffects == entity.Effects)
            && (v.Type != PType.RocketMinstaLaser || v.CachedTeam == (int)entity.Team))
        {
            return;
        }
        v.CachedClassName = entity.ClassName;
        v.CachedModel = entity.Model;
        v.CachedNetName = entity.NetName;
        v.CachedEffects = entity.Effects;
        v.CachedTeam = (int)entity.Team;
        v.CachedBouncing = entity.CsqcProjectileBouncing;
        PType reclass = ProjectileCatalog.Classify(entity);
        if (reclass != v.Type)
        {
            // CSQCProjectile(..., true) porto red<->blue mid-flight portal flip keeps the same flight
            // predictor and only recolors the glow/light. Any other type change (e.g. a recycled slot
            // reused by a different weapon projectile mid-flight) tears down the old Body/scale/spin/
            // trail/sound/light/predictor and spawns a fresh visual for the new type.
            bool isPortoFlip = (v.Type == PType.PortoRed && reclass == PType.PortoBlue)
                            || (v.Type == PType.PortoBlue && reclass == PType.PortoRed);
            if (isPortoFlip)
            {
                v.Type = reclass;
                ApplyTypeGlow(v, ProjectileCatalog.DescOf(reclass));
            }
            else
            {
                OnRemove(entity.Index, entity.Origin, impactEffect: null);
                OnSpawn(entity);
            }
        }
        else if (modelChanged || v.Type == PType.RocketMinstaLaser)
        {
            // Model string or team tint changed on a reused projectile slot of the same catalog type:
            // rebuild cleanly so body mesh, tint, trails, sound, and predictor reset for the new tenant.
            OnRemove(entity.Index, entity.Origin, impactEffect: null);
            OnSpawn(entity);
        }
    }

    /// <summary>Recolour a live visual's body glow + dynamic light to a new type descriptor (porto red->blue swap).</summary>
    private static void ApplyTypeGlow(Visual v, ProjectileCatalog.Desc desc)
    {
        if (v.Body is Sprite3D sprite && GodotObject.IsInstanceValid(sprite))
            sprite.Modulate = desc.GlowColor;
        if (v.Light is { } light && GodotObject.IsInstanceValid(light))
            light.LightColor = desc.GlowColor;
    }

    private static readonly StringName ProjectileOpacity = new("effect_opacity");

    private static void ApplyCrylinkAlpha(Visual visual, float alpha)
    {
        if (visual.FadeAlpha == alpha)
            return;

        visual.FadeAlpha = alpha;
        if (visual.Body is Sprite3D sprite)
        {
            Color color = sprite.Modulate;
            color.A = alpha;
            sprite.Modulate = color;
        }

        else if (visual.Body is MeshInstance3D mesh)
            mesh.SetInstanceShaderParameter(ProjectileOpacity, alpha);

        float particleFade = Mathf.Sqrt(alpha);
        foreach (GpuParticles3D trail in visual.Trails)
        {
            trail.AmountRatio = particleFade;
            trail.Transparency = 1f - particleFade;
        }
    }

    /// <summary>Stop rendering a projectile (it hit something / expired). Optionally play an impact effect.</summary>
    public void OnRemove(Entity entity, string? impactEffect = null)
    {
        if (entity is null) return;
        OnRemove(entity.Index, entity.Origin, impactEffect);
    }

    /// <summary>Stop rendering by index; spawns <paramref name="impactEffect"/> at <paramref name="origin"/> if given.</summary>
    public void OnRemove(int index, NVec3 origin, string? impactEffect = null)
    {
        if (!_visuals.Remove(index, out Visual? v))
            return;

        // Impact effect: ONLY the explicit one a caller passes (the offline demo driver, which has no server
        // feeding it effects). On the live net path the SERVER is authoritative for impacts — every ported
        // projectile weapon emits its wr_impacteffect equivalent (ROCKET_EXPLODE, ELECTRO_IMPACT, …) through
        // EffectEmitter, networked to every client including the listen-server local one. A type-default spawn
        // here too played every impact TWICE (and "exploded" projectiles culled by round cleanup, which never
        // explode upstream).
        if (!string.IsNullOrEmpty(impactEffect))
            Effects?.Spawn(impactEffect!, origin);

        // Let each active trail layer finish emitting its tail before the node disappears (detach + linger).
        foreach (GpuParticles3D trail in v.Trails)
        {
            if (!GodotObject.IsInstanceValid(trail))
                continue;
            trail.Emitting = false;
            trail.Reparent(this, keepGlobalTransform: true);
            _tails.Add((trail, (float)trail.Lifetime + 0.2f));
        }

        if (v.Poolable && GodotObject.IsInstanceValid(v.Root))
        {
            if (!_pool.TryGetValue(v.Type, out Stack<Visual>? stack))
                _pool[v.Type] = stack = new Stack<Visual>(MaxPooledPerType);
            if (stack.Count < MaxPooledPerType)
            {
                v.DpLoop?.StopLoop();
                if (v.Light is not null && GodotObject.IsInstanceValid(v.Light))
                    LightBudget.SetOwnerVisible(v.Light, false);
                v.Root.Visible = false;
                stack.Push(v);
                return;
            }
        }

        if (GodotObject.IsInstanceValid(v.Root))
            v.Root.QueueFree();
    }

    /// <summary>True if a projectile entity is currently rendered.</summary>
    public bool IsTracking(int index) => _visuals.ContainsKey(index);

    /// <summary>Number of live projectile visuals (diagnostics).</summary>
    public int LiveCount => _visuals.Count;

    // =================================================================================================
    //  Per-frame follow / interpolation
    // =================================================================================================

    public override void _ExitTree() => _pool.Clear();

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta) => Process((float)delta);

    /// <summary>Advance every visual toward its entity's current Quake origin (call once per frame).</summary>
    public void Process(float delta)
    {
        using var _projScope = VortexArena.Game.Client.FrameProfiler.Scope("proj"); // [profiling] projectile interp/spin
        // Flight, trail segments and body roll share the same game-time step.
        delta = ClientRenderTime.ScaleDelta(delta);

        // GPU exhaust keeps simulating after impact. Scale both the emitter and its
        // cleanup delay, even when the last projectile has left the scene.
        bool scaleChanged = _trailScale != ClientRenderTime.Scale;
        _trailScale = ClientRenderTime.Scale;
        for (int i = _tails.Count - 1; i >= 0; i--)
        {
            var (trail, remaining) = _tails[i];
            if (!GodotObject.IsInstanceValid(trail) || remaining <= delta)
            {
                if (GodotObject.IsInstanceValid(trail)) trail.QueueFree();
                _tails.RemoveAt(i);
                continue;
            }
            if (scaleChanged) trail.SpeedScale = _trailScale;
            _tails[i] = (trail, remaining - delta);
        }
        if (_visuals.Count == 0)
            return;

        // Iterate over a snapshot since a removal could mutate the dictionary mid-loop in edge cases.
        // Reuse a persistent buffer rather than allocating a fresh List every frame.
        _iterBuffer.Clear();
        foreach (Visual v in _visuals.Values)
            _iterBuffer.Add(v);
        float? orbGravity = null;
        float orbBounce = 0.3f, orbStop = 0.05f;
        foreach (Visual v in _iterBuffer)
        {
            if (v.Entity.IsFreed)
            {
                OnRemove(v.Entity, null);
                continue;
            }
            if (!GodotObject.IsInstanceValid(v.Root))
                continue;

            if (scaleChanged)
                foreach (GpuParticles3D trail in v.Trails)
                    trail.SpeedScale = _trailScale;

            // Even a zero-length prediction step can snap to a received snapshot.
            if (delta == 0f)
                continue;

            var zones = MapWarpzones ?? WarpzoneTrace.AmbientManager;
            Vector3 curPosG;
            NVec3 curPosQ;
            if (Predict)
            {
                // Client-side prediction (CSQC Projectile_Draw): snap to the latest authoritative origin and
                // extrapolate locally by velocity between snapshots. v.Entity.Origin is the RAW server origin
                // (ClientEntityView feeds projectiles the un-interpolated pose for exactly this), v.Entity.Velocity
                // the networked velocity — both Quake-space. The result leaves the muzzle at full speed with no
                // interpolation delay or ease-in. Per the catalog, a detonate-on-impact flier stops at a wall and
                // a gravity-free BOUNCEMISSILE reflects off it (world-only sweep) so the bolt doesn't overrun.
                ProjectileCatalog.CollisionMode mode = ProjectileCatalog.CollisionFor(v.Type);
                if (mode == ProjectileCatalog.CollisionMode.ElectroOrb)
                {
                    if (orbGravity is null)
                    {
                        var cvars = VortexArena.Common.Services.Api.Services?.Cvars;
                        orbGravity = cvars?.Has("sv_gravity") == true ? cvars.GetFloat("sv_gravity") : 800f;
                        if (Weapons.ByName("electro") is Electro electro)
                        {
                            // A configured zero selects the engine default in MoveTypePhysics.
                            orbBounce = electro.Secondary.BounceFactor == 0f ? 0.5f : electro.Secondary.BounceFactor;
                            orbStop = electro.Secondary.BounceStop == 0f ? 60f / 800f : electro.Secondary.BounceStop;
                        }
                    }
                    curPosQ = v.Predictor.Step(v.Entity.Origin, v.Entity.Velocity, delta, TraceOrbDelegate,
                        bounce: true, bounceFactor: orbBounce, zones: zones,
                        gravity: orbGravity.Value, bounceStop: orbStop, extent: new NVec3(4f));
                }
                else
                {
                    bool portalBolt = v.Type is PType.PortoRed or PType.PortoBlue;
                    curPosQ = mode == ProjectileCatalog.CollisionMode.None
                        ? v.Predictor.Step(v.Entity.Origin, v.Entity.Velocity, delta, zones: zones)
                        : v.Predictor.Step(v.Entity.Origin, v.Entity.Velocity, delta, TraceWorldDelegate,
                            bounce: !portalBolt && mode == ProjectileCatalog.CollisionMode.Bounce, bounceFactor: 1f,
                            zones: zones, includeGun: !portalBolt);
                }
                curPosG = Coords.ToGodot(curPosQ);
                v.Root.Position = curPosG;
            }
            else
            {
                // Fallback (cl_projectile_prediction 0): the old exponential ease toward the networked origin,
                // kept for A/B feel-testing. Smooths jitter but trails the true position and eases in at spawn.
                Vector3 prevPos = v.LastPos;
                Vector3 target = Coords.ToGodot(v.Entity.Origin);
                float dist2 = prevPos.DistanceSquaredTo(target);
                if (dist2 > 256f * 256f || WarpzoneView.TryUnfold(zones, Coords.ToQuake(prevPos), v.Entity.Origin, out _))
                    curPosG = target;
                else
                    curPosG = prevPos.Lerp(target, Mathf.Clamp(delta * 30f, 0f, 1f));
                v.Root.Position = curPosG;
                curPosQ = Coords.ToQuake(curPosG);
            }

            if (v.MuzzleOffset != NVec3.Zero)
            {
                v.Age += delta;
                NVec3 left = ThirdPersonMuzzle.OffsetAt(v.MuzzleOffset, v.Age, v.MuzzleBlend);
                // Through a warpzone the offset would point somewhere else.
                if (left == NVec3.Zero || Predict && v.Predictor.EntryPoint is not null)
                {
                    v.MuzzleOffset = NVec3.Zero;
                }
                else
                {
                    curPosQ += left;
                    curPosG = Coords.ToGodot(curPosQ);
                    v.Root.Position = curPosG;
                }
            }

            v.DpLoop?.UpdateOriginQuake(curPosQ);

            var velocity = Predict ? v.Predictor.Velocity : v.Entity.Velocity;
            OrientToVelocity(v.Root, v.Entity, curPosG - v.LastPos, v.Type, velocity);
            v.LastPos = curPosG;

            if (v.Type is PType.Crylink or PType.CrylinkBouncing)
                ApplyCrylinkAlpha(v, Mathf.Clamp(v.Entity.Alpha, 0f, 1f));

            Effects?.WeaponsFx?.Projectile(v.Type, curPosG, velocity, v.FadeAlpha);

            // Faithful trail segment (DP CL_ParticleTrail): feed this frame's flight segment to the sim —
            // its trailspacing stepping + shared accumulator make the per-frame calls compose into the
            // exact DP trail density regardless of frame rate or projectile speed.
            if (v.SegmentTrail is not null)
            {
                NVec3 cur = curPosQ;
                if (Predict && v.Predictor.EntryPoint is { } entry && v.Predictor.ExitPoint is { } exit)
                {
                    Effects?.SpawnTrailSegment(v.SegmentTrail, v.TrailPos, entry, v.Entity.Velocity, v.FadeAlpha);
                    v.TrailPos = exit;
                }
                else if (WarpzoneView.TryUnfold(zones, v.TrailPos, cur, out var t))
                {
                    var before = t.Inverse().TransformOrigin(cur);
                    float d0 = NVec3.Dot(v.TrailPos - t.InOrigin, t.InForward);
                    float d1 = NVec3.Dot(before - t.InOrigin, t.InForward);
                    var hit = NVec3.Lerp(v.TrailPos, before, d0 / (d0 - d1));
                    Effects?.SpawnTrailSegment(v.SegmentTrail, v.TrailPos, hit, t.Inverse().Rotate(velocity), v.FadeAlpha);
                    v.TrailPos = t.TransformOrigin(hit);
                }
                else if (ProjectilePredictor.TrailDiscontinuity(cur - v.TrailPos, v.Entity.Velocity, delta)
                    || WarpzoneView.TryUnfold(zones, cur, v.TrailPos, out _))
                    v.TrailPos = cur;
                NVec3 seg = cur - v.TrailPos;
                if (NVec3.Dot(seg, seg) > 0.01f)
                {
                    Effects?.SpawnTrailSegment(v.SegmentTrail, v.TrailPos, cur, velocity, v.FadeAlpha);
                    v.TrailPos = cur;
                }
            }

            // Spin/tumble the body locally on top of the velocity-aligned root (QC Projectile_Draw rot /
            // avelocity): rocket rolls (z), bouncing grenade tumbles sideways (y), hookbomb pitches (x), …
            if (v.Body is not null && v.SpinDegPerSec != Vector3.Zero && GodotObject.IsInstanceValid(v.Body))
                ApplySpin(v.Body, v.SpinDegPerSec, delta);
        }
    }

    /// <summary>Cached world sweep delegate fed to <see cref="VortexArena.Net.ProjectilePredictor.Step"/> so
    /// predicted projectiles collide with the map. World-only (CSQC <c>move_nomonsters = MOVE_WORLDONLY</c>):
    /// a point sweep against map geometry, ignoring entities. On a listen server this is the real BSP; on a
    /// pure client (flat-floor stub / headless) <c>Api.Services</c> is null and it reports no hit (fly straight).</summary>
    private static readonly ProjectileWorldTrace TraceWorldDelegate = static (start, end) => TraceWorld(start, end, NVec3.Zero);
    private static readonly ProjectileWorldTrace TraceOrbDelegate = static (start, end) => TraceWorld(start, end, new NVec3(4f));

    private static VortexArena.Net.ProjectileTraceHit TraceWorld(NVec3 start, NVec3 end, NVec3 halfSize)
    {
        if (VortexArena.Common.Services.Api.Services is null)
            return new VortexArena.Net.ProjectileTraceHit(false, end, default);
        VortexArena.Common.Services.TraceResult tr = VortexArena.Common.Services.Api.Trace.Trace(
            start, -halfSize, halfSize, end, MoveFilter.WorldOnly, null);
        return tr.Fraction < 1f
            ? new VortexArena.Net.ProjectileTraceHit(true, tr.EndPos, tr.PlaneNormal)
            : new VortexArena.Net.ProjectileTraceHit(false, end, default);
    }

    private static void ApplySpin(Node3D body, Vector3 spinDegPerSec, float delta)
    {
        if (spinDegPerSec.X != 0f) body.RotateObjectLocal(Vector3.Right, Mathf.DegToRad(spinDegPerSec.X * delta));
        if (spinDegPerSec.Y != 0f) body.RotateObjectLocal(Vector3.Up, Mathf.DegToRad(spinDegPerSec.Y * delta));
        if (spinDegPerSec.Z != 0f) body.RotateObjectLocal(Vector3.Back, Mathf.DegToRad(spinDegPerSec.Z * delta));
    }

    // =================================================================================================
    //  Node construction (driven by the catalog descriptor)
    // =================================================================================================

    /// <summary>
    /// Render the projectile's REAL model (<see cref="ProjectileCatalog.Desc.ModelPath"/>) via the host
    /// <see cref="ModelFactory"/>, or null to fall back to the procedural <see cref="BuildBody"/>. The models
    /// are authored Quake-forward (+X — the rocket/grenade meshes are ~2× longer on Quake X), so after the
    /// loader's per-vertex <c>Coords.ToGodot</c> their nose points Godot <b>+X</b>. <see cref="OrientToVelocity"/>
    /// therefore aims the root's +X down the velocity, and <see cref="ApplySpin"/> rolls about +X (the nose).
    /// </summary>
    /// <summary>Optional <see cref="SharedMeshCache"/> ownership scope (non-null for private loaders).</summary>
    internal object? MeshCacheScope { get; set; }

    private Node3D? BuildModelBody(ProjectileCatalog.Desc desc)
    {
        if (string.IsNullOrEmpty(desc.ModelPath) || ModelFactory is null)
            return null;
        // [crash fix 2026-07-26] one built tree per projectile model EVER; every projectile shares its
        // mesh (SharedMeshCache) — the per-spawn MD3 ArrayMesh was residual finalizer churn (#3). The
        // procedural bodies below already share via _bodyResCache; this brings the MD3 family in line.
        MeshInstance3D? model = SharedMeshCache.Instantiate(desc.ModelPath!, () => ModelFactory(desc.ModelPath!), MeshCacheScope);
        if (model is null)
            return null;
        model.Name = "Body";
        return model;
    }

    // Per-(family,color) cache of the procedural body's Mesh + StandardMaterial3D. Every projectile of a given
    // type draws an IDENTICAL solid body (radius/color derive from the catalog Desc, nothing per-instance), so
    // the heavy Resources are built once and SHARED across instances (Godot lets many MeshInstance3D reference
    // the same Mesh/material) — only the lightweight MeshInstance3D node is per-projectile. Mirrors the
    // _trailResCache / _glowTexture pattern; removes the CapsuleMesh/SphereMesh + StandardMaterial3D allocs per
    // spawn (and the first-of-a-color pipeline compile churn) in a firefight.
    private static readonly Dictionary<(BodyFamily, int), (Mesh Mesh, StandardMaterial3D Mat)> _bodyResCache = new();
    private static readonly object _bodyResGate = new();
    private static (ParticleProcessMaterial Proc, Mesh Mesh)? _sharedGenericTrailRes;

    /// <summary>Off-thread safe: pre-build the shared procedural projectile body meshes/materials, glow sprite
    /// texture, and Generic fallback trail resources so <see cref="BuildWarmupInstances"/> hits cache on main.</summary>
    internal static void PrimeSharedResources()
    {
        _glowTexture ??= MakeGlowTexture();
        var grenade = BodyMeshRes(BodyFamily.GrenadeMesh, ProjectileCatalog.DescOf(PType.Hookbomb).GlowColor);
        _ = grenade.Mesh.GetRid();
        _ = grenade.Mat.GetRid();
        var rocket = BodyMeshRes(BodyFamily.RocketMesh, ProjectileCatalog.DescOf(PType.Hagar).GlowColor);
        _ = rocket.Mesh.GetRid();
        _ = rocket.Mat.GetRid();
        if (_sharedGenericTrailRes is null)
        {
            ProjectileCatalog.Desc generic = ProjectileCatalog.DescOf(PType.Generic);
            if (generic.Trail is { } c)
            {
                var tr = CreateTrailResources(c, sprite: null);
                _ = tr.Proc.GetRid();
                _ = tr.Mesh.GetRid();
                if (tr.Mesh is PrimitiveMesh pm && pm.Material is { } mm)
                    _ = mm.GetRid();
                _sharedGenericTrailRes = tr;
            }
        }
    }

    private static (ParticleProcessMaterial Proc, Mesh Mesh) CreateTrailResources(
        ProjectileCatalog.TrailParams c, Texture2D? sprite)
    {
        var mat = new ParticleProcessMaterial
        {
            Direction = Vector3.Up,
            Spread = 25f,
            InitialVelocityMin = 2f,
            InitialVelocityMax = 10f,
            Gravity = new Vector3(0f, c.Gravity, 0f),
            ScaleMin = c.Scale * 0.5f,
            ScaleMax = c.Scale,
            Color = Colors.White,
            EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Point,
        };
        var ramp = new Gradient();
        ramp.SetColor(0, c.Color);
        ramp.SetColor(1, new Color(c.Color.R, c.Color.G, c.Color.B, 0f));
        mat.ColorRamp = new GradientTexture1D { Gradient = ramp };

        var quad = new QuadMesh { Size = new Vector2(1f, 1f) };
        quad.Material = Particles.ParticleSprite.Create(
            c.Additive ? BaseMaterial3D.BlendModeEnum.Add : BaseMaterial3D.BlendModeEnum.Mix, sprite);
        return (mat, quad);
    }

    /// <summary>Shared solid-body Mesh + material for a (family, color) — built once, reused across instances.</summary>
    private static (Mesh Mesh, StandardMaterial3D Mat) BodyMeshRes(BodyFamily family, Color color)
    {
        var key = (family, ColorKey5(color));
        lock (_bodyResGate)
        {
            if (_bodyResCache.TryGetValue(key, out (Mesh Mesh, StandardMaterial3D Mat) res))
                return res;
            // Rocket = elongated capsule along forward (Godot -Z); grenade = sphere.
            bool rocket = family == BodyFamily.RocketMesh;
            Mesh mesh = rocket
                ? new CapsuleMesh { Radius = 2.0f, Height = 12f }
                : new SphereMesh { Radius = 3f, Height = 6f };
            var mat = new StandardMaterial3D { AlbedoColor = color, Metallic = 0.4f, Roughness = 0.6f };
            res = (mesh, mat);
            _bodyResCache[key] = res;
            return res;
        }
    }

    /// <summary>Quantise a color to a 5-bit-per-channel cache key (matches <c>Decals.SolidTexture</c>) so a
    /// continuum of tints collapses to a bounded set of shared resources.</summary>
    private static int ColorKey5(Color c)
        => ((int)(c.R * 31) << 10) | ((int)(c.G * 31) << 5) | (int)(c.B * 31);

    private static Node3D BuildBody(ProjectileCatalog.Desc desc)
    {
        Color color = desc.GlowColor;

        switch (desc.Body)
        {
            case BodyFamily.RocketMesh:
            case BodyFamily.GrenadeMesh:
            {
                // A small solid body, built once per (family,color) and shared across instances.
                bool rocket = desc.Body == BodyFamily.RocketMesh;
                (Mesh mesh, StandardMaterial3D mat) = BodyMeshRes(desc.Body, color);
                var mi = new MeshInstance3D { Name = "Mesh", Mesh = mesh, MaterialOverride = mat };
                if (!rocket)
                    return mi; // sphere: symmetric, spin acts directly on it
                // Capsule's long axis is +Y; lay it along the body's NOSE axis (Godot +X) to match the real
                // rocket model, so OrientToVelocity (+X → velocity) points it the right way. Keep that tilt on a
                // CHILD so the returned body stays identity and ApplySpin's +X roll stays a clean barrel-roll
                // about the nose (symmetric capsule → invisible) rather than a transverse tumble.
                mi.RotationDegrees = new Vector3(0f, 0f, -90f);
                var holder = new Node3D { Name = "Body" };
                holder.AddChild(mi);
                return holder;
            }
            default: // GlowSprite / FireSprite — a bright additive billboard (no real model needed).
            {
                var sprite = new Sprite3D
                {
                    Name = "Glow",
                    Texture = _glowTexture ??= MakeGlowTexture(),
                    Modulate = color,
                    Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
                    Shaded = false,
                    DoubleSided = true,
                    PixelSize = desc.Body == BodyFamily.FireSprite ? 0.4f : 0.25f,
                    NoDepthTest = false,
                    AlphaCut = SpriteBase3D.AlphaCutMode.Disabled,
                    TextureFilter = BaseMaterial3D.TextureFilterEnum.Linear,
                };
                return sprite;
            }
        }
    }

    /// <summary>
    /// Tint a projectile body to a team palette colormod — the QC <c>ROCKETMINSTA_LASER</c> case in
    /// <c>Projectile_Draw</c> (projectile.qc:504-506: <c>colormod = colormapPaletteColor(colormap &amp; 0x0F)</c>
    /// when <c>colormap &gt; 0</c>). A real model body (the elaser meshes) routes through the skin-shader
    /// colormod (<see cref="ModelTint.SetColormod"/> over its <see cref="MeshInstance3D"/>s); the procedural glow
    /// sprite multiplies its <see cref="Sprite3D.Modulate"/> by the team color. A colorless map (team 0 — FFA /
    /// unknown) is left untinted, matching the QC <c>colormap &gt; 0</c> guard.
    /// </summary>
    private static void ApplyTeamColormod(Node3D body, int colormap)
    {
        if (body is null)
            return;
        Color team = ModelTint.TeamColor(colormap, out bool hasTeam);
        if (!hasTeam)
            return; // QC: only tints when colormap > 0
        // Procedural glow sprite: multiply its modulate (the bolt billboard) by the team color.
        if (body is Sprite3D sprite)
        {
            sprite.Modulate *= team;
            return;
        }
        // Real model body: drive the skin-shader colormod uniform across its meshes (plain-material meshes
        // ignore the unset uniform — harmless, exactly as for player models).
        var meshes = new List<MeshInstance3D>();
        CollectMeshes(body, meshes);
        if (meshes.Count > 0)
            ModelTint.SetColormod(meshes, team);
    }

    /// <summary>Depth-first collect every <see cref="MeshInstance3D"/> at or under <paramref name="node"/>.</summary>
    private static void CollectMeshes(Node node, List<MeshInstance3D> dst)
    {
        if (node is MeshInstance3D mi)
            dst.Add(mi);
        foreach (Node child in node.GetChildren())
            CollectMeshes(child, dst);
    }

    // Per-projectile-type cache of the trail's ParticleProcessMaterial + DrawPass mesh. Every projectile of a
    // given type produces an IDENTICAL trail — all params derive from the catalog Desc, nothing per-instance — so
    // the heavy Resources are built once and SHARED across instances (Godot lets many GpuParticles3D reference the
    // same ProcessMaterial/mesh). Only the lightweight GpuParticles3D node is per-projectile. Removes ~5 Resource
    // allocations per projectile spawn (proc mat + gradient + ramp texture + quad + mesh material) in a firefight.
    private readonly System.Collections.Generic.Dictionary<PType, (ParticleProcessMaterial Proc, Mesh Mesh)> _trailResCache = new();

    /// <summary>
    /// The trail layers for a projectile (T5): the REAL effectinfo trail (a rocket's grey smoke + backward
    /// orange fire core + sparks) when the catalog names one and the atlas is mounted, else the legacy single
    /// hand-tuned emitter. <paramref name="initialVelocityGodot"/> seeds velocity-inheriting blocks (the fire
    /// core that streams backward out of the nozzle).
    /// </summary>
    private List<GpuParticles3D> BuildTrails(ProjectileCatalog.Desc desc, Vector3 initialVelocityGodot)
    {
        // Prefer the faithful layered effectinfo trail. Pass no tint so the file's own per-layer colors win.
        if (Effects is not null && !string.IsNullOrEmpty(desc.TrailEffect))
        {
            List<GpuParticles3D>? layers = Effects.BuildProjectileTrailEmitters(desc.TrailEffect!, initialVelocityGodot);
            if (layers is { Count: > 0 })
                return layers;
        }
        // Fallback: the legacy single emitter (also covers trail names absent from effectinfo, e.g. the Generic
        // catch-all). Returns an empty list for trailless kinds (Blaster/HLAC).
        var list = new List<GpuParticles3D>();
        GpuParticles3D? legacy = BuildTrail(desc);
        if (legacy is not null) list.Add(legacy);
        return list;
    }

    private GpuParticles3D? BuildTrail(ProjectileCatalog.Desc desc)
    {
        if (desc.Trail is not { } c)
            return null;

        var p = new GpuParticles3D
        {
            Name = "Trail",
            Amount = Math.Max(1, c.Amount),
            Lifetime = c.Life,
            OneShot = false,
            Emitting = true,
            LocalCoords = false, // emit in world space so the trail stays behind the moving projectile
            Explosiveness = 0f,
            // World-space (LocalCoords=false) particles are LEFT BEHIND the fast-moving emitter, far outside the
            // node's auto AABB — so Godot frustum-culls the whole trail the instant the emitter's tiny AABB
            // leaves view, making the trail vanish/flicker. Pin a generous box so the smoke stays drawn.
            VisibilityAabb = new Aabb(new Vector3(-256f, -256f, -256f), new Vector3(512f, 512f, 512f)),
        };

        if (!_trailResCache.TryGetValue(desc.Type, out (ParticleProcessMaterial Proc, Mesh Mesh) res))
        {
            if (desc.Type == PType.Generic && string.IsNullOrEmpty(desc.TrailEffect) && _sharedGenericTrailRes is { } prebuilt)
            {
                res = prebuilt;
            }
            else
            {
                // Apply the real particlefont atlas sprite when the effectinfo catalog is mounted.
                // The sprite defines the particle SHAPE (smoke wisps for TR_ROCKET, sparkle dots for TR_NEXUIZPLASMA,
                // fire blobs for fireball trails, etc.) while c.Color continues to tint it — matching the
                // sprite shader: texture × tint × vertex color from the ramp.
                Texture2D? sprite = !string.IsNullOrEmpty(desc.TrailEffect)
                    ? Effects?.QueryTrailSprite(desc.TrailEffect)
                    : null;
                res = CreateTrailResources(c, sprite);
            }
            _trailResCache[desc.Type] = res;
        }

        p.ProcessMaterial = res.Proc;
        p.DrawPass1 = res.Mesh;
        return p;
    }

    /// <summary>
    /// Pre-build the shared per-type trail Resources for every projectile type at map-load, so the first rocket/
    /// plasma/grenade of a match doesn't construct its trail material + gradient on its render frame. Idempotent
    /// (the cache is keyed by type); the throwaway emitter node is freed immediately. (Note: this amortizes the
    /// CPU-side construction — the GPU shader pipeline still compiles on the trail's first actual draw.)
    /// </summary>
    public void WarmupTrails()
    {
        // Build the per-type warm instances to populate the shared Resource caches, then free them (the cache
        // persists). The GPU warm pass (A2) instead RENDERS the same instances before freeing them.
        foreach (Node3D n in BuildWarmupInstances())
            n.QueueFree();
    }

    /// <summary>
    /// Build one hidden body + trail-layer set per projectile type for the offscreen GPU warm pass (A2,
    /// <see cref="GpuWarmPass"/>). Each references the SAME cached Resources a real projectile uses
    /// (<c>_bodyResCache</c> / the effectinfo trail materials), so rendering them once offscreen compiles the
    /// trail + body draw pipelines — the first rocket/plasma/grenade in play then hits a warm GPU. Both the
    /// procedural body AND the real model body (when <see cref="ModelFactory"/> is wired) are warmed: the
    /// bolt models (laser.mdl / elaser.mdl / hlac_bullet.md3) compile brand-new autosprite-deform
    /// ShaderMaterials that only exist on the model path, so warming just the procedural stand-in would
    /// leave the first blaster/electro shot to eat the pipeline compile. Nodes are NOT parented here; the
    /// warm pass owns, renders, and frees them.
    /// </summary>
    public List<Node3D> BuildWarmupInstances()
    {
        // A nominal forward velocity so the effectinfo path's velocity-inheriting blocks build their materials.
        Vector3 nominal = new(0f, 0f, -1200f);
        var list = new List<Node3D>();
        var warmedModels = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        var warmedProcedural = new HashSet<BodyFamily>();
        foreach (PType t in System.Enum.GetValues<PType>())
        {
            ProjectileCatalog.Desc d = ProjectileCatalog.DescOf(t);
            // Match OnSpawn: when a real model body exists, it replaces the procedural stand-in. Dedupe
            // procedural bodies by BodyFamily (color is a material/modulate uniform, not a shader variant).
            bool hasModel = false;
            if (!string.IsNullOrEmpty(d.ModelPath))
            {
                if (warmedModels.Add(d.ModelPath!))
                {
                    if (BuildModelBody(d) is { } model)
                    {
                        list.Add(model);
                        hasModel = true;
                    }
                }
                else
                {
                    hasModel = true;
                }
            }
            if (!hasModel && warmedProcedural.Add(d.Body))
                list.Add(BuildBody(d));
            // Match OnSpawn: when faithful segment trails handle this projectile's trail, no GpuParticles3D
            // trail emitters are ever instantiated at runtime (the faithful MultiMesh backend warms its own).
            if (string.IsNullOrEmpty(d.TrailEffect) || Effects?.UseFaithfulTrails != true)
            {
                foreach (GpuParticles3D e in BuildTrails(d, nominal))
                    list.Add(e);
            }
        }
        return list;
    }

    private OmniLight3D BuildLight(ProjectileCatalog.Desc desc)
    {
        // DP attaches the trail effect's no-fade light block to the mover every frame (cl_particles.c:1645
        // "glowing entity") — e.g. TR_NEXUIZPLASMA carries 'lightradius 90, lightcolor 1.5 3 6', the tight
        // saturated blue glow that paints the walls as an electro bolt flies. Use those exact values when the
        // effectinfo defines them (same HDR mapping as EffectSystem.SpawnInfoLight: unit hue × energy); the
        // catalog GlowColor stays the fallback for trailless/unparsed types.
        if (!string.IsNullOrEmpty(desc.TrailEffect) && Effects?.TrailLightFor(desc.TrailEffect) is { } tl)
        {
            float maxc = MathF.Max(1f, MathF.Max(tl.Color.X, MathF.Max(tl.Color.Y, tl.Color.Z)));
            return new OmniLight3D
            {
                Name = "Light",
                LightColor = new Color(tl.Color.X / maxc, tl.Color.Y / maxc, tl.Color.Z / maxc),
                LightEnergy = MathF.Min(8f, maxc),
                OmniRange = Math.Clamp(tl.Radius, 1f, 2000f),
                ShadowEnabled = false,
            };
        }
        return new OmniLight3D
        {
            Name = "Light",
            LightColor = desc.GlowColor,
            LightEnergy = desc.Type is PType.Rocket or PType.Rpc ? 2.0f : 1.4f,
            OmniRange = desc.Body == BodyFamily.FireSprite ? 220f : 160f,
            ShadowEnabled = false,
        };
    }

    /// <summary>Attach a looping spatial fly sound to the projectile root (QC <c>loopsound</c>). Graceful miss.</summary>
    private VortexArena.Game.Audio.DpLoopEmitter? AttachLoopSound(Node3D root, string sample, out bool nonDpAudioAttached)
    {
        nonDpAudioAttached = false;
        // snd_darkplaces 1: QC loopsound(proj, CH_SHOTS_SINGLE, sample, VOL_BASE, ATTEN_NORM) as a looping channel
        // of DarkPlaces' mixer that rides the projectile (game/audio/DpLoopEmitter.cs).
        if (VortexArena.Game.Audio.DpNative.Active && VortexArena.Game.Audio.DpNative.Bank(DpAudioLoader ?? AudioLoader) is { } bank)
        {
            if (bank.Get(sample, forPlay: true) is { Failed: false } sfx)
            {
                var emitter = new VortexArena.Game.Audio.DpLoopEmitter { Name = "FlySound", Sfx = sfx, Volume = 0.7f, Attenuation = 0.5f, ExternallyDriven = true };
                root.AddChild(emitter);
                return emitter;
            }
            return null;
        }
        nonDpAudioAttached = true;
        AttachLegacyLoopSound(root, sample);
        return null;
    }

    private void AttachLegacyLoopSound(Node3D root, string sample)
    {
        AudioStream? stream = LoadLoopStream(sample);
        if (stream is null)
            return;

        var player = new AudioStreamPlayer3D
        {
            Name = "FlySound",
            Stream = stream,
            MaxDistance = 2048f,
            Autoplay = true,
        };
        // Restart on finish so short samples keep looping for the projectile's life (cheap, no glitch for
        // seamless loops; imported .ogg loop points are honored when present).
        player.Finished += () => { if (GodotObject.IsInstanceValid(player)) player.Play(); };
        root.AddChild(player);
    }

    /// <summary>Resolve a loop sample to a stream: the VFS <see cref="AudioLoader"/> first, then the
    /// <see cref="SoundResolver"/> <c>res://</c> fallback. Null = silent (graceful miss).</summary>
    private AudioStream? LoadLoopStream(string sample)
    {
        AudioStream? stream = AudioLoader?.Invoke(sample);
        if (stream is not null)
            return stream;

        string? resPath = SoundResolver is not null ? SoundResolver(sample) : $"res://sound/{sample}.ogg";
        if (string.IsNullOrEmpty(resPath) || !ResourceLoader.Exists(resPath))
            return null;
        try { return ResourceLoader.Load<AudioStream>(resPath); }
        catch { return null; }
    }

    /// <summary>Build a soft round glow texture for energy-bolt sprites (radial alpha falloff).</summary>
    private static ImageTexture MakeGlowTexture()
    {
        const int size = 32;
        var bytes = new byte[size * size * 4];
        float c = (size - 1) * 0.5f;
        int o = 0;
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            float dx = (x - c) / c, dy = (y - c) / c;
            float d = MathF.Sqrt(dx * dx + dy * dy);
            float a = Math.Clamp(1f - d, 0f, 1f);
            a *= a; // sharpen the core
            bytes[o++] = 255;
            bytes[o++] = 255;
            bytes[o++] = 255;
            bytes[o++] = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
        }
        var img = Image.CreateFromData(size, size, false, Image.Format.Rgba8, bytes);
        return ImageTexture.CreateFromImage(img);
    }

    /// <summary>
    /// Aim the root so the body's NOSE (Godot +X — see <see cref="BuildModelBody"/>) points down the entity's
    /// velocity (the QC <c>angles = vectoangles(velocity)</c>). We can't use <see cref="Node3D.LookAt"/> (it
    /// aims -Z, a 90° miss for these +X-forward models — the old sideways-tumble bug); instead build an
    /// orthonormal basis with +X along velocity and a world-up-stable cross for the other two axes. The body's
    /// accumulated roll lives on the child, so re-setting the root basis here every frame never wipes the spin.
    /// </summary>
    private static void OrientToVelocity(Node3D root, Entity e, Vector3? motionFallback = null, PType type = PType.None, NVec3? predictedVelocity = null)
    {
        // A placed mine (W_MineLayer_Stick: angles = vectoangles(-trace_plane_normal), MOVETYPE_NONE/FOLLOW) and a
        // latched grappling hook stay networked as projectiles once they stop; at rest they face along their
        // server ANGLES, not their (zero) velocity or a riding platform's motion.
        if (type is PType.Mine or PType.GrapplingHook && e.Velocity.LengthSquared() < 1f)
        {
            OrientFromAngles(root, e.Angles);
            return;
        }
        Vector3 vel = Coords.ToGodot(predictedVelocity ?? e.Velocity);
        if (vel.LengthSquared() < 1f && motionFallback is { } m && m.LengthSquared() > 1e-4f)
            vel = m;
        if (vel.LengthSquared() < 1e-4f)
            return;
        Vector3 x = vel.Normalized();                                                   // nose → velocity
        Vector3 upRef = Mathf.Abs(x.Dot(Vector3.Up)) > 0.99f ? Vector3.Forward : Vector3.Up; // avoid degeneracy
        Vector3 z = x.Cross(upRef).Normalized();                                         // a transverse axis
        Vector3 y = z.Cross(x).Normalized();                                             // completes RH frame
        root.Basis = new Basis(x, y, z); // columns (X,Y,Z); x×y = z, orthonormal — preserves root.Position
    }

    /// <summary>
    /// Orient a model from QC entity angles the way DarkPlaces draws an alias model (cl_main.c: "if model is
    /// alias ... reverse pitch direction"): QC <c>vectoangles</c> pitch is up-positive, the render matrix is
    /// down-positive, so the pitch is negated before AngleVectors. Model axes: +X forward, +Y left, +Z up →
    /// Godot columns ToGodot(forward), ToGodot(up), ToGodot(right) (the FirstPersonView convention).
    /// </summary>
    private static void OrientFromAngles(Node3D root, NVec3 angles)
    {
        VortexArena.Common.Math.QMath.AngleVectors(new NVec3(-angles.X, angles.Y, angles.Z),
            out NVec3 fwd, out NVec3 right, out NVec3 up);
        root.Basis = new Basis(Coords.ToGodot(fwd), Coords.ToGodot(up), Coords.ToGodot(right));
    }

    /// <summary>Presence link for a projectile entity (so the sim can reach its node, like EntityNode).</summary>
    private sealed class ProjectilePresence : IEntityPresence
    {
        public Node3D Node { get; }
        public ProjectilePresence(Node3D node) => Node = node;
    }
}

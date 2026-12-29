using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Effects;
using NVec3 = System.Numerics.Vector3;
using VortexArena.Common.Presentation;

namespace VortexArena.Game.Client;

/// <summary>
/// Model gibs — the real limb/chunk meshes a player throws when gibbed, instead of a generic particle
/// burst. The C# successor to CSQC's gibs.qc (the <c>net_gibsplash</c> handler + TossGib / Gib_Draw):
/// a gib splash of "type 1" tosses an eye, a bloody skull, then per-amount a spray of arms, chests, legs and
/// fast-flying chunks, each a bouncing MOVETYPE_BOUNCE body. Model gibs and Raptor fragments advance
/// fixed client tics against the map collision world and draw the remaining fraction separately.
///
/// (zero-hitch 2026-08-03) STRUCT-ARRAY SIM + MULTIMESH RENDER — the ShellCasings recipe. The previous
/// shape was one <c>GibBody : Node3D</c> per gib: at the 64 cap that is 64 scene nodes each with its own
/// <c>_PhysicsProcess</c> native callback, 64 render objects/draws, and a slaughter's spawn/QueueFree churn
/// burst (part of the draw-count spikes + unscoped/post-process hitch classes in the release captures).
/// The ballistics advance in one render callback and draw through one
/// fixed-capacity <see cref="MultiMesh"/> batch PER DISTINCT GIB MODEL (~10 total: the limb set, eye,
/// skull, chunk, the raptor shellfrag) — buffers sized once and never resized, zero per-gib nodes, zero
/// steady-state allocation.
///
/// One deliberate visual deviation: end-of-life is the classic idTech CORPSE SINK (the gib settles into the
/// floor over its fade window) instead of the old per-instance alpha fade — per-instance transparency does
/// not compose with the shared skin ShaderMaterials under MultiMesh, and sinking bodies are period-correct.
/// </summary>
public sealed partial class ModelGibs : Node3D
{
    /// <summary>Lifetime in seconds when the client has no cl_gibs_lifetime setting.</summary>
    [Export] public float GibLifetime { get; set; } = 2.5f;

    /// <summary>Fallback live gib limit when no client cvar is available.</summary>
    [Export] public int MaxGibs { get; set; } = 100;

    internal ICvarService? Cvars { get; init; }
    internal DebrisTrace? WorldTrace { get; set; }

    /// <summary>Host model loader (e.g. <c>AssetLoader.LoadModel</c>); null =&gt; generated placeholder chunks.</summary>
    public Func<string, Node3D?>? ModelLoader { get; set; }
    internal Func<string, int, Node3D?>? SkinnedModelLoader { get; set; }
    /// <summary>Optional <see cref="SharedMeshCache"/> ownership scope (non-null for private loaders).</summary>
    internal object? MeshCacheScope { get; set; }

    // The MD3 limb models a normal (type 0x01) gib splash tosses (gibs.qc). The fast chunk.mdl is a Quake1 MDL.
    private static readonly (string Path, float Height, float BaseSpeed)[] LimbModels =
    {
        ("models/gibs/arm.md3", 8f, 90f),
        ("models/gibs/arm.md3", 8f, 90f),
        ("models/gibs/chest.md3", 0f, 80f),
        ("models/gibs/smallchest.md3", 0f, 80f),
        ("models/gibs/leg1.md3", -5f, 85f),
        ("models/gibs/leg2.md3", -5f, 85f),
    };
    private static readonly string[] RobotFragments = Enumerable.Range(1, 8)
        .Select(i => $"models/gibs/robo{i}.md3").ToArray();

    /// <summary>
    /// Every distinct gib model the client can ever spawn — the limb set plus the three
    /// <see cref="Splash"/> always tosses and the clusterbomb fragment. Deduplicated.
    /// </summary>
    public static IReadOnlyList<string> AllModelPaths { get; } = BuildAllModelPaths();

    /// <summary>
    /// Every (model, skin) pair the gib renderer can ever spawn across all <see cref="ModelSpecies"/> variants:
    /// Human/RobotSolid/Alien (skins 0, 1, 2) on organic limbs + skull, RobotRusty/RobotShiny (skins 0, 1) on
    /// robot fragments, plus skin-0 eye, chunk, and raptor clusterbomb fragments. Prewarmers iterate this list so
    /// the first non-human gib splash never stalls compressing <c>meat_robot*</c>/<c>meat_alien*</c> mid-combat.
    /// </summary>
    public static IReadOnlyList<(string Path, int Skin)> AllModelSkins { get; } = BuildAllModelSkins();

    private static string[] BuildAllModelPaths()
    {
        var all = new List<string>(LimbModels.Length + 4 + RobotFragments.Length);
        void Add(string p) { if (!all.Contains(p, StringComparer.OrdinalIgnoreCase)) all.Add(p); }
        foreach (var limb in LimbModels) Add(limb.Path);
        Add("models/gibs/eye.md3");
        Add("models/gibs/bloodyskull.md3");
        Add("models/gibs/chunk.mdl");
        Add("models/gibs/robo.md3");
        foreach (string m in RobotFragments) Add(m);
        Add("models/vehicles/clusterbomb_fragment.md3");
        return all.ToArray();
    }

    private static (string Path, int Skin)[] BuildAllModelSkins()
    {
        var all = new List<(string Path, int Skin)>(48);
        var seen = new HashSet<(string, int)>();
        void Add(string p, int skin)
        {
            if (seen.Add((p.ToLowerInvariant(), skin)))
                all.Add((p, skin));
        }

        // Organic limbs + skull carry skins 0 (human), 1 (robot solid), and 2 (alien).
        foreach (var limb in LimbModels)
            for (int skin = 0; skin <= 2; skin++)
                Add(limb.Path, skin);
        for (int skin = 0; skin <= 2; skin++)
            Add("models/gibs/bloodyskull.md3", skin);

        Add("models/gibs/eye.md3", 0);
        Add("models/gibs/chunk.mdl", 0);

        // Robot head + fragments carry skins 0 (rusty) and 1 (shiny).
        Add("models/gibs/robo.md3", 0);
        Add("models/gibs/robo.md3", 1);
        foreach (string m in RobotFragments)
        {
            Add(m, 0);
            Add(m, 1);
        }

        Add("models/vehicles/clusterbomb_fragment.md3", 0);
        return all.ToArray();
    }

    private const float BounceFactor = 0.5f;  // QC MOVETYPE_BOUNCE default
    // Maximum gibbage on the stock wire, multiplied by EKG.
    internal const float MaxSplashAmount = 5f * 255f / 16f;
    private static readonly NVec3 GibHalfSize = new(8f);
    private const float SinkDepth = 16f;      // Quake units the gib settles into the floor over its fade window

    /// <summary>One simulated gib (pure data — no node, no allocation).</summary>
    private struct Gib
    {
        public int BatchIdx;         // which model batch renders it
        public DebrisMotion Motion;
        public double Age;
        public float Lifetime, FloorZ, GravityScale;
        public bool DestroyOnTouch;
        public uint FragmentRandom; // Per-fragment jitter state, advanced only on committed tics.
        public NVec3 HalfSize, TrailFrom;
        public float Size;          // drawn this many times its size; 0 is as it is
        public bool Flat, Bloody;   // lies flat when it rests; leaves blood where it goes
        public byte Marks;          // how many it has left
        public GoreKind Kind;
    }

    private readonly RubblePool<Gib> _pool = new();
    private readonly RubblePool<Gib> _shellfrags = new();
    private const int ShellfragLimit = 64;

    /// <summary>[T76] Remove every live gib and shell fragment (replay ClearTransients, spec §7). The next frame
    /// hides the batches.</summary>
    public void Clear()
    {
        _pool.Clear();
        _shellfrags.Clear();
    }

    /// <summary>One MultiMesh batch per distinct gib model (mesh/material resolved once via SharedMeshCache).</summary>
    private sealed class Batch
    {
        public MultiMeshInstance3D Node = null!;
        public MultiMesh Mesh = null!;
        public Transform3D BaseXform;
        public int Visible;
    }

    private readonly List<Batch> _batches = new();
    private readonly Dictionary<(string Model, int Skin), int> _batchByModel = new();
    private int[] _packCounts = Array.Empty<int>();   // per-batch pack cursor, reused each frame

    /// <summary>
    /// Spawn a full gib splash at <paramref name="origin"/> (Quake space) with base <paramref name="velocity"/>,
    /// scaled by <paramref name="amount"/> after the client's gib settings. The ground plane at
    /// <paramref name="floorZ"/> is available when there is no map tracer.
    /// </summary>
    public void Splash(NVec3 origin, NVec3 velocity, float amount = 4f, float floorZ = float.NegativeInfinity,
        ModelSpecies species = ModelSpecies.Human)
    {
        if (!(amount > 0f) || !float.IsFinite(amount))
            return;
        // The stock wire carries at most 255/16 units; EKG multiplies the received amount by five.
        amount = Math.Min(amount, MaxSplashAmount);
        if (GibRandom() < amount)
            Toss("models/gibs/eye.md3", origin, velocity, RandomGibVector() * 150f, floorZ, false, origin, species);
        bool gore = Gore;
        GoreKind kind = KindOf(species);
        bool ownLimbs = gore && TossBody(origin, velocity, amount, floorZ, kind);
        if (gore && kind != GoreKind.Machine)
            TossInsides(origin, velocity, amount, floorZ, kind);
        if (!ownLimbs && GibRandom() < amount)
            Toss("models/gibs/bloodyskull.md3", origin + RandomGibVector() * 16f, velocity, RandomGibVector() * 100f, floorZ, false, origin, species);

        // Per the QC loop: for c in 0..amount, gate each limb on (amount-c) so early iterations spawn more.
        for (int c = 0; c < amount; c++)
        {
            float randomValue = amount - c;
            foreach (var limb in LimbModels)
            {
                // The player has two arms. Those built of loose fittings shed them as well.
                if (ownLimbs && species is not (ModelSpecies.RobotRusty or ModelSpecies.RobotShiny))
                    break;
                if (GibRandom() < randomValue)
                {
                    NVec3 jitter = RandomGibVector() * 16f + new NVec3(0f, 0f, limb.Height);
                    Toss(limb.Path, origin + jitter, velocity, RandomGibVector() * (GibRandom() * 120f + limb.BaseSpeed), floorZ, false, origin, species);
                }
            }
            // Fast chunks that splat on impact (the real Quake1 chunk.mdl).
            for (int k = 0; k < 4; k++)
                if (GibRandom() < randomValue)
                    Toss("models/gibs/chunk.mdl", origin + RandomGibVector() * 16f, velocity, RandomGibVector() * 450f, floorZ, true, origin, species);
        }
    }

    public void ImpactChunk(NVec3 origin, NVec3 velocity, float amount, ModelSpecies species)
    {
        // Type 3 tests probability once. EKG can make the toss certain, but never adds chunks per event.
        if (GibRandom() < amount)
            Toss("models/gibs/chunk.mdl", origin, velocity, RandomGibVector() * (GibRandom() * 30f + 20f),
                float.NegativeInfinity, true, origin, species);
    }

    /// <summary>Toss one gib of the given model. Public so callers can drop a single gib (e.g. a chunk).
    /// Returns this node (legacy signature — gibs no longer have per-spawn nodes).</summary>
    public Node3D Toss(string modelPath, NVec3 origin, NVec3 baseVel, NVec3 randVel, float floorZ, bool destroyOnTouch)
        => Toss(modelPath, origin, baseVel, randVel, floorZ, destroyOnTouch, origin);

    private Node3D Toss(string modelPath, NVec3 origin, NVec3 baseVel, NVec3 randVel, float floorZ,
        bool destroyOnTouch, NVec3 safeOrigin, ModelSpecies species = ModelSpecies.Human)
    {
        int limit = RubblePool<Gib>.ReadLimit(Cvars, "cl_gibs_maxcount", MaxGibs);
        if (!_pool.TrySpawn(limit, out int slot))
            return this;
        NVec3 vel = baseVel * Cvar("cl_gibs_velocity_scale", 0.5f)
            + randVel * Cvar("cl_gibs_velocity_random", 2f)
            + NVec3.UnitZ * Cvar("cl_gibs_velocity_up", 1f);
        if (origin != safeOrigin && WorldTrace is not null)
            origin = WorldTrace(safeOrigin, origin, GibHalfSize).EndPos;

        int skin = (int)species;
        if ((species is ModelSpecies.RobotRusty or ModelSpecies.RobotShiny)
            || (species == ModelSpecies.RobotSolid && modelPath == "models/gibs/chunk.mdl"))
        {
            modelPath = modelPath == "models/gibs/bloodyskull.md3"
                ? "models/gibs/robo.md3"
                : RobotFragments[VisualRandom.Gibs.NextUInt() % (uint)RobotFragments.Length];
            skin = species == ModelSpecies.RobotShiny ? 1 : 0;
        }

        _pool[slot] = new Gib
        {
            BatchIdx = EnsureBatch(modelPath, skin),
            Motion = new DebrisMotion(origin, vel, RandomGibVector() * vel.Length() * Cvar("cl_gibs_avelocity_scale", 1f)),
            Lifetime = Cvar("cl_gibs_lifetime", GibLifetime) * (1f + GibRandom() * 0.15f),
            FloorZ = floorZ,
            DestroyOnTouch = destroyOnTouch,
            GravityScale = 1f,
            HalfSize = GibHalfSize,
            Bloody = KindOf(species) != GoreKind.Machine && Gore,
            Kind = KindOf(species),
            TrailFrom = origin,
        };
        return this;
    }

    /// <summary>
    /// Toss the raptor cluster-bomb shell-fragment gibs (QC <c>RaptorCBShellfragToss</c> /
    /// <c>RaptorCBShellfragDraw</c>, raptor_weapons.qc:244-284, dispatched from the DEATH_VH_RAPT_FRAGMENT burst
    /// FX in damageeffects.qc:353-360). Three bouncing <c>clusterbomb_fragment.md3</c> drawables thrown outward
    /// from the burst point: gravity 0.15, a ±|velocity| spin seed and ongoing tumble jitter,
    /// a 3s lifetime that settles over its final second (QC cnt = time+2, nextthink = time+3). Pure cosmetic
    /// debris — <paramref name="origin"/>/<paramref name="bombVel"/> are Quake space (the bursting bomb's pose).
    /// </summary>
    public void TossShellfrags(NVec3 origin, NVec3 bombVel)
    {
        for (int i = 1; i < 4; i++)
        {
            // QC damageeffects.qc: vel = normalize(w_org - (w_org + force_dir*16)) + randomvec()*128. We lack the
            // surface backoff (force_dir) headless, so seed a small outward/upward bias + the dominant random spray.
            NVec3 vel = new NVec3(0f, 0f, 0.4f) + RandomVec() * 128f;
            _shellfrags.TrySpawn(ShellfragLimit, out int slot);
            _shellfrags[slot] = new Gib
            {
                BatchIdx = EnsureBatch("models/vehicles/clusterbomb_fragment.md3"),
                Motion = new DebrisMotion(origin, vel, RandomVec() * vel.Length()),
                GravityScale = 0.15f,
                Lifetime = 3f,
                FloorZ = float.NegativeInfinity,
                FragmentRandom = VisualRandom.Gibs.NextUInt() | 1u,
            };
        }
    }

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        double dt = delta * ClientRenderTime.Scale;
        if (dt <= 0.0)
            return;

        if (_pool.IsEmpty && _shellfrags.IsEmpty && _limbs.IsEmpty && _drops.IsEmpty)
        {
            for (int i = 0; i < _limbNodes.Count; i++)
                HideLimb(i);
            for (int b = 0; b < _batches.Count; b++)
                if (_batches[b].Visible != 0)
                {
                    _batches[b].Mesh.VisibleInstanceCount = 0;
                    _batches[b].Visible = 0;
                    _batches[b].Node.Visible = false;
                }
            return;
        }

        using var _scope = FrameProfiler.Scope("gibs"); // house rule: per-frame node → scoped

        if (_packCounts.Length < _batches.Count)
            _packCounts = new int[_batches.Count];
        Array.Clear(_packCounts, 0, _packCounts.Length);

        DebrisTiming timing = DebrisTiming.Read(Cvars, "cl_gibs_ticrate", "cl_gibs_sloppy", 0.1f);
        (_smearsLeft, _trailsLeft) = (SmearsPerFrame, TrailsPerFrame);
        TickLimbs(dt, timing);
        PackGibs(_pool, dt, timing, removeOnNoImpact: true);
        PackGibs(_shellfrags, dt, timing, removeOnNoImpact: false);
        PackGibs(_drops, dt, timing with { Ticrate = DropTicrate }, removeOnNoImpact: true);

        for (int b = 0; b < _batches.Count; b++)
        {
            int want = _packCounts[b];
            if (_batches[b].Visible != want)
            {
                bool wasVis = _batches[b].Visible > 0;
                bool nowVis = want > 0;
                _batches[b].Mesh.VisibleInstanceCount = want;
                _batches[b].Visible = want;
                if (wasVis != nowVis)
                    _batches[b].Node.Visible = nowVis;
            }
        }
    }

    private void PackGibs(RubblePool<Gib> pool, double dt, DebrisTiming timing, bool removeOnNoImpact)
    {
        for (int i = 0; i < pool.Length; i++)
        {
            if (!pool.IsActive(i))
                continue;

            ref Gib g = ref pool[i];
            g.Age += dt;
            if (g.Age >= g.Lifetime) { pool.Remove(i); continue; }

            float gravity = timing.Gravity * g.GravityScale;
            int steps = g.Motion.Schedule(dt, timing.Ticrate, out double step, out double remainder);
            for (int j = 0; j < steps && !g.Motion.Resting; j++)
            {
                bool stays = g.Motion.Step((float)step, gravity, BounceFactor, g.FloorZ, g.HalfSize,
                    WorldTrace, g.DestroyOnTouch, removeOnNoImpact, removeInSolid: false, out DebrisImpact? touch);
                if (g.Bloody && touch is not null)
                    TryMark(touch, ref g.Marks, g.HalfSize.X, g.Size > 0f ? 3f + 2f * g.Size : 9f, g.Kind);
                if (!stays)
                {
                    pool.Remove(i);
                    break;
                }

                // QC adds angular noise per draw. Sample at committed tics so the native tumble
                // stays consistent across render rates, with an independent sequence per fragment.
                if (g.FragmentRandom != 0 && !g.Motion.Resting)
                {
                    g.Motion.AngularVelocity += new NVec3(NextJitter(ref g.FragmentRandom),
                        NextJitter(ref g.FragmentRandom), NextJitter(ref g.FragmentRandom)) * 15f;
                }
            }
            if (!pool.IsActive(i))
                continue;

            Batch b = _batches[g.BatchIdx];
            int idx = _packCounts[g.BatchIdx]++;
            float remaining = (float)(g.Lifetime - g.Age);
            float sink = (1f - Math.Clamp(remaining, 0f, 1f)) * SinkDepth;
            Transform3D pose = g.Motion.Draw((float)remainder, gravity, timing.Sloppy, g.FloorZ,
                g.HalfSize, WorldTrace, flattenOnGround: g.Flat, sink, out _);
            if (g.Size > 0f)
                pose.Basis = pose.Basis.Scaled(Vector3.One * g.Size);
            if (g.Bloody && !g.DestroyOnTouch)
                TryBleed(g.Motion, ref g.TrailFrom, g.Kind);
            b.Mesh.SetInstanceTransform(idx, pose * b.BaseXform);
        }
    }

    private static float NextJitter(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return (state >> 8) * (2f / 16777216f) - 1f;
    }

    private int EnsureBatch(string modelPath, int skin = 0)
    {
        var key = (modelPath, skin);
        if (_batchByModel.TryGetValue(key, out int idx))
            return idx;
        (Mesh mesh, Material? mat, Transform3D baseXf) = ResolveMesh(modelPath, skin);
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            Mesh = mesh,
            InstanceCount = RubblePool<Gib>.Capacity + ShellfragLimit,   // fixed forever — never resized (GPU realloc)
            VisibleInstanceCount = 0,
        };
        var node = new MultiMeshInstance3D
        {
            Name = "gibs_" + System.IO.Path.GetFileNameWithoutExtension(modelPath),
            Multimesh = mm,
            MaterialOverride = mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            // Instances scatter across the map inside one batch — never cull the lot on a stale AABB.
            ExtraCullMargin = 16384f,
            // Start hidden until at least 1 gib is active so Godot Forward+ never submits an empty
            // draw call per viewport (Main + Portals + WaterReflections) for idle pre-created gib batches.
            Visible = false,
        };
        AddChild(node);
        _batches.Add(new Batch { Node = node, Mesh = mm, BaseXform = baseXf });
        idx = _batches.Count - 1;
        _batchByModel[key] = idx;
        return idx;
    }

    /// <summary>The gib mesh + material + the source node's own transform (folded into every instance).
    /// Prefers the real model via <see cref="SharedMeshCache"/> ([crash fix 2026-07-26]: one built tree per
    /// gib model EVER); generated chunk fallback when the loader is unwired or the parse fails.</summary>
    private (Mesh, Material?, Transform3D) ResolveMesh(string modelPath, int skin = 0)
    {
        if (modelPath.StartsWith(OrganPrefix, StringComparison.Ordinal))
            return ResolveOrgan(modelPath, skin);
        string key = skin == 0 ? modelPath : $"{modelPath}#skin{skin}";
        if (SharedMeshCache.Instantiate(key,
                () => SkinnedModelLoader?.Invoke(modelPath, skin) ?? ModelLoader?.Invoke(modelPath), MeshCacheScope) is { } mi)
        {
            Material? mat = mi.MaterialOverride;
            if (mat is null && mi.GetSurfaceOverrideMaterialCount() > 0)
                mat = mi.GetSurfaceOverrideMaterial(0);
            Mesh m = mi.Mesh;
            Transform3D xf = mi.Transform;
            mi.QueueFree();   // only needed its resolved (mesh, material, transform)
            return (m, mat, xf);
        }
        _chunkMesh ??= new BoxMesh
        {
            Size = new Vector3(4f, 4f, 4f),
            Material = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.45f, 0.06f, 0.05f),
                Roughness = 0.9f,
            },
        };
        return (_chunkMesh, null, Transform3D.Identity);
    }

    private static BoxMesh? _chunkMesh;

    /// <summary>
    /// One hidden instance per DISTINCT gib model for the offscreen GPU pipeline warm pass — as MULTIMESH
    /// instances, because instanced rendering is its own vertex format and therefore its own pipeline (warming
    /// a plain MeshInstance3D would leave the live batches' pipelines cold). Same meshes/materials the live
    /// batches resolve; <see cref="AllModelPaths"/> keeps this set and the spawnable set from drifting apart.
    /// The warm pass parents, renders, and frees them.
    /// </summary>
    public List<Node3D> BuildWarmupInstances()
    {
        var list = new List<Node3D>();
        var seen = new HashSet<(string Model, int Skin)>();
        void AddWarm(string mdl, int skin)
        {
            if (!seen.Add((mdl.ToLowerInvariant(), skin)))
                return;
            // Pre-create the live fixed-capacity MultiMesh batch during load so the first mid-match gib
            // spawn never stalls allocating a 128-instance GPU buffer or adding a scene node mid-fight.
            EnsureBatch(mdl, skin);
            (Mesh mesh, Material? mat, Transform3D baseXf) = ResolveMesh(mdl, skin);
            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                Mesh = mesh,
                InstanceCount = 1,
                VisibleInstanceCount = 1,
            };
            mm.SetInstanceTransform(0, baseXf);
            list.Add(new MultiMeshInstance3D
            {
                Name = $"gib_warm_{System.IO.Path.GetFileNameWithoutExtension(mdl)}_s{skin}",
                Multimesh = mm,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            });
        }

        // Warm all stock species skins (Human=0, RobotSolid=1, Alien=2, Animal=3; RobotRusty=0/RobotShiny=1 on robo*)
        // plus Raptor clusterbomb_fragment.md3 so non-human gibs never trigger mid-match SYNC[surface+1] compiles.
        foreach (string mdl in AllModelPaths)
        {
            AddWarm(mdl, 0);
            if (mdl.Contains("robo", StringComparison.OrdinalIgnoreCase))
            {
                AddWarm(mdl, 1); // RobotShiny
            }
            else
            {
                AddWarm(mdl, (int)ModelSpecies.RobotSolid);
                AddWarm(mdl, (int)ModelSpecies.Alien);
                AddWarm(mdl, (int)ModelSpecies.Animal);
            }
        }
        AddWarm("models/vehicles/clusterbomb_fragment.md3", 0);
        AddGoreWarmups(list, AddWarm);
        return list;
    }

    private static NVec3 RandomVec()
        => new((float)VisualRandom.Gibs.Range(-1.0, 1.0), (float)VisualRandom.Gibs.Range(-1.0, 1.0), (float)VisualRandom.Gibs.Range(-1.0, 1.0));

    private float Cvar(string name, float fallback)
    {
        float value = Cvars?.Has(name) == true ? Cvars.GetFloat(name) : fallback;
        return float.IsFinite(value) ? value : fallback;
    }

    // CSQC lib/random.qc uses three unsigned prandom() values, each in [0, 1).
    // The Raptor code uses the separate, signed randomvec() distribution.
    private static float GibRandom() => (VisualRandom.Gibs.NextUInt() >> 16) / 65536f;

    private static NVec3 RandomGibVector()
    {
        NVec3 vector;
        do { vector = new NVec3(GibRandom(), GibRandom(), GibRandom()); } while (vector.LengthSquared() > 1f);
        return vector;
    }

}

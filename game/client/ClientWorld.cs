using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Md3;
using VortexArena.Formats.Sprites;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Loaders;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// The client-side rendering hub — the Godot successor to CSQC's <c>CSQC_Ent_Update</c> /
/// <c>CSQC_Event</c> / temp-entity dispatch. It owns the four render subsystems
/// (<see cref="EffectSystem"/>, <see cref="ProjectileRenderer"/>, <see cref="ModelAnimator"/>s, the local
/// <see cref="ViewModel"/>) and exposes a tiny, dependency-free public API that the networking layer
/// (<c>game/net/ClientNet</c>, owned by another agent) calls as packets arrive:
///
///   • <see cref="OnEffect"/>      — a networked particle effect fired (Send_Effect / EFF_NET_* decode).
///   • <see cref="OnEntityUpdate"/>— an entity entered/changed in the client's snapshot (CSQC ent update).
///   • <see cref="OnEntityRemove"/>— an entity left the snapshot / was freed.
///   • <see cref="OnSound"/>       — a positional sound event (QC sound() on an entity/point).
///   • <see cref="OnMuzzleFlash"/> — the local player fired (drives the view-model flash).
///
/// These are plain methods (and matching <c>Action</c> properties for code that prefers delegates), so the
/// net layer can wire them with no shared interface beyond <see cref="Entity"/>/<see cref="Effect"/>, which
/// both sides already reference. The class also installs an <see cref="IEffectSink"/> so that any server-side
/// or local <c>EffectEmitter.Emit</c> in this process is mirrored straight onto the renderer — which is what
/// makes the demo show effects without a real network round-trip.
///
/// Each frame it advances the projectile follow/interp and any model animators it owns; the EffectSystem and
/// per-projectile trails self-advance as Godot particle nodes.
/// </summary>
public partial class ClientWorld : Node3D
{
    /// <summary>Particle effect renderer (EFFECT_* catalog → Godot particles).</summary>
    public EffectSystem Effects { get; private set; } = null!;

    /// <summary>Networked projectile visual renderer.</summary>
    public ProjectileRenderer Projectiles { get; private set; } = null!;
    public WarpzoneManager? MapWarpzones { get; set; }
    private readonly WarpzoneModels _warpModels = new();

    /// <summary>Networked nade-orb (heal/ammo/entrap/veil/darkness) effect renderer. Created and owned by
    /// <see cref="VortexArena.Game.Net.NetGame"/> (next to the ProjectileRenderer) and assigned here, so the
    /// entity-stream consumer (<c>ClientEntityView</c>) and the per-frame view-effects feed share the one
    /// instance. Null until NetGame wires it.</summary>
    public NadeOrbRenderer NadeOrbs { get; set; } = null!;

    /// <summary>The shared Draw_CylindricLine primitive (cross-ribbon segment pool) injected into every beam/rope/line
    /// renderer (Lasers, PortoPreview, the hook rope) so they all draw through one pooled node.</summary>
    public CylindricLine CylindricLines { get; private set; } = null!;

    /// <summary>Lightning-arc / beam renderer (te_csqc_lightningarc: electro combo, Golem zaps, Tesla arcs).</summary>
    public BeamRenderer Beams { get; private set; } = null!;

    /// <summary>misc_laser beam renderer (T48 — the Draw_Laser successor; ambient-facade scan).</summary>
    public LaserRenderer Lasers { get; private set; } = null!;

    /// <summary>dynlight realtime-light renderer (the DP engine-driven light; ambient-facade scan).</summary>
    public DynamicLightRenderer DynamicLights { get; private set; } = null!;

    /// <summary>(F5) The r_fakeshadows blob renderer. Set <see cref="FakeShadowRenderer.Grid"/> from the map
    /// BSP for mode 1 to throw along the baked light direction.</summary>
    public FakeShadowRenderer FakeShadows { get; private set; } = null!;

    /// <summary>(F4) The .rtlights world-light renderer. Call <c>LoadForMap</c> when the BSP is known.</summary>
    public WorldLightRenderer WorldLights { get; private set; } = null!;

    /// <summary>(F9) The r_motionblur overlay. Needs <see cref="MotionBlurOverlay.Camera"/> set per map.</summary>
    public MotionBlurOverlay MotionBlur { get; private set; } = null!;

    /// <summary>func_pointparticles / func_sparks persistent emitters (T48; ambient-facade scan).</summary>
    public MapParticleEmitters MapEmitters { get; private set; } = null!;

    /// <summary>func_rain / func_snow weather volumes (T48; ambient-facade scan).</summary>
    public WeatherSystem Weather { get; private set; } = null!;

    /// <summary>The Port-O-Launch aim-trajectory preview (Porto_Draw red/blue reflecting polyline). Idle unless
    /// the local player holds the porto in the non-default combined-shot mode; the host wires its providers.</summary>
    public PortoTrajectoryPreview PortoPreview { get; private set; } = null!;

    /// <summary>The grappling-hook rope renderer (QC <c>Draw_GrapplingHook</c>): draws the segmented hook beam from
    /// the firing player to the hook anchor, leasing its cross-ribbon segments from the shared
    /// <see cref="CylindricLines"/> pool (it idles on a null <c>Lines</c>, so the host MUST inject the shared node —
    /// mirroring <see cref="LaserRenderer"/>/<see cref="PortoPreview"/>). Self-driving off the ambient entity facade,
    /// so LIVE on a listen host / demo and IDLE on a pure --connect client (the established ambient-renderer seam).</summary>
    public HookRopeRenderer HookRope { get; private set; } = null!;

    /// <summary>The local player's first-person weapon view-model (optional; set by the host).</summary>
    public ViewModel? ViewModel { get; set; }

    /// <summary>The listen-server host's own Player entity (set by NetGame). When <see cref="SuppressOwnFireEffects"/>
    /// is on, the in-process effect mirror drops effects flagged <c>Except = </c> this player (their own muzzle
    /// flash), so it isn't doubled with the locally-predicted one — remotes already get it via the server's
    /// per-peer except pass. Null on a pure client (no in-process emission to mirror).</summary>
    public VortexArena.Common.Gameplay.Player? LocalHostPlayer { get; set; }

    /// <summary>
    /// Effects reach this renderer in the server's bundles, on a listen host as well, so the in-process mirror
    /// must leave those to the bundle. Drawn from both, each would show twice.
    /// </summary>
    public bool EffectsArriveInBundles { get; set; }

    /// <summary>cl_predict_weapons: when true, suppress the local host player's own in-process fire effects (they are
    /// predicted locally). False = render them (the host sees the networked copy, e.g. cl_predict_weapons 0).</summary>
    public bool SuppressOwnFireEffects { get; set; }

    /// <summary>Per-entity render nodes for non-projectile networked entities (players/monsters/items).</summary>
    private readonly Dictionary<int, EntityNode> _entityNodes = new();

    /// <summary>(§12.8) The map's compiled PVS, wired by the host after the BSP loads (null on a non-BSP/demo
    /// scene → entity PVS culling is inert). Drives <see cref="DriveEntityNodes"/>: DP-faithful render culling
    /// of remote entities whose bounds fall outside the camera's potentially-visible set. When the cvar is off,
    /// the same loop simply marks every node visible each frame (no separate disable-reset bookkeeping needed).</summary>
    public VortexArena.Formats.Bsp.BspPvs? Pvs { get; set; }

    /// <summary>Per-entity model animators (players/monsters/vehicles with MD3 anim).</summary>
    private readonly Dictionary<int, ModelAnimator> _animators = new();

    /// <summary>Per-player skeletal models (IQM + CPU upper/lower split + view-pitch aim), driven each frame.</summary>
    private readonly Dictionary<int, PlayerModel> _playerModels = new();
    private readonly PlayerGround _playerGround = new();
    private readonly RagdollStage _ragdolls = new() { Platform = PlayerGround.Under };
    private readonly List<PlayerModel> _poseBatch = new(16);
    private Action<int>? _poseWorker;
    private static readonly System.Threading.Tasks.ParallelOptions s_poseParallelOptions = new()
    {
        MaxDegreeOfParallelism = Math.Min(4, Math.Max(1, System.Environment.ProcessorCount)),
    };
    private static readonly bool s_parallelPoseEnabled =
        System.Environment.GetEnvironmentVariable("VORTEX_PARALLEL_POSE") == "1";
    private Node3D? _playerPoolRoot;
    private readonly Dictionary<string, Stack<PlayerModel>> _playerPool = new(StringComparer.Ordinal);
    private int _pooledPlayerCount;
    private const int MaxPooledPlayersTotal = 32;
    private const int MaxPooledPlayersPerKey = 4;

    private int _chaseBodyId;
    private float _chaseBodyAlpha = 1f;
    private float _chaseBodyTargetAlpha = 1f;

    /// <summary>Per-entity vehicle visual drivers (rotors/barrels/engine sound/gibs/heal-beam) for vehicle entities.</summary>
    private readonly Dictionary<int, VehicleVisuals> _vehicles = new();

    /// <summary>
    /// Owns the cosmetic add-on models that hang off a networked entity each frame (the QC
    /// <c>csqcmodel_hooks.qc</c> add-on layer): the ice block on a Frozen player, the held <c>buff_*</c> glow, and
    /// the nade spawn-loc marker. It networks nothing new — it reads the already-decoded StatusEffects blob + the
    /// standard entity delta (Origin/Angles/Effects/EF_STARDUST) and attaches/updates/removes the cosmetic child
    /// nodes off the supplied attach root. Driven from the per-frame entity + player-model passes; keyed by
    /// entity index for teardown on removal.
    /// </summary>
    private CosmeticModelLayer _cosmetics = null!;

    /// <summary>Entity indices whose animation frame is networked (CSQCMODEL_AUTOUPDATE): their
    /// <see cref="ModelAnimator"/> follows <see cref="Entity.Frame"/> directly instead of the local
    /// movement-derived clip heuristic. Populated by <see cref="OnEntityUpdate(Entity,bool)"/>.</summary>
    private readonly HashSet<int> _frameDriven = new();

    /// <summary>
    /// Per-entity CSQC-model render state (the C# successor to the per-edict CSQCModel fields the client kept in
    /// <c>csqcmodel_hooks.qc</c>): the persistent effect-light + jetpack-loop state, the last-seen colormap, and
    /// the client-OBSERVED death timestamp (the wire doesn't carry the server <c>death_time</c>, so the
    /// <c>cl_deathglow</c> fade starts from when this client first saw the model dead). Driven each frame in
    /// <see cref="DriveCsqcModelHooks"/>; torn down in <see cref="OnEntityRemove(int,NVec3,string?)"/>.
    /// </summary>
    private sealed class CsqcState
    {
        public readonly CsqcModelEffects.State Effects = new();
        public bool WasDead;          // last frame's dead test (to capture the death instant)
        public float DeathTime;       // client-observed time the model went dead (cl_deathglow fade origin)
        public bool IsPlayerModel;    // a skeletal/MD3 player model (gets the appearance/deathglow pass)
        /// <summary>(N2) Last dynamic-light probe pushed onto this entity lobe 2, so an unchanged probe
        /// costs no interop. Change-gated exactly like ItemTintSpecApplied and ModelTint.TintCache.</summary>
        public ModelLightProbe.ProbeCache LightProbe;
        /// <summary>(N8) Last rim-light state pushed onto this model.</summary>
        public RimLight.RimCache Rim;
        public ItemDespawnFx? Despawn; // loot despawn animation (lazily created when ITS_EXPIRING first seen)
        public bool ItemFaded;        // a despawn/ghost transparency is currently applied (reset to opaque on the way back)
        public NVec3 TrailTail;       // Quake-space tail of the last emitted CSQC-model trail segment (EF_BRIGHTFIELD / jetpack MF_ROCKET) — csqcmodel_hooks.qc trailparticles continuation
        public bool HasTrailTail;     // false until the first frame a trail is active, so the first segment starts at the model origin (no spurious long streak on spawn)
        public float ItemFadeApplied; // last transparency pushed (§11 R9 change gate; 0 = opaque, the node default)
        public int ItemFadeMeshCount; // mesh-list size at last push (re-push after a cache rebuild)
        // The ONE applied-tint record for the item paint state machine (ApplyItemTint): what spec is currently
        // painted, and on which mesh list (count + first id — a same-count placeholder→real swap must repaint;
        // the ModelTint.TintCache pattern). All three render channels (instance uniforms, surface overrides,
        // whole-mesh MaterialOverride) are derived from the spec by ApplyItemTint alone — no split gates.
        public ItemTintSpec ItemTintSpecApplied;
        public bool ItemTintSpecValid;
        public int ItemTintSpecMeshCount;
        public int ItemTintModelGen;
        public MeshInstance3D? ItemTintSpecFirstMesh;
        /// <summary>PER-ENTITY dark-ghost flat (whole-mesh MaterialOverride). Never shared across entities:
        /// CsqcModelEffects' render-flag setters mutate any BaseMaterial3D MaterialOverride in place (additive/
        /// fullbright/nodepthtest), so a shared cached flat would be corrupted for every ghost at once.</summary>
        public StandardMaterial3D? ItemFlatMat;
        public int ItemFlatResetVer;
        // Resolved resting-paint cache: TryGetItemDuotone's output keyed on its raw inputs, so the per-frame
        // resting pass costs two compares instead of a cvar read + registry probe + palette/HSV math per item.
        public bool PaintKeyValid;
        public string PaintKeyModel = "";
        public int PaintKeyCmap;
        public int PaintKeyWeapon = -1;
        public bool PaintHas;
        public ItemPaint PaintCached;
        // (perf 2026-11-19) What the entity's classname and model SAY it is, resolved once per (classname,
        // model) pair instead of by case-insensitive string scans per entity per frame. Keyed on the two
        // string references: an entity's classname and model change a handful of times in its life.
        public string? KindKeyClass, KindKeyModel;
        public bool KindItemClass;    // classname is item / item_* / weapon_* / ammo_*
        public bool KindWeaponClass;  // classname starts with weapon_
        public bool KindCtfFlag;      // model path contains ctf/flag
        public NVec3 FlagTrailPos;    // last world position emitted for g_ctf_flag_glowtrails
        public bool HasFlagTrailPos;  // false until first frame so spawn/return never streaks across map
        // Static MultiMesh batch cache (ClientWorld.Batch.cs)
        public bool StaticBatchChecked;
        public bool StaticBatchEligible;
        public MeshInstance3D? StaticBatchFirstMesh;
        public int StaticBatchMeshCount;
        public int StaticBatchModelGen;
        public int StaticBatchMatVersion;
        public StaticBatchPartRef[]? StaticBatchParts;
        // Lazy ModelAnimator promotion for networked multi-frame MD3 props sitting on a static integer frame
        // (e.g. space-elevator's 22 xonotic_launchpad01.md3 jump pads at frame=2): shares one cached static
        // ArrayMesh and MultiMesh-batches until/unless Entity.Frame ever moves.
        public Md3Data? DeferredMorphMd3;
        public VortexArena.Formats.Sidecars.SkinFile? DeferredMorphSkin;
        public int DeferredMorphFrame;
        public MeshInstance3D? DeferredMorphMesh;
        /// <summary>The entity's model when that is a sprite: it shows the frame, blend and colour it is told to.</summary>
        public SpriteModel? Sprite;
    }
    private readonly Dictionary<int, CsqcState> _csqc = new();

    /// <summary>Brings <see cref="CsqcState"/>'s Kind* flags up to date with the entity's classname and model.</summary>
    private static void RefreshKind(Entity e, CsqcState st)
    {
        if (ReferenceEquals(st.KindKeyClass, e.ClassName) && ReferenceEquals(st.KindKeyModel, e.Model))
            return;
        string cn = e.ClassName;
        st.KindKeyClass = cn;
        st.KindKeyModel = e.Model;
        st.KindWeaponClass = cn.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase);
        st.KindItemClass = st.KindWeaponClass
            || cn.Equals("item", StringComparison.OrdinalIgnoreCase)
            || cn.StartsWith("item_", StringComparison.OrdinalIgnoreCase)
            || cn.StartsWith("ammo_", StringComparison.OrdinalIgnoreCase);
        st.KindCtfFlag = IsCtfFlagModel(e);
    }

    /// <summary>Pool of positional audio players reused for one-shot sound events.</summary>
    private readonly List<AudioStreamPlayer3D> _audioPool = new();

    /// <summary>
    /// Active one-shot players on SINGLE (positive) channels keyed by (emitter net id, channel). A new sound
    /// on the same key stops the previous player before starting — DP's CH_*_SINGLE replacement semantic.
    /// Auto/negative channels never key here (they always stack via the pool).
    /// </summary>
    private readonly Dictionary<(int netId, int channel), AudioStreamPlayer3D> _singleChannelPlayers = new();

    /// <summary>
    /// Every currently-playing one-shot, driven each frame by <see cref="DriveOneShots"/>: it (a) FOLLOWS its
    /// emitter when <see cref="ActiveOneShot.NetId"/> &gt; 0 (DP attaches a sound to the entity so it tracks the
    /// moving emitter — without this a gunshot fired while running is stranded at the firing point), and (b)
    /// re-applies the DP distance attenuation (<see cref="SetSpatialVolume"/>) relative to the listener, so a
    /// fixed-point impact gets quieter/louder as YOU move toward or away from it. Entries are pruned when the
    /// player stops or is recycled. (Looping sounds carry the same data on <see cref="LoopingSound"/>.)
    /// </summary>
    private readonly List<ActiveOneShot> _activeOneShots = new();

    /// <summary>A live one-shot player + the data needed to re-spatialize it each frame.</summary>
    private struct ActiveOneShot
    {
        public AudioStreamPlayer3D Player;
        public int NetId;          // emitter net id to follow (0 = a fixed world point, e.g. an impact/explosion)
        public float BaseVolume;   // pre-attenuation volume (QC vol); the DP falloff scales this each frame
        public float Attenuation;  // QC ATTEN_* — 0 = heard everywhere (no spatialization)
        // (perf 2026-08-03) Last position we WROTE, so the per-frame drive can skip an unchanged
        // GlobalPosition write and needs no GlobalPosition read for the falloff math. Null until first write.
        public Godot.Vector3? LastPos;
    }

    /// <summary>
    /// Persistent LOOPING positional sounds keyed by (emitter net id, channel) — DP's entity+channel sound
    /// model (the Arc beam loop, vehicle engines). Distinct from the one-shot <see cref="_audioPool"/>: a loop
    /// follows its emitter each frame (<see cref="EntityOriginResolver"/>), is replaced by a new loop on the
    /// same key, and ends on <see cref="OnStopSound"/> / the emitter leaving the snapshot / a keepalive lapse.
    /// <see cref="OnLoopingSound"/> populates it.
    /// </summary>
    private readonly Dictionary<(int netId, int channel), LoopingSound> _loopingSounds = new();
    private readonly List<(int netId, int channel)> _loopScratch = new(); // reused: keys to drop this frame

    /// <summary>One persistent looping positional source (Arc beam / vehicle engine) keyed in <see cref="_loopingSounds"/>.</summary>
    private sealed class LoopingSound
    {
        public AudioStreamPlayer3D Player = null!;
        public string Sample = "";   // the resolved sample currently looping (idempotency check on re-emit)
        public float SilentTime;     // seconds since the last keepalive refresh (auto-stop past the timeout)
        public bool Alive = true;    // false once stopped, so the Finished re-play handler goes inert
        public float BaseVolume = 1f; // pre-attenuation volume; the DP falloff scales this each frame
        public float Attenuation = 1f; // QC ATTEN_* for the distance falloff
    }

    // Darkplaces distance-attenuation parameters (snd_main.c SND_Spatialize), read LIVE from the snd_* cvars each
    // frame (ClientSettings registers the defaults) so they're tunable at runtime. Godot's own attenuation is
    // disabled; we reproduce DP's curve in SetSpatialVolume. Godot units are 1:1 with Quake units (Coords swap).
    // gain = (exponent==0 ? 1 : (1 - min(1, dist*atten/radius))^exponent) * (decibel==0 ? 1 : 0.1^(0.1*decibel*f)).
    // Defaults below mirror Xonotic's shipped method 1 (radius 2400 / exponent 4) — a steep tail so distant
    // sounds go quiet — vs the Quake default (1200 / exponent 1) which is a too-flat linear ramp.
    private float _sndRadius = 2400f;     // snd_soundradius
    private float _sndExponent = 4f;      // snd_attenuation_exponent
    private float _sndDecibel = 0f;       // snd_attenuation_decibel

    /// <summary>Last known listener (camera) position in Godot space; the fallback when no camera is available
    /// this frame so a transient null doesn't silence or mis-place sounds.</summary>
    private Godot.Vector3 _lastListener;

    /// <summary>A looping sound auto-stops if it isn't refreshed (re-emitted) for this long — the safety net for an
    /// emitter that stops without an explicit stop (e.g. the player switches off the Arc mid-fire, so the server
    /// stops re-emitting the loop but never sends a stop). Generous vs the per-tick/per-frame re-emit cadence.</summary>
    private const float LoopKeepaliveTimeout = 0.5f;

    /// <summary>
    /// Resolves an <see cref="Entity.ModelIndex"/> / model name to a parsed <see cref="Md3Data"/> for the
    /// renderer. The host sets this (it knows the asset/precache table); when null, entities render as a
    /// placeholder box. Keeping it a delegate avoids a hard dependency on the asset pipeline here.
    /// </summary>
    public Func<Entity, Md3Data?>? ModelResolver { get; set; }

    /// <summary>
    /// The material facade (host-set to <c>AssetLoader.Assets</c>) used to texture models built from a
    /// <see cref="ModelResolver"/> result — the <see cref="ModelAnimator"/> morph, the single-frame
    /// <see cref="ModelLoader.BuildModel"/> snapshot, and vehicle bodies. Null → those surfaces render untextured.
    /// Also feeds the <see cref="EffectSystem"/> its particlefont atlas + effectinfo.txt loaders (so explosions,
    /// impacts and decals draw the real Xonotic sprites), wired whether this is set before or after _Ready.
    /// </summary>
    public AssetSystem? Assets
    {
        get => _assets;
        set
        {
            if (_assets != value)
                _onslaughtShieldMaterial = null;
            _assets = value;
            WireEffectAssets();
        }
    }
    private AssetSystem? _assets;
    private Material? _onslaughtShieldMaterial;

    /// <summary>Push the asset-backed texture/text loaders into the effect system so it can build the
    /// particlefont atlas and read effectinfo.txt from the mounted VFS. No-op until both Effects and Assets
    /// exist (the host sets Assets before AddChild, so this also runs from _Ready once Effects is created).</summary>
    private void WireEffectAssets()
    {
        if (Effects is null || _assets is null)
            return;
        Effects.TextureLoader = _assets.LoadTexture;
        Effects.VfsTextLoader = v =>
        {
            try { return _assets.Vfs.ReadText(v); }
            catch { return null; }
        };
        // The laser beam texture (particles/laserbeam.tga) resolves through the same asset pipeline; the
        // host may set Assets before OR after _Ready, so wire it from both sites (null until _Ready ran).
        if (Lasers is not null)
            Lasers.TextureLoader = _assets.LoadTexture;
        if (HookRope is not null)
            HookRope.TextureLoader = _assets.LoadTexture; // particles/hook_* (the chain picture)
    }

    /// <summary>
    /// Format-agnostic fallback model factory: builds a fully-textured, animated scene node for a non-player
    /// world entity of ANY model format (IQM/DPM/MD3) straight from the asset pipeline
    /// (<c>AssetLoader.LoadModel</c>). Tried after <see cref="ModelResolver"/> (the MD3-only, server-frame-driven
    /// path) returns null, so IQM/DPM props/items/monsters render their real model instead of a placeholder box.
    /// Host-wired; null → those entities fall back to the placeholder.
    /// </summary>
    public Func<Entity, Node3D?>? EntityModelFactory { get; set; }

    /// <summary>
    /// Host-wired raw-MD3 reader for the cosmetic add-on layer (<c>AssetLoader.LoadMd3</c>, cached). Used by the
    /// freezetag ice block / buff-carrier glow (<see cref="AttachedCosmeticModel"/>) to parse their <c>.md3</c>
    /// files. Null in headless/teardown → no cosmetic models resolve.
    /// </summary>
    public Func<string, Md3Data?>? CosmeticMd3Loader { get; set; }

    /// <summary>
    /// Host-wired format-agnostic model reader for the cosmetic add-on layer (<c>AssetLoader.LoadModel</c>,
    /// cached) — the IQM/DPM path for a non-MD3 cosmetic. Null in headless/teardown → those cosmetics don't draw.
    /// </summary>
    public Func<string, int, Node3D?>? CosmeticModelLoader { get; set; }

    /// <summary>
    /// Resolves a player entity to a skeletal <see cref="PlayerModel"/> (an IQM with the CPU upper/lower-body
    /// split + view-pitch aim). Tried before <see cref="ModelResolver"/>: when it returns non-null the entity
    /// renders as a posed skeleton; null falls through to the MD3 morph path / placeholder. The host wires it
    /// to the asset pipeline (<c>AssetLoader.LoadSkeletalModel</c>); null = no skeletal players.
    /// </summary>
    public Func<Entity, PlayerModel?>? PlayerModelResolver { get; set; }

    /// <summary>
    /// Resolves a sound sample path (QC <c>sound_str</c>, e.g. "weapons/rocket_impact") to a loadable Godot
    /// audio resource path (e.g. "res://sound/weapons/rocket_impact.ogg"). Host-provided; defaults to a
    /// res://sound/&lt;sample&gt;.ogg convention. Returning null/blank skips playback.
    /// </summary>
    public Func<string, string?>? SoundResolver { get; set; }

    /// <summary>
    /// Loads a sound sample straight to a decoded <see cref="AudioStream"/> from the mounted asset VFS
    /// (host-set to <c>AssetLoader.LoadSound</c>). This is the primary path — it reads the real Xonotic
    /// <c>sound/</c> tree out of the mounted content packs. When null (or it returns null) the code falls
    /// back to the <see cref="SoundResolver"/> <c>res://</c> path convention. Shared with the projectile
    /// and vehicle renderers so every positional cue resolves the same way.
    /// </summary>
    public Func<string, AudioStream?>? AudioLoader { get; set; }

    /// <summary>
    /// Resolves a networked entity's CURRENT Quake-space origin by its net id, so a LOOPING positional sound
    /// (Arc beam, vehicle engine) follows its emitter each frame (DP channel sounds track the entity). Host-wired
    /// to the net layer (local player → predicted origin; remotes → interpolated pose). Returns null when the id
    /// is unknown — the loop then holds its last position. Only looping sounds use it; one-shots fire at a fixed point.
    /// </summary>
    public Func<int, NVec3?>? EntityOriginResolver { get; set; }

    /// <summary>
    /// The client-side appearance context the CSQC <c>CSQCPlayer_ModelAppearance_Apply</c> FORCEMODEL/FORCECOLORS
    /// branch needs (csqcmodel_hooks.qc:141-327): which net id is the local player, the local player's team +
    /// gametype flags, and the local player number. Host-set (NetGame reads it from <see cref="ClientNet"/>);
    /// when null the force-model/force-color overrides are inert (the entity keeps its own model + networked
    /// colormap, the pre-T58 behavior). The fields mirror the QC globals of the same intent.
    /// </summary>
    public sealed class AppearanceContext
    {
        public int LocalNetId;       // QC: the local player's entnum (islocalplayer = entnum == this)
        public int MyTeam;           // QC myteam (1..4 in team modes; NUM_SPECTATOR=5 spectating; 0 none)
        public bool Teamplay;        // QC teamplay
        public bool Is1v1;           // QC gametype.m_1v1 (Duel)
        public int TeamCount;        // QC team_count (2 for the 2-team force-color gate)

        // QC cl_survival.qc NET_HANDLE(ENT_CLIENT_SURVIVALSTATUSES) + MUTATOR_HOOKFUNCTION(cl_surv,
        // ForcePlayercolors_Skip, CBC_ORDER_LAST): in Survival, once the client has received a status block (round
        // live/over), EVERY known player is recolored to the hardcoded survival palette — green prey / red hunter
        // — overriding scoreboard + player-model colors AND any cl_forceplayercolors (the hook runs LAST).
        public bool SurvivalActive;  // a Survival status block has been received (a round is live or just resolved)
        public System.Collections.Generic.HashSet<int>? SurvivalHunterIds; // net ids the client knows are hunters
    }

    // QC survival.qh: hardcoded survival colormap palette indices (the colormap is 1024 + index).
    private const int SurvColorPrey = 51;   // green
    private const int SurvColorHunter = 68; // red

    /// <summary>Host-set provider for the live <see cref="AppearanceContext"/> (read each frame). Null = no force
    /// model/colors (overrides inert). NetGame wires it; a pure demo leaves it null.</summary>
    public Func<AppearanceContext?>? AppearanceProvider { get; set; }

    /// <summary>[W14b LI3] Host-set accessor for the player render time (<see cref="ClientNet.PlayerRenderTime"/>)
    /// — the clock the networked <c>Entity.AnimActionTime</c> (the upper-body action start) is stamped on, so the
    /// torso-action overlay computes the right play phase (<c>now − start</c>). NetGame wires it; null (a pure demo /
    /// the smoke harness) uses the local locomotion and death clocks.</summary>
    public Func<float>? ServerTimeProvider { get; set; }

    /// <summary>
    /// Resolve a FORCED player model (QC <c>cl_forcemyplayermodel</c> / the <c>cl_forceplayermodels</c> →
    /// <c>_cl_playermodel</c> swap) to a render node for an entity: given the entity, the forced model NAME + skin,
    /// build the skeletal/MD3 node the same way <see cref="PlayerModelResolver"/>/<see cref="ModelResolver"/> would.
    /// The entity is passed so the async (streamed) build can validate staleness and re-attach via
    /// <see cref="RebuildEntityModel"/> when the forced parse settles (a forced skeletal model returns a placeholder
    /// shell immediately, exactly like <see cref="PlayerModelResolver"/>). Host-set (NetGame); null → no force-model
    /// swap (the entity keeps its own networked model). Returns null when the forced model can't be built (QC
    /// <c>fexists</c>-miss → keep own).
    /// </summary>
    public Func<Entity, string, int, Node3D?>? ForcedModelResolver { get; set; }

    // ---- delegate-style hooks (for net code that prefers Action wiring) ----
    public Action<string, NVec3, NVec3, int>? EffectHook;
    public Action<Entity>? EntityUpdateHook;
    public Action<Entity>? EntityRemoveHook;
    public Action<string, NVec3>? SoundHook;
    /// <summary>A boot of an animated player came down. Used for footprints.</summary>
    public Action<Entity, VortexArena.Engine.Simulation.Footfall>? FootfallHook;

    // =================================================================================================
    //  Setup
    // =================================================================================================

    private LightBudget _lightBudget = null!;
    private CoronaRenderer _coronas = null!;
    private WaterRenderer _water = null!;
    public WaterRenderer Water => _water;
    private FrustumProbe _frustumProbe = null!;
    private SpawnPointParticles _spawnPointFx = null!;

    public override void _Ready()
    {
        var weapons = new NativeWeaponFx { Name = "NativeWeaponFx" };
        AddChild(weapons);
        Effects = new EffectSystem { Name = "Effects", WeaponsFx = weapons };
        AddChild(Effects);
        Effects.Muzzles = Muzzles;
        // The host set Assets before AddChild (so before this _Ready), when Effects was still null; now that it
        // exists, push the particlefont/effectinfo loaders into it so the real sprites/decals are used.
        WireEffectAssets();

        // The cosmetic add-on layer (frozen ice block, held buff_* glow, nade spawn-loc marker). It builds its
        // models through the asset pipeline, which the host may set before OR after _Ready — so hand it a late-
        // bound accessor (() => _assets) rather than the current (possibly-null) value.
        _cosmetics = new CosmeticModelLayer(
            () => _assets,
            path => CosmeticMd3Loader?.Invoke(path),
            (path, skin) => CosmeticModelLoader?.Invoke(path, skin));

        Effects.Gibs.FindVictim = FindGibVictim;

        // Casing bounce sounds (Base Casing_Touch: brass*/casings* on touch at speed): route them through the
        // positional sound path at VOL_BASE on CH_SHOTS with ATTEN_LARGE (the DP atten value 1 → quieter/closer
        // falloff, since gain = (1 - min(1, dist*atten/radius))^exp). Matches sound(this, CH_SHOTS, s, VOL_BASE,
        // ATTEN_LARGE) in Casing_Touch.
        Effects.Casings.SoundHook = (sample, origin) => OnSound(sample, origin, 0.7f, 1f, /*CH_SHOTS auto*/ -4);

        Projectiles = new ProjectileRenderer { Name = "Projectiles", Effects = Effects };
        // Share the client's sound resolution so projectile fly-loops (rocket/electro/fireball) resolve the
        // same way positional sounds do (QC loopsound on the CSQC projectile).
        Projectiles.SoundResolver = ResolveSound;
        // Share the VFS audio loader so projectile fly-loops resolve from the mounted content packs too
        // (late-bound: the host sets AudioLoader after _Ready; ProjectileRenderer keeps the res:// fallback).
        Projectiles.AudioLoader = s => AudioLoader?.Invoke(s);
        Projectiles.DpAudioLoader = AudioLoader;
        AddChild(Projectiles);

        // The one shared Draw_CylindricLine primitive (cross-ribbon segment pool). Every beam/rope/line renderer
        // leases its segments from this single node, so the host MUST inject it into each consumer below — without
        // it Lasers/PortoPreview/the hook rope idle (they gate on a null Lines). Added first so the consumers can
        // reference it as they're built.
        CylindricLines = new CylindricLine { Name = "CylindricLines" };
        AddChild(CylindricLines);

        Beams = new BeamRenderer { Name = "Beams" };
        AddChild(Beams);
        // Let the effect system route beam-class effects (lightning/arc/laser) to the real beam renderer
        // instead of a particle burst (te_csqc_lightningarc).
        Effects.Beams = Beams;

        // T48 map-entity client renderers: misc_laser beams, func_pointparticles/func_sparks continuous
        // emitters, func_rain/func_snow weather. All self-driving ambient-facade scanners (the
        // TriggerTouch.Predict*Ambient pattern) — live on the listen-server/demo paths; a pure --connect
        // client has no entity facade (or BSP) yet, so they idle there (the established seam).
        Lasers = new LaserRenderer { Name = "Lasers", Effects = Effects, Lines = CylindricLines };
        if (_assets is not null)
            Lasers.TextureLoader = _assets.LoadTexture;
        AddChild(Lasers);
        // dynlight realtime light — the consumer DarkPlaces drives from the engine reading light_lev/color.
        // (N6) The light arbiter goes in FIRST: every light-owning system below registers with it on
        // creation, and Register() is a no-op until Instance exists.
        _lightBudget = new LightBudget { Name = "LightBudget" };
        AddChild(_lightBudget);

        DynamicLights = new DynamicLightRenderer { Name = "DynamicLights" };
        AddChild(DynamicLights);

        // (F5) r_fakeshadows - cheap projected ground blobs under players and pickups. Inert at the default
        // r_fakeshadows 0; ClientWorld/NetGame hands it the map grid so mode 1 can throw along the baked
        // light direction.
        FakeShadows = new FakeShadowRenderer { Name = "FakeShadows" };
        AddChild(FakeShadows);

        // Hidden live-tree parking root for pooled PlayerModel instances so deaths/respawns/corpses reuse
        // already-warmed skeletal meshes + Vulkan skinning buffers without mid-match stalls.
        _playerPoolRoot = new Node3D { Name = "PlayerModelPool", Visible = false };
        AddChild(_playerPoolRoot);

        // (F2) r_coronas - flares on lights that author one. On in every Xonotic preset, so this is
        // default-look parity rather than an extra; it stays inert until a light asks for a corona.
        _coronas = new CoronaRenderer { Name = "Coronas" };
        AddChild(_coronas);
        _water = new WaterRenderer { Name = "Water" };   // r_water: reflective and refractive water
        AddChild(_water);

        // (F9) r_motionblur - camera motion blur. A CanvasLayer, so it lives here beside the other client
        // render systems rather than in the HUD tree; NetGame hands it the camera.
        MotionBlur = new MotionBlurOverlay { Name = "MotionBlur" };
        AddChild(MotionBlur);

        // (F4/F7) .rtlights world lights. Inert until r_shadow_realtime_world 1, which is also where
        // Xonotic leaves it below the ultra preset.
        WorldLights = new WorldLightRenderer { Name = "WorldLights" };
        AddChild(WorldLights);
        MapEmitters = new MapParticleEmitters
        {
            Name = "MapEmitters",
            Effects = Effects,
            EmissionSound = (sample, origin, volume, attenuation) =>
                PlayRawSound(sample, origin, volume, attenuation, MapEmitterAmbientChannel, sourceNetId: 0, pitch: 1f),
        };
        AddChild(MapEmitters);

        // Spawn-point idle glow (CSQC Spawn_Draw, gated by cl_spawn_point_particles).
        _spawnPointFx = new SpawnPointParticles { Name = "SpawnPointFx", Effects = Effects };
        AddChild(_spawnPointFx);
        Weather = new WeatherSystem { Name = "Weather", ViewOriginProvider = () => ViewOrigin() };
        AddChild(Weather);

        // Porto aim-trajectory preview (Porto_Draw). Self-driving; idle until the host wires its providers and
        // the local player holds the porto in the non-default combined-shot mode (g_balance_porto_secondary 0).
        PortoPreview = new PortoTrajectoryPreview { Name = "PortoPreview", Lines = CylindricLines };
        AddChild(PortoPreview);

        // Grappling-hook rope (Draw_GrapplingHook). Inject the SAME shared CylindricLine pool the beam/line
        // renderers lease from — without it HookRopeRenderer gates on the null Lines and idles. Self-driving off
        // the ambient entity facade, exactly like Lasers/PortoPreview above (live on a listen host/demo).
        HookRope = new HookRopeRenderer { Name = "HookRope", Lines = CylindricLines };
        if (_assets is not null)
            HookRope.TextureLoader = _assets.LoadTexture;
        AddChild(HookRope);

        // r_debug_frustum_probe: logs any camera whose frustum Godot's light culler rejects. Inert at 0.
        _frustumProbe = new FrustumProbe { Name = "FrustumProbe" };
        AddChild(_frustumProbe);

        // Central C# frame pump for all 17 child renderers (exact tree order, zero per-child Godot _Process
        // native->managed crossings, and ticked AFTER cw.process closes so FrameProfiler stays non-overlapping).
        Effects.SetProcess(false);
        Projectiles.SetProcess(false);
        Lasers.SetProcess(false);
        _lightBudget.SetProcess(false);
        DynamicLights.SetProcess(false);
        FakeShadows.SetProcess(false);
        _coronas.SetProcess(false);
        _water.SetProcess(false);
        MotionBlur.SetProcess(false);
        WorldLights.SetProcess(false);
        MapEmitters.SetProcess(false);
        _spawnPointFx.SetProcess(false);
        Weather.SetProcess(false);
        PortoPreview.SetProcess(false);
        HookRope.SetProcess(false);
        _frustumProbe.SetProcess(false);

        // Mirror in-process effect emissions (server/local gameplay calling EffectEmitter.Emit) onto the
        // renderer. This is what makes a single-process demo show effects with no network layer present.
        EffectEmitter.Sink = new RenderSink(this, EffectEmitter.Sink);

        // Bind the Action hooks to the methods so either calling convention works for the net layer.
        EffectHook = (name, origin, vel, count) => OnEffect(name, origin, vel, count);
        EntityUpdateHook = OnEntityUpdate;
        EntityRemoveHook = OnEntityRemove;
        SoundHook = (s, o) => OnSound(s, o);
    }

    public override void _ExitTree()
    {
        WorldTint.ResetDebugLighting();
        // (perf 2026-08-03) Exact effectiveness of the per-entity PVS memo — see the counter note. A timing
        // A/B cannot resolve this optimization against the benchmark's run-to-run spread; the hit rate can,
        // and it is deterministic.
        long pvsTotal = _pvsTestsRun + _pvsTestsSaved;
        if (pvsTotal > 0)
            VortexArena.Common.Diagnostics.Log.Info(
                $"[perf] entity PVS tests: {_pvsTestsRun} run, {_pvsTestsSaved} skipped by memo "
                + $"({100.0 * _pvsTestsSaved / pvsTotal:F1}% of {pvsTotal} avoided BSP descents)");

        // Detach our sink so a torn-down client doesn't keep mirroring into freed nodes.
        if (EffectEmitter.Sink is RenderSink rs)
            EffectEmitter.Sink = rs.Inner;

        // Free every cosmetic add-on node the layer is still holding (ice blocks / buff glows / spawn-loc markers).
        _cosmetics?.Clear();

        // Drop the static item-tint material caches: their keys are PER-MAP Material instances (AssetSystem
        // shared surface materials), so carrying them across sessions pins every visited map's weapon-item
        // materials + tint/duotone duplicates (and their textures) for the process lifetime. The dropper
        // shirt/pants palette alone is up to 16×16 variants per source material. Rebuilt on demand next map.
        _itemTintVariants.Clear();
        _shaderTakesColormod.Clear();
        _itemDuotoneVariants.Clear();
        _weaponsByItemModel.Clear();

        // Same deterministic-disposal rule for any live per-entity ghost flat (see ReleaseItemFlat): on teardown
        // the entities are not individually removed, so sweep whatever CsqcState is still held.
        _playerPool.Clear();
        _pooledPlayerCount = 0;
        ReleaseNativeStaticBatches();
        foreach (CsqcState cs in _csqc.Values)
            ReleaseItemFlat(cs);
    }

    /// <summary>Park a freshly built &amp; GPU-warmed <see cref="PlayerModel"/> in the live pool during map load
    /// so initial spawns and corpses pop a ready node with zero placeholder flash or Vulkan buffer stall.</summary>
    internal void SeedPooledPlayerModel(PlayerModel pm)
    {
        if (!TryReturnPlayerModelToPool(pm) && GodotObject.IsInstanceValid(pm))
        {
            pm.ReleaseSkeleton();
            pm.QueueFree();
        }
    }

    /// <summary>Rent a pre-built, already-warmed <see cref="PlayerModel"/> matching <c>(model, skin)</c>, or null
    /// on pool miss.</summary>
    internal PlayerModel? TryRentPooledPlayerModel(string model, int skin, string shellName)
    {
        if (_playerPoolRoot is null || !GodotObject.IsInstanceValid(_playerPoolRoot) || _pooledPlayerCount <= 0)
            return null;
        string key = PlayerModel.MakePoolKey(model, skin);
        if (!_playerPool.TryGetValue(key, out Stack<PlayerModel>? stack))
            return null;
        while (stack.Count > 0)
        {
            PlayerModel pm = stack.Pop();
            _pooledPlayerCount--;
            if (!GodotObject.IsInstanceValid(pm) || !pm.CanPool)
                continue;
            pm.PreserveOnExitTree = true;
            if (pm.GetParent() is { } parent)
                parent.RemoveChild(pm);
            pm.PreserveOnExitTree = false;
            pm.PrepareForReuse(shellName);
            return pm;
        }
        return null;
    }

    private bool TryReturnPlayerModelToPool(PlayerModel pm)
    {
        if (_playerPoolRoot is null || !GodotObject.IsInstanceValid(_playerPoolRoot)
            || !pm.CanPool || _pooledPlayerCount >= MaxPooledPlayersTotal)
            return false;
        string key = pm.PoolKey!;
        if (!_playerPool.TryGetValue(key, out Stack<PlayerModel>? stack))
            _playerPool[key] = stack = new Stack<PlayerModel>(4);
        if (stack.Count >= MaxPooledPlayersPerKey)
            return false;
        pm.PrepareForPool(this);
        pm.PreserveOnExitTree = true;
        if (pm.GetParent() is { } parent)
            parent.RemoveChild(pm);
        _playerPoolRoot.AddChild(pm);
        pm.PreserveOnExitTree = false;
        stack.Push(pm);
        _pooledPlayerCount++;
        return true;
    }

    // =================================================================================================
    //  Public API — called by the networking layer
    // =================================================================================================

    /// <summary>The guns whose muzzles weapon effects start from and stay on. The host supplies their places.</summary>
    public MuzzleAnchors Muzzles { get; } = new();

    /// <summary>A networked particle effect fired at a point (Send_Effect). Names are EFFECT_* or effectinfo.
    /// <paramref name="shooter"/> names the gun that made it, if one did (see <see cref="MuzzleAnchors"/>).</summary>
    public void OnEffect(string name, NVec3 origin, NVec3 velocity = default, int count = 1, Color? color = null, ArcPath? path = null,
        int shooter = MuzzleAnchors.Nobody)
    {
        Effects.SpawnAtMuzzle(shooter, name, origin, velocity, count, color, path);
    }

    /// <summary>Effect fired from a decoded <see cref="EffectRequest"/> (the wire form).</summary>
    public void OnEffect(in EffectRequest request) => Effects.Spawn(request);

    /// <summary>
    /// A networked lightning arc between two Quake-space points (the TE_CSQC_ARC temp-entity: electro combo,
    /// Golem zaps, Tesla turret arcs). Draws the jagged crackling bolt; <paramref name="color"/> tints it.
    /// </summary>
    public void OnArc(NVec3 from, NVec3 to, Color? color = null) => Beams.Arc(from, to, color);

    /// <summary>A straight steady beam between two Quake-space points (rail / lightning trunk).</summary>
    public void OnBeam(NVec3 from, NVec3 to, Color? color = null) => Beams.Beam(from, to, color);

    /// <summary>
    /// An entity entered the client snapshot or changed. Routes projectiles to the
    /// <see cref="ProjectileRenderer"/> and everything else to an <see cref="EntityNode"/> (+ animator).
    /// Safe to call every snapshot for the same entity — it creates on first sight, updates thereafter.
    /// </summary>
    // (GC audit 2026-08-03) Per-entity vehicle-classification cache — see the note at the call site.
    // (perf 2026-11-19) The same entry also carries the projectile verdict. IsProjectile is up to 38
    // case-insensitive substring searches over the classname and the model path, and it ran for every entity
    // on every frame (4% of the main thread's managed time in a sampled capture) to reach an answer that,
    // like the vehicle kind, can only change when one of those two strings does.
    private struct VehicleKindCacheEntry { public string? Cls; public string? Model; public VehicleCatalog.VehicleKind Kind; public bool Projectile; }
    private readonly System.Collections.Generic.Dictionary<int, VehicleKindCacheEntry> _vehicleKindCache = new();
    private readonly System.Collections.Generic.Dictionary<int, VehicleCatalog.VehicleKind> _vehicleBuiltKind = new();

    private VehicleKindCacheEntry ClassifyCached(Entity e)
    {
        if (_vehicleKindCache.TryGetValue(e.Index, out VehicleKindCacheEntry c)
            && c.Cls == e.ClassName && c.Model == e.Model)
            return c;
        bool projectile = IsProjectile(e);
        // A projectile is routed before the vehicle test is reached, so its kind is never asked for.
        VehicleCatalog.VehicleKind kind = projectile
            ? VehicleCatalog.VehicleKind.None
            : VehicleCatalog.Classify(e.ClassName + " " + e.Model);
        c = new VehicleKindCacheEntry { Cls = e.ClassName, Model = e.Model, Kind = kind, Projectile = projectile };
        _vehicleKindCache[e.Index] = c;
        return c;
    }

    public void OnEntityUpdate(Entity entity) => OnEntityUpdate(entity, frameDriven: false);

    /// <summary>
    /// As <see cref="OnEntityUpdate(Entity)"/>, but when <paramref name="frameDriven"/> is true the entity's
    /// animation is driven by its networked <see cref="Entity.Frame"/> (CSQCMODEL_AUTOUPDATE) rather than the
    /// local movement-derived clip heuristic — used for networked remote players/monsters fed by the entity
    /// stream (see <c>ClientEntityView</c>). The flag takes effect when the model/animator is first attached.
    /// </summary>
    public void OnEntityUpdate(Entity entity, bool frameDriven)
    {
        if (entity is null || entity.IsFreed)
            return;

        if (frameDriven) _frameDriven.Add(entity.Index);
        else _frameDriven.Remove(entity.Index);

        VehicleKindCacheEntry kindOf = ClassifyCached(entity);
        if (kindOf.Projectile)
        {
            // If this net index previously held an EntityNode or VehicleVisuals, tear it down cleanly
            // before routing to ProjectileRenderer so stale visuals cannot linger alongside the projectile.
            if (_entityNodes.ContainsKey(entity.Index) || _vehicles.ContainsKey(entity.Index)
                || _animators.ContainsKey(entity.Index) || _playerModels.ContainsKey(entity.Index))
            {
                RemoveNonProjectileVisuals(entity.Index);
            }
            if (Projectiles.IsTracking(entity.Index)) Projectiles.OnUpdate(entity);
            else Projectiles.OnSpawn(entity);
            return;
        }

        // Vehicles get the dedicated visual driver (rotors/barrels/engine/gibs/heal-beam) instead of a plain
        // model node (Racer/Raptor/Spiderbot/Bumblebee — the bulk of the client vehicle TODOs).
        if (kindOf.Kind != VehicleCatalog.VehicleKind.None)
        {
            if (Projectiles.IsTracking(entity.Index))
                Projectiles.OnRemove(entity.Index, entity.Origin, null);
            if (_entityNodes.ContainsKey(entity.Index) || _animators.ContainsKey(entity.Index) || _playerModels.ContainsKey(entity.Index))
                RemoveEntityNodeVisuals(entity.Index);
            UpdateVehicle(entity, kindOf.Kind);
            return;
        }

        // Non-projectile, non-vehicle: cleanly drop any prior ProjectileRenderer or VehicleVisuals tenant
        // on this index before updating/creating the EntityNode.
        if (Projectiles.IsTracking(entity.Index))
            Projectiles.OnRemove(entity.Index, entity.Origin, null);
        if (_vehicles.Remove(entity.Index, out VehicleVisuals? staleVeh))
        {
            _vehicleBuiltKind.Remove(entity.Index);
            if (GodotObject.IsInstanceValid(staleVeh))
                staleVeh.QueueFree();
        }

        // Non-projectile: ensure an EntityNode exists and is bound; it syncs origin/yaw each frame itself.
        if (!_entityNodes.TryGetValue(entity.Index, out EntityNode? node))
        {
            node = new EntityNode { Name = $"ent#{entity.Index}_{Safe(entity.ClassName)}" };
            AddChild(node);
            node.SetProcess(false); // R1: ClientWorld drives DriveSync centrally; kill the per-node _Process callback
            node.Bind(entity);
            _entityNodes[entity.Index] = node;

            TryAttachModel(entity, node);
        }
        else
        {
            node.Entity = entity;
            // If an existing EntityNode sees its entity's Model (or Skin) differ from what was built,
            // trigger a clean rebuild so reused slots or in-place swaps never keep a stale mesh.
            string curModel = entity.Model ?? "";
            int curSkin = (int)entity.Skin;
            if (!string.Equals(node.BuiltModel, curModel, StringComparison.Ordinal) || node.BuiltSkin != curSkin)
                RebuildEntityModel(entity);
        }

        // Drive animation from the entity's frame/movement if it has an animator.
        UpdateAnimatorState(entity);
    }

    private void RemoveEntityNodeVisuals(int index)
    {
        if (_csqc.Remove(index, out CsqcState? cs))
        {
            ReleaseStaticBatchParts(cs);
            Entity? stopEntity = cs.Effects.LoopChannel != 0 && Api.Services?.Sound is not null
                ? new Entity { Index = index }
                : null;
            CsqcModelEffects.Release(stopEntity!, cs.Effects, Api.Services?.Sound);
            ReleaseItemFlat(cs);
        }
        _cosmetics?.Remove(index);
        if (_animators.Remove(index, out ModelAnimator? anim) && GodotObject.IsInstanceValid(anim))
            anim.QueueFree();
        if (_playerModels.Remove(index, out PlayerModel? pm) && GodotObject.IsInstanceValid(pm))
        {
            if (!TryReturnPlayerModelToPool(pm))
            {
                pm.ReleaseSkeleton();
                pm.QueueFree();
            }
        }
        if (_entityNodes.Remove(index, out EntityNode? node) && GodotObject.IsInstanceValid(node))
            node.QueueFree();
    }

    private void RemoveNonProjectileVisuals(int index)
    {
        RemoveEntityNodeVisuals(index);
        if (_vehicles.Remove(index, out VehicleVisuals? veh))
        {
            _vehicleBuiltKind.Remove(index);
            if (GodotObject.IsInstanceValid(veh))
                veh.QueueFree();
        }
    }

    /// <summary>An entity left the snapshot / was freed. Tears down its visual(s).</summary>
    public void OnEntityRemove(Entity entity)
    {
        if (entity is null)
            return;
        OnEntityRemove(entity.Index, entity.Origin);
    }

    /// <summary>Remove by index (the net layer may only have the id by the time it's culled).</summary>
    public void OnEntityRemove(int index, NVec3 lastOrigin = default, string? impactEffect = null)
    {
        _attachedDamage.Remove(index);
        _frameDriven.Remove(index);
        _graceHidden.Remove(index); // a net id is reusable — a stale grace mark would start the next tenant hidden
        _vehicleKindCache.Remove(index);
        _vehicleBuiltKind.Remove(index);
        StopLoopsForEntity(index); // end any looping sounds this entity emitted (Arc beam, vehicle engine)

        // Tear down the CSQC-model effect state (stop the jetpack loop, free the dynamic light).
        if (_csqc.Remove(index, out CsqcState? cs))
        {
            ReleaseStaticBatchParts(cs);
            // Only construct the throwaway sound-stop entity when a looping channel is actually active;
            // non-looping entities still free their lights without allocating a fresh Entity per removal.
            Entity? stopEntity = cs.Effects.LoopChannel != 0 && Api.Services?.Sound is not null
                ? new Entity { Index = index }
                : null;
            CsqcModelEffects.Release(stopEntity!, cs.Effects, Api.Services?.Sound);
            ReleaseItemFlat(cs);
        }

        if (Projectiles.IsTracking(index))
            Projectiles.OnRemove(index, lastOrigin, impactEffect);

        _cosmetics?.Remove(index); // free any cosmetic add-on (ice block / buff glow / spawn-loc marker) for this entity

        if (_animators.Remove(index, out ModelAnimator? anim) && GodotObject.IsInstanceValid(anim))
            anim.QueueFree();

        if (_playerModels.Remove(index, out PlayerModel? pm) && GodotObject.IsInstanceValid(pm))
        {
            if (!TryReturnPlayerModelToPool(pm))
            {
                pm.ReleaseSkeleton(); // skel_delete on the CPU poser
                pm.QueueFree();
            }
        }

        if (_vehicles.Remove(index, out VehicleVisuals? veh) && GodotObject.IsInstanceValid(veh))
        {
            // Trigger the death gibs/explosion on removal, then let the driver self-free after they settle.
            veh.Apply(new VehicleVisuals.State { Alive = false }, 0f);
        }

        if (_entityNodes.Remove(index, out EntityNode? node) && GodotObject.IsInstanceValid(node))
            node.QueueFree();
    }

    /// <summary>
    /// [crash fix 2026-07-26] Hide/show an entity's render nodes WITHOUT tearing them down — the
    /// PVS-flicker grace window (ClientEntityView.CullDeparted) parks a briefly-unseen entity here
    /// instead of destroying it: a full teardown+rebuild per PVS boundary crossing was churning
    /// ~5-10 mesh/material RIDs per second into the .NET finalizer thread, whose concurrent
    /// RenderingServer::free calls race the main thread's surface updates (the 0xC0000374 mid-session
    /// heap corruption). No-op for ids with no render state.
    /// </summary>
    public void SetEntityHidden(int index, bool hidden)
    {
        // The grace set is consulted by the per-frame player pass — without it, that pass's
        // first-person visibility toggle force-shows a PVS-hidden player model every frame,
        // making the hide half of this mechanism a no-op for players.
        if (hidden)
        {
            _graceHidden.Add(index);
            _attachedDamage.Remove(index);
        }
        else _graceHidden.Remove(index);
        if (_animators.TryGetValue(index, out ModelAnimator? anim) && GodotObject.IsInstanceValid(anim))
            anim.Visible = !hidden;
        if (_playerModels.TryGetValue(index, out PlayerModel? pm) && GodotObject.IsInstanceValid(pm))
            pm.Visible = !hidden;
        if (_entityNodes.TryGetValue(index, out EntityNode? node) && GodotObject.IsInstanceValid(node))
            node.SetGameplayVisible(!hidden);
    }

    // Ids currently parked hidden by the PVS-flicker grace window (see SetEntityHidden).
    private readonly System.Collections.Generic.HashSet<int> _graceHidden = new();

    /// <summary>
    /// The Godot node a child should attach to in order to track entity <paramref name="ownerIndex"/> at the
    /// named model tag (QC <c>setattachment(weapon, player, "tag_weapon")</c>) — the owner's
    /// <see cref="ModelAnimator"/> tag <see cref="Marker3D"/> when present (so the attachment follows the
    /// animation), else the owner's animator/entity root, else null when the owner isn't rendered yet. Used by
    /// the weapon view-entity renderer to hang a remote player's held weapon off their hand.
    /// </summary>
    public Node3D? GetAttachmentMarker(int ownerIndex, string tagName)
    {
        // QW1: a skeletal player (the primary player path) exposes the resolved weapon bone as a tracked
        // "tag_weapon" marker — return it FIRST so the held weapon attaches to the HAND bone, not the body root.
        // When the weapon bone is unresolved (TagWeaponMarker null) fall through to the old animator/entity-root
        // behavior below.
        if (_playerModels.TryGetValue(ownerIndex, out PlayerModel? pm) && GodotObject.IsInstanceValid(pm))
        {
            Node3D? tag = pm.TagWeaponMarker;
            if (tag is not null && GodotObject.IsInstanceValid(tag))
                return tag;
        }
        if (_animators.TryGetValue(ownerIndex, out ModelAnimator? anim) && GodotObject.IsInstanceValid(anim))
        {
            Marker3D? m = string.IsNullOrEmpty(tagName) ? null : anim.GetTag(tagName);
            return m ?? (Node3D)anim;
        }
        if (_entityNodes.TryGetValue(ownerIndex, out EntityNode? node) && GodotObject.IsInstanceValid(node))
            return node;
        return null;
    }

    internal bool DrivesWeaponSwitch(int ownerIndex) =>
        _playerModels.TryGetValue(ownerIndex, out var player) && GodotObject.IsInstanceValid(player)
        && player.DrivesWeaponSwitch;

    /// <summary>Invalidate the cached mesh list for <paramref name="entityIndex"/> so newly attached or swapped
    /// child models (such as a third-person held weapon under <c>tag_weapon</c>) join the lighting, tint, and
    /// warpzone-split mesh passes on the next frame.</summary>
    public void InvalidateEntityMeshCache(int entityIndex)
    {
        if (_entityNodes.TryGetValue(entityIndex, out EntityNode? en))
            en.BumpModelGeneration();
        if (_csqc.TryGetValue(entityIndex, out CsqcState? st))
        {
            CsqcModelEffects.InvalidateMeshCache(st.Effects);
            st.LightProbe.Valid = false;
            st.Rim.Valid = false;
            st.ItemTintSpecValid = false;
            st.StaticBatchChecked = false;
        }
    }

    /// <summary>
    /// Dispose an entity's per-entity dark-ghost flat material DETERMINISTICALLY. Dropping the CsqcState
    /// without this leaves the material to the .NET finalizer thread, whose RenderingServer::free races the
    /// main thread's renderer work — the 0xC0000374 heap-corruption class documented in SharedMeshCache.
    /// It is a per-ENTITY material (see CsqcState.ItemFlatMat), so every picked-up item that later leaves the
    /// PVS would orphan one: a steady drip on any populated map, not a one-off.
    /// </summary>
    private static void ReleaseItemFlat(CsqcState cs)
    {
        if (cs.ItemFlatMat is null)
            return;
        cs.ItemFlatMat.Dispose();
        cs.ItemFlatMat = null;
    }

    /// <summary>
    /// Tear down the entity's model visual(s) and re-run the attach. Used when an ASYNC player-model resolve
    /// settles on a different outcome than first assumed (the streamed parse found a non-skeletal model → fall
    /// back to the MD3/static path) or the entity's model changed while a resolve was in flight. The node
    /// survives; the freed model children invalidate the cached csqc mesh list on the next effects pass.
    /// </summary>
    public void RebuildEntityModel(Entity entity)
    {
        if (entity is null || entity.IsFreed)
            return;
        if (!_entityNodes.TryGetValue(entity.Index, out EntityNode? node) || !GodotObject.IsInstanceValid(node))
            return;

        // Release the per-entity render state exactly like OnEntityRemove, but keep the node.
        _vehicleKindCache.Remove(entity.Index);
        if (_csqc.Remove(entity.Index, out CsqcState? cs))
        {
            ReleaseStaticBatchParts(cs);
            CsqcModelEffects.Release(entity, cs.Effects, Api.Services?.Sound);
            ReleaseItemFlat(cs);
        }
        _cosmetics?.Remove(entity.Index);
        _animators.Remove(entity.Index);
        if (_playerModels.Remove(entity.Index, out PlayerModel? pm) && GodotObject.IsInstanceValid(pm))
        {
            if (!TryReturnPlayerModelToPool(pm))
                pm.ReleaseSkeleton(); // the node itself is swept below
        }

        foreach (Node child in node.GetChildren())
        {
            node.RemoveChild(child);
            child.QueueFree();
        }

        node.ForceSync();
        TryAttachModel(entity, node);
    }

    /// <summary>
    /// Run the appearance pass (colormap/forcecolors tint) for one entity NOW — a model whose meshes were
    /// built after the attach (the streamed player-model path) would otherwise render a frame untinted before
    /// the per-frame <c>DriveCsqcModelHooks</c> pass reaches it.
    /// </summary>
    public void SeedAppearance(Entity entity)
    {
        if (entity is null || entity.IsFreed)
            return;
        if (!_entityNodes.TryGetValue(entity.Index, out EntityNode? node) || !GodotObject.IsInstanceValid(node))
            return;
        ModelTint.ApplyAppearance(node, ResolveForcedColormap(entity), isDead: false, deathTime: 0f, isRespawnGhost: false);
    }

    /// <summary>Resolve a model for a networked entity via the host's <see cref="ModelResolver"/> (or null).</summary>
    public VortexArena.Formats.Md3.Md3Data? ResolveModel(Entity e) => ModelResolver?.Invoke(e);

    /// <summary>The node networked render children (e.g. weapon view-entities) parent under when unattached.</summary>
    public Node3D RenderRoot => this;

    /// <summary>
    /// A positional sound event at a point (QC sound() on an entity, networked to the client). Resolves the
    /// sample to a Godot audio resource and plays it spatially. <paramref name="sample"/> is the bare path
    /// (QC <c>sound_str</c>) or a registered <see cref="GameSound.NetName"/>. When the channel is a positive
    /// SINGLE channel and the emitter has a valid net id, a new play replaces (stops) the previous sound on
    /// that (entity, channel) key — DP's CH_*_SINGLE semantic. Auto/negative channels always stack.
    /// </summary>
    public void OnSound(string sample, NVec3 origin, float volume = 1f, float attenuation = 0.5f,
        int channel = 0, int sourceNetId = 0, float pitch = 1f)
    {
        GameSound? reg = Sounds.ByName(sample);
        string bare = reg?.Sample ?? sample;
        if (reg is not null) { volume = reg.Volume; }
        PlayRawSound(bare, origin, volume, attenuation, channel, sourceNetId, pitch);
    }

    // Map emitters supply a sample path and their own map-authored volume. They play at a fixed
    // world position on the stacking CH_AMBIENT, with no server entity or sound packet involved.
    private const int MapEmitterAmbientChannel = -(int)SoundChannel.AmbientSingle;

    private void PlayRawSound(string bare, NVec3 origin, float volume, float attenuation,
        int channel, int sourceNetId, float pitch)
    {
        // snd_darkplaces 1: a channel of DarkPlaces' mixer (ClientWorld.DpSound.cs). What follows is the
        // previous engine-node path, kept for one release behind snd_darkplaces 0.
        if (VortexArena.Game.Audio.DpNative.Active && DpStartSound(bare, origin, volume, attenuation, channel, sourceNetId, pitch))
            return;

        if (_dpFocusGuard.ShouldSuppress(bare, Time.GetTicksMsec() / 1000.0, isLooping: false)) // capture-audit: OS window focus-mute guard; capture disables idle-mute
            return;

        AudioStream? stream = LoadStream(bare);
        if (stream is null)
            return;

        string bus = BusForChannel(channel);
        bool isSingle = channel > 0 && sourceNetId > 0;

        if (isSingle)
        {
            var key = (sourceNetId, channel);
            if (_singleChannelPlayers.TryGetValue(key, out AudioStreamPlayer3D? prev)
                && GodotObject.IsInstanceValid(prev) && prev.Playing)
                prev.Stop();
            _singleChannelPlayers[key] = StartOneShot(stream, bus, origin, volume, attenuation, pitch, sourceNetId);
        }
        else
        {
            StartOneShot(stream, bus, origin, volume, attenuation, pitch, sourceNetId);
        }
    }

    private void StopNonLoopingOneShots()
    {
        for (int i = 0; i < _activeOneShots.Count; i++)
        {
            AudioStreamPlayer3D player = _activeOneShots[i].Player;
            if (GodotObject.IsInstanceValid(player) && player.Playing)
                player.Stop();
        }
        _activeOneShots.Clear();
        _singleChannelPlayers.Clear();
    }

    internal NVec3 WarpzoneSoundOrigin(NVec3 origin, NVec3 listenerQuake)
        => WarpzoneView.ClosestSoundOrigin(MapWarpzones ?? WarpzoneTrace.AmbientManager, listenerQuake, origin);

    /// <summary>Rent, configure and play a one-shot positional player and register it in <see cref="_activeOneShots"/>
    /// so it is re-spatialized each frame (<see cref="DriveOneShots"/>): it FOLLOWS its emitter when the record has
    /// a valid net id — DP attaches a sound to the entity so it tracks the moving emitter instead of being stranded
    /// at the firing point — and its DP distance volume is updated as the listener moves.</summary>
    private AudioStreamPlayer3D StartOneShot(AudioStream stream, string bus, NVec3 origin,
        float volume, float attenuation, float pitch, int sourceNetId)
    {
        Godot.Vector3 listener = ListenerPos();
        AudioStreamPlayer3D player = RentAudioPlayer();
        player.Stream = stream;
        player.Bus = bus;
        // ATTEN_NONE: play centered on the listener (DP plays these non-spatialized); else at the emit point
        // (mapped through any linked map warpzone when the portal path is shorter than world distance).
        NVec3 soundOrigin = attenuation > 0f && _dpSceneOrigins is null
            ? WarpzoneSoundOrigin(origin, Coords.ToQuake(listener))
            : origin;
        player.GlobalPosition = attenuation <= 0f ? listener : Coords.ToGodot(soundOrigin);
        player.PitchScale = pitch;
        SetSpatialVolume(player, volume, attenuation, listener); // initial DP-attenuated volume (no 1-frame blast)
        player.Play();

        // A pooled player may still be registered from a previous sound — drop that stale entry before re-adding,
        // so one sound can't be dragged around / re-volumed by a prior emitter's tracking.
        for (int i = _activeOneShots.Count - 1; i >= 0; i--)
            if (_activeOneShots[i].Player == player)
                _activeOneShots.RemoveAt(i);
        _activeOneShots.Add(new ActiveOneShot
        {
            Player = player, NetId = sourceNetId, BaseVolume = volume, Attenuation = attenuation,
        });
        return player;
    }

    // (R18) Cache the active Camera3D per process-frame. ListenerPos + ViewOrigin each resolve it (and ListenerPos
    // is called again per looping sound), and GetViewport().GetCamera3D() is two marshalled crossings each call.
    // Keyed on the frame counter so a camera from a prior frame is never returned stale.
    private ulong _camFrame = ulong.MaxValue;
    private Camera3D? _camThisFrame;

    private Camera3D? FrameCamera()
    {
        ulong f = Godot.Engine.GetProcessFrames();
        if (f != _camFrame)
        {
            Camera3D? cam = GetViewport()?.GetCamera3D();
            _camThisFrame = cam is not null && GodotObject.IsInstanceValid(cam) ? cam : null;
            _camFrame = f;
        }
        return _camThisFrame;
    }

    private AudioListener3D? _mirrorEars;

    /// <summary><c>v_flipped</c> with the engine's own sound nodes: listen from the camera with left and right swapped.
    /// The DarkPlaces mixer gets the same from <see cref="DpListenerNow"/>.</summary>
    private void MirrorEars()
    {
        if (!ViewMirror.Active || VortexArena.Game.Audio.DpNative.Active || FrameCamera() is not { } cam)
        {
            _mirrorEars?.QueueFree(); // the camera listens again
            _mirrorEars = null;
            return;
        }
        if (_mirrorEars is null)
        {
            AddChild(_mirrorEars = new AudioListener3D { Name = "MirrorEars" });
            _mirrorEars.MakeCurrent();
        }
        Transform3D at = cam.GlobalTransform;
        at.Basis.X = -at.Basis.X;
        _mirrorEars.GlobalTransform = at;
    }

    /// <summary>The current listener position (the active <see cref="Camera3D"/>, which IS Godot's audio listener)
    /// in Godot space; falls back to the last known position when no camera is available this frame.</summary>
    private Godot.Vector3 ListenerPos()
    {
        if (_dpSceneListener is { } scripted) return Coords.ToGodot(scripted.Origin);   // a test scene's ears
        Camera3D? cam = FrameCamera();
        if (cam is not null)
            _lastListener = cam.GlobalPosition;
        return _lastListener;
    }

    /// <summary>DP distance gain (snd_main.c SND_Spatialize): the exponent term — <c>(1 - min(1, f))^exponent</c>,
    /// f = dist·atten/radius — times the optional decibel term — <c>0.1^(0.1·decibel·f)</c>. With the shipped
    /// exponent 4 the curve has a steep tail so distant sounds go quiet; exponent 1 is the flat Quake linear ramp;
    /// the decibel method (exponent 0, decibel&gt;0) is a pure dB falloff with no hard cutoff. ATTEN_NONE (≤0) is
    /// full everywhere.</summary>
    private float DpDistanceGain(float distance, float attenuation)
    {
        if (attenuation <= 0f)
            return 1f;
        float radius = _sndRadius > 0f ? _sndRadius : 2400f;
        float f = distance * (attenuation / radius); // DP: dist * distfade, distfade = atten/soundradius
        float g = _sndExponent == 0f ? 1f : Mathf.Pow(Mathf.Max(0f, 1f - Mathf.Min(1f, f)), _sndExponent);
        if (_sndDecibel != 0f)
            g *= Mathf.Pow(0.1f, 0.1f * _sndDecibel * f);
        return g;
    }

    /// <summary>Apply the DP distance attenuation to a 3D player relative to <paramref name="listener"/>, scaling
    /// its pre-attenuation <paramref name="baseVolume"/>. Godot's own attenuation model is DISABLED on these
    /// players (see <see cref="RentAudioPlayer"/>/<see cref="CreateLoop"/>), so this is the sole volume curve —
    /// it reproduces DP's falloff instead of Godot's steep inverse-distance one. Panning still comes from the
    /// player's 3D position relative to the listener.</summary>
    private void SetSpatialVolume(AudioStreamPlayer3D player, float baseVolume, float attenuation, Godot.Vector3 listener)
    {
        SetSpatialVolume(player, baseVolume, attenuation, listener, player.GlobalPosition);
    }

    /// <summary>As above, but with the emitter position already in hand — the per-frame drives just wrote or
    /// read it, and <c>GlobalPosition</c> is a marshalled native read (perf 2026-08-03: ~5 interop crossings
    /// per live sound per frame, 150-300/frame in a firefight). The dB write is change-gated at 0.25 dB, which
    /// is well under audible: re-writing an unchanged volume is pure interop.</summary>
    private void SetSpatialVolume(AudioStreamPlayer3D player, float baseVolume, float attenuation,
        Godot.Vector3 listener, Godot.Vector3 emitterPos)
    {
        float dist = emitterPos.DistanceTo(listener);
        float gain = Mathf.Clamp(baseVolume, 0f, 1f) * DpDistanceGain(dist, attenuation);
        float db = gain <= 0.0008f ? -80f : Mathf.LinearToDb(gain); // -80 dB ≈ silent
        if (Mathf.Abs(player.VolumeDb - db) >= 0.25f)
            player.VolumeDb = db;
    }

    /// <summary>
    /// Map a <see cref="SoundChannel"/> value to the corresponding Godot audio bus name. Provides per-channel
    /// volume control (QC <c>snd_channel&lt;N&gt;volume</c> → dedicated buses created by <c>ClientSettings</c>).
    /// </summary>
    private static string BusForChannel(int channel) =>
        VortexArena.Engine.Audio.AudioBusVolumes.BusForChannel(channel);

    /// <summary>
    /// Start (or refresh, or replace) a LOOPING positional sound keyed by (<paramref name="netId"/>,
    /// <paramref name="channel"/>) — DP <c>loopsound</c> on an entity+channel (the Arc beam, vehicle engines).
    /// Idempotent on re-emit: if the SAME sample is already looping on that key, this only refreshes its spatial
    /// params + keepalive and does NOT restart it — so a continuous emitter (the Arc) can call it every
    /// weapon-think without audible stacking. A DIFFERENT sample on the key replaces the old loop. The source
    /// then follows its emitter each frame via <see cref="EntityOriginResolver"/>.
    /// </summary>
    public void OnLoopingSound(int netId, int channel, string sample, NVec3 origin, float volume = 1f, float attenuation = 1f)
    {
        if (string.IsNullOrEmpty(sample))
            return;

        // Allow either a registered sound name or a raw sample path (same resolution as the one-shot OnSound).
        GameSound? reg = Sounds.ByName(sample);
        string bare = reg?.Sample ?? sample;
        if (reg is not null) volume = reg.Volume;

        if (VortexArena.Game.Audio.DpNative.Active && DpStartLoop(netId, channel, bare, origin, volume, attenuation))
            return;

        var key = (netId, channel);
        if (_loopingSounds.TryGetValue(key, out LoopingSound? existing) && GodotObject.IsInstanceValid(existing.Player))
        {
            if (existing.Sample == bare)
            {
                // Same loop already playing on this (entity, channel): refresh, don't restart (idempotent re-emit).
                existing.SilentTime = 0f;
                ApplyLoopSpatial(existing, origin, volume, attenuation, ListenerPos());
                return;
            }
            DestroyLoop(existing);          // a different sample on the key → replace
            _loopingSounds.Remove(key);
        }

        AudioStream? stream = LoadStream(bare);
        if (stream is null)
            return;

        LoopingSound ls = CreateLoop(netId, channel, stream, bare);
        ApplyLoopSpatial(ls, origin, volume, attenuation, ListenerPos());
        _loopingSounds[key] = ls;
    }

    /// <summary>
    /// Stop the sound on (<paramref name="netId"/>, <paramref name="channel"/>) — DP
    /// <c>sound(e, ch, SND_Null)</c>.
    /// </summary>
    public void OnStopSound(int netId, int channel)
    {
        if (VortexArena.Game.Audio.DpNative.Active) DpStopSound(netId, channel);
        if (_loopingSounds.Remove((netId, channel), out LoopingSound? ls))
            DestroyLoop(ls);
        if (_singleChannelPlayers.Remove((netId, channel), out var oneShot)
            && GodotObject.IsInstanceValid(oneShot))
            oneShot.Stop();
    }

    /// <summary>Build a dedicated looping <see cref="AudioStreamPlayer3D"/> for a (netId, channel) loop (NOT pooled —
    /// the one-shot pool would cut it off). Ogg/MP3 loop natively; other types re-trigger on <c>Finished</c>.</summary>
    private LoopingSound CreateLoop(int netId, int channel, AudioStream stream, string sample)
    {
        AudioStream looping = AudioLoop.MakeLooping(stream, out bool nativeLoop);
        var player = new AudioStreamPlayer3D
        {
            Name = $"loop_{netId}_{channel}",
            Bus = BusForChannel(channel),
            Stream = looping,
            // Godot attenuation off — the DP linear curve is applied each frame in DriveLoopingSounds.
            AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.Disabled,
            MaxDistance = 0f,
            AttenuationFilterCutoffHz = 20500f, // disable Godot's distance low-pass (DP has none)
        };
        var ls = new LoopingSound { Player = player, Sample = sample };
        AddChild(player);
        if (!nativeLoop)
            // WAV / no native loop flag: re-trigger on end while this entry is still the live loop on its key.
            player.Finished += () => { if (ls.Alive && GodotObject.IsInstanceValid(player)) player.Play(); };
        player.Play();
        return ls;
    }

    private static void DestroyLoop(LoopingSound ls)
    {
        ls.Alive = false; // the Finished re-play handler (if any) goes inert
        if (GodotObject.IsInstanceValid(ls.Player))
        {
            ls.Player.Stop();
            ls.Player.QueueFree();
        }
    }

    /// <summary>Place + tune a looping source (mirrors the one-shot spatialization in <see cref="StartOneShot"/>):
    /// store the base volume/attenuation for the per-frame DP falloff and set the initial position + volume.</summary>
    private void ApplyLoopSpatial(LoopingSound ls, NVec3 origin, float volume, float attenuation, Godot.Vector3 listener)
    {
        ls.BaseVolume = volume;
        ls.Attenuation = attenuation;
        ls.Player.GlobalPosition = attenuation <= 0f ? listener : Coords.ToGodot(origin);
        SetSpatialVolume(ls.Player, volume, attenuation, listener);
    }

    /// <summary>Follow each looping source to its emitter's current position and age its keepalive; auto-stop a loop
    /// not refreshed for <see cref="LoopKeepaliveTimeout"/> (its emitter stopped without an explicit stop).</summary>
    private void DriveLoopingSounds(float delta, Godot.Vector3 listener)
    {
        if (_loopingSounds.Count == 0)
            return;

        _loopScratch.Clear();
        foreach (var kv in _loopingSounds)
        {
            LoopingSound ls = kv.Value;
            if (!GodotObject.IsInstanceValid(ls.Player))
            {
                _loopScratch.Add(kv.Key);
                continue;
            }
            ls.SilentTime += delta * ClientRenderTime.LoopKeepaliveScale; // [T78] a paused replay holds its loops
            if (ls.SilentTime > LoopKeepaliveTimeout)
            {
                _loopScratch.Add(kv.Key);
                continue;
            }
            // ATTEN_NONE → centered on the listener; else follow the emitter (local player → predicted eye;
            // remotes → interpolated pose). Then re-apply the DP distance falloff.
            if (ls.Attenuation <= 0f)
                ls.Player.GlobalPosition = listener;
            else if (EntityOriginResolver?.Invoke(kv.Key.netId) is { } pos)
                ls.Player.GlobalPosition = Coords.ToGodot(pos);
            SetSpatialVolume(ls.Player, ls.BaseVolume, ls.Attenuation, listener);
        }
        for (int i = 0; i < _loopScratch.Count; i++)
            if (_loopingSounds.Remove(_loopScratch[i], out LoopingSound? dead))
                DestroyLoop(dead);
    }

    /// <summary>Each frame, for every live one-shot: follow its emitter (so a sound tracks the entity that made it
    /// rather than being stranded where it started) and re-apply the DP distance attenuation relative to the
    /// listener (so a fixed-point impact gets quieter/louder as YOU move toward or away from it — Godot's own
    /// attenuation is disabled). Prune entries whose player has finished or been recycled.</summary>
    private void DriveOneShots(Godot.Vector3 listener)
    {
        for (int i = _activeOneShots.Count - 1; i >= 0; i--)
        {
            ActiveOneShot a = _activeOneShots[i];
            if (!GodotObject.IsInstanceValid(a.Player) || !a.Player.Playing)
            {
                _activeOneShots.RemoveAt(i);
                continue;
            }
            // Track the emitter position we know locally so the volume math needs no GlobalPosition READ, and
            // skip the position WRITE when it hasn't moved (a fixed-point one-shot never moves at all).
            Godot.Vector3 emitter;
            if (a.Attenuation <= 0f)
                emitter = listener;                                  // ATTEN_NONE: stay centered
            else if (a.NetId > 0 && EntityOriginResolver?.Invoke(a.NetId) is { } pos)
                emitter = Coords.ToGodot(pos);                       // follow the emitter
            else
                emitter = a.LastPos ?? a.Player.GlobalPosition;      // fixed point: read once, then reuse
            if (a.LastPos is not { } last || last.DistanceSquaredTo(emitter) > 0.0001f)
            {
                a.Player.GlobalPosition = emitter;
                a.LastPos = emitter;
                _activeOneShots[i] = a;   // ActiveOneShot is a STRUCT — store the memo back into the list
            }
            SetSpatialVolume(a.Player, a.BaseVolume, a.Attenuation, listener, emitter);
        }
    }

    /// <summary>Stop every looping sound emitted by <paramref name="netId"/> (any channel) — the emitter left the
    /// snapshot / was removed, so its loops (Arc beam, vehicle engine) must end even without an explicit stop.</summary>
    private void StopLoopsForEntity(int netId)
    {
        if (VortexArena.Game.Audio.DpNative.Active) DpStopLoopsForEntity(netId);
        if (_loopingSounds.Count == 0 && _singleChannelPlayers.Count == 0)
            return;

        _loopScratch.Clear();
        foreach (var kv in _loopingSounds)
            if (kv.Key.netId == netId)
                _loopScratch.Add(kv.Key);
        for (int i = 0; i < _loopScratch.Count; i++)
            if (_loopingSounds.Remove(_loopScratch[i], out LoopingSound? ls))
                DestroyLoop(ls);

        _loopScratch.Clear();
        foreach (var kv in _singleChannelPlayers)
            if (kv.Key.netId == netId)
                _loopScratch.Add(kv.Key);
        for (int i = 0; i < _loopScratch.Count; i++)
        {
            if (_singleChannelPlayers.Remove(_loopScratch[i], out AudioStreamPlayer3D? p)
                && GodotObject.IsInstanceValid(p) && p.Playing)
                p.Stop();
        }
    }

    /// <summary>
    /// [T76] The replay ClearTransients seam (planning/specs/demo-replay-and-spectator.md §7): drop every transient
    /// that belongs to the instant a replay just jumped away from — particles, decals, gibs, casings, effect lights,
    /// beams, burning/attached damage effects, one-shot sounds and entity loops (both audio paths). Entities, map
    /// emitters, weather and static map sounds are untouched: they belong to every instant.
    ///
    /// Loops are stopped rather than kept because nothing on the viewer knows which of them are still active at the
    /// new instant; a live server re-emits a loop every tick, so the recorded keepalives restart the right ones
    /// within a tick of forward play. While paused after a seek they stay silent until play resumes — the gap format
    /// v3's loop-sound index (T78) closes (see NetGame.Replay's RebuildFinished hook).
    /// </summary>
    public void ClearTransients()
    {
        Effects?.ClearTransients();
        Beams?.Clear();
        _attachedDamage.Clear();
        // [T65] State drawn from a visual stream and kept across frames, or paced by a running timer: reset so what
        // follows the discontinuity depends on the new instant and the reseed, not on the frames before it.
        _cosmetics?.ClearTransients();
        MapEmitters?.ClearTransients();

        if (VortexArena.Game.Audio.DpNative.Active)
            DpClearTransients();
        for (int i = 0; i < _activeOneShots.Count; i++)
            if (GodotObject.IsInstanceValid(_activeOneShots[i].Player))
                _activeOneShots[i].Player.Stop();
        _activeOneShots.Clear();
        foreach (AudioStreamPlayer3D p in _singleChannelPlayers.Values)
            if (GodotObject.IsInstanceValid(p))
                p.Stop();
        _singleChannelPlayers.Clear();
        foreach (LoopingSound ls in _loopingSounds.Values)
            DestroyLoop(ls);
        _loopingSounds.Clear();
    }

    /// <summary>The local player fired — drive the view-model muzzle flash (CSQC W_MuzzleFlash).</summary>
    public void OnMuzzleFlash(string? effectOverride = null) => ViewModel?.Fire(effectOverride);

    /// <summary>Choose the viewed body to fade and its absolute render-alpha ceiling. Zero id clears the fade.</summary>
    public void SetChaseBodyAlpha(int netId, float alpha)
    {
        if (_chaseBodyId != netId)
            _chaseBodyAlpha = 1f;
        _chaseBodyId = netId;
        _chaseBodyTargetAlpha = alpha;
    }

    /// <summary>
    /// QC CSQC's view-entity suppression: the net id of the player the camera currently renders from INSIDE
    /// (a first-person followed spectatee) — that body is hidden in the player pass. 0 = none (chase view or
    /// not spectating). Set every frame by NetGame.UpdateCamera; instant on/off by design (no fade).
    /// </summary>
    private int _viewedFirstPersonNetId;

    /// <inheritdoc cref="_viewedFirstPersonNetId"/>
    /// <param name="netId">The player, or 0 for none.</param>
    /// <param name="exterior"><c>r_drawexteriormodel</c>: 0 hides the body, 1 leaves only its shadow, 2 draws all of it.</param>
    public void SetViewedFirstPerson(int netId, int exterior = 0)
    {
        _viewedFirstPersonNetId = netId;
        _viewedExterior = exterior;
    }

    private int _viewedExterior;
    private readonly ShadowOnlyBody _shadowOnly = new();

    /// <summary>Whether this player is drawn as a shadow only, because the camera is behind their eyes.</summary>
    internal bool IsShadowOnly(int netId) => netId != 0 && netId == _viewedFirstPersonNetId && _viewedExterior == 1;

    // =================================================================================================
    //  Per-frame drive
    // =================================================================================================

    private readonly OnslaughtGeneratorEffects _generatorEffects = new();
    private readonly AttachedDamageEffects _attachedDamage = new();

    internal Func<string, int, string?>? DamageModelSpecies { get; set; }
    internal Func<int, bool?>? DamageSpawnParity { get; set; }

    internal void OnAttachedDamage(VortexArena.Net.AttachedDamageWire hit)
    {
        _attachedDamage.Queue(hit);
        _ragdolls.Hit(hit.TargetId, hit.HitOffset); // where a player who dies of it was struck
    }
    internal bool HasAttachedDamage(int id) => _attachedDamage.HasTarget(id);
    internal void ClearAttachedDamage()
    {
        _attachedDamage.Clear();
        _ragdolls.Clear();
    }

    internal bool TryGetDamageTarget(int id, out Entity owner, out Node3D root)
    {
        if (!_graceHidden.Contains(id))
        {
            if (_entityNodes.TryGetValue(id, out EntityNode? node) && node.Entity is { } e
                && (!_playerModels.TryGetValue(id, out PlayerModel? playerModel) || playerModel.Active))
            {
                owner = e;
                root = node;
                return true;
            }
            if (_vehicles.TryGetValue(id, out VehicleVisuals? vehicle) && vehicle.Bound is { } driver)
            {
                owner = driver;
                root = vehicle;
                return true;
            }
        }
        owner = null!;
        root = null!;
        return false;
    }

    public void SetOnslaughtDestruction(OnslaughtDestruction? destruction, float serverTime) =>
        _generatorEffects.Set(destruction, serverTime);

    // Cached per-frame cvars refreshed only when MenuState.Cvars.ChangeVersion bumps (0 dictionary lookups steady-state).
    private int _cwCvarVer = int.MinValue;
    private bool _cvPoseCull, _cvPvsCullEntities = true, _cvWeaponItemColors = true, _cvProjectilePredict = true;
    private float _cvPoseCullDist = 1500f, _cvPvsMargin = 64f;
    private float _cvPlayerBlendTime = 0.05f, _cvPlayerMoveBlend = 0.11f;
    private bool _cvPlayerProcedural = true;
    private float _cvPlayerWeaponScale = 0.75f;
    private int _cvRagdolls = 8;
    private bool _cvPlayerCosmetics = true;

    // cl_simple_items: items as flat icons. The icon set is the file-name ending in cl_simpleitems_postfix.
    private bool _cvSimpleItems;
    private string _cvSimplePostfix = "";

    private void RefreshSimpleItems()
    {
        bool on = CvarF("cl_simple_items", 0f) != 0f;
        string postfix = VortexArena.Game.Menu.MenuState.Cvars.GetString("cl_simpleitems_postfix");
        if (on == _cvSimpleItems && (!on || postfix == _cvSimplePostfix)) return;
        (_cvSimpleItems, _cvSimplePostfix) = (on, postfix);
        foreach (EntityNode node in new List<EntityNode>(_entityNodes.Values))
            if (GodotObject.IsInstanceValid(node) && node.Entity is { IsFreed: false } e && IsPickup(e))
                RebuildEntityModel(e);
    }

    private static bool IsPickup(Entity e) => e.ItemAnimate != 0
        || e.ClassName.Equals("item", StringComparison.OrdinalIgnoreCase)
        || e.ClassName.StartsWith("item_", StringComparison.OrdinalIgnoreCase)
        || e.ClassName.StartsWith("ammo_", StringComparison.OrdinalIgnoreCase)
        || e.ClassName.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase);

    /// <summary>The icon model an item is drawn with now, or null when it is drawn as its 3D model.</summary>
    public string? SimpleItemModel(string? model)
    {
        if (!_cvSimpleItems || Assets is not { } assets) return null;
        foreach (string path in SimpleItems.Candidates(model, _cvSimplePostfix))
            if (assets.Vfs.Exists(path)) return path;
        return null;
    }

    private int _cvItemsAnimate = 7;
    private int _cvPlayerDetail = 4;
    private float _cvLodDistance1 = 1024f, _cvLodDistance2 = 3072f;

    private void RefreshCwCvars()
    {
        int ver = VortexArena.Game.Menu.MenuState.Cvars.ChangeVersion;
        if (ver != 0 && ver == _cwCvarVer)
            return;
        _cwCvarVer = ver;
        _cvPoseCull = CvarF("cl_pose_cull", 0f) != 0f;
        _cvPoseCullDist = CvarF("cl_pose_cull_distance", 1500f);
        _cvPlayerDetail = (int)CvarF("cl_playerdetailreduction", 4f);
        _cvLodDistance1 = CvarF("cl_loddistance1", 1024f);
        _cvLodDistance2 = CvarF("cl_loddistance2", 3072f);
        _cvPvsCullEntities = CvarF("r_pvs_cull_entities", 1f) != 0f;
        _cvPvsMargin = Mathf.Max(CvarF("r_pvs_cull_entities_margin", 64f), 0f);
        _cvWeaponItemColors = CvarF("cl_weapon_item_colors", 1f) != 0f;
        _cvProjectilePredict = CvarF("cl_projectile_prediction", 1f) != 0f;
        _cvPlayerBlendTime = CvarF("cl_nolerp", 0f) != 0f ? 0f : CvarF("cl_lerpanim_maxdelta_framegroups", 0.05f);
        _cvPlayerMoveBlend = Mathf.Clamp(CvarF("cl_player_locomotion_blend", 0.11f), 0f, 0.3f);
        _cvPlayerProcedural = CvarF("cl_player_procedural_motion", 1f) != 0f;
        _cvPlayerWeaponScale = Mathf.Clamp(CvarF("cl_player_weapon_scale", 0.75f), 0.4f, 1.5f);
        _cvPlayerCosmetics = CvarF(PlayerCosmetics.ShowCvar, 1f) != 0f;
        _cvRagdolls = CvarF("cl_ragdoll", 1f) != 0f ? Mathf.Clamp((int)CvarF("cl_ragdoll_max", 8f), 0, 32) : 0;
        RefreshSimpleItems();
        _ghostColorThisFrame = CvarColormodCached("cl_ghost_items_color", new Godot.Vector3(-1f, -1f, -1f), ref _ghostColorRaw, ref _ghostColorCached);
        _stayColorThisFrame = CvarColormodCached("cl_weapon_stay_color", new Godot.Vector3(2f, 0.5f, 0.5f), ref _stayColorRaw, ref _stayColorCached);
        _ghostAlphaThisFrame = Mathf.Clamp(CvarF("cl_ghost_items", 0.45f), 0f, 1f);
        _stayAlphaThisFrame = Mathf.Clamp(CvarF("cl_weapon_stay_alpha", 0.75f), 0f, 1f);
        _itemsMaxDistThisFrame = CvarF("g_items_maxdist", 4500f);
        _itemsFadeDistThisFrame = CvarF("cl_items_fadedist", 500f);
        _cvItemsAnimate = (int)CvarF("cl_items_animate", 7f);
        _sndRadius = CvarF("snd_soundradius", 2400f);
        _sndExponent = CvarF("snd_attenuation_exponent", 4f);
        _sndDecibel = CvarF("snd_attenuation_decibel", 0f);
    }

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        // Run WaterRenderer BEFORE cw.process (and outside cw.process scope so TopLevelNodeScopes never
        // double-counts "water") so active water reflection frustums are registered in CameraFrustumCache
        // for THIS frame before cw.players and cw.batch frustum-cull.
        _water.TickFrame(delta);

        using (FrameProfiler.Scope("cw.process")) // [profiling] whole ClientWorld._Process
        {
        RefreshCwCvars();
        // #30 slowmo/pause: every VISUAL animation in this drive advances by the slowmo-scaled delta (the port
        // of DP's cl.time — all CSQC animation freezes/slows with the sim). Audio spatialization below stays on
        // the raw delta (DP doesn't timescale sound envelopes).
        float dtAnim = ClientRenderTime.ScaleDelta((float)delta);
        using (FrameProfiler.Scope("cw.onslaught"))
            _generatorEffects.Advance(this, dtAnim);
        // Skeletal player models: synthesize the four-pose split + aim each frame and push the CPU bones.
        bool poseCull = _cvPoseCull && VortexArena.Game.Client.PortalRenderer.ActiveExitViewsQuake.Count == 0;
        float cullDistSq = poseCull ? _cvPoseCullDist * _cvPoseCullDist : 0f;
        int localId = AppearanceProvider?.Invoke()?.LocalNetId ?? -1;
        // (R1/R2) central entity-node drive runs BEFORE cw.anim and cw.players so each entity's PVS visibility
        // (EffectiveVisible) is already up to date — PVS-culled players and animated MD3 props/flags skip
        // pose/morph uploads (clocks still advance cleanly).
        using (FrameProfiler.Scope("entitynode")) DriveEntityNodes(localId);

        // Zero-lag same-frame multi-frustum culling for off-screen remote player skeletons & animated MD3s
        // (unions main camera + any active portal and water reflection cameras registered this frame).
        bool playerFrustumCull = !ShadowSettings.ModelShadowsActive && CameraFrustumCache.Ensure(FrameCamera());

        using (FrameProfiler.Scope("cw.anim"))
        foreach (var kv in _animators)
        {
            ModelAnimator anim = kv.Value;
            Entity? e = anim.Entity;
            if (!anim.FollowEntityFrame && e is not null && !e.IsFreed)
                SelectClipFromMovement(e, anim);
            bool animVisible = true;
            if (_entityNodes.TryGetValue(kv.Key, out EntityNode? animEn))
            {
                if (!animEn.EffectiveVisible)
                    animVisible = false;
                else if (playerFrustumCull && CameraFrustumCache.SphereOutsideAllActiveGodot(animEn.CachedTransform.Origin, 128f))
                    animVisible = false;
            }
            anim.Advance(dtAnim, animVisible);
        }

        // [W14b LI3] the server clock the networked anim-action start is stamped on; NaN (no provider) disables the
        // live action overlay in a demo without snapshots.
        float serverNow = ServerTimeProvider?.Invoke() ?? float.NaN;
        float blendTime = _cvPlayerBlendTime;
        float moveBlend = _cvPlayerMoveBlend;
        bool proceduralLegs = _cvPlayerProcedural;
        PlayerAnimation.HeldWeaponScale = _cvPlayerWeaponScale;
        _playerGround.NextFrame(dtAnim);
        _ragdolls.Trace ??= TraceRagdoll;
        _ragdolls.Submerged ??= at => Effects.WorldTrace is { } water && (water.PointContents(at) & VortexArena.Engine.Collision.SuperContents.LiquidsMask) != 0;
        _ragdolls.Most = Effects.WorldTrace != null ? _cvRagdolls : 0;
        _ragdolls.ServerTime = serverNow;
        _ragdolls.NextFrame(dtAnim);
        Godot.Vector3 viewG = ListenerPos();
        float viewScale = DetailScale();
        _capeClock += dtAnim;
        _capes.Clear();
        using (FrameProfiler.Scope("cw.players"))
        {
            _poseBatch.Clear();
            foreach (PlayerModel pm in _playerModels.Values)
            {
                Entity? e = pm.Bound;
                if (e is not null && !e.IsFreed && GodotObject.IsInstanceValid(pm))
                {
                    bool isLocal = e.Index == localId;
                    bool viewedFp = e.Index == _viewedFirstPersonNetId && _viewedExterior <= 0;
                    bool wantVisible = !viewedFp && !_graceHidden.Contains(e.Index);
                    if (pm.Visible != wantVisible)
                        pm.Visible = wantVisible;
                    EntityNode? en = null;
                    bool pvsVisible = isLocal || !_entityNodes.TryGetValue(e.Index, out en) || en.EffectiveVisible;
                    bool frustumHidden = !isLocal && playerFrustumCull && en is not null
                        && CameraFrustumCache.SphereOutsideAllActiveGodot(en.CachedTransform.Origin + new Godot.Vector3(0f, 24f, 0f), pm.Limp ? 144f : 96f);
                    float distSq = poseCull || pm.HasCape ? ((en is not null ? en.CachedTransform.Origin : pm.GlobalPosition) - viewG).LengthSquared() : 0f;
                    pm.FrozenHold = HasStatusEffect(e, StatusEffectsCatalog.Frozen);
                    bool hidden = !wantVisible || !pvsVisible || frustumHidden;
                    if (!hidden && pm.HasDetails)
                        pm.SetDetail(PlayerDetail(pm.Detail, (en?.CachedTransform.Origin ?? pm.GlobalPosition) - viewG, viewScale));
                    if (pm.PreparePose(e, dtAnim, poseCull, isLocal, distSq, cullDistSq, serverNow, hidden, blendTime, moveBlend,
                        proceduralLegs, _playerGround.Probe, proceduralLegs && !hidden && _playerGround.Rides(e), _ragdolls))
                    {
                        _poseBatch.Add(pm);
                    }
                    _cosmetics.Drive(e, pm);
                    if (pm.Wear(_cvPlayerCosmetics ? e.CosmeticHat : 0, _cvPlayerCosmetics ? e.CosmeticCape : 0))
                    {
                        if (pm.WornRoot is { } worn) ModelTint.EnableGridLight(worn, true);
                        InvalidateEntityMeshCache(e.Index);
                    }
                    if (!hidden && pm.HasCape)
                        _capes.Add((pm, distSq));
                }
            }

            int poseCount = _poseBatch.Count;
            if (poseCount > 0)
            {
                using (FrameProfiler.Scope("cw.player.pose"))
                {
                    if (s_parallelPoseEnabled && poseCount >= 4)
                    {
                        _poseWorker ??= i => _poseBatch[i].ComputePoseCpu();
                        System.Threading.Tasks.Parallel.For(0, poseCount, s_poseParallelOptions, _poseWorker);
                    }
                    else
                    {
                        for (int i = 0; i < poseCount; i++)
                            _poseBatch[i].ComputePoseCpu();
                    }
                }
                for (int i = 0; i < poseCount; i++)
                    _poseBatch[i].FlushBones();
                _poseBatch.Clear();
            }
        }

        DriveChaseBodyAlpha(dtAnim);
        DriveKillerHighlight();

        using (FrameProfiler.Scope("cw.csqc")) DriveCsqcModelHooks(dtAnim);
        using (FrameProfiler.Scope("cw.batch")) DriveStaticEntityBatches();
        var zones = MapWarpzones ?? WarpzoneTrace.AmbientManager;
        Projectiles.MapWarpzones = zones;
        if (zones is { Zones.Count: > 0 } || _warpModels.Active)
        {
            using var scope = FrameProfiler.Scope("cw.warpmodels");
            if (zones is not null)
            {
                foreach ((EntityNode node, Entity e) in _liveEntityScratch)
                {
                    if (e.Index == _viewedFirstPersonNetId || _graceHidden.Contains(e.Index)
                        || !_csqc.TryGetValue(e.Index, out var state) || !state.IsPlayerModel) continue;
                    // Include the head, extended limbs and the held model in the broad phase.
                    var zone = WarpzoneView.Straddling(zones, e.Origin + new NVec3(0, 0, 12), PlayerReach(e));
                    if (zone is null) continue;
                    var halves = _warpModels.Draw(this, CsqcModelEffects.GetCachedMeshes(state.Effects, node), zone.Transform);
                    if (halves.Count == 0) continue;
                    // Read the original tint from the CPU cache. Reading instance parameters
                    // from the rendering server stalls the render thread on every draw.
                    var tint = state.Effects.Tint;
                    ModelTint.Apply(halves, HasStatusEffect(e, StatusEffectsCatalog.Frozen) ? FrozenColormod : tint.Colormod,
                        tint.Glowmod, tint.Shirt, tint.Pants);
                    RimLight.RimCache rim = default;
                    RimLight.Apply(halves, ResolveForcedColormap(e), CarriesPowerup(e), Now(), ref rim);
                    ModelLightProbe.ProbeCache light = default;
                    ModelLightProbe.Apply(halves, Coords.ToGodot(zone.Transform.TransformOrigin(e.Origin)), ref light);
                }
            }
            _warpModels.EndFrame();
        }
        using (FrameProfiler.Scope("cw.vehicles")) DriveVehicles(dtAnim);
        _attachedDamage.Advance(this, dtAnim, serverNow, localId, _viewedFirstPersonNetId);
        using (FrameProfiler.Scope("cw.selfshadow"))
            _shadowOnly.Drive(IsShadowOnly(_viewedFirstPersonNetId)
                && _entityNodes.TryGetValue(_viewedFirstPersonNetId, out EntityNode? viewed)
                && GodotObject.IsInstanceValid(viewed) ? viewed : null);
        WorldTint.PollCvars();
        NativeColour.Frame(dtAnim, this);   // dp_time, the clock of the DarkPlaces-rule surface shaders
        ModelLighting.PollCvars();
        SceneLightingSettings.Poll();
        Projectiles.Predict = _cvProjectilePredict;
        if (!VortexArena.Game.Audio.DpNative.Active) DpSceneStep((float)delta);
        Godot.Vector3 listener = ListenerPos();
        using (FrameProfiler.Scope("cw.audio"))
        {
            MirrorEars();
            DriveLoopingSounds((float)delta, listener);
            DriveOneShots(listener);
        }
        } // cw.process

        // Pump DpFrame + ClientWorld's 17 child renderers + EffectSystem's 4 sub-renderers OUTSIDE cw.process so
        // FrameProfiler.TopLevelNodeScopes never double-counts them, in scene-tree order but for the projectiles.
        DriveCapes();
        DrainDeferredEffects();
        if (VortexArena.Game.Audio.DpNative.Active) DpFrame((float)delta);
        // The view and every gun are in place by now, so the effects of this frame's shots can start at the muzzles.
        Muzzles.Update(ClientRenderTime.ScaleDelta((float)delta));
        Effects.FlushMuzzleSpawns();
        // Before the particles' own step, as in DarkPlaces, so a trail is drawn right up to its projectile.
        Projectiles.TickFrame(delta);
        Effects.TickFrame(delta);
        Effects.TickChildren(delta);
        Effects.WeaponsFx?.TickFrame(delta);
        Lasers.TickFrame(delta);
        _lightBudget.TickFrame(delta);
        DynamicLights.TickFrame(delta);
        FakeShadows.TickFrame(delta);
        _coronas.TickFrame(delta);
        MotionBlur.TickFrame(delta);
        WorldLights.TickFrame(delta);
        MapEmitters.TickFrame(delta);
        _spawnPointFx.TickFrame(delta);
        Weather.TickFrame(delta);
        PortoPreview.TickFrame(delta);
        HookRope.TickFrame(delta);
        _frustumProbe.TickFrame(delta);
    }

    // The capes in view this frame, with the square of their distance. One that is out of view hangs still, and is hung
    // anew if that took long.
    private readonly List<(PlayerModel Model, float DistSq)> _capes = new();
    private double _capeClock;
    private Action<int>? _capeWorker;
    private const float CoarseCape = 700f;

    private void DriveCapes()
    {
        if (_capes.Count == 0) return;
        using var scope = FrameProfiler.Scope("capes");
        for (int i = _capes.Count - 1; i >= 0; i--)
            if (!GodotObject.IsInstanceValid(_capes[i].Model) || !_capes[i].Model.PrepareCape(_capeClock, _capes[i].DistSq > CoarseCape * CoarseCape))
                _capes.RemoveAt(i);
        _capeWorker ??= i => _capes[i].Model.MoveCape();
        if (s_parallelPoseEnabled && _capes.Count >= 3)
            System.Threading.Tasks.Parallel.For(0, _capes.Count, s_poseParallelOptions, _capeWorker);
        else
            for (int i = 0; i < _capes.Count; i++) _capeWorker(i);
        foreach ((PlayerModel model, _) in _capes) model.ShowCape();
        _capes.Clear();
    }

    // Head, stretched limbs and the held gun included. A ragdoll may lie some way from where the player died.
    private NVec3 PlayerReach(Entity e)
        => _playerModels.TryGetValue(e.Index, out PlayerModel? pm) && pm.Limp ? new NVec3(96, 96, 72) : new NVec3(48, 48, 52);

    // Ragdolls fall on the static map alone. Its tracer sees no players and takes no lock, so a pile of bodies stays cheap.
    private RagdollHit TraceRagdoll(NVec3 from, NVec3 to, out NVec3 point, out NVec3 normal)
    {
        TraceResult hit = Effects.WorldTrace!.Trace(from, NVec3.Zero, NVec3.Zero, to, MoveFilter.WorldOnly, null);
        (point, normal) = (hit.EndPos, hit.PlaneNormal);
        return hit.StartSolid ? RagdollHit.Inside : hit.Fraction < 1f ? RagdollHit.Surface : RagdollHit.Clear;
    }

    private readonly KillerHighlight _killerHighlight = new();
    private int _killerId;
    private float _killerLight;

    /// <summary>The player who just killed the local one: kept drawn behind walls for as long as
    /// <paramref name="netId"/> is set, and lit by <paramref name="strength"/> (0 to 1). 0, 0 ends it.</summary>
    public void SetKiller(int netId, float strength)
    {
        _killerId = netId;
        _killerLight = strength;
    }

    private void DriveKillerHighlight()
    {
        if (_killerId == 0 && !_killerHighlight.Active) return;
        using var scope = FrameProfiler.Scope("cw.killer");
        Node3D? body = _killerId != 0 && _entityNodes.TryGetValue(_killerId, out EntityNode? node)
            && GodotObject.IsInstanceValid(node) && node.EffectiveVisible ? node : null;
        _killerHighlight.Drive(body, _killerLight);
    }

    private readonly SilhouetteFade _silhouette = new();

    private void DriveChaseBodyAlpha(float delta)
    {
        using var scope = FrameProfiler.Scope("cw.silhouette");
        if (_chaseBodyId <= 0 || !_playerModels.TryGetValue(_chaseBodyId, out PlayerModel? model)
            || !GodotObject.IsInstanceValid(model) || model.Bound is not { IsFreed: false } body)
        {
            _silhouette.Drive(null, null, 1f);
            return;
        }

        // Pose applied the body's network alpha already. Chase must never brighten a transparent body.
        float bodyAlpha = Mathf.Clamp(body.Alpha, 0f, 1f);
        float target = Mathf.Min(bodyAlpha, _chaseBodyTargetAlpha);
        _chaseBodyAlpha = Mathf.MoveToward(Mathf.Min(_chaseBodyAlpha, bodyAlpha), target, delta * 5f);
        model.ApplyAlpha(_chaseBodyAlpha);
        // The whole figure, gun and attachments included, fades as one flat shape.
        Node3D whole = _entityNodes.TryGetValue(_chaseBodyId, out EntityNode? node) && GodotObject.IsInstanceValid(node)
            ? node : model;
        _silhouette.Drive(whole, model, _chaseBodyAlpha);
    }

    /// <summary>
    /// (R1+R2) Central per-frame drive for every entity node — replaces the per-node <see cref="EntityNode"/>
    /// <c>_Process</c> callback (the dominant render-submission / interop tax at ~150 entities × high fps). One
    /// pass over <see cref="_entityNodes"/> that:
    /// <list type="bullet">
    /// <item>(§12.8) computes the DP-faithful PVS visibility — the entity's BOUNDS (origin ±
    ///       <c>r_pvs_cull_entities_margin</c>) vs the camera's visible cluster set — and routes it through
    ///       <see cref="EntityNode.SetPvsVisible"/> so it ANDs with the gameplay ghost/fade flag (neither owner
    ///       clobbers the other). DP draws an entity only when its leaf cluster is in the view's visible set;</item>
    /// <item>(R2) skips the transform sync entirely for an effectively-hidden node — Godot does NOT gate
    ///       processing on <c>Visible</c>, so a culled entity behind a wall would otherwise still pay the full
    ///       marshalled transform write every frame. A hidden→visible regain force-re-syncs (see
    ///       <see cref="EntityNode.DriveSync"/> / <see cref="EntityNode.ForceSync"/>);</item>
    /// <item>(R1) for a visible node, drives the dirty-gated <see cref="EntityNode.DriveSync"/> — which itself
    ///       skips the interop writes when nothing the sync reads (origin/yaw/pitch/roll/scale, or the bob clock
    ///       while <c>ItemAnimate != 0</c>) changed.</item>
    /// </list>
    /// PVS culling is gated behind <c>r_pvs_cull_entities</c> (default 1); when off, every node is visible and
    /// simply syncs. Conservative: the LOCAL player and an unvised map / camera-in-solid keep everything visible
    /// (wrongly culling a visible enemy is far worse than under-culling one solidly behind a wall).
    /// </summary>
    private void DriveEntityNodes(int localId)
    {
        bool pvsEnabled = _cvPvsCullEntities && Pvs is { HasVis: true };

        int viewerCluster = -1;
        bool showAll = true;
        float baseMargin = 0f;
        if (pvsEnabled)
        {
            NVec3? view = ViewOrigin();
            viewerCluster = view is { } v ? Pvs!.LeafCluster(Pvs.FindLeaf(v)) : -1;
            showAll = viewerCluster < 0; // camera in solid / outside the tree → show everything
            baseMargin = _cvPvsMargin;
        }

        // ACTIVE portal exit viewpoints (PortalRenderer.ActiveExitViewsQuake): SetPvsVisible(false) hides the
        // node from EVERY viewport sharing the World3D, so an entity standing at a portal's exit must stay
        // visible while that portal renders — union its cluster in, exactly like WorldPvsCuller's cell pass.
        _entityPvsExtraClusters.Clear();
        var portalViews = VortexArena.Game.Client.PortalRenderer.ActiveExitViewsQuake;
        for (int i = 0; pvsEnabled && i < portalViews.Count; i++)
        {
            int pc = Pvs!.LeafCluster(Pvs.FindLeaf(portalViews[i]));
            if (pc >= 0 && !_entityPvsExtraClusters.Contains(pc))
                _entityPvsExtraClusters.Add(pc);
        }

        // (perf 2026-08-03) Viewpoint STAMP: bump only when the set of viewpoint clusters actually changes.
        // Every entity's cached PVS verdict keys on it, so a frame that doesn't cross a cluster boundary (the
        // overwhelming majority) does zero BSP descents for entities that also haven't moved.
        if (viewerCluster != _pvsStampCluster || !SameExtraClusters())
        {
            _pvsStampCluster = viewerCluster;
            _pvsStampExtras.Clear();
            _pvsStampExtras.AddRange(_entityPvsExtraClusters);
            _pvsStamp++;
        }
        // Re-test an entity only once it could have left the leaf its last test covered. The test box is
        // ±halfExtent, so drifting less than half the base margin keeps the SAME box overlap conservative-safe.
        float pvsMoveTol = Mathf.Max(baseMargin * 0.5f, 1f);

        // ONE walk of _entityNodes now feeds BOTH per-entity passes (this one and the csqc hooks below) —
        // the live set is collected here and reused, instead of re-enumerating the dictionary and re-running
        // the validity checks a second time in DriveCsqcModelHooks.
        _liveEntityScratch.Clear();

        const float MaxEntityPvsCullRadius = 1024f;
        foreach (var kv in _entityNodes)
        {
            EntityNode node = kv.Value;
            Entity? e = node.Entity;
            if (e is null || e.IsFreed || !GodotObject.IsInstanceValid(node))
                continue;
            _liveEntityScratch.Add((node, e));
            // DP-faithful PVS visibility. Local player, unvised map / camera-in-solid, BSP brush submodels
            // (*N — whose geometry can be far from e.Origin), and very large map models (> 1024 qu) stay visible
            // (wrongly culling a visible entity is far worse than under-culling one behind a wall).
            bool pvsVis = true;
            bool isSubmodel = !string.IsNullOrEmpty(e.Model) && e.Model[0] == '*';
            if (pvsEnabled && !showAll && e.Index != localId && e.Index != _killerId && !isSubmodel)
            {
                float scale = e.ScaleFactor > 1f ? e.ScaleFactor : 1f;
                float half = MathF.Max(baseMargin, node.GetPvsMeshRadius()) * scale;
                if (half <= MaxEntityPvsCullRadius)
                {
                    NVec3 o = e.Origin;
                    if (!node.TryGetCachedPvs(_pvsStamp, o, half, pvsMoveTol, out pvsVis))
                    {
                        _pvsTestsRun++;
                        var halfVec = new NVec3(half, half, half);
                        NVec3 bMin = NVec3.Min(o - halfVec, o + e.Mins);
                        NVec3 bMax = NVec3.Max(o + halfVec, o + e.Maxs);
                        pvsVis = Pvs!.BoxAnyClusterVisibleFrom(viewerCluster, bMin, bMax);
                        for (int i = 0; i < _entityPvsExtraClusters.Count && !pvsVis; i++)
                            pvsVis = Pvs!.BoxAnyClusterVisibleFrom(_entityPvsExtraClusters[i], bMin, bMax);
                        node.CachePvs(_pvsStamp, o, half, pvsVis);
                    }
                    else
                    {
                        _pvsTestsSaved++;
                    }
                }
            }
            bool firstPerson = e.Index == _viewedFirstPersonNetId;
            // A straddling player's other half can be visible even if their origin is outside the PVS.
            if (!pvsVis && _csqc.TryGetValue(e.Index, out var state) && state.IsPlayerModel
                && (MapWarpzones ?? WarpzoneTrace.AmbientManager) is { } zones
                && WarpzoneView.Straddling(zones, e.Origin + new NVec3(0, 0, 12), PlayerReach(e)) != null)
                pvsVis = true;
            node.SetPvsVisible(pvsVis && !(firstPerson && _viewedExterior <= 0));

            // R1/R2: only an effectively-visible node pays the transform sync; a hidden one re-syncs on regain.
            if (node.EffectiveVisible || firstPerson && _attachedDamage.HasTarget(e.Index))
                node.DriveSync();
            else
                node.ForceSync();
        }
    }

    // Scratch for ApplyEntityPvsCull's portal-exit cluster union (rebuilt per frame; empty when no portal renders).
    private readonly List<int> _entityPvsExtraClusters = new();

    // (perf 2026-08-03) Viewpoint stamp for the per-entity PVS memo (see EntityNode.TryGetCachedPvs) and the
    // live-entity scratch the two per-entity passes share, so _entityNodes is walked once per frame.
    // (perf 2026-08-03) Deterministic effectiveness counters. Frame-time deltas of 0.05-0.2 ms are BELOW this
    // benchmark's run-to-run spread (~0.5 ms p50 on identical code), so a timing A/B cannot resolve a single
    // micro-optimization. Counting the work actually eliminated can: these are exact, reproducible, and
    // independent of thermals. Printed once at teardown.
    private long _pvsTestsRun, _pvsTestsSaved;

    private int _pvsStamp;
    private int _pvsStampCluster = int.MinValue;
    private readonly List<int> _pvsStampExtras = new();
    private readonly List<(EntityNode Node, Entity Entity)> _liveEntityScratch = new();

    private bool SameExtraClusters()
    {
        if (_pvsStampExtras.Count != _entityPvsExtraClusters.Count)
            return false;
        for (int i = 0; i < _pvsStampExtras.Count; i++)
            if (_pvsStampExtras[i] != _entityPvsExtraClusters[i])
                return false;
        return true;
    }

    /// <summary>
    /// Port of the per-frame CSQCModel PreDraw hooks (<c>CSQCModel_Hook_PreDraw</c>, csqcmodel_hooks.qc:674) for
    /// every rendered entity: the appearance/glowmod + death-fade pass on player models (<see cref="ModelTint"/>),
    /// the LOD distance pick (<see cref="CsqcModelLod"/>, best-effort — see note), and the EF_*/MF_* effects pass
    /// (<see cref="CsqcModelEffects"/>). Mirrors the QC order: appearance → LOD → effects.
    /// </summary>
    private float _ghostAlphaThisFrame = 0.45f, _stayAlphaThisFrame = 0.75f;
    private float _itemsMaxDistThisFrame = 4500f, _itemsFadeDistThisFrame = 500f;
    private string? _ghostColorRaw, _stayColorRaw;
    private Godot.Vector3 _ghostColorCached = new(-1f, -1f, -1f);
    private Godot.Vector3 _stayColorCached = new(2f, 0.5f, 0.5f);

    private Godot.Vector3 CvarColormodCached(string name, Godot.Vector3 fallback, ref string? lastRaw, ref Godot.Vector3 cached)
    {
        string raw = VortexArena.Game.Menu.MenuState.Cvars.GetString(name);
        if (string.Equals(raw, lastRaw, StringComparison.Ordinal))
            return cached;
        lastRaw = raw;
        cached = CvarColormod(name, fallback);
        return cached;
    }

    private void DriveCsqcModelHooks(float delta)
    {
        if (_entityNodes.Count == 0 && _playerModels.Count == 0)
            return;

        float frameTime = Mathf.Clamp(delta, 0f, 0.1f); // QC bound(0, frametime, 0.1) used for the particle bursts
        NVec3? viewOrigin = ViewOrigin();

        // Weapon-item duotone toggle — cached on CvarService.ChangeVersion in RefreshCwCvars().
        bool weaponItemColors = _cvWeaponItemColors;
        // Whether the dynamic-light probe can do anything this frame. When it cannot (no light grid bound, or
        // the DarkPlaces colour pipeline lights models per pixel) the loop skips it without first fetching
        // the node's global position from the engine - which is what it used to do for every entity.
        bool lightProbe = ModelLightProbe.Active;

        // (perf 2026-08-03) Iterate the live set DriveEntityNodes already collected + validated this frame,
        // not the dictionary again: same entities, same order, one walk and one round of validity checks.
        // DriveEntityNodes always runs first (ClientWorld._Process), so the scratch is current.
        foreach ((EntityNode node, Entity e) in _liveEntityScratch)
        {
            CsqcState st = CsqcStateFor(e);
            RefreshKind(e, st);

            // A grace-hidden entity is parked invisible awaiting departure or return: never let item/effect
            // passes overwrite SetGameplayVisible(true) or emit trails/particles while hidden.
            if (_graceHidden.Contains(e.Index))
                continue;

            // Promote a lazily-static multi-frame MD3 prop to a full ModelAnimator the first time its networked
            // frame actually moves (100% animation fidelity while keeping frozen map props MultiMesh-batched).
            if (st.DeferredMorphMd3 is not null && e.Frame != st.DeferredMorphFrame)
                PromoteDeferredMorphAnimator(e, node, st);

            // Skip purely visual tint/cosmetic/lightprobe passes for PVS-culled non-player entities that have no
            // active effects (no trails/lights to emit or clear). When they re-enter PVS, they refresh on the spot.
            if (!node.EffectiveVisible && !st.IsPlayerModel && e.Effects == 0 && st.Effects.LastEffects == 0 && st.Effects.LoopChannel == 0 && !e.UsingJetpack)
                continue;

            // (N2) Dynamic lights on grid-lit models. The baked grid knows where the map lamps are and
            // nothing else, so without this an explosion lights the wall behind a player and leaves the
            // player exactly as dim as before. Feeds the skin shader lobe 2, which the per-pixel grid leaves
            // free; no-op when no grid is bound (lobe 2 then belongs to the CPU sample).
            if (lightProbe)
                ModelLightProbe.Apply(CsqcModelEffects.GetCachedMeshes(st.Effects, node),
                    node.CachedTransform.Origin, ref st.LightProbe);

            // (1) APPEARANCE (player models only): the FORCECOLORS reassignment + glowmod from the colormap +
            //     the cl_deathglow death fade. MUST run before LOD in QC; here LOD is a no-op swap so order is
            //     moot, but we keep it first.
            if (st.IsPlayerModel)
            {
                bool dead = IsDeadModel(e);
                // Capture the death instant the first frame we observe it dead (death_time isn't networked).
                if (dead && !st.WasDead)
                    st.DeathTime = Now();
                st.WasDead = dead;
                bool ghost = (e.Effects & CsqcModelEffectFlags.CSQCMODEL_EF_RESPAWNGHOST) != 0;
                // FORCECOLORS: the cl_forceplayercolors family can reassign this.colormap (else keep e.Team).
                int colormap = ResolveForcedColormap(e);
                // Tint the CACHED, flattened mesh list (3.2-2) instead of re-walking node.GetChildren() every
                // frame. This is the SAME cache the effects pass uses below (keyed on st.Effects + node), built
                // once and invalidated on model swap / freed mesh (incl. the staggered placeholder→real swap), so
                // the appearance and effects lists can never diverge. Only player models need it, so it's fetched
                // inside this branch — a player model with zero effects never builds it for the effects pass.
                List<MeshInstance3D> meshes = CsqcModelEffects.GetCachedMeshes(st.Effects, node);
                // Change-gated (§11 R8): the uniform pushes only happen when the computed colors or the mesh
                // list changed (colors only move while dead-fading or on a rainbow palette nibble).
                ModelTint.ApplyAppearance(meshes, colormap, dead, st.DeathTime, ghost, ref st.Effects.Tint);

                // (N8) Gameplay rim light: team identity, or a pulse on a powerup carrier. Off by default -
                // it makes a player easier to see, which is a balance decision rather than a look one.
                if (RimLight.IsEnabled || !st.Rim.Valid || st.Rim.Color != ModelTint.Black)
                    RimLight.Apply(meshes, colormap, CarriesPowerup(e), Now(), ref st.Rim);

                // QC ENT_CLIENT_STATUSEFFECTS frozen overlay: a frozen player renders icy-blue (the remote analogue
                // of the freeze tint). Multiply the model's colormod toward ice ON TOP of the team appearance just
                // applied, and invalidate the appearance change-gate so the model repaints its real colormod the
                // first frame after it thaws (otherwise the blue would stick, since ApplyAppearance would see its
                // cached White == computed White and skip the push). The status effects are decoded onto the proxy
                // by ClientEntityView from the networked bitmap.
                if (HasStatusEffect(e, StatusEffectsCatalog.Frozen))
                {
                    ModelTint.SetColormod(meshes, FrozenColormod);
                    st.Effects.Tint.Valid = false;
                }
            }
            else if (st.KindCtfFlag)
            {
                // playtest-bugs #8: the CTF flag banner (banner.tga + banner_shirt.tga) auto-compiles to the
                // team-colorable PlayerSkinShader with shirt_color defaulting to black (→ the flag reads gray).
                // Drive the team colormap onto it via the cached mesh list + change-gate so steady CTF frames
                // do zero tree walks and zero shader-parameter allocations.
                List<MeshInstance3D> flagMeshes = CsqcModelEffects.GetCachedMeshes(st.Effects, node);
                ModelTint.ApplyColormap(flagMeshes, NormalizeTeamColormap((int)e.Team), ref st.Effects.Tint);
                DriveCtfFlagGlowTrail(e, st);
            }

            // Cosmetic add-on layer (csqcmodel_hooks.qc add-ons): the Frozen ice block, the held buff_* glow, and
            // the nade spawn-loc marker. Attach off the EntityNode — it already syncs origin/yaw each frame, so the
            // ice/glow inherit the model's pose for free. Skip skeletal players already driven in cw.players above.
            if (!st.IsPlayerModel || !_playerModels.ContainsKey(e.Index))
                _cosmetics.Drive(e, node);

            // (2) LOD: see PlayerDetail, called where the player models are posed.

            // (3) EFFECTS: EF_* lights/particles/render-flags from the networked Effects bitfield. MF_* model
            //     flags aren't networked, so 0 here for remote entities (EF_BRIGHTFIELD trail still applies) —
            //     EXCEPT MF_ROCKET, which the client re-derives from the networked IT_USING_JETPACK bit (QC
            //     common/physics/player.qc:879) and passes via ComposeForcedAppearance below to drive the rocket
            //     trail + looping jetpack-fly sound (csqcmodel_hooks.qc:611/645).
            //     Skip the per-frame material reset for the common no-effects prop UNLESS state is still active
            //     (so the frame effects turn off, we still run once to clear the light/render-flags) — QC sets a
            //     cheap int flag every frame; the port's reset walks meshes, so guard it to avoid churn.
            bool ghostBit = (e.Effects & CsqcModelEffectFlags.CSQCMODEL_EF_RESPAWNGHOST) != 0;
            // QC IT_USING_JETPACK → csqcmodel_modelflags |= MF_ROCKET. Re-derived per player on the client (the
            // Wave-3 ComposeForcedAppearance seam) since MF_* isn't networked. Drives the jetpack-fly loop + trail.
            CsqcModelAppearance.ForcedAppearance forced = e.UsingJetpack
                ? CsqcModelAppearance.ComposeForcedAppearance(strength: false, shield: false, jetpackActive: true, forcedGlowmod: (-1f, -1f, -1f))
                : default;
            bool effectsActive = e.Effects != 0 || ghostBit || st.Effects.LoopChannel != 0
                                 || e.UsingJetpack          // start the jetpack loop the frame the bit turns on
                                 || st.Effects.LastEffects != 0; // re-run ONE frame after effects clear so the
                                                                 // render-flags/visibility/light all reset (no stick)
            if (effectsActive)
            {
                const int fullbright = CsqcModelEffectFlags.EF_FULLBRIGHT;
                if (((e.Effects ^ st.Effects.LastEffects) & fullbright) != 0 && CosmeticModelLayer.IsBuffRelic(e.Model))
                    ModelTint.SetRelicLighting(node, (e.Effects & fullbright) != 0);

                // CSQCModel_Effects_Apply returns the trail-effect name for this model (csqcmodel_hooks.qc:611/554):
                // EF_BRIGHTFIELD -> TR_NEXUIZPLASMA, and the client-re-derived jetpack MF_ROCKET -> TR_ROCKET. Entities
                // in _entityNodes are non-projectiles (players/items/monsters) — projectiles own their trail via
                // ProjectileRenderer — but a player MODEL with EF_BRIGHTFIELD (and a jetpacking player's rocket plume)
                // DOES trail in Base, so route the return through the faithful per-segment trail like the projectile path.
                string? tref = CsqcModelEffects.Apply(Effects, node, e, st.Effects, modelFlags: 0, frameTime, Api.Services?.Sound, ghostBit, forced);
                DriveModelTrail(e, st, tref, frameTime);
            }

            // (4) ITEM VISIBILITY FX (item-only — these flags are never set on players/monsters): QC ItemDraw's
            //     alpha pass (client/items/items.qc:144-210). QC sets a base alpha from the DISTANCE fade
            //     (g_items_maxdist/cl_items_fadedist) FIRST, then multiplies the availability (ghost) / weapon-stay /
            //     expiring (despawn) factors on top. The port composes the same way: distFade is the base, the
            //     ghost/despawn fade multiplies onto it. An available, non-expiring item that is also un-faded by
            //     distance resets to opaque once (no per-frame churn).
            if (st.KindItemClass || e.ItemAnimate != 0 || e.ItemExpiringFx || !e.ItemAvailable)   // IsItemEntity
            {
                float distAlpha = ItemDistanceAlpha(e, viewOrigin); // QC lines 144-158 base alpha
                if (CosmeticModelLayer.IsBuffRelic(e.Model))
                    distAlpha *= Mathf.Clamp(e.Alpha, 0f, 1f);
                if (e.ItemExpiringFx)
                {
                    DriveItemDespawnFx(e, node, st, distAlpha);
                    st.ItemFaded = true;
                }
                else if (!e.ItemAvailable)
                {
                    DriveItemGhostFx(node, st, distAlpha);
                    st.ItemFaded = true;
                }
                else if (st.KindWeaponClass && (e.Effects & CsqcModelEffectFlags.EF_STARDUST) != 0)
                {
                    // QC ItemDraw weapon-stay branch (client/items/items.qc): a still-pickable g_weapon_stay
                    // ghost (Item_Show mode 0 set EF_STARDUST + cleared the live marker server-side; it stays
                    // AVAILABLE so it falls through the ghost branch above) renders translucent at
                    // cl_weapon_stay_alpha (0.75) tinted by the cl_weapon_stay_color ('2 0.5 0.5') colormod
                    // (playtest #29). The stay-marker isn't networked, so we infer it from the weapon_ classname
                    // + the server-set EF_STARDUST that ONLY a weapon-stay ghost carries (Item_Show ll.531).
                    DriveItemStayFx(node, st, distAlpha);
                    st.ItemFaded = true;
                }
                else if (distAlpha < 0.999f)
                {
                    // Available but distance-faded: apply only the distance alpha (QC's available branch keeps the
                    // base alpha, colormod 1, no ghost/stay multiply). Hidden once fully faded out past fade_end.
                    SetTreeTransparency(node, st, 1f - distAlpha);
                    ApplyRestingItemTint(e, node, st, weaponItemColors); // weapon duotone (or colormod 1) — QC available branch
                    node.SetGameplayVisible(distAlpha > 0.001f);
                    st.ItemFaded = true;
                }
                else if (st.ItemFaded)
                {
                    // Back to available + in-range — undo the prior ghost/despawn/distance fade exactly once.
                    SetTreeTransparency(node, st, 0f);
                    ApplyRestingItemTint(e, node, st, weaponItemColors);
                    node.SetGameplayVisible(true);
                    st.ItemFaded = false;
                }
                else
                {
                    // Resting (available, in-range, no fx): keep the weapon duotone painted — the dropper's
                    // shirt/pants on a thrown weapon, the HUD-icon-derived base/highlight on a map pickup.
                    // Change-gated inside, so this is a no-op after the first application.
                    ApplyRestingItemTint(e, node, st, weaponItemColors);
                }
            }

            if (e.ClassName == OnslaughtControlPoint.IconClassName)
            {
                // cpicon_draw expresses build progress as the opacity of the world model.
                SetTreeTransparency(node, st, 1f - e.Alpha);
                node.SetGameplayVisible(e.Alpha > 0f);
            }

            DriveSprite(e, st);

            // (5) STATUS-EFFECT BURNING: the flame visual is now driven by the networked EF_FLAME .effects bit
            //     that BurningTick ORs in server-side (burning.qc:21) and CsqcModelEffects.Apply renders (the
            //     orange light + the EF_FLAME particle burst, step 3 above) — exactly like spawnshield/stunned.
            //     The former per-frame client-side EF_FLAME stand-in here was removed so the burst isn't emitted
            //     twice; the frozen tint still rides the appearance pass above.
        }
    }

    /// <summary>
    /// Shows an entity's sprite with the entity's own <c>.frame</c>, EF_ADDITIVE, colour and alpha. The sprite keeps
    /// what it was last told, so an entity that does not change costs a few compares. The colour is the one the item
    /// pass settled on for this frame, so this runs after it.
    /// </summary>
    private void DriveSprite(Entity e, CsqcState st)
    {
        if (st.Sprite is not { } sprite || !GodotObject.IsInstanceValid(sprite))
            return;
        Godot.Vector3 colormod = st.ItemTintSpecValid && st.ItemTintSpecApplied.Kind == ItemTintKind.Colormod
            ? st.ItemTintSpecApplied.Colormod : Godot.Vector3.One;
        System.Numerics.Vector4 tint = SpriteBlendRules.EntityTint(new NVec3(colormod.X, colormod.Y, colormod.Z), e.Alpha);
        sprite.ShowFrame(sprite.Data.PoseFor(e.Frame, Now()), (e.Effects & CsqcModelEffectFlags.EF_ADDITIVE) != 0,
            new Color(tint.X, tint.Y, tint.Z, tint.W));
    }

    /// <summary>
    /// Render a still-pickable <c>g_weapon_stay</c> ghost as the translucent stay-weapon -- QC <c>ItemDraw</c>'s
    /// weapon-stay branch (client/items/items.qc): <c>alpha *= cl_weapon_stay_alpha</c> (default 0.75) and
    /// <c>colormod = cl_weapon_stay_color</c> ('2 0.5 0.5', the reddish overbright tint) while the item stays
    /// AVAILABLE (a stay weapon is pickable, just gives no ammo). Composed multiplicatively with the distance
    /// fade, exactly like <see cref="DriveItemGhostFx"/> does for the unavailable ghost. (playtest #29)
    /// </summary>
    private void DriveItemStayFx(EntityNode node, CsqcState st, float distAlpha = 1f)
    {
        float stay = _stayAlphaThisFrame; // cl_weapon_stay_alpha, read once a frame in DriveCsqcModelHooks
        float alpha = stay * Mathf.Clamp(distAlpha, 0f, 1f); // QC: alpha = distFade; then alpha *= cl_weapon_stay_alpha
        SetTreeTransparency(node, st, 1f - alpha);
        if (!node.HoldStill) ApplyItemTint(node, st, ItemTintSpec.ForColormod(_stayColorThisFrame));
        node.SetGameplayVisible(alpha > 0.001f);
    }

    /// <summary>
    /// Render a picked-up item awaiting respawn as the faded "ghost" — QC ItemDraw's <c>!ITS_AVAILABLE</c> branch
    /// (client/items/items.qc:182-186): <c>alpha *= cl_ghost_items</c> (default 0.45) and
    /// <c>colormod = glowmod = cl_ghost_items_color</c> (default <c>'-1 -1 -1'</c> — a REAL negative colormod:
    /// DP multiplies the surface color and clamps, so the shipped default renders the ghost as a translucent
    /// near-BLACK silhouette; '0 0 0' is the "leave color unchanged" sentinel, per the cfg description).
    /// <c>cl_ghost_items</c> 0 hides it entirely (QC <c>alpha 0 → drawmask 0</c>). Alpha rides the per-instance
    /// transparency, the tint an <see cref="ApplyItemTint"/> colormod spec — neither touches
    /// the shared/cached item materials; the bob+spin keeps running (driven in EntityNode). (playtest #29)
    /// </summary>
    private void DriveItemGhostFx(EntityNode node, CsqcState st, float distAlpha = 1f)
    {
        float ghost = _ghostAlphaThisFrame; // cl_ghost_items, read once a frame in DriveCsqcModelHooks
        float alpha = ghost * Mathf.Clamp(distAlpha, 0f, 1f); // QC: alpha = distFade; then alpha *= cl_ghost_items
        SetTreeTransparency(node, st, 1f - alpha);
        // The dark silhouette is a plain fill, which would turn an icon into a black square: it only fades.
        if (!node.HoldStill) ApplyItemTint(node, st, ItemTintSpec.ForColormod(_ghostColorThisFrame));
        node.SetGameplayVisible(alpha > 0.001f);
    }

    /// <summary>
    /// Drive one frame of a loot item's despawn animation (QC <c>ItemDraw</c>'s <c>ITS_EXPIRING</c> branch,
    /// client/items/items.qc:191-210): fade the item node's alpha and emit the accelerating
    /// <c>EFFECT_ITEM_DESPAWN</c> puffs at <c>origin + (0,0,16)</c>. Honors <c>cl_items_animate</c> bit 2 (fade)
    /// and bit 4 (particles); the pure timing/bit logic lives in <see cref="ItemDespawnFx"/> so it's unit-tested.
    /// </summary>
    private void DriveItemDespawnFx(Entity e, EntityNode node, CsqcState st, float distAlpha = 1f)
    {
        ItemDespawnFx fx = st.Despawn ??= new ItemDespawnFx();
        int animate = _cvItemsAnimate; // xonotic-client.cfg default 7 (bob+fade+particles)
        fx.Tick(Now(), animate, out float despawnAlpha, out bool emitPuff);

        // QC: alpha = distFade (base); then alpha *= (wait - time)/IT_DESPAWNFX_TIME — apply as a per-instance
        // transparency on the model (animate bit 2). Bit 2 clear → Tick returns 1, so only the distance fade
        // (if any) applies; both clear → opaque, just particles.
        float alpha = despawnAlpha * Mathf.Clamp(distAlpha, 0f, 1f);
        SetTreeTransparency(node, st, 1f - alpha);
        node.SetGameplayVisible(alpha > 0.001f); // hidden once fully faded (QC drawmask 0); transparency handles the gradient

        // QC: pointparticles(EFFECT_ITEM_DESPAWN, this.origin + '0 0 16', '0 0 0', 1) — same client path the
        // pickup/respawn bursts take (EffectSystem.Spawn); item_despawn resolves from effectinfo.txt.
        if (emitPuff)
            Effects.Spawn("ITEM_DESPAWN", e.Origin + new NVec3(0f, 0f, 16f));
    }

    /// <summary>
    /// QC ItemDraw's distance alpha-fade (client/items/items.qc:144-158): an item past the server's
    /// <c>g_items_maxdist</c> (the per-item networked <c>fade_end</c>; default 4500) is fully hidden, and within the
    /// last <c>cl_items_fadedist</c> (default 500) units before that it linearly fades to zero. The port doesn't
    /// network the per-item <c>fade_end</c>, so we read <c>g_items_maxdist</c> as the effective value (matching the
    /// server's <c>if(!fade_end) fade_end = autocvar_g_items_maxdist</c>, items.qc:1051) — uniform across items, the
    /// stock case. Returns the fade alpha in [0,1] (1 = no fade / disabled), to be composed multiplicatively with
    /// the availability (ghost) and expiring (despawn) fades — exactly as QC sets <c>this.alpha</c> here FIRST and
    /// then multiplies the ghost/stay/despawn factors on top. Returns 1 when the fade is disabled
    /// (<c>fade_end &lt;= 0</c>) or no view origin is available. The bbox-centre offset matches QC's
    /// <c>vlen(org - this.origin - 0.5*(mins+maxs))</c>.
    /// </summary>
    private float ItemDistanceAlpha(Entity e, NVec3? viewOrigin)
    {
        // fade_end: the per-item networked value isn't carried on the port wire, so use g_items_maxdist (the
        // server's fallback when fade_end is 0). 0 / unset → no distance fade (QC: `if(this.fade_end ...)`).
        float fadeEnd = _itemsMaxDistThisFrame;   // g_items_maxdist, read once a frame in DriveCsqcModelHooks
        if (fadeEnd <= 0f || viewOrigin is not { } org)
            return 1f;

        // QC vdist(org - this.origin, >, fade_end): a cheap squared-distance reject (0 Sqrt on 99% of items).
        float originDistSq = (org - e.Origin).LengthSquared();
        if (originDistSq > fadeEnd * fadeEnd)
            return 0f; // fully past the draw distance → hidden (QC alpha = 0)

        float fadeDist = _itemsFadeDistThisFrame; // cl_items_fadedist (default 500; 0 disables fading), read once a frame
        if (fadeDist <= 0f)
            return 1f;

        float fadeStart = Mathf.Max(500f, fadeEnd - fadeDist); // QC: max(500, fade_end - cl_items_fadedist)
        if (originDistSq <= fadeStart * fadeStart)
            return 1f; // inside the solid-draw radius

        // QC: bound(0, (fade_end - vlen(org - origin - 0.5*(mins+maxs))) / (fade_end - fade_start), 1).
        NVec3 bboxCentre = e.Origin + 0.5f * (e.Mins + e.Maxs);
        float centreDist = (org - bboxCentre).Length();
        float denom = fadeEnd - fadeStart;
        if (denom <= 0f)
            return 1f; // degenerate band → no gradient (treat as solid; the > fade_end reject already hid the far ones)
        return Mathf.Clamp((fadeEnd - centreDist) / denom, 0f, 1f);
    }

    /// <summary>
    /// Apply a whole-model transparency (0 = opaque, 1 = invisible) to every mesh of an item node — the
    /// render-side analogue of QC's per-entity <c>.alpha</c>. Uses <see cref="GeometryInstance3D.Transparency"/>
    /// (a per-instance property, NOT a material edit) so it never mutates the shared/cached item materials.
    /// (§11 R9) Pushes through the SAME cached flattened mesh list the appearance/effects passes use
    /// (3.2-2) instead of a recursive <c>GetChild</c> walk per fading item per frame, and change-gates on the
    /// last-applied value (the ghost fade is a constant — one push, not one per frame). Child <c>Visible</c> is
    /// left untouched (other systems own it); the caller hides the root node outright once fully faded.
    /// </summary>
    private static void SetTreeTransparency(EntityNode node, CsqcState st, float transparency)
    {
        transparency = Mathf.Clamp(transparency, 0f, 1f);
        List<MeshInstance3D> meshes = CsqcModelEffects.GetCachedMeshes(st.Effects, node);
        if (st.ItemFadeApplied == transparency && st.ItemFadeMeshCount == meshes.Count)
            return;
        for (int i = 0; i < meshes.Count; i++)
            meshes[i].Transparency = transparency;
        st.ItemFadeApplied = transparency;
        st.ItemFadeMeshCount = meshes.Count;
        st.StaticBatchMatVersion++;
    }

    /// <summary>The kind of paint an item wants this frame — the single input to <see cref="ApplyItemTint"/>.</summary>
    private enum ItemTintKind : byte
    {
        None,     // stock look (shared materials live, identity uniforms)
        Colormod, // QC .colormod/.glowmod multiply (ghost / weapon-stay fx tints)
        Duotone,  // the weapon two-tone paint (dropper colors / HUD-icon colors)
    }

    /// <summary>The desired item look, as one value: compare-for-equality is the whole change gate.</summary>
    private readonly record struct ItemTintSpec(ItemTintKind Kind, Godot.Vector3 Colormod, ItemPaint Paint)
    {
        /// <summary>The shaders take the colour as their glowmod alone (see <see cref="ForRelic"/>).</summary>
        public bool GlowOnly { get; init; }

        /// <summary>Whether this look writes the colormod/glowmod/shirt/pants instance uniforms.</summary>
        public bool PaintsUniforms => Kind != ItemTintKind.None;

        /// <summary>A buff relic's colour. In QuakeC it is the relic's glowmod and not its colormod
        /// (sv_buffs.qc), so it colours the glow of its shaders and does not multiply their picture
        /// (<see cref="ItemTintRules.Uniforms"/>). A plain material has no glowmod and is tinted as a whole.</summary>
        public static ItemTintSpec ForRelic(Godot.Vector3 c) => ForColormod(c) with { GlowOnly = true };

        public static readonly ItemTintSpec None = new(ItemTintKind.None, Godot.Vector3.One, default);

        /// <summary>QC/DP semantics: '0 0 0' means "leave the color unchanged", '1 1 1' is identity → None.</summary>
        public static ItemTintSpec ForColormod(Godot.Vector3 c)
            => c == Godot.Vector3.Zero || c == Godot.Vector3.One ? None : new(ItemTintKind.Colormod, c, default);

        public static ItemTintSpec ForDuotone(in ItemPaint p)
            => new(ItemTintKind.Duotone, Godot.Vector3.One, p);
    }

    /// <summary>
    /// The ONE owner of an item's paint. Callers declare the desired look (<see cref="ItemTintSpec"/>) and this
    /// derives ALL THREE render channels from it — the <see cref="PlayerSkinShader"/> instance uniforms, the
    /// per-surface override variants, and the whole-mesh dark-flat MaterialOverride — behind a single change
    /// gate (spec + mesh-list identity), so no caller can update one channel and forget the others (the
    /// stuck-tint bug class that fired three times while this machinery was split across two methods).
    ///
    /// <para>Channel rules: a colormod goes to every surface on its own, as in DarkPlaces — the model shaders take it
    /// as their <c>colormod</c>/<c>glowmod</c> uniforms, plain BaseMaterial3D surfaces get a multiplied variant.
    /// Each shader then applies its blend function's own rule (<see cref="DpMaterialRules.AllowsColormod"/>):
    /// the shipped ghost colour '-1 -1 -1' turns the body of a taken 25-health item into a black silhouette while
    /// its red glass, a multiplying blend, stays red glass. Only a mesh with a shader that has no such uniform
    /// falls back, for a DARK colormod (<see cref="ItemTintRules.IsSilhouette"/>), to a PER-ENTITY unshaded
    /// MaterialOverride over the whole mesh (per-entity because CsqcModelEffects' render-flag setters mutate any
    /// BaseMaterial3D MaterialOverride in place; properties re-asserted each push to heal that). The duotone pushes the four instance uniforms (the
    /// channel skin-shader weapon materials actually read) plus BaseMaterial3D duotone variants. Foreign
    /// MaterialOverrides (the placeholder box, MdlBuilder skins — meshes whose ONLY material lives there) are
    /// never touched. Uniforms are reset to identity when a look that painted them ends.</para>
    /// </summary>
    private static void ApplyItemTint(EntityNode node, CsqcState st, in ItemTintSpec spec)
    {
        // Fast pure-C# path for unchanged resting and ghosted items (0 Godot interop calls): when the entity's
        // model generation, desired tint spec, and render-flag reset counter match, return immediately without
        // touching GetCachedMeshes or Godot objects.
        if (st.ItemTintSpecValid && st.ItemTintModelGen == node.ModelGeneration
            && st.ItemTintSpecApplied == spec
            && (st.ItemFlatMat is null || st.ItemFlatResetVer == st.Effects.RenderFlagsResetVersion))
            return;

        List<MeshInstance3D> meshes = CsqcModelEffects.GetCachedMeshes(st.Effects, node);

        // The flat's SHADING must be re-asserted whenever CsqcModelEffects.ResetRenderFlags has run since our
        // last check — ResetRenderFlags mutates any BaseMaterial3D MaterialOverride in place (SetFullbright(false)
        // → PerPixel). Keying on RenderFlagsResetVersion preserves that heal without per-frame interop.
        if (st.ItemFlatMat is { } liveFlat && st.ItemTintSpecApplied.Kind == ItemTintKind.Colormod)
        {
            if (liveFlat.ShadingMode != BaseMaterial3D.ShadingModeEnum.Unshaded)
                liveFlat.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
            if (liveFlat.BlendMode != BaseMaterial3D.BlendModeEnum.Mix)
                liveFlat.BlendMode = BaseMaterial3D.BlendModeEnum.Mix;
            st.ItemFlatResetVer = st.Effects.RenderFlagsResetVersion;
        }

        if (st.ItemTintSpecValid && st.ItemTintSpecMeshCount == meshes.Count
            && ReferenceEquals(st.ItemTintSpecFirstMesh, FirstMesh(meshes)) && st.ItemTintSpecApplied == spec)
        {
            st.ItemTintModelGen = node.ModelGeneration;
            return;
        }

        // Channel 1 — instance uniforms. ONLY touched when the look paints them or the previously applied one did
        // (the identity reset that un-paints it). Never write identity onto uniforms we never
        // painted: other systems own that channel on some item-classified entities — the CTF flag's per-frame
        // team ApplyColormap (step 1 of this same loop) would be overwritten to a gray banner on every frame
        // this gate re-opens (spawn, model stream-in).
        bool prevPainted = st.ItemTintSpecValid && st.ItemTintSpecApplied.PaintsUniforms;
        var tint = new System.Numerics.Vector3(spec.Colormod.X, spec.Colormod.Y, spec.Colormod.Z);
        float cr = Mathf.Max(spec.Colormod.X, 0f), cg = Mathf.Max(spec.Colormod.Y, 0f), cb = Mathf.Max(spec.Colormod.Z, 0f);
        if (spec.Kind == ItemTintKind.Duotone)
            ModelTint.Apply(meshes, spec.Paint.Colormod, spec.Paint.Glowmod, spec.Paint.Shirt, spec.Paint.Pants);
        else if (spec.PaintsUniforms)
        {
            var (body, glow) = ItemTintRules.Uniforms(tint, spec.GlowOnly);
            ModelTint.Apply(meshes, new Color(body.X, body.Y, body.Z), new Color(glow.X, glow.Y, glow.Z), ModelTint.Black, ModelTint.Black);
        }
        else if (prevPainted)
            ModelTint.Apply(meshes, ModelTint.White, ModelTint.White, ModelTint.Black, ModelTint.Black);

        for (int i = 0; i < meshes.Count; i++)
        {
            MeshInstance3D mi = meshes[i];
            if (mi.Mesh is not Mesh mesh)
                continue;
            int surfaces = mesh.GetSurfaceCount();

            // Channel 2 — the whole-mesh fill, for a dark tint on a mesh with a surface that cannot be tinted.
            bool darkFlat = false;
            if (spec.Kind == ItemTintKind.Colormod)
            {
                bool all = true;
                for (int s = 0; s < surfaces && all; s++)
                    all = mesh.SurfaceGetMaterial(s) switch
                    {
                        BaseMaterial3D => true,
                        ShaderMaterial { Shader: { } shader } => TakesColormod(shader),
                        _ => false,
                    };
                darkFlat = ItemTintRules.ChannelFor(tint, all) == ItemTintChannel.Fill;
            }
            StandardMaterial3D? flat = null;
            if (darkFlat)
            {
                flat = st.ItemFlatMat ??= new StandardMaterial3D();
                flat.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
                flat.BlendMode = BaseMaterial3D.BlendModeEnum.Mix;
                flat.AlbedoColor = new Color(cr, cg, cb, 1f);
            }
            // Only touch MaterialOverride slots we own (null or our own flat) — some meshes carry their ONLY
            // material there (the unresolved-model placeholder box, MdlBuilder skins); replacing or nulling
            // those would strip them to Godot's default white. Such meshes keep their material (alpha still
            // applies), exactly the pre-duotone behavior.
            if (mi.MaterialOverride is null || ReferenceEquals(mi.MaterialOverride, st.ItemFlatMat))
                mi.MaterialOverride = darkFlat ? flat : null;

            // Channel 3 — per-surface override variants.
            for (int s = 0; s < surfaces; s++)
            {
                Material? ov = spec.Kind switch
                {
                    ItemTintKind.Duotone => DuotoneVariant(mesh.SurfaceGetMaterial(s),
                        spec.Paint.OverrideBase, spec.Paint.OverrideEmission),
                    ItemTintKind.Colormod when !darkFlat => TintVariant(mesh.SurfaceGetMaterial(s), spec.Colormod),
                    _ => null, // None, or darkFlat (the fill carries the look)
                };
                mi.SetSurfaceOverrideMaterial(s, ov);
            }
        }

        st.ItemTintSpecApplied = spec;
        st.ItemTintSpecValid = true;
        st.ItemTintSpecMeshCount = meshes.Count;
        st.ItemTintModelGen = node.ModelGeneration;
        st.ItemTintSpecFirstMesh = FirstMesh(meshes);
        st.ItemFlatResetVer = st.Effects.RenderFlagsResetVersion;
        st.StaticBatchMatVersion++;
    }

    /// <summary>Mesh-list identity fingerprint for the item tint change gate: the first mesh (null = empty).
    /// Combined with the count it catches a same-count model swap (ModelTint.TintCache pattern). The object
    /// itself rather than its instance id: asking for the id is a call into the engine, and this is asked
    /// per item per frame.</summary>
    private static MeshInstance3D? FirstMesh(List<MeshInstance3D> meshes)
        => meshes.Count > 0 ? meshes[0] : null;

    /// <summary>
    /// Paint an item's RESTING tint — what an available, un-fx'd pickup looks like. Weapons get the two-tone
    /// paint (<see cref="TryGetItemDuotone"/>): a dropped weapon keeps its DROPPER's shirt/pants until it
    /// despawns or is picked up (the next owner's drop then carries THEIR colors), a map-spawned weapon wears
    /// its HUD-icon-derived base/highlight. Relics use the buff color associated with the networked skin.
    /// Other items use the shared material. Setters are change-gated to avoid redundant material writes.
    /// </summary>
    private static void ApplyRestingItemTint(Entity e, EntityNode node, CsqcState st, bool colorsOn)
    {
        if (node.HoldStill) return; // a flat icon carries its own colours
        if (string.Equals(e.Model, "models/relics/relic.md3", StringComparison.OrdinalIgnoreCase))
        {
            var buffs = StatusEffectsCatalog.All;
            for (int i = 0; i < buffs.Count; i++)
            {
                var def = buffs[i];
                if (!def.IsBuff || def.Skin != e.Skin)
                    continue;
                ApplyItemTint(node, st, ItemTintSpec.ForRelic(new Godot.Vector3(def.Color.R, def.Color.G, def.Color.B)));
                return;
            }
        }

        ApplyItemTint(node, st, TryGetItemDuotone(e, st, colorsOn, out ItemPaint paint)
            ? ItemTintSpec.ForDuotone(paint)
            : ItemTintSpec.None);
    }

    /// <summary>
    /// The full two-channel weapon-item paint: the four <see cref="PlayerSkinShader"/> instance uniforms
    /// (the channel that reaches skin-shader weapon materials — g_*.md3 textures ship _shirt/_reflect/_glow
    /// siblings, so they compile to <see cref="PlayerSkinShader"/> and IGNORE surface overrides) plus the
    /// base/emission pair for the plain-BaseMaterial3D surface-override fallback. Both are pushed; each
    /// no-ops on the material kind it doesn't apply to.
    /// </summary>
    private readonly record struct ItemPaint(
        Color Colormod, Color Glowmod, Color Shirt, Color Pants, // instance uniforms (skin-shader surfaces)
        Color OverrideBase, Color OverrideEmission);             // BaseMaterial3D override variant (fallback)

    /// <summary>
    /// Resolve the two-tone paint for a weapon pickup, if it gets one (<c>cl_weapon_item_colors</c>, default on).
    /// A DROPPED weapon (RENDER_COLORMAPPED colormap inherited from the thrower — WeaponThrowing) keeps the
    /// dropper's colors: highlight = pants palette color (the same nibble DP feeds glowmod), base = the shirt
    /// color darkened for contrast. A MAP-SPAWNED <c>weapon_*</c> pickup derives its pair from the weapon's
    /// HUD-icon color (<see cref="Weapon.Color"/> — the registry RGB generated from the icon art): highlight =
    /// the icon color itself, base = a darker, slightly desaturated version of it (e.g. devastator orange-yellow
    /// over dark amber, crylink purple over dark plum). Non-weapon items get no duotone.
    /// </summary>
    private static bool TryGetItemDuotone(Entity e, CsqcState st, bool colorsOn, out ItemPaint paint)
    {
        paint = default;
        if (!colorsOn)
        {
            st.PaintKeyValid = false; // cvar back on → recompute
            return false;
        }

        // Per-entity resolved-paint cache: the paint is a pure function of (ItemWeaponId, Model,
        // ColorMapOverride), all of which change rarely — so the per-frame resting pass costs three compares
        // here instead of a registry probe + palette/HSV math + struct build discarded by the gate downstream.
        if (st.PaintKeyValid && st.PaintKeyCmap == e.ColorMapOverride && st.PaintKeyWeapon == e.ItemWeaponId
            && (ReferenceEquals(st.PaintKeyModel, e.Model) || st.PaintKeyModel == e.Model))
        {
            paint = st.PaintCached;
            return st.PaintHas;
        }
        bool has = ResolveItemDuotone(e, out paint);
        st.PaintKeyValid = true;
        st.PaintKeyModel = e.Model;
        st.PaintKeyCmap = e.ColorMapOverride;
        st.PaintKeyWeapon = e.ItemWeaponId;
        st.PaintHas = has;
        st.PaintCached = paint;
        return has;
    }

    private static bool ResolveItemDuotone(Entity e, out ItemPaint paint)
    {
        paint = default;
        // WEAPON pickups only. Preferred identity: the networked weapon registry id (Entity.ItemWeaponId,
        // protocol v17 — explicit, survives a mapper overriding the pickup's model). Fallback: match the item
        // MODEL filename against Weapon.ItemModel (proxies predating the decode, old demos). Ammo/health/
        // armor/powerups — and colormapped map PROPS, which also arrive with the Item kind — keep their
        // stock look. Either way ONE weapon def is resolved and the icon color derives from it in one place.
        Weapon? weapon = e.ItemWeaponId >= 0 && e.ItemWeaponId < VortexArena.Common.Gameplay.Weapons.All.Count
            ? VortexArena.Common.Gameplay.Weapons.ById(e.ItemWeaponId)
            : WeaponForModel(e.Model);
        if (weapon is not { } w)
            return false;
        var icon = new Color(w.Color.X, w.Color.Y, w.Color.Z);

        // Dropped loot carrying the thrower's packed colormap (1024 + (shirt<<4) + pants | BIT(10)) — set by
        // the server at throw time and never rewritten, so the paint stays the DROPPER's until pickup/despawn.
        if ((e.ColorMapOverride & Entity.RenderColormapped) != 0)
        {
            int lo = e.ColorMapOverride & 0x0F;
            int hi = (e.ColorMapOverride >> 4) & 0x0F;
            // Fixed t=0: the animated rainbow palette nibble would otherwise change color every frame,
            // regrowing a paint (and a material variant) per frame — a dropped weapon keeps ONE frozen
            // paint, which also matches "the colors they had when dropped".
            (float sr, float sg, float sb) = CsqcModelAppearance.ColormapPaletteColor(hi, isPants: false, 0f);
            (float pr, float pg, float pb) = CsqcModelAppearance.ColormapPaletteColor(lo, isPants: true, 0f);
            var shirt = new Color(sr, sg, sb);
            var pants = new Color(pr, pg, pb);
            // Skin-shader channel = Base's dropped-loot look exactly (csqcmodel colormap apply): shirt/pants
            // masks tinted with the dropper's palette colors, glowmod = the pants color, no darkening.
            // Plain-material fallback = the duotone contrast pair (dark shirt base, pants emission).
            paint = new ItemPaint(ModelTint.White, pants, shirt, pants,
                DarkenForBase(shirt), pants);
            return true;
        }

        // Map-spawned weapon pickup → HUD-icon-derived duotone: the whole diffuse is multiplied toward the
        // dark desaturated BASE (colormod), while the glow texture + the team-colorable shirt/pants mask
        // accents carry the HIGHLIGHT (the icon color itself).
        // Weapon.Color is a plain field defaulting to Vector3.Zero and not every def sets one (BallStealer
        // ships without it), so guard HERE rather than at the top: a colorless weapon would paint colormod
        // (0,0,0) = pure black, strictly worse than the stock look. The dropped-loot path above is deliberately
        // outside this guard — its colors come from the DROPPER, so it works for a colorless weapon too.
        if (w.Color == System.Numerics.Vector3.Zero)
            return false;
        Color baseCol = DarkenForBase(icon);
        paint = new ItemPaint(baseCol, icon, icon, icon, baseCol, icon);
        return true;
    }

    // Ghost / weapon-stay colormods, hoisted once per frame in the entity-drive pass (see the read site).
    // Only consumed by DriveItemGhostFx/DriveItemStayFx, which run inside that same pass.
    private Godot.Vector3 _ghostColorThisFrame = new(-1f, -1f, -1f);
    private Godot.Vector3 _stayColorThisFrame = new(2f, 0.5f, 0.5f);

    /// <summary>Derive the duotone BASE from a highlight: darker and slightly desaturated, so the highlight
    /// pops against it (the user-spec contrast pair). Applied as a MULTIPLY over already-mid-gray weapon
    /// diffuse textures, so V stays moderate — 0.35 would land near-black in a dim room.</summary>
    private static Color DarkenForBase(Color c)
        => Color.FromHsv(c.H, c.S * 0.8f, c.V * 0.5f);

    /// <summary>Per-model weapon-lookup cache: the item model path (".../g_rl.md3") → the weapon whose
    /// <see cref="Weapon.ItemModel"/> matches by filename (null = not a weapon item model). Keyed on the FULL
    /// networked model path. The FALLBACK identity only — the networked <see cref="Entity.ItemWeaponId"/> is
    /// preferred; the color derivation itself lives with the caller so both paths share it.</summary>
    private static readonly Dictionary<string, Weapon?> _weaponsByItemModel = new();

    private static Weapon? WeaponForModel(string model)
    {
        if (string.IsNullOrEmpty(model))
            return null;
        if (_weaponsByItemModel.TryGetValue(model, out Weapon? cached))
            return cached;
        Weapon? result = null;
        int slash = model.LastIndexOfAny(new[] { '/', '\\' });
        string file = slash >= 0 ? model[(slash + 1)..] : model;
        foreach (Weapon w in VortexArena.Common.Gameplay.Weapons.All)
        {
            if (string.IsNullOrEmpty(w.ItemModel)
                || !string.Equals(w.ItemModel, file, System.StringComparison.OrdinalIgnoreCase))
                continue;
            result = w;
            break;
        }
        _weaponsByItemModel[model] = result;
        return result;
    }

    /// <summary>Cache of duotone BaseMaterial3D variants keyed by (shared source material, base, highlight).
    /// Bounded by the few weapon-item materials × the shipped weapon/player palette; variants hold their
    /// source's textures by reference. Main-thread only (built inside the ClientWorld drive).</summary>
    private static readonly Dictionary<(Material, Color, Color), Material?> _itemDuotoneVariants = new();

    /// <summary>
    /// Get (or build) the duotone duplicate of a plain BaseMaterial3D item surface: albedo multiplied by the
    /// BASE color (gray weapon metal reads as the base hue), emission carrying the HIGHLIGHT — masked by the
    /// surface's own glow texture when it has one (the DP glowmod semantic), otherwise a soft flat accent so
    /// an unlit model still shows the highlight without turning into a slab. Returns null (no override, the
    /// shared material stays live) for ShaderMaterial surfaces — those take the paint through the
    /// <see cref="PlayerSkinShader"/> instance uniforms <see cref="ApplyItemTint"/> pushes alongside.
    /// </summary>
    private static Material? DuotoneVariant(Material? source, Color baseCol, Color highlight)
    {
        if (source is not BaseMaterial3D src)
            return null;
        var key = (source!, baseCol, highlight);
        if (_itemDuotoneVariants.TryGetValue(key, out Material? cached))
            return cached;
        var variant = (BaseMaterial3D)src.Duplicate();
        Color a = src.AlbedoColor;
        variant.AlbedoColor = new Color(a.R * baseCol.R, a.G * baseCol.G, a.B * baseCol.B, a.A);
        if (src.EmissionEnabled)
        {
            variant.Emission = highlight; // the glow texture masks it — the DP glowmod path
        }
        else
        {
            variant.EmissionEnabled = true;
            variant.Emission = highlight;
            variant.EmissionEnergyMultiplier = 0.35f; // flat accent, not a glowing slab
        }
        _itemDuotoneVariants[key] = variant;
        return variant;
    }

    /// <summary>Cache of tinted BaseMaterial3D variants keyed by (shared source material, colormod). Bounded by the
    /// few item materials × the shipped tints; variants hold their source's textures by reference. Main-thread only
    /// (built inside the ClientWorld drive).</summary>
    private static readonly Dictionary<(Material, Godot.Vector3), Material?> _itemTintVariants = new();

    /// <summary>Whether a shader has the per-entity <c>colormod</c> uniform, answered once per shader. Main-thread
    /// only, like <see cref="_itemTintVariants"/>, and emptied with it.</summary>
    private static readonly Dictionary<Shader, bool> _shaderTakesColormod = new();

    private static bool TakesColormod(Shader shader)
    {
        if (!_shaderTakesColormod.TryGetValue(shader, out bool takes))
            _shaderTakesColormod[shader] = takes = shader.Code.Contains("instance uniform vec3 colormod", StringComparison.Ordinal);
        return takes;
    }

    /// <summary>
    /// Get (or build) the tinted duplicate of a shared item surface material. DP applies colormod as a straight
    /// color multiply clamped at 0 — so albedo AND emission (QC sets <c>glowmod</c> to the same vector in the
    /// item branches) are multiplied by <c>max(colormod, 0)</c> per channel; '-1 -1 -1' therefore lands on black.
    /// Returns null (→ no override, shared material stays live) for non-BaseMaterial3D surfaces.
    /// </summary>
    private static Material? TintVariant(Material? source, Godot.Vector3 colormod)
    {
        if (source is not BaseMaterial3D src)
        {
            // [#54] A ShaderMaterial stays live: ApplyItemTint gives it the colour as an instance uniform. One without
            // that uniform keeps its own look under a bright tint (a fill would erase its picture), and is
            // covered by the whole-mesh fill under a dark one.
            return null;
        }
        var key = (source!, colormod);
        if (_itemTintVariants.TryGetValue(key, out Material? cached))
            return cached;
        float mr = Mathf.Max(colormod.X, 0f), mg = Mathf.Max(colormod.Y, 0f), mb = Mathf.Max(colormod.Z, 0f);
        var variant = (BaseMaterial3D)src.Duplicate();
        Color a = src.AlbedoColor;
        variant.AlbedoColor = new Color(a.R * mr, a.G * mg, a.B * mb, a.A);
        if (variant.EmissionEnabled)
        {
            Color em = src.Emission;
            variant.Emission = new Color(em.R * mr, em.G * mg, em.B * mb, em.A);
        }
        // A silhouette has no sheen: a lit black material would still show its highlights.
        if (ItemTintRules.IsSilhouette(new System.Numerics.Vector3(colormod.X, colormod.Y, colormod.Z)))
            variant.SpecularMode = BaseMaterial3D.SpecularModeEnum.Disabled;
        _itemTintVariants[key] = variant;
        return variant;
    }

    /// <summary>
    /// Read an "r g b" vector cvar as a colormod <see cref="Godot.Vector3"/> (QC <c>stov(autocvar_…)</c>) —
    /// negatives preserved (they're meaningful: DP clamps them to black at render time). Falls back to
    /// <paramref name="fallback"/> when unset/unparseable.
    /// </summary>
    private Godot.Vector3 CvarColormod(string name, Godot.Vector3 fallback)
    {
        if (Api.Services is null)
            return fallback;
        string s = Api.Cvars.GetString(name);
        if (!VortexArena.Common.Framework.VecParse.TryParseFloats(s, min: 3, out float[] v))
            return fallback;
        return new Godot.Vector3(v[0], v[1], v[2]);
    }

    /// <summary>
    /// QC <c>CSQCModel_LOD_Apply</c> for a player whose model has simpler versions: which one to draw at this distance.
    /// </summary>
    private int PlayerDetail(int now, Godot.Vector3 away, float scale)
        => CsqcModelLod.NextLodIndex(now, _cvPlayerDetail, away.Length() * scale, _cvLodDistance1, _cvLodDistance2);

    /// <summary>How much smaller than on a 1080-line screen without zoom a distant player appears: the other half of
    /// <see cref="PlayerDetail"/>. QC knows the zoom alone; a 4K screen shows twice the detail. An open portal may
    /// show a player from close by, so everybody is drawn in full while one is in view.</summary>
    private float DetailScale()
    {
        if (PortalRenderer.ActiveExitViewsQuake.Count > 0)
            return 0f;
        if (FrameCamera() is not { } camera)
            return 1f;
        float lines = camera.GetViewport().GetVisibleRect().Size.Y;
        return lines <= 0f ? 1f : camera.GetCameraProjection().Y.Y is > 0f and var close ? 1.333f / close * 1080f / lines : 1f;
    }

    /// <summary>
    /// Emit one frame of a CSQC-model trail (QC <c>CSQCModel_Effects_Apply</c>'s <c>trailparticles</c> continuation,
    /// csqcmodel_hooks.qc:554/611): when the effects pass returned a trail name (EF_BRIGHTFIELD -> TR_NEXUIZPLASMA, or
    /// the client-re-derived jetpack MF_ROCKET -> TR_ROCKET on this player/monster MODEL), spawn a faithful per-segment
    /// trail from the model's previous position to its current one — the same <see cref="EffectSystem.SpawnTrailSegment"/>
    /// path the projectile renderer uses (DP <c>CL_ParticleTrail</c>). The tail anchor is kept per-entity on
    /// <see cref="CsqcState"/> so successive frames join up; it resets the first frame the trail (re)activates so a
    /// spawn or a teleport doesn't draw one long streak. A null/empty trail clears the anchor (the trail stops cleanly).
    /// </summary>
    private void DriveModelTrail(Entity e, CsqcState st, string? tref, float frameTime)
    {
        if (string.IsNullOrEmpty(tref) || frameTime <= 0f)
        {
            st.HasTrailTail = false; // trail off this frame → next activation restarts the tail at the origin
            return;
        }
        NVec3 cur = e.Origin;
        // First active frame (or after a clear): start the segment at the current origin so we don't streak across
        // the whole map from a stale tail (DP seeds trail_pos at the first emission too).
        NVec3 from = st.HasTrailTail ? st.TrailTail : cur;
        // A jetpack plume must never bridge the two rooms on a crossing.
        if (!WarpzoneView.TryUnfold(MapWarpzones ?? WarpzoneTrace.AmbientManager, from, cur, out _))
            Effects.SpawnTrailSegment(tref!, from, cur, e.Velocity);
        st.TrailTail = cur;
        st.HasTrailTail = true;
    }

    /// <summary>The active camera's Quake-space origin (CSQC <c>view_origin</c>) for LOD distance, or null.</summary>
    private NVec3? ViewOrigin()
    {
        Camera3D? cam = FrameCamera();
        if (cam is null)
            return null;
        return Coords.ToQuake(cam.GlobalPosition);
    }

    private CsqcState CsqcStateFor(Entity e)
    {
        if (!_csqc.TryGetValue(e.Index, out CsqcState? st))
        {
            st = new CsqcState { IsPlayerModel = _playerModels.ContainsKey(e.Index) || IsPlayerMd3(e.Index) };
            _csqc[e.Index] = st;
        }
        return st;
    }

    /// <summary>An MD3 animator bound to a player entity (the non-skeletal player path).</summary>
    private bool IsPlayerMd3(int index)
        => _animators.TryGetValue(index, out ModelAnimator? a) && GodotObject.IsInstanceValid(a)
           && a.Entity is { } e && e.ClassName.Equals("player", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// QC <c>csqcmodel_isdead</c> for the death-fade. Base derives it from <c>IS_DEAD_FRAME(frame)</c> =
    /// <c>(frame==0||frame==1)</c> (csqcmodel_hooks.qc:374/408) — the MD3 death-anim frame convention. The
    /// VortexArena wire does NOT carry that 0/1 death frame for players (the server animates players client-side via
    /// <see cref="PlayerModel"/>/<see cref="SelectClipFromMovement"/>, and <see cref="Entity.Frame"/> is 0 for a
    /// LIVING idle player), so a literal <c>frame==0||frame==1</c> port would false-positive living players as
    /// dead. We instead use the networked DeadState / Health&lt;=0-with-real-MaxHealth, which captures the same
    /// intent faithfully against the port's wire. (Documented T58 parity note — matching Base's frame test here
    /// would reduce fidelity, not raise it.)
    /// </summary>
    private static bool IsDeadModel(Entity e)
        => e.DeadState is DeadFlag.Dying or DeadFlag.Dead || (e.Health <= 0f && e.MaxHealth > 0f);

    /// <summary>
    /// QC FORCECOLORS (csqcmodel_hooks.qc:239-327): the cl_forceplayercolors family can reassign a player's
    /// colormap (force-my-colors / force-enemy-colors / unique-enemy-colors). Returns the colormap to render with
    /// — the forced packed-palette colormap (&gt;=1024) when a force applies, else the entity's own networked team
    /// id (<see cref="Entity.Team"/>). With no <see cref="AppearanceProvider"/> wired (a pure demo) the override is
    /// inert and the entity keeps its own colormap. The pure decision is <see cref="CsqcModelAppearance.ResolveForcedColormap"/>.
    /// </summary>
    /// <summary>
    /// The colormap a player's HELD WEAPON should be tinted with — the same resolved value the player BODY
    /// gets (forcecolors + team normalization), because Base's weaponentity inherits its owner's colormap
    /// verbatim (<c>this.colormap = this.owner.colormap</c>, weaponsystem.qc:180). Public for the weapon
    /// view-entity renderer + the first-person viewmodel (playtest #36: the weapon _shirt/_pants panels sat
    /// at the black no-colormap default forever — desaturated gun panels).
    /// </summary>
    public int PlayerColormap(Entity e) => ResolveForcedColormap(e);

    private ICvarService? _fcCvars;
    private int _fcCvarVer = int.MinValue;
    private OtherPlayerSettings _others = new();
    private static readonly OtherPlayerSettings NoForce = new();
    // The forced model each player was last built with (null: their own), to tell when it is time to build again.
    private readonly Dictionary<int, (string? Model, int Skin)> _builtForced = new();
    private readonly List<Entity> _reforce = new();

    private void RefreshForceColorCvars()
    {
        ICvarService? cv = Api.Services?.Cvars;
        if (cv is null)
        {
            _fcCvars = null;
            _others = NoForce;
            return;
        }
        int ver = cv.ChangeVersion;
        if (ReferenceEquals(cv, _fcCvars) && ver != 0 && ver == _fcCvarVer)
            return;
        _fcCvars = cv;
        _fcCvarVer = ver;
        _others = OtherPlayerSettings.Read(cv.GetString);
    }

    /// <summary>The match as the forced-model and forced-colour rules see it. A client of somebody else's server is
    /// not told its own team by the host, so it is read from the player's own entity.</summary>
    private OtherPlayerMatch MatchOf(AppearanceContext ctx)
    {
        int team = ctx.MyTeam;
        if (team == 0 && ctx.Teamplay && _entityNodes.TryGetValue(ctx.LocalNetId, out EntityNode? me) && me.Entity is { IsFreed: false } self)
            team = (int)self.Team;
        return new(ctx.Teamplay, ctx.Is1v1, ctx.TeamCount, team);
    }

    private static OtherPlayerState StateOf(Entity e, AppearanceContext ctx, int own) =>
        new(e.Index, e.Index == ctx.LocalNetId, (int)e.Team, e.Model ?? "", (int)e.Skin, own);

    /// <summary>Builds the players again whose forced model is another one now: a setting changed, or a team did.
    /// Runs between frames, since the pass that notices is walking the players.</summary>
    private void RebuildReforced()
    {
        foreach (Entity e in _reforce)
            RebuildEntityModel(e);
        _reforce.Clear();
    }

    private int ResolveForcedColormap(Entity e)
    {
        int own = (int)e.Team;
        // [r15 #43] the networked packed clientcolors (16*shirt+pants — FFA profile colors, or the team-forced
        // 17*teamcode). When present, the UNFORCED colormap is the QC-form 1024+colors so ModelTint paints the
        // real shirt/pants palette (Base: .colormap follows .clientcolors); 0 falls back to the team path.
        int packed = e.Colors != 0 ? 1024 + (e.Colors & 0xFF) : 0;
        AppearanceContext? ctx = AppearanceProvider?.Invoke();
        if (ctx is null || e.ClassName == PlayerBody.ClassName)
            return packed != 0 ? packed : NormalizeTeamColormap(own);

        RefreshForceColorCvars();
        WatchForcedModel(e, ctx);

        // QC cl_survival.qc NET_HANDLE colormap override + ForcePlayercolors_Skip (CBC_ORDER_LAST): once a Survival
        // round is live/resolved, every known player wears the hardcoded survival palette — red if the client knows
        // them to be a hunter (own side mid-round; everyone at round end), green otherwise. This runs LAST in QC so
        // it overrides cl_forceplayercolors; we honor that here by returning BEFORE the force-color resolution.
        if (ctx.SurvivalActive)
        {
            bool hunter = ctx.SurvivalHunterIds is { } ids && ids.Contains(e.Index);
            return 1024 + (hunter ? SurvColorHunter : SurvColorPrey);
        }

        // playtest-bugs #8: `own` is Entity.Team = the NUM_TEAM_* color CODE (4/13/12/9), but ModelTint wants the
        // colormap nibble — normalize it (team codes → 1..4) so team PLAYERS tint the right color, not pink. A
        // forced (packed >=1024) colormap is already in colormap form, so it flows through untouched. Unforced,
        // the networked clientcolors (packed) win over the plain team nibble (#43 — FFA profile colors paint).
        OtherPlayerMatch match = MatchOf(ctx);
        OtherPlayerState who = StateOf(e, ctx, packed != 0 ? packed : NormalizeTeamColormap(own));
        (int colormap, ForcedRgbColor? color) = CsqcModelAppearance.ResolveOtherPlayerColor(_others, match, who);
        // The outline and the brighter lights of an enemy, but not of one who paid for being unseen or is dead.
        float glow = _others.EnemyGlow > 0f && CsqcModelAppearance.RelationOf(match, who) == PlayerRelation.Enemy
            && !IsDeadModel(e) && !(e.StatusEffects.Count > 0 && HasStatusEffect(e, StatusEffectsCatalog.ByName("invisibility")))
                ? _others.EnemyGlow : 0f;
        return CsqcModelAppearance.Pack(colormap, color, glow);
    }

    /// <summary>Has a player built again when the model forced on them is no longer the one they were built with.</summary>
    private void WatchForcedModel(Entity e, AppearanceContext ctx)
    {
        if (ForcedModelResolver is null || !e.ClassName.Equals("player", StringComparison.OrdinalIgnoreCase))
            return;
        (string? Model, int Skin) built = _builtForced.GetValueOrDefault(e.Index);
        if (built.Model is null && !_others.ForcesModels)
            return;
        if (CsqcModelAppearance.ResolveOtherPlayerModel(_others, MatchOf(ctx), StateOf(e, ctx, 0)) == built || _reforce.Contains(e))
            return;
        if (_reforce.Count == 0)
            Callable.From(RebuildReforced).CallDeferred();
        _reforce.Add(e);
    }

    private float Now()
    {
        if (ServerTimeProvider is not null)
            return ServerTimeProvider();
        if (ClientRenderTime.Clock > 0f)
            return ClientRenderTime.Clock;
        return Api.Services?.Clock?.Time ?? 0f;
    }

    /// <summary>Icy-blue colormod for the frozen overlay (QC ENT_CLIENT_STATUSEFFECTS frozen tint): tilts the whole
    /// model toward cold blue (blue &gt; 1 so it reads bright/frosted, red+green pulled down).</summary>
    private static readonly Color FrozenColormod = new(0.45f, 0.65f, 1.15f);

    /// <summary>True when <paramref name="e"/> currently carries the given networked status effect (decoded onto the
    /// proxy by ClientEntityView). Null-def safe — returns false if the effect isn't registered on this client.</summary>
    /// <summary>(N8) True while this entity carries any of the four Xonotic powerups (strength / shield /
    /// speed / invisibility). Buffs deliberately do not count - there are a dozen of them and a rim that
    /// lights up for every one says nothing.</summary>
    private static bool CarriesPowerup(Entity e) =>
        e.StatusEffects.Count > 0 && (
            HasStatusEffect(e, StatusEffectsCatalog.ByName("strength"))
            || HasStatusEffect(e, StatusEffectsCatalog.ByName("shield"))
            || HasStatusEffect(e, StatusEffectsCatalog.ByName("speed"))
            || HasStatusEffect(e, StatusEffectsCatalog.ByName("invisibility")));

    private static bool HasStatusEffect(Entity e, StatusEffectDef? def)
        => def is not null && StatusEffectsCatalog.Has(e, def);

    internal static float CvarF(string name, float fallback)
    {
        if (Api.Services is null) return fallback;
        string s = Api.Cvars.GetString(name);
        return string.IsNullOrWhiteSpace(s) ? fallback : Api.Cvars.GetFloat(name);
    }

    /// <summary>
    /// Position each vehicle driver at its entity and feed it the live presentation state derived from the
    /// networked entity (speed from velocity, leg frame, alive from health). Rotors/barrels/engine/heal-beam
    /// follow from there.
    /// </summary>
    private void DriveVehicles(float delta)
    {
        if (_vehicles.Count == 0)
            return;

        const float speedRef = 700f; // a representative top engine load speed (u/s) for the idle↔move crossfade
        foreach (VehicleVisuals vis in _vehicles.Values)
        {
            Entity? e = vis.Bound;
            if (e is null || e.IsFreed || !GodotObject.IsInstanceValid(vis))
                continue;

            // Follow the entity transform (Quake → Godot), like EntityNode.
            vis.Position = Coords.ToGodot(e.Origin);
            // The raptor flight controller (Raptor.Frame) writes the full nose-down/up PITCH (Angles.X) +
            // bank-on-strafe ROLL (Angles.Z) into the entity Angles, not just yaw — so build the full orientation
            // the SAME way EntityNode does (Coords.EntityBasis: DP's entity matrix, alias-model pitch reversal
            // included). The old yaw-only branch `Rotation.Y = -yaw` mirrored every flat vehicle's heading
            // (playtest-bugs #76).
            vis.Basis = Coords.EntityBasis(e.Angles, e.Model);

            float speed01 = Mathf.Clamp(
                Mathf.Sqrt(e.Velocity.X * e.Velocity.X + e.Velocity.Y * e.Velocity.Y) / speedRef, 0f, 1f);
            bool alive = !(e.Health <= 0f && e.MaxHealth > 0f);

            // Firing/boost ride the entity's networked Effects bitfield (the server vehicle frame sets them).
            bool firing = (e.Effects & VehicleEffects.Firing) != 0;
            bool boosting = (e.Effects & VehicleEffects.Boosting) != 0;

            vis.Apply(new VehicleVisuals.State
            {
                Speed01 = speed01,
                Frame = (int)e.Frame,
                Alive = alive,
                Firing = firing,
                Boosting = boosting,
                // Heal-target rides the Bumblebee's networked heal state (see VehicleHealBeam wiring).
            }, delta);
        }
    }

    // =================================================================================================
    //  Model + animation attachment
    // =================================================================================================

    private static bool IsProjectile(Entity e)
        => VortexArena.Net.NetEntityRouting.IsProjectileClass(e.ClassName);

    // =================================================================================================
    //  Vehicles (dedicated visual driver)
    // =================================================================================================

    /// <summary>
    /// Create (first sight) or re-bind a <see cref="VehicleVisuals"/> driver for a vehicle entity. The driver
    /// owns the body/rotors/barrels/engine-sound/heal-beam; <see cref="DriveVehicles"/> feeds it the live
    /// state and positions it each frame. Dependencies (effects/beams/model/sound) are wired from this client.
    /// </summary>
    private void UpdateVehicle(Entity entity, VehicleCatalog.VehicleKind kind)
    {
        if (_vehicles.TryGetValue(entity.Index, out VehicleVisuals? vis))
        {
            if (_vehicleBuiltKind.TryGetValue(entity.Index, out VehicleCatalog.VehicleKind built) && built == kind
                && GodotObject.IsInstanceValid(vis))
            {
                vis.Bound = entity;
                return;
            }
            _vehicles.Remove(entity.Index);
            _vehicleBuiltKind.Remove(entity.Index);
            if (GodotObject.IsInstanceValid(vis))
                vis.QueueFree();
        }

        vis = NewVehicleVisuals($"vehicle#{entity.Index}", entity.ClassName + " " + entity.Model);
        vis.Bound = entity;
        _vehicles[entity.Index] = vis;
        _vehicleBuiltKind[entity.Index] = kind;
    }

    // A vehicle's client-side driver with this client's effects, beams, models and sounds wired in.
    private VehicleVisuals NewVehicleVisuals(string name, string classNameOrModel)
    {
        VehicleVisuals vis = new()
        {
            Name = name,
            Effects = Effects,
            Beams = Beams,
            // Resolve a vehicle model by name through the shared resolver (wrap the name in a temp entity).
            ModelResolver = model => ModelResolver?.Invoke(new Entity { ClassName = "vehicle", Model = model }),
            SoundResolver = ResolveSound,
            AudioLoader = s => this.AudioLoader?.Invoke(s),
            DpAudioLoader = this.AudioLoader,   // the loader's own delegate: the DarkPlaces mixer's sample bank is keyed on it
        };
        AddChild(vis);
        vis.Assets = Assets;   // texture the vehicle body/guns built via ModelLoader.BuildModel/ModelAnimator
        vis.Build(classNameOrModel);
        return vis;
    }

    /// <summary>
    /// QC FORCEMODEL (csqcmodel_hooks.qc:204-235), with the "Other players" settings before it: when
    /// <c>cl_forceenemy_model</c>, <c>cl_forceteam_model</c>, <c>cl_forcemyplayermodel</c> (for a friend) or
    /// <c>cl_forceplayermodels</c> is set and the forced model resolves, build THAT model+skin for the player
    /// entity and attach it, returning true. Returns false (the caller renders the entity's own model) when no
    /// force applies, the entity isn't a player, no <see cref="AppearanceProvider"/>/<see cref="ForcedModelResolver"/>
    /// is wired, or the forced model can't be built (the QC <c>fexists</c>-miss → keep own). The forced model is a
    /// plain render node (it doesn't get the skeletal pose/animation path — a documented force-model parity note).
    /// </summary>
    private bool TryAttachForcedModel(Entity entity, EntityNode node)
    {
        if (ForcedModelResolver is null)
            return false;
        if (!entity.ClassName.Equals("player", StringComparison.OrdinalIgnoreCase))
            return false;
        AppearanceContext? ctx = AppearanceProvider?.Invoke();
        if (ctx is null)
            return false;

        RefreshForceColorCvars();
        OtherPlayerMatch match = MatchOf(ctx);
        OtherPlayerState who = StateOf(entity, ctx, 0);
        (string? Model, int Skin) want = CsqcModelAppearance.ResolveOtherPlayerModel(_others, match, who);
        _builtForced[entity.Index] = want;
        // The native server can still assign a stock model. Resolve a locally installed Forge
        // look for our own third-person body only, behind explicit friend and global overrides.
        if (want.Model is null && who.IsLocal && CvarF("sv_defaultcharacter", 0f) == 0f)
        {
            string custom = _others.MyModel;
            if (SpawnSystem.IsForgeModel(custom) && !SpawnSystem.IsForgeModel(entity.Model)
                && ForcedModelResolver(entity, custom, 0) is { } own)
            {
                AttachForcedNode(entity, node, own);
                return true;
            }
        }

        // A model that cannot be built gives way to the next in line (the port's fexists analog), down to their own.
        List<string>? missing = null;
        while (want.Model is { } model)
        {
            if (ForcedModelResolver(entity, model, want.Skin) is { } forced)
            {
                AttachForcedNode(entity, node, forced);
                return true;
            }
            (missing ??= new()).Add(model);
            want = CsqcModelAppearance.ResolveOtherPlayerModel(_others, match, who, m => !missing.Contains(m));
        }
        return false; // forced model(s) didn't resolve → fall through to the entity's own model
    }

    /// <summary>Parent a forced-model render node under the entity node and run the appearance pass on it (so the
    /// FORCECOLORS/glowmod/deathglow tint applies to the forced model too). A forced <see cref="PlayerModel"/> is
    /// registered for the per-frame skeletal pose so it animates like the entity's own model would.</summary>
    private void AttachForcedNode(Entity entity, EntityNode node, Node3D forcedNode)
    {
        node.AddChild(forcedNode);
        if (forcedNode is PlayerModel pm)
        {
            pm.RebindDirectSkinning();
            pm.Bound = entity;
            _playerModels[entity.Index] = pm;
            pm.SteppedDown = OnFootfall;
        }
        CsqcStateFor(entity).IsPlayerModel = true;
        ModelTint.ApplyAppearance(node, ResolveForcedColormap(entity), isDead: false, deathTime: 0f, isRespawnGhost: false);
    }

    /// <summary>Whose body came apart at this place. The gib event carries a place and no name, as in Xonotic,
    /// but the body stays registered, in its last pose, until its owner spawns again.</summary>
    private ModelGibs.Victim? FindGibVictim(NVec3 origin)
    {
        const float Reach = 96f, Alive = 48f;
        ulong now = VisualClock.Msec;
        PlayerModel? best = null;
        float nearest = Reach + Alive;
        foreach (PlayerModel model in _playerModels.Values)
        {
            if (!GodotObject.IsInstanceValid(model) || model.Bound is not { IsFreed: false } player
                || (model.BurstAt != 0 && now - model.BurstAt < 1000))
                continue;
            float distance = NVec3.Distance(player.Origin, origin);
            if (distance > Reach)
                continue;
            // The event can come before the news of the death, so the living count, but behind the dead.
            if (player.Alpha >= 0f && !IsDeadModel(player))
                distance += Alive;
            if (distance < nearest)
                (best, nearest) = (model, distance);
        }
        if (best?.Severed() is not { } pieces)
            return null;
        best.BurstAt = Math.Max(now, 1);
        return new ModelGibs.Victim(best, pieces, _csqc.TryGetValue(best.Bound!.Index, out CsqcState? st) ? st.Effects.Tint : default);
    }

    private void OnFootfall(PlayerModel model, VortexArena.Engine.Simulation.Footfall step)
    {
        if (model.Bound is { IsFreed: false } player)
            FootfallHook?.Invoke(player, step);
    }

    private void TryAttachModel(Entity entity, EntityNode node)
    {
        node.BuiltModel = entity.Model ?? "";
        node.BuiltSkin = (int)entity.Skin;
        if (_csqc.TryGetValue(entity.Index, out CsqcState? before))
            before.Sprite = null;
        TryAttachModelCore(entity, node);
        node.BumpModelGeneration();
        // F1-B: every model this port draws is lit from the map's baked light grid, the way DarkPlaces lights
        // every model. Done HERE, once, after whichever of the attach paths below ran, rather than in each of
        // them - the method has five separate returns and a per-path call would rot the first time a sixth is
        // added. Unconditional: grid_lit 1 is a REQUEST the shader honours only while a grid texture is bound,
        // so this is right whether the model attaches before or after the map binds one, and it survives
        // r_model_lightgrid being toggled under a live match.
        ModelTint.EnableGridLight(node, true);
    }

    private void TryAttachModelCore(Entity entity, EntityNode node)
    {
        // FORCEMODEL (csqcmodel_hooks.qc:204-235): cl_forcemyplayermodel (friend) / cl_forceplayermodels swaps the
        // player's model+skin to the forced one before it's built. When a force applies AND the forced model
        // resolves, render THAT instead of the entity's own model.
        if (TryAttachForcedModel(entity, node))
            return;

        // Players: a skeletal IQM with the CPU upper/lower split + view-pitch aim (driven each frame in _Process).
        if (PlayerModelResolver?.Invoke(entity) is { } playerModel)
        {
            playerModel.Bound = entity;
            node.AddChild(playerModel);
            playerModel.RebindDirectSkinning();
            _playerModels[entity.Index] = playerModel;
            playerModel.SteppedDown = OnFootfall;
            // Mark this entity for the per-frame CSQC appearance/deathglow pass (DriveCsqcModelHooks). The
            // networked colormap rides on Entity.Team (ClientEntityView); FFA/unknown stays untinted, native glow.
            CsqcStateFor(entity).IsPlayerModel = true;
            // Seed the tint immediately so the model isn't a frame untinted (the per-frame pass refreshes it).
            ModelTint.ApplyAppearance(node, ResolveForcedColormap(entity), isDead: false, deathTime: 0f, isRespawnGhost: false);
            return;
        }

        node.HoldStill = false;
        if (_cvSimpleItems && !entity.ItemNoSimple && IsPickup(entity)
            && SimpleItemModel(entity.Model) is { } iconPath && CosmeticModelLoader?.Invoke(iconPath, 0) is { } icon)
        {
            node.AddChild(icon);
            node.HoldStill = true;
            node.ForceSync();
            return;
        }

        Md3Data? md3 = ModelResolver?.Invoke(entity);
        if (md3 is null)
        {
            // Not an MD3 (the MD3 resolver passed): try the format-agnostic factory (IQM/DPM/MD3 via the asset
            // pipeline → textured + animated). This is what covers non-MD3 world props/items/monsters.
            if (EntityModelFactory?.Invoke(entity) is { } built)
            {
                node.AddChild(built);
                if (built is SpriteModel sprite)
                {
                    CsqcState state = CsqcStateFor(entity);
                    state.Sprite = sprite;
                    DriveSprite(entity, state);
                }
                // CSQCMODEL_AUTOUPDATE for skeletal DPM monsters (golem/spider/mage/zombie/wyvern): a networked
                // frame-driven entity plays the frame GROUP its server brain stamped onto Entity.Frame (QC mr_anim
                // → MonsterAI.DriveAnimFrame). DpmBuilder bakes the .framegroups ranges into AnimationPlayer clips
                // in group order; this binds the driver so the model actually plays idle/walk/run/melee/pain/spawn/
                // die clips through their real .dpm fps timeline instead of holding the bind pose. The attach is
                // inert for a DPM that carries no framegroup metadata (a single-clip prop) or a non-frame-driven
                // (local/demo) entity, mirroring the MD3 ModelAnimator.FollowEntityFrame gate just below.
                if (_frameDriven.Contains(entity.Index))
                    DpmFrameDriver.TryAttach(built, entity);
                return;
            }

            // Nothing resolved at all: drop a small placeholder so the entity is still visible.
            node.AddChild(new MeshInstance3D
            {
                Name = "Placeholder",
                Mesh = new BoxMesh { Size = new Vector3(24f, 56f, 24f) },
                Position = new Vector3(0f, 28f, 0f),
                MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.6f, 0.6f, 0.65f) },
            });
            return;
        }

        var skin = Assets?.LoadModelSkin(entity.Model, skinIndex: 0);
        if (md3.FrameCount > 1)
        {
            bool followEntityFrame = _frameDriven.Contains(entity.Index);
            bool isPlayer = entity.ClassName.Equals("player", StringComparison.OrdinalIgnoreCase)
                || entity.ClassName == PlayerBody.ClassName;
            // Static multi-frame MD3 props on a fixed integer frame (e.g. map jump pads with frame="2") start
            // as a shared cached static MeshInstance3D so they MultiMesh-batch with 0 morph overhead; if their
            // networked Frame ever changes, PromoteDeferredMorphAnimator swaps in a live ModelAnimator on the spot.
            if (followEntityFrame && !isPlayer && !IsCtfFlagModel(entity)
                && float.IsFinite(entity.Frame) && MathF.Floor(entity.Frame) == entity.Frame)
            {
                int frameInt = Math.Clamp((int)entity.Frame, 0, md3.FrameCount - 1);
                MeshInstance3D staticModel = ModelLoader.BuildModel(md3, frameInt, Assets, skin);
                node.AddChild(staticModel);
                CsqcState st = CsqcStateFor(entity);
                st.DeferredMorphMd3 = md3;
                st.DeferredMorphSkin = skin;
                st.DeferredMorphFrame = frameInt;
                st.DeferredMorphMesh = staticModel;
                return;
            }

            var anim = ModelAnimator.Create(md3, $"anim#{entity.Index}", Assets, skin);
            anim.Entity = entity;
            // Networked entities play their server-computed frame directly (CSQCMODEL_AUTOUPDATE); local
            // (demo) entities fall to the movement-derived clip heuristic in SelectClipFromMovement.
            anim.FollowEntityFrame = followEntityFrame;
            // Non-local player MD3 models: route the raw frame through the CSQC fallback-frame remap so a model
            // missing the melee/duckwalk anims falls back to a present frame (csqcmodel_hooks.qc:702).
            anim.UseFallbackFrame = isPlayer && anim.FollowEntityFrame;
            if (isPlayer)
                CsqcStateFor(entity).IsPlayerModel = true;
            node.AddChild(anim);
            anim.SetProcess(false); // R1: ClientWorld's cw.anim loop drives Advance(); kill the per-node callback
            _animators[entity.Index] = anim;
        }
        else
        {
            MeshInstance3D model = ModelLoader.BuildModel(md3, 0, Assets, skin);
            // The stock Onslaught shields' shared surface animates environment UVs without a blendFunc.
            // Xonotic supplies the blend via EF_ADDITIVE on the shield entity. Keep the asset's shared
            // material (also referenced by a CTF skin) intact and override only this native model instance.
            if ((entity.Effects & CsqcModelEffectFlags.EF_ADDITIVE) != 0
                && (entity.Model.Equals("models/onslaught/controlpoint_shield.md3", StringComparison.OrdinalIgnoreCase)
                    || entity.Model.Equals("models/onslaught/generator_shield.md3", StringComparison.OrdinalIgnoreCase))
                && Assets is { } assets && assets.GetShader("ons_shield") is { } shield)
            {
                _onslaughtShieldMaterial ??= DpSurfaceShader.Compile(shield, assets, forModel: true, entityAdditive: true);
                model.MaterialOverride = _onslaughtShieldMaterial;
            }
            node.AddChild(model);
        }
    }

    private void PromoteDeferredMorphAnimator(Entity entity, EntityNode node, CsqcState st)
    {
        Md3Data? md3 = st.DeferredMorphMd3;
        var skin = st.DeferredMorphSkin;
        MeshInstance3D? oldMesh = st.DeferredMorphMesh;
        st.DeferredMorphMd3 = null;
        st.DeferredMorphSkin = null;
        st.DeferredMorphMesh = null;
        if (md3 is null) return;

        // Release any MultiMesh batch ownership before swapping the child mesh out.
        if (st.StaticBatchParts is { } oldParts)
        {
            for (int i = 0; i < oldParts.Length; i++)
            {
                if (oldParts[i].HiddenByBatch)
                {
                    oldParts[i].HiddenByBatch = false;
                    oldParts[i].OwnerNode.SetBatchedByMultiMesh(false);
                }
            }
        }
        st.StaticBatchChecked = false;
        st.StaticBatchEligible = false;
        st.StaticBatchParts = null;
        CsqcModelEffects.InvalidateMeshCache(st.Effects);

        if (oldMesh is not null && GodotObject.IsInstanceValid(oldMesh))
        {
            if (oldMesh.GetParent() == node)
                node.RemoveChild(oldMesh);
            oldMesh.QueueFree();
        }

        var anim = ModelAnimator.Create(md3, $"anim#{entity.Index}", Assets, skin);
        anim.Entity = entity;
        anim.FollowEntityFrame = true;
        node.AddChild(anim);
        anim.SetProcess(false);
        _animators[entity.Index] = anim;
        node.BumpModelGeneration();
        ModelTint.EnableGridLight(anim, true);
        anim.Advance(0f);
    }

    /// <summary>
    /// True when this networked entity is a CTF flag (its resolved model lives under models/ctf/flag*). Its banner
    /// texture (banner.tga) carries a <c>banner_shirt.tga</c> companion, so AssetSystem auto-compiles it to the
    /// team-colorable <see cref="VortexArena.Game.Loaders.PlayerSkinShader"/> — the flag just needs the team
    /// colormap driven onto it like a player (playtest-bugs #8).
    /// </summary>
    private static bool IsCtfFlagModel(Entity e) =>
        e.Model is { } m && m.Contains("ctf/flag", System.StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Normalize a networked colormap / <see cref="Entity.Team"/> for <see cref="ModelTint"/>: it holds Xonotic's
    /// NUM_TEAM_* color CODE (<see cref="VortexArena.Common.Gameplay.Teams"/>: Red=4/Blue=13/Yellow=12/Pink=9),
    /// but <c>ModelTint.ColormapColors</c>/<c>TeamColor</c> were written for the colormap LOW NIBBLE (1=red..4=pink).
    /// Map the four team codes to their nibble so a team entity (player OR flag) tints the RIGHT team color; leave
    /// everything else unchanged — 0 (FFA/none) and a packed FORCECOLORS value (&gt;=1024) both flow through as-is.
    /// (playtest-bugs #8: a red flag/player rendered PINK because code 4 hit TeamColor(4)=pink.)
    /// </summary>
    /// <summary>Map a NUM_TEAM_* color CODE (Red=4/Blue=13/Yellow=12/Pink=9 — what <c>Entity.Team</c> carries)
    /// onto the colormap low NIBBLE (1..4) <see cref="ModelTint.TeamColor"/> expects; pass-through for values
    /// already in nibble/colormap form. Public: NetGame's viewmodel team tint needs the same mapping
    /// (playtest r9: the raw BLUE code 13 is no valid nibble → the first-person gun never team-tinted).</summary>
    public static int NormalizeTeamColormap(int cm) => cm switch
    {
        VortexArena.Common.Gameplay.Teams.Red => 1,    // 4  → 1 red
        VortexArena.Common.Gameplay.Teams.Blue => 2,   // 13 → 2 blue
        VortexArena.Common.Gameplay.Teams.Yellow => 3, // 12 → 3 yellow
        VortexArena.Common.Gameplay.Teams.Pink => 4,   // 9  → 4 pink
        _ => cm,
    };

    private void UpdateAnimatorState(Entity entity)
    {
        if (_animators.TryGetValue(entity.Index, out ModelAnimator? anim) && !anim.FollowEntityFrame)
            SelectClipFromMovement(entity, anim);
    }

    /// <summary>
    /// Pick a locomotion clip from the entity's state — the client-side animation selection the libs flag
    /// (walk/strafe/idle/jump/death). Dead → death; airborne → jump; moving → run; else idle. If the model
    /// registered no such clips, <see cref="ModelAnimator.PlayIfChanged"/> simply no-ops and the current
    /// (auto-detected) clip keeps playing.
    /// </summary>
    private static void SelectClipFromMovement(Entity e, ModelAnimator anim)
    {
        string clip;
        bool dead = e.DeadState is DeadFlag.Dying or DeadFlag.Dead
                    || (e.Health <= 0f && e.MaxHealth > 0f);
        if (dead)
            clip = "death";
        else if (!e.OnGround && e.MoveType is MoveType.Walk or MoveType.Step or MoveType.Fly)
            clip = "jump";
        else
        {
            float speed2 = e.Velocity.X * e.Velocity.X + e.Velocity.Y * e.Velocity.Y;
            clip = speed2 > 100f ? "run" : "idle";
        }
        anim.PlayIfChanged(clip);
    }

    // =================================================================================================
    //  Helpers
    // =================================================================================================

    private string? ResolveSound(string bareSample)
    {
        if (SoundResolver is not null)
            return SoundResolver(bareSample);
        // Default convention: res://sound/<sample>.ogg (the Xonotic sound/ tree under the project).
        return $"res://sound/{bareSample}.ogg";
    }

    /// <summary>
    /// Resolve a sample to a playable <see cref="AudioStream"/>: the VFS <see cref="AudioLoader"/> first
    /// (the real mounted content packs), then the <see cref="ResolveSound"/> <c>res://</c> fallback.
    /// Returns null to stay silent (missing sample).
    /// </summary>
    private AudioStream? LoadStream(string bareSample)
    {
        AudioStream? stream = AudioLoader?.Invoke(bareSample);
        if (stream is not null)
            return stream;

        string? resPath = ResolveSound(bareSample);
        if (string.IsNullOrEmpty(resPath) || !ResourceLoader.Exists(resPath))
            return null;
        try { return ResourceLoader.Load<AudioStream>(resPath); }
        catch { return null; }
    }

    private AudioStreamPlayer3D RentAudioPlayer()
    {
        foreach (AudioStreamPlayer3D p in _audioPool)
        {
            if (!GodotObject.IsInstanceValid(p) || p.Playing)
                continue;

            // A finished single-channel voice can be reassigned to an unrelated emitter.
            foreach (var entry in _singleChannelPlayers)
            {
                if (entry.Value != p)
                    continue;
                _singleChannelPlayers.Remove(entry.Key);
                break;
            }
            return p;
        }

        // Godot's own distance attenuation is DISABLED (we apply the DP linear curve via SetSpatialVolume each
        // frame); MaxDistance 0 = no Godot cutoff, so our gain alone decides the audible radius.
        var np = new AudioStreamPlayer3D
        {
            Name = $"sfx{_audioPool.Count}",
            Bus = "SFX",
            AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.Disabled,
            MaxDistance = 0f,
            AttenuationFilterCutoffHz = 20500f, // disable Godot's distance low-pass (DP has none — no far muffling)
        };
        AddChild(np);
        _audioPool.Add(np);
        return np;
    }

    private static string Safe(string s) => string.IsNullOrEmpty(s) ? "entity" : s;

    /// <summary>
    /// An <see cref="IEffectSink"/> that mirrors every in-process <c>EffectEmitter.Emit</c> onto the client
    /// renderer (and still forwards to whatever sink was previously installed, e.g. the recorder/network
    /// sink). This bridges server-side gameplay emission to the client visuals within one process, which is
    /// exactly the demo path; in a real client the network sink stays primary and the decoded effect comes
    /// in via <see cref="OnEffect(in EffectRequest)"/> instead.
    /// </summary>
    private readonly record struct DeferredEffect(
        string Name, NVec3 Origin, NVec3 Velocity, int Count, Color? Tint, ArcPath? Path, bool OwnShot);

    private readonly System.Collections.Concurrent.ConcurrentQueue<DeferredEffect> _deferredEffects = new();

    /// <summary>
    /// Honor <c>g_ctf_flag_glowtrails</c> (default 1): emit continuous team-colored glow/trail particles on
    /// moving carried, dropped, or passed CTF flags while leaving stationary base flags silent.
    /// </summary>
    private void DriveCtfFlagGlowTrail(Entity e, CsqcState st)
    {
        var cvars = VortexArena.Game.Menu.MenuState.Cvars;
        bool enabled = !cvars.Has(Ctf.CvarFlagGlowTrails) || cvars.GetFloat(Ctf.CvarFlagGlowTrails) != 0f;
        NVec3 cur = e.Origin;
        if (CtfFlagAttachment.ShouldEmitGlowTrail(enabled, st.FlagTrailPos, cur, st.HasFlagTrailPos))
        {
            string trailEffect = CtfFlagAttachment.TrailEffectName((int)e.Team);
            Effects.SpawnTrailSegment(trailEffect, st.FlagTrailPos, cur, e.Velocity);
        }
        st.FlagTrailPos = cur;
        st.HasFlagTrailPos = true;
    }

    internal delegate void ShotStart(ref NVec3 origin, NVec3 end, ref ArcPath? path);

    /// <summary>Moves the start of the local player's beam to the gun they are seen holding (third person).</summary>
    internal ShotStart? OwnShotStart { get; set; }

    private void DrainDeferredEffects()
    {
        while (_deferredEffects.TryDequeue(out DeferredEffect ef))
        {
            NVec3 origin = ef.Origin;
            ArcPath? path = ef.Path;
            if (ef.OwnShot) OwnShotStart?.Invoke(ref origin, ef.Velocity, ref path);
            Effects.Spawn(ef.Name, origin, ef.Velocity, ef.Count, ef.Tint, path);
        }
    }

    private sealed class RenderSink : IEffectSink
    {
        private readonly ClientWorld _world;
        public IEffectSink Inner { get; }

        public RenderSink(ClientWorld world, IEffectSink inner)
        {
            _world = world;
            Inner = inner;
        }

        public void Emit(FireballBlastEffect effect) => Inner.Emit(effect);
        public void Emit(AttachedDamageHit hit) => Inner.Emit(hit); // listen host uses its decoded recipient stream

        public void Emit(in EffectRequest request)
        {
            Inner.Emit(request);                 // keep recording / networking behaviour intact
            if (!GodotObject.IsInstanceValid(_world))
                return;

            // The bundle has everything but two kinds: what the wire cannot carry (a point effect without a count,
            // such as a lightning bolt), and the host's own muzzle flash for a shot the bundle does not name.
            bool ownFlash = request.Except is not null && ReferenceEquals(request.Except, _world.LocalHostPlayer);
            if (_world.EffectsArriveInBundles && (request.IsTrail || request.Count != 0)
                && (!ownFlash || WeaponShot.Seq != 0))
                return;

            // Drop the local host player's OWN excepted effect (their muzzle flash) — it's predicted locally on the
            // refire clock (cl_predict_weapons), so rendering the in-process copy here would double it. The networked
            // path already excludes the shooter (Send_Effect_Except → ServerNet's per-peer pass), so remote players
            // are unaffected; this only fixes the listen-server in-process mirror, which otherwise ignores Except.
            if (_world.SuppressOwnFireEffects && ownFlash)
                return;

            // Render on the client. Defer onto the node's thread — emission can come from a sim tick, and
            // building Godot nodes must happen on the main/scene thread. Capture by value (struct copy).
            string name = request.Effect?.Name ?? request.EffectName;
            NVec3 origin = request.Origin;
            NVec3 velocity = request.Velocity;
            ArcPath? path = request.ArcPath;
            int count = request.Count;
            Color? tint = null;
            if (request.ColorMin != default || request.ColorMax != default)
            {
                NVec3 mid = (request.ColorMin + request.ColorMax) * 0.5f;
                tint = new Color(mid.X, mid.Y, mid.Z);
            }

            // Enqueue onto lock-free struct queue drained on the main thread each frame (0 closure/Callable allocs).
            _world._deferredEffects.Enqueue(new DeferredEffect(name, origin, velocity, count, tint, path,
                request.ShotOwner is not null && ReferenceEquals(request.ShotOwner, _world.LocalHostPlayer)));
        }
    }
}

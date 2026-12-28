using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Game.Client;
using VortexArena.Net;
using NVec3 = System.Numerics.Vector3;
using VortexArena.Common.Presentation;

namespace VortexArena.Game.Net;

/// <summary>
/// The networked entity → renderer bridge — the Godot successor to CSQC's <c>CSQC_Ent_Update</c> /
/// <c>CSQCModel_Hook_PreUpdate</c> dispatch loop (lib/csqcmodel). <see cref="ClientNet"/> decodes the
/// delta-compressed snapshot into a per-entity <see cref="NetEntityState"/> table and interpolates each
/// remote entity's pose; this node, once per frame, reads that table and drives the actual render
/// representation in <see cref="ClientWorld"/>:
///
/// <list type="bullet">
///   <item><b>Player / Generic / Gib</b> → an <c>EntityNode</c> + <see cref="ModelAnimator"/> whose animation
///         is <b>frame-driven</b> by the networked <see cref="NetEntityState.Frame"/> (CSQCMODEL_AUTOUPDATE),
///         which is the gap this closes — remote players/monsters now play their server-computed frame instead
///         of the local movement heuristic.</item>
///   <item><b>Item</b> → a static/bobbing model node (no frame playback).</item>
///   <item><b>Projectile</b> → the <see cref="ProjectileRenderer"/> (trail/scale/spin from the catalog).</item>
///   <item><b>ViewModel</b> → the held-weapon entity, attached to its owner (see <see cref="ViewEntityRenderer"/>).</item>
///   <item><b>Nameplate</b> → a lightweight pose-only entity (radar/nameplate; no world model).</item>
/// </list>
///
/// It keeps one reusable proxy <see cref="Entity"/> per net id (the sim is Godot-free, so the renderer wants
/// an <see cref="Entity"/> to bind to). The proxy is mutated each frame from the decoded state + the
/// interpolated pose, then handed to the renderer — exactly how the QC client filled a CSQCModel entity from
/// the read functions and let the draw path consume it.
///
/// Model identity: the wire carries a numeric <see cref="NetEntityState.ModelIndex"/> (a precache slot), not a
/// classname. <see cref="ResolveModelIndex"/> (host-provided, backed by the precache table) maps it to a
/// classname/model string so projectiles classify correctly and <c>ClientWorld.ModelResolver</c> can load the
/// mesh; without it, entities fall back to kind-derived names (still renders, just less specific).
/// </summary>
public sealed partial class ClientEntityView : Node
{
    private readonly ClientNet _net;
    private readonly ClientWorld _render;
    private readonly ViewEntityRenderer _viewEntities;

    // One reusable proxy entity per net id (mutated in place each frame, like a CSQCModel slot).
    private readonly Dictionary<int, Entity> _proxies = new();
    private readonly Dictionary<int, NetEntityKind> _proxyKinds = new();
    private readonly HashSet<int> _projectileOnlyProxies = new();
    private readonly Stack<Entity> _projectileProxyPool = new(64);
    private const int MaxPooledProjectileProxies = 128;
    private readonly Dictionary<int, StaticItemCache> _staticItemCache = new();
    private readonly HashSet<int> _seen = new();

    private struct StaticItemCache
    {
        public NetEntityKind Kind;
        public NVec3 Origin, Angles, Velocity;
        public int ModelIndex, Skin, Frame, Effects, Alpha, Colormap, Colors, ColorMapOverride, Weapon;
        public CountdownIndicatorState Countdown;
        public byte Scale, ObjState, TurFlags, ObjHealthByte;
        public float Health, TurHeadPitch, TurHeadYaw, TurHeadAVelYaw;
        public NetEntityFlags Flags;
        public byte[]? StatusBlob;
        public string? Model;
    }
    private readonly List<int> _stale = new();
    private readonly Dictionary<int, ControlPointIconAnimation> _controlPointIcons = new();
    private readonly Dictionary<int, string> _playerLooks = new();
    private float _iconTime;

    // The render cache keeps some departed entries for PVS flicker. Diagnostics see this frame's set.
    internal IEnumerable<Entity> VisibleEntities
    {
        get
        {
            foreach (int id in System.Linq.Enumerable.OrderBy(_seen, id => id))
                if (_proxies.TryGetValue(id, out Entity? entity))
                    yield return entity;
        }
    }

    private sealed class ControlPointIconAnimation
    {
        public float Yaw;
        public NVec3 Punch;
        public float HitLift;
        public byte Health;
        public bool Captured;
    }

    /// <summary>
    /// Resolve a networked model index (precache slot) to a classname + model name, so the renderer can pick
    /// the right projectile type / load the right mesh. Host-provided (precache table). When null, entities
    /// use a generic kind-derived classname.
    /// </summary>
    public Func<int, (string ClassName, string Model)>? ResolveModelIndex { get; set; }

    /// <summary>
    /// Builds the world model for a third-person carried weapon (a weapon registry id → a fresh scene node),
    /// host-wired to the asset pipeline. Forwarded to the <see cref="ViewEntityRenderer"/>; when null the
    /// renderer falls back to a placeholder box.
    /// </summary>
    public Func<int, Node3D?>? WeaponModelFactory
    {
        get => _viewEntities.WeaponModelFactory;
        set => _viewEntities.WeaponModelFactory = value;
    }

    internal Func<string, Node3D?>? FlashModelFactory
    {
        set => _viewEntities.FlashModelFactory = value;
    }

    internal Func<string, ArrayMesh?[]?>? FlashFramesFactory
    {
        set => _viewEntities.FlashFramesFactory = value;
    }

    internal void Flash(in MuzzleFlashSource source)
    {
        if (source.ShooterId != _net.LocalNetId)
            _viewEntities.Flash(source);
    }

    /// <summary>The local player's own shot, predicted, on the third-person gun.</summary>
    internal void FlashPredicted(string model) => _viewEntities.Flash(_net.LocalNetId, model);

    internal bool TryGetGun(int netId, out NVec3 muzzle, out NVec3 hand) => _viewEntities.TryGetGun(netId, out muzzle, out hand);

    internal Func<int, bool>? LocalBgmModel { get; set; }
    internal bool ShowLocalBody { get; set; }
    internal NVec3? LocalBodyOrigin { get; set; }
    internal NVec3? LocalCarrierOrigin { get; set; }
    internal NVec3 LocalBodyAngles { get; set; }
    internal bool LocalBodyDucked { get; set; }
    private float? _attachedDamageMatchStart;

    public ClientEntityView(ClientNet net, ClientWorld render)
    {
        _net = net ?? throw new ArgumentNullException(nameof(net));
        _render = render ?? throw new ArgumentNullException(nameof(render));
        _viewEntities = new ViewEntityRenderer(render);
    }

    /// <summary>
    /// [T65] A replay discontinuity: forget the control-point icon animations (their hit punch and lift were drawn
    /// from a visual stream and decay over frames) and restart the icon bob clock (a running sum of frame steps since
    /// this view was made). Both would otherwise carry how many frames and draws came before a capture's seek into
    /// the clip.
    /// </summary>
    public void ClearTransients()
    {
        _controlPointIcons.Clear();
        _iconTime = 0f;
    }

    private uint _lastSnapRev = uint.MaxValue;
    private bool _hasDynamicList;
    private readonly List<int> _dynamicIds = new(32);

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        if (!_net.Accepted)
        {
            _attachedDamageMatchStart = null;
            _hasDynamicList = false;
            _lastSnapRev = uint.MaxValue;
            _dynamicIds.Clear();
            _render.ClearAttachedDamage();
            return;
        }

        using var _prof = FrameProfiler.Scope("cev.process");
        if (_net.HasMatchState)
        {
            if (_attachedDamageMatchStart is float previous && previous != _net.MatchStartTime)
                _render.ClearAttachedDamage();
            _attachedDamageMatchStart = _net.MatchStartTime;
        }

        // Interpolate all non-projectile entities on the unified presentation clock (PlayerRenderTime, aliased as
        // RemoteRenderTime for camera directors) so players, ascending bodies/ghosts, dropped flags/keys/balls,
        // movers, and gibs glide smoothly between snapshots at full render framerate (including under slowmo).
        // Projectiles and NadeOrbs still override with raw s.Origin.
        float renderTime = _net.PlayerRenderTime;
        float animationDelta = ClientRenderTime.ScaleDelta((float)delta);
        _iconTime += animationDelta;

        // (perf-investigation) the remote-entity count drives this whole loop's cost; surface it as a marker so
        // the profiler shows how many entities catharsis carries at the spawn (estimates diverged 20x).
        VortexArena.Common.Diagnostics.Prof.Mark("remote.ents", _net.RemoteIds.Count);

        uint snapRev = _net.SnapshotRevision;
        bool fullPass = !_hasDynamicList || snapRev != _lastSnapRev;
        bool localBody = !_net.IsObserving && _net.SpectatingNetId == 0 && _net.LocalState is { Kind: NetEntityKind.Player }
            && (ShowLocalBody || _net.ActiveViewLocation is not null || _render.HasAttachedDamage(_net.LocalNetId));

        if (fullPass)
        {
            _lastSnapRev = snapRev;
            _hasDynamicList = true;
            _seen.Clear();
            _dynamicIds.Clear();

            using (FrameProfiler.Scope("cev.drive"))
            foreach (int id in _net.RemoteIdKeys)
            {
                if (id == _net.LocalNetId)
                    continue;
                if (LocalBgmModel?.Invoke(id) == true || !_net.TryGetRemoteState(id, out NetEntityState s))
                    continue;

                if (!_net.SampleRemote(id, renderTime, out NVec3 origin, out NVec3 angles, out NVec3 lean))
                {
                    origin = s.Origin;
                    angles = s.Angles;
                    lean = s.Lean;
                }

                // A player leaving the PVS can remain on radar. Let CullDeparted
                // remove its previous model and weapon even though the id still exists.
                if (s.Kind == NetEntityKind.Nameplate)
                    continue;
                _seen.Add(id);
                ApplyCarriedItemAttachment(in s, renderTime, ref origin, ref angles);
                if (!TrySkipUnchangedStaticItem(id, in s, origin, angles))
                {
                    _dynamicIds.Add(id);
                    DriveEntity(id, s, origin, angles, lean, animationDelta);
                }
            }

            if (localBody && _net.LocalState is { Kind: NetEntityKind.Player } local)
            {
                _seen.Add(_net.LocalNetId);
                DriveEntity(_net.LocalNetId, local, LocalBodyOrigin ?? _net.PredictedOrigin,
                    LocalBodyOrigin.HasValue ? LocalBodyAngles : local.Angles, local.Lean, animationDelta);
            }

            using (FrameProfiler.Scope("cev.cull"))
            {
                CullDeparted();
                _viewEntities.Process();
            }
        }
        else
        {
            // Non-snapshot render frame (~90%+ of frames at high fps): nothing can spawn or depart and settled
            // static items cannot move — only interpolate active dynamic entities (players, projectiles, movers).
            using (FrameProfiler.Scope("cev.drive"))
            for (int i = 0; i < _dynamicIds.Count; i++)
            {
                int id = _dynamicIds[i];
                if (!_net.TryGetRemoteState(id, out NetEntityState s))
                    continue;
                if (!_net.SampleRemote(id, renderTime, out NVec3 origin, out NVec3 angles, out NVec3 lean))
                {
                    origin = s.Origin;
                    angles = s.Angles;
                    lean = s.Lean;
                }
                ApplyCarriedItemAttachment(in s, renderTime, ref origin, ref angles);
                DriveEntity(id, s, origin, angles, lean, animationDelta);
            }

            if (localBody && _net.LocalState is { Kind: NetEntityKind.Player } local)
            {
                DriveEntity(_net.LocalNetId, local, LocalBodyOrigin ?? _net.PredictedOrigin,
                    LocalBodyOrigin.HasValue ? LocalBodyAngles : local.Angles, local.Lean, animationDelta);
            }

            using (FrameProfiler.Scope("cev.cull"))
                _viewEntities.Process();
        }
    }

    private static bool IsStaticCacheEligible(in NetEntityState s)
        => (s.Kind == NetEntityKind.Item && s.ObjState == 0 && s.Owner == 0)
        || (s.Kind == NetEntityKind.Generic && s.ObjState == 0 && s.Velocity == NVec3.Zero && s.Frame == 0);

    /// <summary>
    /// Smoothly anchor any carried objective item (Key Hunt keys, CTF flags, Keepaway/TeamKeepaway balls, Nexball
    /// basketball, or generic player-owned items) onto its carrier's live rendered transform — local predicted pose
    /// for the local player (1P &amp; 3P), or exact interpolated pose at <paramref name="renderTime"/> for remote
    /// carriers — eliminating snapshot lag, 20 Hz orbit jitter, and carrier/item clock skew.
    /// </summary>
    private void ApplyCarriedItemAttachment(in NetEntityState s, float renderTime, ref NVec3 origin, ref NVec3 angles)
    {
        if (s.Kind != NetEntityKind.Item || s.Owner == 0)
            return;

        string modelPath = s.Model;
        if (string.IsNullOrEmpty(modelPath) && s.ModelIndex != 0 && ResolveModelIndex is not null)
            modelPath = ResolveModelIndex(s.ModelIndex).Model;
        CarriedItemKind kind = CarriedItemAttachment.ClassifyModel(modelPath);
        if (kind == CarriedItemKind.None)
            return;

        float dtFromSnapshot = renderTime - _net.LatestServerTime;

        if (s.Owner == _net.LocalNetId)
        {
            if (_net.IsObserving || _net.SpectatingNetId != 0 || _net.Health <= 0)
                return;
            if (_net.LocalState is not { Kind: NetEntityKind.Player } local)
                return;

            NVec3 carrierOrigin = LocalCarrierOrigin ?? LocalBodyOrigin ?? _net.PredictedOrigin;
            NVec3 carrierAngles = LocalCarrierOrigin.HasValue || LocalBodyOrigin.HasValue ? LocalBodyAngles : local.Angles;
            bool inVehicle = local.VehicleView.VehKind != 0;
            bool crouched = LocalBodyDucked || (local.Flags & NetEntityFlags.Crouched) != 0;
            CarriedItemAttachment.TryComputeCarriedPose(
                kind, s.Origin, local.Origin, carrierOrigin, carrierAngles,
                inVehicle, crouched, dtFromSnapshot, ref origin, ref angles);
            return;
        }

        if (!_net.TryGetRemoteState(s.Owner, out NetEntityState carrierState)
            || carrierState.Kind != NetEntityKind.Player
            || (carrierState.Flags & NetEntityFlags.Dead) != 0)
            return;

        if (!_net.SampleRemote(s.Owner, renderTime, out NVec3 remoteOrigin, out NVec3 remoteAngles, out _))
        {
            remoteOrigin = carrierState.Origin;
            remoteAngles = carrierState.Angles;
        }
        bool remoteInVehicle = carrierState.VehicleView.VehKind != 0;
        bool remoteCrouched = (carrierState.Flags & NetEntityFlags.Crouched) != 0;
        CarriedItemAttachment.TryComputeCarriedPose(
            kind, s.Origin, carrierState.Origin, remoteOrigin, remoteAngles,
            remoteInVehicle, remoteCrouched, dtFromSnapshot, ref origin, ref angles);
    }

    private static bool MatchesStaticCache(in StaticItemCache c, in NetEntityState s, NVec3 origin, NVec3 angles)
        => c.Kind == s.Kind
        && c.Origin == origin && c.Angles == angles && c.Velocity == s.Velocity
        && c.ModelIndex == s.ModelIndex && c.Skin == s.Skin && c.Frame == s.Frame
        && c.Effects == s.Effects && c.Alpha == s.Alpha
        && c.Colormap == s.Colormap && c.Colors == s.Colors
        && c.ColorMapOverride == s.ColorMapOverride && c.Weapon == s.Weapon
        && c.Scale == s.Scale && c.Flags == s.Flags && c.ObjState == s.ObjState
        && c.Health == s.Health
        && c.TurHeadPitch == s.TurHeadPitch && c.TurHeadYaw == s.TurHeadYaw
        && c.TurHeadAVelYaw == s.TurHeadAVelYaw && c.TurFlags == s.TurFlags
        && c.ObjHealthByte == s.ObjHealthByte
        && c.Countdown.Equals(s.CountdownIndicator)
        && ReferenceEquals(c.StatusBlob, s.StatusEffects)
        && string.Equals(c.Model, s.Model, StringComparison.Ordinal);

    private bool TrySkipUnchangedStaticItem(int id, in NetEntityState s, NVec3 origin, NVec3 angles)
    {
        if (!IsStaticCacheEligible(in s) || !_proxies.ContainsKey(id))
            return false;
        if (origin != s.Origin || angles != s.Angles)
            return false;
        return _staticItemCache.TryGetValue(id, out StaticItemCache c)
            && MatchesStaticCache(in c, in s, origin, angles);
    }

    // =====================================================================================
    //  Per-entity drive
    // =====================================================================================

    private void DriveEntity(int id, in NetEntityState s, NVec3 origin, NVec3 angles, NVec3 lean, float animationDelta)
    {
        // Fast skip for unchanged static pickups/items and motionless static map props (~80-160 entities per map):
        // when the proxy already exists and every visual field matches last frame, skip the 40-field copy,
        // identity lookup, status decode, and OnEntityUpdate dispatch.
        if (IsStaticCacheEligible(in s) && _proxies.ContainsKey(id))
        {
            if (_staticItemCache.TryGetValue(id, out StaticItemCache c)
                && MatchesStaticCache(in c, in s, origin, angles))
            {
                return;
            }
            _staticItemCache[id] = new StaticItemCache
            {
                Kind = s.Kind,
                Origin = origin, Angles = angles, Velocity = s.Velocity,
                ModelIndex = s.ModelIndex, Skin = s.Skin, Frame = s.Frame,
                Effects = s.Effects, Alpha = s.Alpha,
                Colormap = s.Colormap, Colors = s.Colors,
                ColorMapOverride = s.ColorMapOverride, Weapon = s.Weapon,
                Scale = s.Scale, Flags = s.Flags, ObjState = s.ObjState,
                Health = s.Health,
                TurHeadPitch = s.TurHeadPitch, TurHeadYaw = s.TurHeadYaw,
                TurHeadAVelYaw = s.TurHeadAVelYaw, TurFlags = s.TurFlags,
                ObjHealthByte = s.ObjHealthByte,
                Countdown = s.CountdownIndicator,
                StatusBlob = s.StatusEffects, Model = s.Model,
            };
        }
        else if (_staticItemCache.Count > 0)
        {
            _staticItemCache.Remove(id);
        }

        Entity e = GetOrCreateProxy(id, s.Kind, out bool newlyCreated);

        // Fill the proxy from the decoded state + interpolated pose (the CSQCModel property copy).
        e.Origin = origin;
        e.OldOrigin = origin;
        // [#50] Player BODIES are yaw-only in Base: entcs networks angles_y alone (ent_cs.qc:144-146 forces
        // X/Z to 0) and CSQCPlayer only ever writes e.angles_y (cl_player.qc:659), so looking up/down NEVER
        // pitches the model — aim pitch belongs to the animdecide upper-body layer, not the entity basis.
        // The port networks the player's full view angles (the aim), which routed players onto EntityNode's
        // pitched full-basis path and tilted the whole body. Zero pitch/roll for player kinds here — the one
        // choke point both the pure client AND the listen host render players through. The pitch isn't lost: it
        // rides the separate render-only ViewPitch field, which PlayerModel's aim-bone layer reads (#7), so the
        // torso/arms still aim up/down while the legs stay upright — the body yaw-only, the aim layer pitched.
        // Respawn ghosts rotate freely. Their pitch and roll belong to the body itself.
        if (s.Kind == NetEntityKind.Player || (s.Kind == NetEntityKind.Body && (s.Flags & NetEntityFlags.Dead) == 0))
        {
            e.Angles = new NVec3(0f, angles.Y, 0f);
            e.ViewPitch = angles.X;
        }
        else
        {
            e.Angles = angles;
            e.ViewPitch = 0f;
        }
        e.LeanAngles = lean;
        e.RagdollPose = s.Ragdoll;
        (e.CosmeticHat, e.CosmeticCape) = (s.Hat, s.Cape);
        e.Velocity = id == _net.LocalNetId && LocalBodyOrigin.HasValue ? _net.PredictedVelocity : s.Velocity;
        e.Frame = s.Frame;
        float oldSkin = e.Skin;
        e.Skin = s.Skin;
        e.ModelIndex = s.ModelIndex;
        e.CountdownIndicator = s.CountdownIndicator;
        e.Effects = s.Effects;
        // [W5-cloaked] Decode the networked render alpha (QC csqcmodel m_alpha) onto the proxy so PlayerModel/
        // EntityNode renders the Cloaked / Invisibility / fade transparency. ServerNet.QuantizeAlpha sends 0 for
        // a fully-opaque entity (costs nothing on the wire), 1..254 for a real fade (= byte/255), and 255 for the
        // QC -1 "do not render" sentinel (Running Guns hides the player model). Mirror that mapping back to the
        // float Entity.Alpha (1 = opaque; -1 = hidden, which ApplyAlpha clamps to fully transparent).
        e.Alpha = s.Alpha switch { 0 => 1f, 255 => -1f, _ => s.Alpha / 255f };
        e.Health = s.Health;
        e.Team = s.Colormap;
        e.Colors = s.Colors; // [r15 #43] packed clientcolors → shirt/pants/glow on the body + held weapon
        // RENDER_COLORMAPPED entities (dropped weapons; colormapped props/monsters): the server networks its
        // authoritative Entity.ColorMapOverride verbatim (own delta field), so ClientWorld's item tint pass
        // paints the DROPPER's shirt/pants on the loot model. This is the ONLY path that fills it for
        // rendering — the listen host renders from these same decoded proxies (ClientWorld.OnEntityUpdate has
        // no caller outside this file), so there is no shared-edict shortcut to fall back on.
        e.ColorMapOverride = s.ColorMapOverride;
        // QC .scale (DP's 1/16-step byte): EntityNode scales the model node by it; 0 = unscaled.
        e.ScaleFactor = NetEntityState.DecodeScale(s.Scale);
        // A weapon PICKUP's explicit identity (non-player Weapon field = RegistryId + 1, 0 = not a weapon
        // pickup): the render layer prefers this over matching the item model filename.
        e.ItemWeaponId = s.Kind != NetEntityKind.Player && s.Weapon > 0 ? s.Weapon - 1 : -1;
        // Players only: the raw held-weapon registry id. On non-player entities the wire Weapon field carries
        // the +1-BIASED pickup id (decoded into ItemWeaponId below) — letting it leak into ActiveWeaponId
        // would hand every raw-id consumer (Weapons.ById callers) an off-by-one weapon on item proxies.
        e.ActiveWeaponId = s.Kind == NetEntityKind.Player ? s.Weapon : -1;
        // The renderer derives the action duration from the displayed model.
        e.UpperAction = s.UpperAction;
        e.AnimActionTime = s.AnimActionTime;
        // [W14a-wepent] decode the exterior-weapon block (QC common/wepent.qh) onto the proxy: the remote third-person
        // held weapon's switch target / in-transition weapon / raise-drop phase / skin / align, plus the gun's own
        // alpha (mapped exactly like the body Alpha: 0 = opaque, 255 = hidden -1, else byte/255). Drives the remote
        // weapon switch raise/lower tween + exterior-weapon transparency (QW5; ViewEntityRenderer reads them).
        e.SwitchWeapon = s.SwitchWeapon;
        e.SwitchingWeapon = s.SwitchingWeapon;
        e.WepPhase = s.WepPhase;
        e.ViewmodelSkin = s.ViewmodelSkin;
        e.GunAlign = s.GunAlign;
        e.WepAlpha = s.WepAlpha switch { 0 => 1f, 255 => -1f, _ => s.WepAlpha / 255f };
        // [W-wepent-view] decode the per-player wepent HUD view-state (charge/clip/heat/beam) onto the proxy so a
        // spectator following this player and any third-person beam consumer can read the watched player's live
        // weapon state — the all-clients counterpart of the owner-block rings.
        e.WepentView = s.WepentView;
        // [W-vehicleview] decode the spectator-follow vehicle view-state (health/shield/energy/ammo/reload bars +
        // veh kind + weapon-2 mode + lock strength/flags) onto the proxy so a spectator FOLLOWING this player can
        // read the watched pilot's live vehicle HUD — the all-clients counterpart of the owner block. The LOCAL
        // pilot does not read this; it reads its own decoded slice off ClientNet.LocalState (captured wholesale in
        // ClientNet.HandleSnapshot). VehicleViewState.None (VehKind 0 = on-foot/observing) keeps the bit clear.
        e.VehicleView = s.VehicleView;
        // [W-nadeclient] decode the owner-only nade feedback fields (QC STAT(NADE_DARKNESS_TIME / NADE_BONUS /
        // NADE_BONUS_TYPE / NADE_BONUS_SCORE)) onto the proxy. These are 0 on every non-owner entity (the Feedback
        // bit stays clear for remotes), so they only carry data on the local player's own delta — NetGame reads them
        // off the local proxy to drive the darkness overlay + the HUD bonus-nade count/score ring.
        e.NadeDarknessTime = s.NadeDarknessTime;
        e.NadeBonus = s.NadeBonus;
        e.NadeBonusType = s.NadeBonusType;
        e.NadeBonusScore = s.NadeBonusScore;
        // [W-objstream] decode the turret-head + objective view-state onto the per-id proxy each frame (decode only;
        // no render work here). These feed the Phase-3 turret-head node (HeadWorldAngles = Entity.Angles +
        // (TurHeadPitch,TurHeadYaw,0); integrate TurHeadAVelYaw*dt for the idle head spin) and the objective HUD
        // healthbar/build-bar. ObjHealthFrac defaults to full (1f) unless the entity is an active/damaged objective.
        e.TurHeadPitch = s.TurHeadPitch;
        e.TurHeadYaw = s.TurHeadYaw;
        e.TurHeadAVelYaw = s.TurHeadAVelYaw;
        e.TurActive = (s.TurFlags & 1) != 0;
        e.ObjState = s.ObjState;
        e.ObjHealthFrac = (s.ObjState != 0 || s.ObjHealthByte != 0) ? s.ObjHealthByte / 255f : 1f;
        // QC ITS_EXPIRING (item snapshot flag): drives ClientWorld's loot despawn animation. Refreshed every
        // frame so it tracks the networked status (only ever set by the server on an expiring loot item).
        e.ItemExpiringFx = (s.Flags & NetEntityFlags.ItemExpiring) != 0;
        // QC !ITS_AVAILABLE (item snapshot flag): a picked-up item awaiting respawn → ClientWorld renders it as
        // the cl_ghost_items fade. Only ever set by the server on an unavailable item, so non-items stay available.
        e.ItemAvailable = (s.Flags & NetEntityFlags.ItemGhost) == 0;
        // QC ITS_ANIMATE1/2 (item bob+spin class): refreshed each frame from the snapshot. ANIMATE1 takes
        // priority (matches the client's if/else if). EntityNode reads this to drive the float + rotation.
        e.ItemAnimate = (s.Flags & NetEntityFlags.ItemAnimate1) != 0 ? (byte)1
                      : (s.Flags & NetEntityFlags.ItemAnimate2) != 0 ? (byte)2 : (byte)0;
        e.ItemNoSimple = (s.Flags & NetEntityFlags.NoSimpleItem) != 0;
        bool isLocalPredicted = id == _net.LocalNetId && LocalBodyOrigin.HasValue;
        // QC FL_DUCKED: a remote player's crouch drives LocomotionBlend (duck legs) + the lowered hull/nameplate.
        // For the local predicted 3P body, use live predicted crouch so slowmo doesn't lag 139ms behind prediction.
        e.IsDucked = isLocalPredicted ? LocalBodyDucked : (s.Flags & NetEntityFlags.Crouched) != 0;
        // QC IT_USING_JETPACK (common/physics/player.qc:878): a firing jetpack → the client derives
        // csqcmodel_modelflags |= MF_ROCKET, which drives the looping jetpack-fly sound + rocket trail. Carried on
        // the proxy so ClientWorld's effects pass can compose the per-player MF_ROCKET forced appearance.
        e.UsingJetpack = (s.Flags & NetEntityFlags.UsingJetpack) != 0;
        // QC FL_ONGROUND: the skeletal PlayerModel's LocomotionBlend.SelectLegs picks the JUMP clip whenever the
        // player is airborne — so without copying the networked on-ground flag onto the proxy (Entity.OnGround is
        // derived from EntFlags.OnGround), every remote player reads as in-air and is frozen in the jump pose
        // (the "bot doesn't animate" bug). For the local predicted 3P body, mirror PredictedOnGround so jumps and
        // landings don't contradict PredictedOrigin/PredictedVelocity for an entire server tick under slowmo.
        bool onGround = isLocalPredicted ? _net.PredictedOnGround : (s.Flags & NetEntityFlags.OnGround) != 0;
        if (onGround) e.Flags |= EntFlags.OnGround;
        else e.Flags &= ~EntFlags.OnGround;
        // QC csqcmodel_isdead: a corpse plays the death animation (LocomotionBlend.Dead). PlayerModel.Pose also
        // checks Health, but the proxy carries no MaxHealth, so drive the dead state straight off the networked
        // flag so a killed remote player poses dead instead of idling.
        e.DeadState = (s.Flags & NetEntityFlags.Dead) != 0 ? DeadFlag.Dead : DeadFlag.No;
        // QC ENT_CLIENT_STATUSEFFECTS read: decode the networked status-effect bitmap onto the proxy so a remote
        // entity carries the same frozen/burning/buff set the server has — the data ClientWorld's overlay pass
        // (and any consumer of Entity.StatusEffects) reads to draw the burning particles / frozen tint.
        ApplyStatusEffects(e, s.StatusEffects);
        string oldModel = e.Model;
        bool newLook = false;
        if (e.ClassName == OnslaughtControlPoint.IconClassName)
            e.ClassName = "";
        ApplyIdentity(e, s);

        // The snapshot precaches a model name, not a classname. Identify the icon independently
        // of which damage mesh is currently selected so a swap preserves the animation state.
        if (s.ObjState is 1 or 2 && e.Model.StartsWith("models/onslaught/controlpoint_icon", StringComparison.Ordinal))
        {
            e.ClassName = OnslaughtControlPoint.IconClassName;
            AnimateControlPointIcon(e, s, animationDelta);
        }
        else if (_controlPointIcons.Count > 0)
        {
            _controlPointIcons.Remove(id);
        }

        // A player may change character in the middle of a match.
        if (s.Kind == NetEntityKind.Player && e.Model.Length > 0)
        {
            newLook = _playerLooks.TryGetValue(id, out string? look) && look != e.Model;
            _playerLooks[id] = e.Model;
        }

        // Rebuild the 3D visual whenever an existing non-projectile proxy swaps model or skin in place
        // (same-kind slot reuse, item/pickup change, onslaught stage change, player look swap, buff relic swap, etc.).
        bool modelOrSkinChanged = !string.Equals(oldModel, e.Model, StringComparison.Ordinal) || oldSkin != e.Skin;
        if (!newlyCreated
            && s.Kind is not (NetEntityKind.Projectile or NetEntityKind.ViewModel or NetEntityKind.Nameplate or NetEntityKind.NadeOrb)
            && (newLook || modelOrSkinChanged))
        {
            _render.RebuildEntityModel(e);
        }

        switch (s.Kind)
        {
            case NetEntityKind.Projectile:
                // Client-side prediction (CSQC client-animated projectiles do NOT two-snapshot-interpolate):
                // hand the ProjectileRenderer the RAW authoritative origin, not the lerp-delayed interpolated
                // pose, so its predictor snaps to server truth and extrapolates locally by velocity. Using the
                // interpolated (one-snapshot-stale) origin would reintroduce the very lag the predictor removes.
                e.Origin = s.Origin;
                e.OldOrigin = s.Origin;
                // ClientWorld.IsProjectile routes this to the ProjectileRenderer (catalog-classified).
                _render.OnEntityUpdate(e);
                break;

            case NetEntityKind.ViewModel:
                // The local player's own held weapon is the first-person ViewModel, not a world entity — only
                // render OTHER players' carried weapons (third-person attachment).
                if (s.Owner != _net.LocalNetId)
                    _viewEntities.Update(e, s);
                break;

            case NetEntityKind.Nameplate:
                // Pose-only (radar/nameplate). No world model; the HUD/radar reads the state separately.
                break;

            case NetEntityKind.Player:
                // Animated networked actor + its held-weapon view-entity (wepent) attached third-person.
                _render.OnEntityUpdate(e, frameDriven: true);
                _viewEntities.Update(e, s);
                break;

            case NetEntityKind.Body:
            case NetEntityKind.Generic:
            case NetEntityKind.Gib:
                // Animated networked actors: drive the model frame straight from the network (autoupdate).
                _render.OnEntityUpdate(e, frameDriven: true);
                break;

            case NetEntityKind.NadeOrb:
                // [W-nadeclient] heal/ammo/entrap/veil/darkness orb effect entity. Map the networked orb block onto
                // the proxy and route it to the dedicated NadeOrbRenderer (wired through ClientWorld like the
                // ProjectileRenderer). The orb is otherwise static — its Origin rides the normal Origin field, so use
                // the RAW server origin (no two-snapshot interp) the same way projectiles do.
                e.NadeBonusType = s.OrbType;
                e.NadeOrbExpire = s.OrbExpire;
                e.OrbRadiusClient = s.OrbRadius;
                e.Origin = s.Origin;
                // NadeOrbs is wired by NetGame.SetupCameraAndHud, which runs right after SetupRender (where this
                // view is built); a stray orb delta before that wiring is a no-op rather than a null deref.
                _render.NadeOrbs?.OnSpawn(e);
                _render.NadeOrbs?.OnUpdate(e);
                break;

            case NetEntityKind.Item:
            default:
                // Static/bobbing pickups: render the model, no frame playback.
                _render.OnEntityUpdate(e, frameDriven: false);
                break;
        }
    }

    private void AnimateControlPointIcon(Entity e, in NetEntityState state, float delta)
    {
        if (!_controlPointIcons.TryGetValue(e.Index, out ControlPointIconAnimation? animation))
        {
            animation = new ControlPointIconAnimation();
            _controlPointIcons.Add(e.Index, animation);
        }

        // QC cpicon_draw: the icon bobs even while building. Its opacity expresses build progress.
        e.Origin.Z += 9f * (1f - MathF.Cos(1.875f * _iconTime));
        if (state.ObjState == 2)
        {
            if (animation.Captured && state.ObjHealthByte < animation.Health)
            {
                animation.Punch = new NVec3(RandomPunchAngle(), RandomPunchAngle(), RandomPunchAngle());
                animation.HitLift = VisualRandom.EntityView.Signed() * 15f;
            }

            animation.HitLift = MathF.Max(0f, animation.HitLift - 3f * delta);
            float step = 60f * delta;
            animation.Punch = new NVec3(
                Mathf.MoveToward(animation.Punch.X, 0f, step),
                Mathf.MoveToward(animation.Punch.Y, 0f, step),
                Mathf.MoveToward(animation.Punch.Z, 0f, step));
            animation.Yaw = (animation.Yaw + animation.Punch.Y + 45f * delta) % 360f;
            e.Angles += new NVec3(animation.Punch.X, animation.Yaw, animation.Punch.Z);
            e.Origin.Z += animation.HitLift;
            animation.Captured = true;
        }
        else
        {
            animation.Captured = false;
            animation.Punch = NVec3.Zero;
            animation.Yaw = 0f;
            animation.HitLift = 0f;
            if (state.ObjState == 1)
                e.Alpha *= e.ObjHealthFrac;
        }
        animation.Health = state.ObjHealthByte;
    }

    private static float RandomPunchAngle()
    {
        float angle = 8f + 17f * VisualRandom.EntityView.NextSingle();
        return VisualRandom.EntityView.Next(2) == 0 ? angle : -angle;
    }

    /// <summary>Set the proxy's classname/model from the snapshot + precache resolver, clearing stale strings.</summary>
    private void ApplyIdentity(Entity e, in NetEntityState s)
    {
        NetEntityRouting.ResolveIdentity(s.Kind, s.Model, s.ModelIndex, ResolveModelIndex, out string className, out string model);
        e.ClassName = className;
        e.Model = model;
    }

    /// <summary>
    /// Decode the networked status-effect bitmap (QC <c>ENT_CLIENT_STATUSEFFECTS</c>) onto a proxy entity: rebuild
    /// its <see cref="Entity.StatusEffects"/> list from the full snapshot the server packed. The blob is the full
    /// bitmap each time it's networked (delta-resent only on change), so a clear-and-refill is correct — a null or
    /// empty blob (the "no effects" / "effects cleared" case) leaves the list empty. The per-effect
    /// <c>Strength</c> isn't networked (the QC wire carries only time + flags), so it's defaulted; the overlays
    /// only need the effect's PRESENCE + timer, which round-trip exactly.
    /// </summary>
    internal static void ApplyStatusEffects(Entity e, byte[]? blob)
    {
        // The blob is delta-resent only on change, so its reference is stable while unchanged — skip the re-decode
        // (StatusEffectsCatalog.Read allocates a dictionary) when it's the same blob we last applied. This runs
        // every render frame per remote entity AND for the pure-client HUD mirror, so the skip is real gen0 relief.
        if (ReferenceEquals(blob, e.LastStatusBlob))
            return;
        e.LastStatusBlob = blob;

        List<ActiveStatusEffect> list = e.StatusEffects;
        if (list.Count == 0 && (blob is null || blob.Length == 0))
            return; // common case: no effects either side — nothing to do
        list.Clear();
        if (blob is null || blob.Length == 0)
            return;
        StatusEffectsCatalog.ReadInto(blob, list);
    }

    private Entity GetOrCreateProxy(int id, NetEntityKind kind, out bool newlyCreated)
    {
        if (_proxies.TryGetValue(id, out Entity? e))
        {
            if (_proxyKinds.TryGetValue(id, out NetEntityKind prevKind) && prevKind == kind)
            {
                newlyCreated = false;
                return e;
            }
            // Same net ID transitioned to a different NetEntityKind without an intervening CullDeparted:
            // tear down the previous entity's visual/cache state cleanly so stale identity cannot leak.
            _unseenSince.Remove(id);
            _controlPointIcons.Remove(id);
            _viewEntities.Remove(id);
            _render.NadeOrbs?.OnRemove(id);
            _render.OnEntityRemove(id, e.Origin);
            _proxies.Remove(id);
            _proxyKinds.Remove(id);
            _staticItemCache.Remove(id);
            _playerLooks.Remove(id);
            if (_projectileOnlyProxies.Remove(id) && _projectileProxyPool.Count < MaxPooledProjectileProxies)
            {
                ResetProjectileProxy(e, 0);
                _projectileProxyPool.Push(e);
            }
        }

        if (kind == NetEntityKind.Projectile && _projectileProxyPool.Count > 0)
        {
            e = _projectileProxyPool.Pop();
            ResetProjectileProxy(e, id);
            _projectileOnlyProxies.Add(id);
        }
        else
        {
            e = new Entity { Index = id };
            if (kind == NetEntityKind.Projectile)
                _projectileOnlyProxies.Add(id);
        }
        _proxies[id] = e;
        _proxyKinds[id] = kind;
        newlyCreated = true;
        return e;
    }

    private static void ResetProjectileProxy(Entity e, int id)
    {
        e.Index = id;
        e.IsFreed = false;
        e.Presence = null;
        e.ClassName = "";
        e.Model = "";
        e.NetName = "";
        e.Origin = default;
        e.OldOrigin = default;
        e.Angles = default;
        e.Velocity = default;
        e.LeanAngles = default;
        e.ViewPitch = 0f;
        e.Frame = 0f;
        e.Skin = 0f;
        e.ModelIndex = 0;
        e.Effects = 0;
        e.Alpha = 1f;
        e.Health = 0f;
        e.Team = 0f;
        e.Colors = 0;
        e.ColorMapOverride = 0;
        e.ScaleFactor = 0f;
        e.ItemWeaponId = -1;
        e.ActiveWeaponId = -1;
        e.CsqcProjectileBouncing = false;
        e.Flags = default;
        e.DeadState = DeadFlag.No;
        e.LastStatusBlob = null;
        e.StatusEffects.Clear();
    }

    // [crash fix 2026-07-26] PVS-flicker grace: sv_cullentities_pvs removes an entity from the snapshot
    // the moment it leaves the client's PVS and re-adds it on return. Tearing the render node down on
    // FIRST absence rebuilt the same ModelAnimators over and over (measured: 107 full mesh+material
    // builds in 100 s of implosion fly-around), flooding the finalizer thread with RenderingServer
    // frees that race the main thread's surface updates — the 0xC0000374 heap corruption. Instead:
    // hide the node on first absence and only tear down after a sustained absence. Projectiles are
    // exempt (their removal carries impact semantics and must stay immediate).
    private const ulong CullGraceMs = 750;
    private readonly Dictionary<int, ulong> _unseenSince = new();
    private readonly List<int> _returned = new();

    /// <summary>Remove proxies (and their render nodes) for ids the server stopped sending this frame.</summary>
    private void CullDeparted()
    {
        ulong now = VortexArena.Game.Client.VisualClock.Msec; // [T65] the hide-then-cull grace on the capture clock under video capture

        // Ids that came BACK inside the grace window: unhide, forget the absence.
        _returned.Clear();
        foreach (KeyValuePair<int, ulong> kv in _unseenSince)
            if (_seen.Contains(kv.Key))
                _returned.Add(kv.Key);
        for (int i = 0; i < _returned.Count; i++)
        {
            _unseenSince.Remove(_returned[i]);
            _render.SetEntityHidden(_returned[i], false);
        }

        _stale.Clear();
        foreach (KeyValuePair<int, Entity> kv in _proxies)
            if (!_seen.Contains(kv.Key))
                _stale.Add(kv.Key);

        for (int i = 0; i < _stale.Count; i++)
        {
            int id = _stale[i];
            Entity e = _proxies[id];
            // Grace path (non-projectiles): first absence hides; teardown only after CullGraceMs.
            if (!_render.Projectiles.IsTracking(id))
            {
                if (!_unseenSince.TryGetValue(id, out ulong since))
                {
                    _unseenSince[id] = now;
                    _controlPointIcons.Remove(id);
                    _render.SetEntityHidden(id, true);
                    continue;
                }
                if (now - since < CullGraceMs)
                    continue;
            }
            _unseenSince.Remove(id);
            _viewEntities.Remove(id);
            // [W-nadeclient] tear down the orb render state for a departed id. The NadeOrbRenderer only tracks
            // nade_orb ids, so this is a harmless no-op for any non-orb entity — same idempotent contract as
            // ProjectileRenderer's removal path.
            _render.NadeOrbs?.OnRemove(id);
            _render.OnEntityRemove(id, e.Origin);
            _proxies.Remove(id);
            _proxyKinds.Remove(id);
            _staticItemCache.Remove(id);
            _playerLooks.Remove(id);
            if (_projectileOnlyProxies.Remove(id) && _projectileProxyPool.Count < MaxPooledProjectileProxies)
            {
                ResetProjectileProxy(e, 0);
                _projectileProxyPool.Push(e);
            }
        }
    }

    public override void _ExitTree()
    {
        _viewEntities.Clear();
        _projectileProxyPool.Clear();
        _projectileOnlyProxies.Clear();
        _proxyKinds.Clear();
    }
}

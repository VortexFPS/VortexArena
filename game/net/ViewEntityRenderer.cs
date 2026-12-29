using System.Collections.Generic;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Game.Client;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Net;

/// <summary>
/// Renders the held-weapon view-entities of networked players — the C# successor to CSQC's
/// <c>CL_SpawnWeaponentity</c> / the <c>wepent</c> weapon-entity channel (lib/csqcmodel + weapons/weapons.qc).
/// A remote player carries its active weapon id in <see cref="NetEntityState.Weapon"/>; this renderer attaches
/// (and swaps, on weapon change) that weapon's world model to the player, co-located with the player's
/// interpolated pose at a hand offset. A standalone <see cref="NetEntityKind.ViewModel"/> entity (a thrown gun
/// / detached weapon model) renders its own <see cref="NetEntityState.ModelIndex"/> the same way.
///
/// It owns its weapon nodes as children of the <see cref="ClientWorld"/> (so they live in the render tree and
/// are freed when it is). The actual mesh is host-injected via <see cref="WeaponModelFactory"/> (wired to the
/// asset pipeline's weapon world models); without it, a small placeholder stands in so the attachment is visible.
/// </summary>
public sealed class ViewEntityRenderer
{
    private readonly ClientWorld _render;

    /// <summary>Builds the world model for a weapon registry id (host-wired to the asset pipeline). Null → placeholder.</summary>
    public Func<int, Node3D?>? WeaponModelFactory { get; set; }
    public Func<string, Node3D?>? FlashModelFactory { get; set; }
    internal Func<string, ArrayMesh?[]?>? FlashFramesFactory { get; set; }

    /// <summary>The hand offset (Godot local space, relative to the player's posed frame) the weapon sits at.</summary>
    public Vector3 HandOffset { get; set; } = new(6f, 36f, -18f);

    // Fallback for a mesh without a calibrated hand pose.
    private const float SwitchLowerDistance = 22f; // Godot units the gun dips below the hand when fully lowered

    private sealed class CachedWeapon
    {
        public Node3D Model = null!;
        public Node3D? Muzzle;
        public MeshInstance3D[] Meshes = System.Array.Empty<MeshInstance3D>();
        public GeometryInstance3D[] Geometries = System.Array.Empty<GeometryInstance3D>();
        public bool HasShader;
        public bool CanPool = true;
        public float LastAlpha = float.NaN;
        public StandardMaterial3D? GlowMaterial;
        public Color LastGlow = new(float.NaN, float.NaN, float.NaN);
        public bool ShaderGlowActive;
        public int LastColormap = int.MinValue;
    }

    private sealed class Held
    {
        public Node3D Holder = null!;  // posed to the player frame each Update
        public Node3D? Model;          // the currently visible weapon model child
        public CachedWeapon? ActiveWeapon;
        public readonly Dictionary<int, CachedWeapon> WeaponCache = new();
        public int WeaponId = int.MinValue;
        public readonly MuzzleFlashModel Flash = new();
        public Node3D? Muzzle;
        public bool Hidden;

        // [#34] Hand-tag attachment (QC CL_ExteriorWeaponentity_Think: gettagindex "tag_weapon" else
        // setattachment "bip01 r hand", weaponsystem.qc:158-165). When the owner's skeletal model exposes its
        // weapon-bone marker (PlayerModel.TagWeaponMarker via ClientWorld.GetAttachmentMarker), the holder is
        // reparented UNDER that marker with an identity transform — the bone pose IS the gun pose — and
        // RestOffset goes to zero. While the owner's model is still streaming (no marker yet) the holder falls
        // back to the old origin+yaw pose with the fixed HandOffset; every Update re-checks, so the gun snaps
        // onto the hand the frame the skeleton lands.
        public Node3D? AttachedTo;     // the hand marker we're parented under (null = origin+HandOffset fallback)
        public Vector3 RestOffset;     // the model's rest position under the holder (Zero attached, HandOffset not)

        // [W14a QW5] Remote weapon-switch render state (decoded from the wepent block onto the proxy Entity).
        public byte SwitchPhase;       // last seen WepPhase (0 ready, 1 = WS_RAISE, 2 = WS_DROP)
        public float Scale = 1f;       // size the holder has in the hand, see PlayerAnimation.HeldWeaponScale
        public float SwitchOffset;     // [0,1] raise/lower lerp: 0 = fully raised (rest), 1 = fully lowered
        public Vector3 LastModelPos;
        public bool HasLastModelPos;
    }

    private readonly Dictionary<int, Held> _held = new();
    // Cross-player exterior weapon model pool: avoids LoadModel/MeshInstance3D/QueueFree churn whenever a
    // player leaves PVS past CullGraceMs and later re-enters or respawns with the same weapon.
    private readonly Dictionary<int, Stack<CachedWeapon>> _weaponPool = new();
    private const int MaxPooledWeaponsPerKey = 16;

    private static readonly StringName s_tagWeaponName = "tag_weapon";

    public ViewEntityRenderer(ClientWorld render) => _render = render;

    // The bone pose IS the gun pose, apart from the size the fingers are fitted to as well.
    private static void SeatInHand(Held h)
    {
        h.Scale = PlayerAnimation.HeldWeaponScale;
        h.Holder.Transform = new Transform3D(Basis.FromScale(Vector3.One * h.Scale), Vector3.Zero);
    }

    /// <summary>Use the actual attack. A late packet must never flash the replacement gun.</summary>
    public void Flash(in MuzzleFlashSource source)
    {
        if (source.ShooterId <= 0 || _render.IsShadowOnly(source.ShooterId) || (uint)source.WeaponId >= Weapons.Count
            || !_held.TryGetValue(source.ShooterId, out Held? held) || held.WeaponId != source.WeaponId
            || held.Muzzle is not { } socket || !GodotObject.IsInstanceValid(socket) || !socket.IsVisibleInTree())
            return;

        WeaponFlash flash = WeaponFlash.For(Weapons.ById(source.WeaponId), source.Mode);
        held.Flash.Play(socket, FlashModelFactory, flash.Model, firstPerson: false, FlashFramesFactory);
    }

    /// <summary>The flash model of a shot this client predicted, on the gun <paramref name="netId"/> holds.</summary>
    public void Flash(int netId, string model)
    {
        if (TryGetHeld(netId, out Held held) && held.Muzzle is { } socket && GodotObject.IsInstanceValid(socket))
            held.Flash.Play(socket, FlashModelFactory, model, firstPerson: false, FlashFramesFactory);
    }

    private bool TryGetHeld(int netId, out Held held)
        => _held.TryGetValue(netId, out held!) && !held.Hidden && !_render.IsShadowOnly(netId)
            && held.Model is { } model && GodotObject.IsInstanceValid(model) && model.IsVisibleInTree();

    /// <summary>Where the barrel and the hand of the gun <paramref name="netId"/> is seen holding are now, in Quake
    /// space. False when no gun is drawn for them.</summary>
    public bool TryGetGun(int netId, out System.Numerics.Vector3 muzzle, out System.Numerics.Vector3 hand)
    {
        muzzle = hand = default;
        if (!TryGetHeld(netId, out Held held)) return false;
        hand = Coords.ToQuake(held.Model!.GlobalPosition);
        muzzle = held.Muzzle is { } socket && GodotObject.IsInstanceValid(socket)
            ? Coords.ToQuake(socket.GlobalPosition) : hand;
        return true;
    }

    /// <summary>
    /// Where the muzzle of the gun in this player's hands is drawn. False while the player shows none.
    /// </summary>
    public bool TryGetMuzzlePose(int playerId, NVec3 velocity, out MuzzlePose pose)
    {
        pose = default;
        if (!_held.TryGetValue(playerId, out Held? held) || held.Muzzle is not { } socket
            || !GodotObject.IsInstanceValid(socket) || !socket.IsVisibleInTree())
            return false;
        Transform3D muzzle = socket.GlobalTransform;
        Vector3 grip = held.Holder.GlobalPosition;
        // The model's own axes: +X forward, +Y up, -Z left.
        Vector3 up = muzzle.Basis.Y.Normalized();
        pose = new MuzzlePose
        {
            Origin = Coords.ToQuake(muzzle.Origin),
            Forward = Coords.ToQuake(muzzle.Basis.X.Normalized()),
            Left = Coords.ToQuake(-muzzle.Basis.Z.Normalized()),
            Up = Coords.ToQuake(up),
            Velocity = velocity,
            Eject = Coords.ToQuake(grip.Lerp(muzzle.Origin, 0.35f) + up * 2f),
            Gun = held.WeaponId,
        };
        return true;
    }

    /// <summary>
    /// Update (or create) the weapon view-entity for <paramref name="e"/>: a player shows its
    /// <see cref="NetEntityState.Weapon"/>; a ViewModel entity shows its own model. Re-poses the holder to the
    /// entity's interpolated transform and rebuilds the mesh only when the weapon id actually changes.
    /// </summary>
    public void Update(Entity e, in NetEntityState s)
    {
        // A dead player or a player with no weapon shows nothing. For a live player still in the match, hide the
        // holder and preserve its cached weapon models so respawns never re-build + QueueFree every weapon mesh.
        int weaponId = s.Kind == NetEntityKind.ViewModel ? -2 /* sentinel: use model index */ : s.Weapon;
        bool wantWeapon = (s.Flags & NetEntityFlags.Dead) == 0
                          && (s.Kind == NetEntityKind.ViewModel || weaponId >= 0);
        if (!wantWeapon)
        {
            if (s.Kind == NetEntityKind.Player && _held.TryGetValue(e.Index, out Held? existing))
            {
                if (!existing.Hidden)
                {
                    existing.Hidden = true;
                    existing.Flash.Clear();
                    if (GodotObject.IsInstanceValid(existing.Holder))
                        existing.Holder.Visible = false;
                }
            }
            else
            {
                Remove(e.Index);
            }
            return;
        }

        if (!_held.TryGetValue(e.Index, out Held? h))
        {
            h = new Held { Holder = new Node3D { Name = $"wepent#{e.Index}" }, RestOffset = HandOffset };
            if (GodotObject.IsInstanceValid(_render))
                _render.AddChild(h.Holder);
            _held[e.Index] = h;
        }
        else if (h.Hidden)
        {
            h.Hidden = false;
            if (GodotObject.IsInstanceValid(h.Holder))
                h.Holder.Visible = true;
        }

        bool playerHeld = s.Kind == NetEntityKind.Player;

        // [#34] Attach a player's held weapon to the owner's HAND marker when available (QC setattachment to
        // tag_weapon / "bip01 r hand"); fall back to the origin+yaw fixed-offset pose while the skeletal model
        // is still streaming. Fast-path when already attached to the exact same marker (0 StringName allocs,
        // 0 Node.Name / GetParent() Godot interop calls per bot per frame!).
        if (GodotObject.IsInstanceValid(h.Holder))
        {
            Node3D? marker = s.Kind == NetEntityKind.Player ? _render.GetAttachmentMarker(e.Index, "tag_weapon") : null;
            if (marker is not null && ReferenceEquals(h.AttachedTo, marker))
            {
                // Already attached to this live hand marker — bone pose IS the gun pose; nothing to reparent.
                if (h.Scale != PlayerAnimation.HeldWeaponScale)
                    SeatInHand(h);
            }
            else
            {
                bool markerUsable = marker is not null && GodotObject.IsInstanceValid(marker)
                    && !ReferenceEquals(marker, _render) && marker.Name == s_tagWeaponName;
                if (markerUsable)
                {
                    if (h.Holder.GetParent() != marker)
                    {
                        h.Holder.Reparent(marker!, keepGlobalTransform: false);
                        SeatInHand(h);
                    }
                    h.Holder.Visible = true; // a body returned to the pool hides what it was carrying
                    h.AttachedTo = marker;
                    h.RestOffset = Vector3.Zero;
                    h.HasLastModelPos = false;
                    if (h.Model is not null && GodotObject.IsInstanceValid(h.Model))
                    {
                        h.Model.Position = h.RestOffset; // re-seat immediately (AdvanceSwitch keeps it fresh)
                        h.LastModelPos = h.RestOffset;
                        h.HasLastModelPos = true;
                    }
                    _render.InvalidateEntityMeshCache(e.Index);
                }
                else
                {
                    if (h.AttachedTo is not null)
                    {
                        // Marker went away (model rebuild / respawn) — fall back to the render-root pose.
                        if (GodotObject.IsInstanceValid(_render) && h.Holder.GetParent() != _render)
                            h.Holder.Reparent(_render, keepGlobalTransform: false);
                        h.AttachedTo = null;
                        h.RestOffset = HandOffset;
                        h.HasLastModelPos = false;
                        _render.InvalidateEntityMeshCache(e.Index);
                    }
                    // Without a hand yet it hangs in the open, which must not show in that player's own view.
                    if (playerHeld) h.Holder.Visible = !_render.IsShadowOnly(e.Index);
                    // Pose the holder to the player's interpolated frame (same Quake→Godot mapping as EntityNode).
                    h.Holder.Position = Coords.ToGodot(e.Origin);
                    h.Holder.Basis = Coords.YawBasis(e.Angles.Y); // +θ about Godot +Y (playtest-bugs #76)
                }
            }
        }

        // [W14a QW5] Pick which model to show during a switch, faithful to view.qc viewmodel_draw: WS_DROP
        // (phase 2) lowers the OLD weapon out of the hand, then at the bottom the model swaps and WS_RAISE
        // (phase 1) raises the NEW weapon (.m_switchingweapon) into place. Outside a transition (phase 0) show the
        // settled active weapon. Standalone ViewModel entities ignore the wepent block (model index only).
        int displayWeaponId = playerHeld ? e.DisplayWeaponId : weaponId;

        // Swap visible cached weapon model on weapon change (builds each weapon once per player and hides
        // inactive weapons instead of QueueFree + LoadModel on every bot weapon switch or respawn).
        int key = s.Kind == NetEntityKind.ViewModel ? -1 - s.ModelIndex : displayWeaponId;
        if (h.WeaponId != key || h.ActiveWeapon is null || !GodotObject.IsInstanceValid(h.ActiveWeapon.Model))
        {
            h.WeaponId = key;
            h.Flash.Clear();
            if (h.ActiveWeapon is { } prev && GodotObject.IsInstanceValid(prev.Model))
                prev.Model.Visible = false;

            if (!h.WeaponCache.TryGetValue(key, out CachedWeapon? cw) || !GodotObject.IsInstanceValid(cw.Model))
            {
                cw = TryRentPooledWeapon(key);
                if (cw is not null)
                {
                    cw.LastAlpha = float.NaN;
                    cw.LastGlow = new Color(float.NaN, float.NaN, float.NaN);
                    cw.LastColormap = int.MinValue;
                    cw.ShaderGlowActive = false;
                    cw.Model.Position = h.RestOffset;
                    h.WeaponCache[key] = cw;
                    if (GodotObject.IsInstanceValid(h.Holder))
                    {
                        h.Holder.AddChild(cw.Model);
                        RimLight.Reset(cw.Meshes);
                        ModelLightProbe.Reset(cw.Meshes);
                        ModelTint.EnableGridLight(cw.Model, true);
                        cw.Model.Visible = true;
                        _render.InvalidateEntityMeshCache(e.Index);
                    }
                }
                else
                {
                    Node3D? model = WeaponModelFactory?.Invoke(s.Kind == NetEntityKind.ViewModel ? weaponId : displayWeaponId);
                    model ??= Placeholder();
                    Node3D? muzzle = playerHeld ? model.GetNodeOrNull<Node3D>("ExteriorMuzzle") : null;
                    cw = new CachedWeapon { Model = model, Muzzle = muzzle };
                    CacheWeaponGeometry(cw, model);
                    h.WeaponCache[key] = cw;
                    if (GodotObject.IsInstanceValid(h.Holder))
                    {
                        model.Position = h.RestOffset;
                        h.Holder.AddChild(model);
                        // Put the third-person weapon on the map's baked GPU lightgrid (matching player bodies,
                        // pickups, and WarpzoneModels copies) instead of leaving grid_lit at its 0/PBR default.
                        ModelTint.EnableGridLight(model, true);
                        _render.InvalidateEntityMeshCache(e.Index);
                    }
                }
            }
            else
            {
                cw.Model.Position = h.RestOffset;
                cw.Model.Visible = true;
            }
            h.ActiveWeapon = cw;
            h.Model = cw.Model;
            h.Muzzle = cw.Muzzle;
            h.LastModelPos = h.RestOffset;
            h.HasLastModelPos = true;
            h.LastModelPos = h.RestOffset;
            h.HasLastModelPos = true;
        }

        CachedWeapon active = h.ActiveWeapon!;

        // [#36] Tint the held weapon's _shirt/_pants skin panels with the OWNER's resolved colormap — Base's
        // weaponentity inherits owner.colormap (weaponsystem.qc:180), so the gun panels match the body. Uses
        // the same resolution the player-body appearance pass uses (forcecolors + normalization). Without
        // this the skin shader's black no-colormap default rendered every panel desaturated gray forever.
        if (playerHeld && GodotObject.IsInstanceValid(active.Model)
            && GodotObject.IsInstanceValid(_render))
        {
            int cmap = _render.PlayerColormap(e);
            if (cmap != active.LastColormap)
            {
                active.LastColormap = cmap;
                ModelTint.ApplyColormap(active.Model, cmap);
                if (active.ShaderGlowActive)
                    active.LastGlow = new Color(float.NaN, float.NaN, float.NaN);
            }
        }

        // [W14a QW5] Drive the raise/lower dip off the networked WepPhase (1 = WS_RAISE, 2 = WS_DROP); phase 0
        // (ready) settles the gun back to rest. The offset advances per frame in Process so it animates smoothly
        // regardless of snapshot cadence.
        h.SwitchPhase = playerHeld ? e.WepPhase : (byte)0;

        float weaponAlpha = playerHeld && e.WepAlpha != 1f
            ? e.WepAlpha
            : ResolveExteriorWeaponAlpha(e.Alpha);
        if (GodotObject.IsInstanceValid(active.Model) && weaponAlpha != active.LastAlpha)
        {
            active.LastAlpha = weaponAlpha;
            float clamped = weaponAlpha < 0f ? 0f : (weaponAlpha > 1f ? 1f : weaponAlpha);
            ApplyTransparency(active, 1f - clamped);
        }

        if (playerHeld)
            UpdateChargeGlow(active, (int)e.Team, displayWeaponId, e.WepentView.VortexCharge);
    }

    private static void UpdateChargeGlow(CachedWeapon h, int colormap, int displayWeaponId, float vortexCharge)
    {
        if (h.Model is null || !GodotObject.IsInstanceValid(h.Model))
            return;

        // Team color drives the glow (DP weaponentity_glowmod tints from the pants/team color); FFA / no team
        // leaves the carrier with no charge glow, matching the first-person fall-through.
        Color teamColor = ModelTint.TeamColor(colormap, out bool hasTeam);

        // Only a Vortex-family weapon (vortex / vaporizer / *nex*) with live charge glows; everything else clears.
        bool isVortexWeapon = false;
        if (displayWeaponId >= 0 && displayWeaponId < VortexArena.Common.Gameplay.Weapons.Count)
        {
            VortexArena.Common.Gameplay.Weapon w = VortexArena.Common.Gameplay.Weapons.ById(displayWeaponId);
            string net = w?.NetName ?? "";
            isVortexWeapon = net is "vortex" or "vaporizer" || net.Contains("nex");
        }

        bool glowing = hasTeam && isVortexWeapon && vortexCharge > 0f;
        Color glow = glowing
            ? VortexGlowColor(teamColor, Mathf.Max(0.25f, vortexCharge))
            : Black;

        if (glow == h.LastGlow)
            return;
        h.LastGlow = glow;

        // Real weapon models use PlayerSkinShader (ShaderMaterial), where `glowmod` is a per-instance uniform.
        // Never replace a ShaderMaterial with a blank PBR StandardMaterial3D (which strips textures, lightgrid
        // lighting, and warpzone clipping — turning every held weapon into a black silhouette on baked maps).
        if (!glowing && h.GlowMaterial is null)
        {
            if (h.ShaderGlowActive)
            {
                h.ShaderGlowActive = false;
                if (h.LastColormap != int.MinValue)
                    ModelTint.ApplyColormap(h.Model, h.LastColormap);
            }
            return;
        }

        if (h.HasShader)
        {
            if (glowing)
            {
                SetShaderGlowmod(h.Meshes, glow);
                h.ShaderGlowActive = true;
            }
            else if (h.ShaderGlowActive)
            {
                h.ShaderGlowActive = false;
                if (h.LastColormap != int.MinValue)
                    ModelTint.ApplyColormap(h.Model, h.LastColormap);
            }
            return;
        }

        // StandardMaterial3D fallback (e.g. placeholder box): lazily duplicate the seed material only when
        // glowing is actually active or an override already exists.
        StandardMaterial3D? mat = h.GlowMaterial ??= BuildGlowMaterial(h.Meshes);
        if (mat is null)
            return;
        if (glowing)
        {
            mat.EmissionEnabled = true;
            mat.Emission = glow;
            mat.EmissionEnergyMultiplier = 1f;
        }
        else
        {
            mat.EmissionEnabled = false;
        }
    }

    private static void CacheWeaponGeometry(CachedWeapon cw, Node3D root)
    {
        var meshes = new List<MeshInstance3D>(4);
        var geos = new List<GeometryInstance3D>(4);
        bool hasShader = false;
        bool canPool = true;
        CollectWeaponGeometry(root, meshes, geos, ref hasShader, ref canPool);
        cw.Meshes = meshes.Count > 0 ? meshes.ToArray() : System.Array.Empty<MeshInstance3D>();
        cw.Geometries = geos.Count > 0 ? geos.ToArray() : System.Array.Empty<GeometryInstance3D>();
        cw.HasShader = hasShader;
        cw.CanPool = canPool;
    }

    private static void CollectWeaponGeometry(Node node, List<MeshInstance3D> meshes,
        List<GeometryInstance3D> geos, ref bool hasShader, ref bool canPool)
    {
        // Animated MD3 nodes dispose their private morph meshes on _ExitTree(); exclude them from pooling.
        if (node is VortexArena.Game.Loaders.Models.Md3Morph or ModelAnimator)
            canPool = false;
        if (node is GeometryInstance3D gi && GodotObject.IsInstanceValid(gi))
        {
            geos.Add(gi);
            if (gi is MeshInstance3D mi)
            {
                meshes.Add(mi);
                if (!hasShader)
                {
                    if (mi.MaterialOverride is ShaderMaterial)
                        hasShader = true;
                    else
                    {
                        int count = mi.GetSurfaceOverrideMaterialCount();
                        for (int i = 0; i < count; i++)
                        {
                            if (mi.GetActiveMaterial(i) is ShaderMaterial)
                            {
                                hasShader = true;
                                break;
                            }
                        }
                    }
                }
            }
        }
        int childCount = node.GetChildCount();
        for (int i = 0; i < childCount; i++)
            CollectWeaponGeometry(node.GetChild(i), meshes, geos, ref hasShader, ref canPool);
    }

    private static void SetShaderGlowmod(MeshInstance3D[] meshes, Color glow)
    {
        for (int i = 0; i < meshes.Length; i++)
        {
            MeshInstance3D mi = meshes[i];
            if (GodotObject.IsInstanceValid(mi))
                mi.SetInstanceShaderParameter(VortexArena.Game.Loaders.PlayerSkinShader.GlowmodUniform, glow);
        }
    }

    /// <summary>Duplicate the carrier mesh's <see cref="StandardMaterial3D"/> into a per-instance override
    /// (so the charge glow can't leak onto a shared material), apply it to every mesh under the held weapon,
    /// and return it for the <see cref="Held"/> to drive. Returns null when no StandardMaterial3D exists.</summary>
    private static StandardMaterial3D? BuildGlowMaterial(MeshInstance3D[] meshes)
    {
        StandardMaterial3D? seed = ResolveSeedMaterial(meshes);
        if (seed is null)
            return null;
        if (seed.Duplicate() is not StandardMaterial3D mat)
            return null;
        ApplyMaterialOverride(meshes, mat);
        return mat;
    }

    /// <summary>Find a surface material to seed the per-instance glow override from (the active override, then the
    /// mesh's surface-0 material) on the first mesh under the held weapon.</summary>
    private static StandardMaterial3D? ResolveSeedMaterial(MeshInstance3D[] meshes)
    {
        for (int i = 0; i < meshes.Length; i++)
        {
            MeshInstance3D mi = meshes[i];
            if (!GodotObject.IsInstanceValid(mi)) continue;
            if (mi.MaterialOverride is StandardMaterial3D ov)
                return ov;
            if (mi.GetSurfaceOverrideMaterialCount() > 0 && mi.GetActiveMaterial(0) is StandardMaterial3D active)
                return active;
        }
        return null;
    }

    /// <summary>Set <paramref name="mat"/> as the per-instance <see cref="GeometryInstance3D.MaterialOverride"/> on
    /// every mesh under the held weapon, so the charge emission affects only this carrier (never the shared
    /// cached model material).</summary>
    private static void ApplyMaterialOverride(MeshInstance3D[] meshes, Material mat)
    {
        for (int i = 0; i < meshes.Length; i++)
        {
            MeshInstance3D mi = meshes[i];
            if (GodotObject.IsInstanceValid(mi))
                mi.MaterialOverride = mat;
        }
    }

    /// <summary>Port of <c>vortex_glowcolor</c> (weapon/vortex.qc:7), duplicating <c>NetGame.VortexGlowColor</c>
    /// EXACTLY: a charge-scaled blend of the team color ramping 0→0.3× up to the anim limit (0.5) then 0.3→1.0×
    /// above it. <paramref name="charge"/> is the [0,1] charge fraction.</summary>
    private static Color VortexGlowColor(Color teamColor, float charge)
    {
        const float animlimit = 0.5f; // g_balance_vortex_charge_animlimit default
        float f = Mathf.Min(1f, charge / animlimit);
        Color g = teamColor * (f * 0.3f);
        if (charge > animlimit)
        {
            f = (charge - animlimit) / (1f - animlimit);
            g += teamColor * (f * 0.7f);
        }
        return g;
    }

    /// <summary>Opaque-black sentinel for "no charge glow" (emission disabled).</summary>
    private static readonly Color Black = new(0f, 0f, 0f);

    /// <summary>
    /// Resolve the exterior weapon entity's render alpha from its owner's networked alpha, porting the QC
    /// three-way rule in <c>CL_ExteriorWeaponentity_Think</c> (weaponsystem.qc:170-175):
    /// owner at <c>default_player_alpha</c> ⇒ <c>default_weapon_alpha</c>; owner at a custom non-zero fade ⇒
    /// match the owner; owner alpha 0 ⇒ opaque. <paramref name="ownerAlpha"/> is the decoded owner alpha
    /// (-1 = the QC "hidden default" sentinel, i.e. owner == default_player_alpha under Running Guns).
    /// <see cref="MutatorHooks.DefaultPlayerAlpha"/>/<see cref="MutatorHooks.DefaultWeaponAlpha"/> carry the
    /// worldspawn seed on a listen server; on a pure remote client they default to 1 (opaque), which is the
    /// correct Running-Guns weapon default — so the gun stays visible either way.
    /// </summary>
    private static float ResolveExteriorWeaponAlpha(float ownerAlpha)
    {
        float defaultPlayerAlpha = MutatorHooks.DefaultPlayerAlpha;
        float defaultWeaponAlpha = MutatorHooks.DefaultWeaponAlpha;
        // Branch 1 — owner is at the spawn default (e.g. Running Guns -1 hidden, or Cloaked 0.25): the gun
        // takes the weapon default. The decoded -1 sentinel is treated as the hidden default_player_alpha.
        if (ownerAlpha == defaultPlayerAlpha || (ownerAlpha < 0f && defaultPlayerAlpha < 0f))
            return defaultWeaponAlpha;
        // Branch 2 — owner has a custom non-zero alpha (an Invisibility-powerup fade): the gun matches it.
        if (ownerAlpha != 0f)
            return ownerAlpha;
        // Branch 3 — owner alpha 0: opaque.
        return 1f;
    }

    /// <summary>Render the owner's QC <c>.alpha</c> as a per-instance transparency on every mesh under the held
    /// weapon (0 = opaque .. 1 = invisible), matching <c>exteriorweaponentity.alpha</c>.</summary>
    private static void ApplyTransparency(CachedWeapon cw, float transparency)
    {
        GeometryInstance3D[] geos = cw.Geometries;
        for (int i = 0; i < geos.Length; i++)
        {
            GeometryInstance3D gi = geos[i];
            if (GodotObject.IsInstanceValid(gi))
                gi.Transparency = transparency;
        }
    }

    private CachedWeapon? TryRentPooledWeapon(int key)
    {
        if (key < 0 || !_weaponPool.TryGetValue(key, out Stack<CachedWeapon>? stack))
            return null;
        while (stack.Count > 0)
        {
            CachedWeapon cw = stack.Pop();
            if (GodotObject.IsInstanceValid(cw.Model) && cw.Model.GetParent() is null)
                return cw;
        }
        return null;
    }

    private void ReleaseOrPoolHeldResources(Held h, bool allowPool)
    {
        h.Flash.Dispose();
        foreach (KeyValuePair<int, CachedWeapon> kv in h.WeaponCache)
        {
            CachedWeapon cw = kv.Value;
            if (allowPool && kv.Key >= 0 && cw.CanPool && cw.GlowMaterial is null
                && GodotObject.IsInstanceValid(cw.Model))
            {
                if (!_weaponPool.TryGetValue(kv.Key, out Stack<CachedWeapon>? stack))
                    _weaponPool[kv.Key] = stack = new Stack<CachedWeapon>(MaxPooledWeaponsPerKey);
                if (stack.Count < MaxPooledWeaponsPerKey)
                {
                    if (cw.Model.GetParent() is { } parent && GodotObject.IsInstanceValid(parent))
                        parent.RemoveChild(cw.Model);
                    cw.Model.Visible = false;
                    stack.Push(cw);
                    continue;
                }
            }
            cw.GlowMaterial?.Dispose();
            cw.GlowMaterial = null;
        }
        h.WeaponCache.Clear();
        h.ActiveWeapon = null;
        h.Model = null;
        h.Muzzle = null;
    }

    /// <summary>Drop the weapon view-entity for a departed/removed entity id.</summary>
    public void Remove(int id)
    {
        if (_held.Remove(id, out Held? h))
        {
            ReleaseOrPoolHeldResources(h, allowPool: true);
            if (GodotObject.IsInstanceValid(h.Holder))
            {
                DisposeOwnedMeshes(h.Holder);
                h.Holder.QueueFree();
            }
            if (GodotObject.IsInstanceValid(_render))
                _render.InvalidateEntityMeshCache(id);
        }
    }

    /// <summary>
    /// [W14a QW5] Per-frame hook: advance each held weapon's switch raise/lower dip toward the target set by its
    /// networked <see cref="Held.SwitchPhase"/> and re-place the model. Phase 2 (WS_DROP) lowers the gun out of
    /// the hand; phase 1 (WS_RAISE) and phase 0 (ready) raise it back into place. Uses the engine frame delta so
    /// the tween is smooth regardless of snapshot cadence (the holder pose itself is refreshed in Update).
    /// </summary>
    public void Process()
    {
        float dt = ClientRenderTime.ScaleDelta(
            (float)(GodotObject.IsInstanceValid(_render) ? _render.GetProcessDeltaTime() : 0.0));
        foreach (var (owner, held) in _held)
        {
            held.Flash.Tick(dt);
            if (!held.Hidden)
                AdvanceSwitch(owner, held, dt);
        }
    }

    /// <summary>
    /// Move a held weapon's dip toward its phase target (down on WS_DROP, up otherwise) and apply it as a Y-offset
    /// below the hand. The drop and raise use distinct rates (Base switchdelay_drop / switchdelay_raise).
    /// </summary>
    private void AdvanceSwitch(int owner, Held h, float dt)
    {
        h.SwitchOffset = PlayerAnimation.AdvanceWeaponDip(h.SwitchOffset, h.SwitchPhase, dt);

        if (h.Model is null || !GodotObject.IsInstanceValid(h.Model))
            return;
        // A rigged player's shoulders lower both hands together. A second
        // offset here would slide the handle out of the firing hand.
        Vector3 targetPos;
        if (h.SwitchOffset > 0 && h.AttachedTo is not null && _render.DrivesWeaponSwitch(owner))
        {
            targetPos = h.RestOffset;
        }
        else
        {
            // The model rests at RestOffset (#34: Zero when parented to the hand marker — the bone pose IS the gun
            // pose — else the legacy HandOffset fallback); the dip lowers it (Godot −Y) and tucks it slightly back
            // toward the body (−Z) so it reads as stowed rather than sinking through the hand. A zero dip
            // (SwitchOffset 0) leaves the gun exactly at rest.
            float dip = h.SwitchOffset * SwitchLowerDistance;
            targetPos = dip == 0f ? h.RestOffset : h.RestOffset + new Vector3(0f, -dip, -dip * 0.25f);
        }
        if (!h.HasLastModelPos || h.LastModelPos != targetPos)
        {
            h.Model.Position = targetPos;
            h.LastModelPos = targetPos;
            h.HasLastModelPos = true;
        }
    }

    /// <summary>Free every weapon view-entity (client teardown).</summary>
    public void Clear()
    {
        foreach (Held h in _held.Values)
        {
            ReleaseOrPoolHeldResources(h, allowPool: false);
            if (GodotObject.IsInstanceValid(h.Holder))
            {
                DisposeOwnedMeshes(h.Holder);
                h.Holder.QueueFree();
            }
        }
        _held.Clear();
        foreach (Stack<CachedWeapon> stack in _weaponPool.Values)
        {
            while (stack.Count > 0)
            {
                CachedWeapon cw = stack.Pop();
                cw.GlowMaterial?.Dispose();
                cw.GlowMaterial = null;
                if (GodotObject.IsInstanceValid(cw.Model))
                {
                    DisposeOwnedMeshes(cw.Model);
                    cw.Model.QueueFree();
                }
            }
        }
        _weaponPool.Clear();
    }

    // [crash fix 2026-07-26] The held-weapon world models are fresh per-build Md3Builder trees (the
    // comment further up claiming CACHED + SHARED is true of the MATERIALS only — the ArrayMesh is
    // per-build). Dispose those meshes on the MAIN thread before the QueueFree, instead of leaving
    // them to the .NET finalizer thread whose RenderingServer::free races the render loop (the
    // 0xC0000374 family). Materials are the shared AssetSystem cache and are never touched.
    // (2026-08-02) ...and since the IQM builder now hands ONE cached ArrayMesh to every instance of a model
    // (IqmBuilder.SharedSkinnedGeometry), "per-build" is no longer true for the 69 IQM weapon models: disposing
    // one holder's mesh would kill the geometry every other holder — and the next LoadModel — is still using.
    // Cache-owned meshes are dropped by reference here and freed with the cache, exactly as the materials
    // always were. MD3 holders keep the per-build dispose.
    private static void DisposeOwnedMeshes(Node n)
    {
        if (n is ModelAnimator) return; // transient flash owns and disposes its own morph mesh
        if (n is MeshInstance3D mi && mi.Mesh is Mesh m)
        {
            mi.Mesh = null;
            if (!VortexArena.Game.Loaders.Models.IqmBuilder.IsShared(m))
                m.Dispose();
        }
        foreach (Node c in n.GetChildren())
            DisposeOwnedMeshes(c);
    }

    private static void FreeChildren(Node n)
    {
        if (!GodotObject.IsInstanceValid(n)) return;
        foreach (Node c in n.GetChildren())
        {
            DisposeOwnedMeshes(c);
            c.QueueFree();
        }
    }

    private static Node3D Placeholder()
    {
        // A thin "gun" box so the attachment point is visible without the real weapon asset.
        var box = new MeshInstance3D
        {
            Name = "WeaponPlaceholder",
            Mesh = new BoxMesh { Size = new Vector3(6f, 6f, 28f) },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.25f, 0.25f, 0.3f) },
        };
        return box;
    }
}

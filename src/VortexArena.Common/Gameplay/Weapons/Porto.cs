using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Math;
using VortexArena.Common.Services;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// Portal Gun. Primary and secondary replace one end each of a two-way warpzone.
/// The original porto registry key, models and optional combined-shot mode remain compatible.
/// </summary>
[Weapon]
public sealed class Porto : Weapon
{
    /// <summary>Per-fire-mode balance block — QC WEP_CVAR_BOTH(WEP_PORTO, (type <= 0), *).</summary>
    public struct ModeBalance
    {
        public float Animtime; // *_animtime
        public float Lifetime; // *_lifetime (portal projectile self-destruct)
        public float Refire;   // *_refire
        public float Speed;    // *_speed (launch speed)
    }

    public ModeBalance Primary;
    public ModeBalance Secondary;

    /// <summary>
    /// g_balance_porto_secondary — when 1, primary shoots the in-portal (type 0) and secondary the
    /// out-portal (type 1); when 0, primary shoots a combined red->blue portal (type -1).
    /// </summary>
    public bool SecondaryEnabled = true;

    public Porto()
    {
        NetName = "porto";
        BotPickupBaseValue = 0;  // QC bot_pickupbasevalue ("rating" ATTRIB)
        DisplayName = "Portal Gun";
        Impulse = 0;
        // WEP_TYPE_OTHER | WEP_FLAG_SUPERWEAPON | WEP_FLAG_NODUAL | WEP_FLAG_NOTRUEAIM
        SpawnFlags = WeaponFlags.TypeOther | WeaponFlags.SuperWeapon | WeaponFlags.NoDual | WeaponFlags.NoTrueAim;
        Color = new Vector3(0.404f, 0.545f, 0.937f);
        ViewModel = "h_porto.iqm";  // MDL_PORTO_VIEW
        WorldModel = "v_porto.md3"; // MDL_PORTO_WORLD
        ItemModel = "g_porto.md3";  // MDL_PORTO_ITEM
    }

    // porto.qh: ATTRIB(PortoLaunch, w_crosshair, "gfx/crosshairporto"); ATTRIB(PortoLaunch, w_crosshair_size, 0.6).
    public override string? Crosshair => "gfx/crosshairporto";
    public override float CrosshairSize => 0.6f;

    public override void Configure()
    {
        Primary.Animtime = Bal("g_balance_porto_primary_animtime", 0.3f);
        Primary.Lifetime = Bal("g_balance_porto_primary_lifetime", 5f);
        Primary.Refire = Bal("g_balance_porto_primary_refire", 0.35f);
        Primary.Speed = Bal("g_balance_porto_primary_speed", 4000f);

        Secondary.Animtime = Bal("g_balance_porto_secondary_animtime", 0.3f);
        Secondary.Lifetime = Bal("g_balance_porto_secondary_lifetime", 5f);
        Secondary.Refire = Bal("g_balance_porto_secondary_refire", 0.35f);
        Secondary.Speed = Bal("g_balance_porto_secondary_speed", 4000f);

        SecondaryEnabled = BalBool("g_balance_porto_secondary", true);

        // autocvar_g_balance_powerup_strength_force (balance-xonotic.cfg:237 = 3). Read live so a balance/ruleset
        // variant (e.g. nexuiz25 = 4) is honoured rather than the previously-hardcoded constant.
        StrengthForce = Bal("g_balance_powerup_strength_force", 3f);
    }

    /// <summary>QC Q3SURFACEFLAG_NOIMPACT — a portal projectile fails (no portal) on noimpact faces.</summary>
    private const int Q3SurfaceFlagNoImpact = 0x10;

    // METHOD(PortoLaunch, wr_think) — common/weapons/weapon/porto.qc
    public override void WrThink(Entity actor, WeaponSlot slot, FireMode fire)
    {
        var st = actor.WeaponState(slot);

        // Only one portal projectile may be in flight, and porto_forbidden gates re-fires.
        if (st.PortoCurrent is not null && st.PortoCurrent.IsFreed) st.PortoCurrent = null;
        bool canFire = st.PortoCurrent is null && st.PortoForbidden <= 0;

        if (SecondaryEnabled)
        {
            // Each portal shot is refire-gated (QC weapon_prepareattack) on top of the one-portal canFire gate.
            if (fire == FireMode.Primary && canFire)
            {
                if (PrepareAttack(actor, slot, fire))
                    Attack(actor, slot, st, Primary, type: 0);   // in-portal
            }
            else if (fire == FireMode.Secondary && canFire)
            {
                if (PrepareAttack(actor, slot, fire))
                    Attack(actor, slot, st, Secondary, type: 1); // out-portal
            }
        }
        else
        {
            // Non-secondary mode: secondary HOLDS the aim angle (porto_v_angle), primary shoots the combined
            // red->blue portal (type -1) along the held angle. QC wr_think processes both buttons in one call
            // every tick (porto.qc:372-396); the port driver instead calls WrThink once per fire-mode, but the
            // driver records BOTH live buttons on the slot state (st.ButtonAttack2) before either call, so we can
            // reproduce the exact QC bitmask logic from the Primary tick (which always runs every frame):
            //   - while held: release the hold the instant ATCK2 is no longer down (QC `if (!(fire & 2)) held=0`);
            //   - while not held: capture+hold the current aim angle on a fresh ATCK2 press (QC `if (fire & 2)`).
            // We drive this ONLY on the Primary tick so the state machine ticks exactly once per frame with the
            // real ATCK2 edge (the Secondary tick is a no-op here). (Dormant in stock play: g_balance_porto_secondary
            // defaults to 1, so this branch is never reached.)
            if (fire == FireMode.Primary)
            {
                bool atck2 = st.ButtonAttack2; // QC (fire & 2)
                if (st.PortoVAngleHeld)
                {
                    if (!atck2)
                        st.PortoVAngleHeld = false; // QC: if (!(fire & 2)) porto_v_angle_held = 0;
                }
                else if (atck2)
                {
                    st.PortoVAngle = actor.Angles; // QC porto_v_angle = actor.v_angle
                    st.PortoVAngleHeld = true;      // QC porto_v_angle_held = 1
                }

                // QC: if (fire & 1) ... weapon_prepareattack ... W_Porto_Attack(type -1). The held angle (if any)
                // overrides the aim — Attack reads st.PortoVAngle when PortoVAngleHeld is set (porto.qc:386-387
                // makevectors(porto_v_angle) overriding the previously set angles).
                if (canFire && PrepareAttack(actor, slot, fire))
                    Attack(actor, slot, st, Primary, type: -1);
            }
        }
    }

    // Refire/animtime from the (cvar-seeded) per-mode balance blocks.
    public override float RefireFor(FireMode fire) => (fire == FireMode.Secondary ? Secondary : Primary).Refire;
    public override float AnimtimeFor(FireMode fire) => (fire == FireMode.Secondary ? Secondary : Primary).Animtime;

    // METHOD(PortoLaunch, wr_aim) — porto.qc:342. QC clears ATCK/ATCK2, then in NON-secondary mode runs
    // bot_aim(speed, lifetime) and presses ATCK if a target is found; in the default (secondary) mode it presses
    // nothing. The port's generic bot-aim path already leads by the primary speed (BotAimShotSpeed default =
    // primary speed cvar) and presses ATCK when a target is in the deviation cone — which reproduces the
    // non-secondary bot_aim decision. The only Base divergence is the secondary mode, where porto's wr_aim never
    // fires: veto all bot fire when secondary mode is on (the stock default), so a porto-holding bot holds fire.
    // (Porto never presses ATCK2 via the bot path — BotWantsSecondary stays the default false.)
    public override bool BotForbidsFire() => SecondaryEnabled;

    // W_Porto_Attack — launch a bouncing portal projectile that tracks its right_vector for orientation. porto.qc
    private void Attack(Entity actor, WeaponSlot slot, WeaponSlotState st, ModeBalance bal, int type)
    {
        // Porto uses no ammo (wr_checkammo always true).
        Vector3 aimAngles = (st.PortoVAngleHeld && !SecondaryEnabled) ? st.PortoVAngle : actor.Angles;
        QMath.AngleVectors(aimAngles, out Vector3 forward, out _, out _);
        // Always shoot from the eye along v_forward (W_SetupShot then override w_shotdir = v_forward).
        WeaponFiring.SetupShot(actor, forward, recoil: 0f);
        Vector3 origin = actor.Origin + actor.ViewOfs;
        Vector3 dir = forward;

        // Strength powerup boosts the launch speed. QC: StatusEffects_active(STATUSEFFECT_Strength, actor),
        // whose netname is "strength" (NOT "buff_strength" — only buffs carry the buff_ prefix). Matches the
        // canonical query used elsewhere (Ctf.cs:801).
        float speed = bal.Speed;
        if (StatusEffectsCatalog.ByName("strength") is { } str && StatusEffectsCatalog.Has(actor, str))
            speed *= StrengthForce;

        Entity gren = Api.Entities.Spawn();
        gren.ClassName = "porto";
        gren.Owner = actor;
        gren.NetName = NetName;
        gren.Count = type; // QC gren.cnt = type (-1 combined, 0 in-portal, 1 out-portal)
        // QC W_Porto_Attack sets gren.effects = EF_RED, then CSQCProjectile(... type>0 ? PORTO_BLUE : PORTO_RED).
        // The port has no separate networked CSQC-type field — the client classifier (ProjectileCatalog.Classify)
        // derives red vs blue from the networked EF_RED/EF_BLUE bits — so seed the effect bit to the RENDER colour:
        // the out-portal (type 1) ships PORTO_BLUE (EF_BLUE); the in-portal/combined (type<=0) ships PORTO_RED
        // (EF_RED). The combined red->blue flip (OnTouch) only runs on the cnt<0 path, which keeps EF_RED here.
        gren.Effects = type > 0 ? EffectBlue : EffectRed;
        gren.MoveType = MoveType.BounceMissile;
        Projectiles.MakeTrigger(gren); // QC PROJECTILE_MAKETRIGGER (SOLID_CORPSE): transparent to the firer's movement
        gren.Flags = EntFlags.Item; // QC FL_PROJECTILE
        // QC: gren.bot_dodge = true; gren.bot_dodgerating = 200; IL_PUSH(g_bot_dodge, gren). The BotBrain's
        // HavocbotDodge scan (the port's g_bot_dodge equivalent) reads these flags off every non-client edict, so
        // setting them here is all that's needed for a SUPERBOT to steer away from an incoming porto projectile.
        gren.BotDodge = true;
        gren.BotDodgeRating = 200f;
        gren.LTime = Api.Clock.Time; // portal_id (unique per shot)
        Api.Entities.SetSize(gren, Vector3.Zero, Vector3.Zero);
        Api.Entities.SetOrigin(gren, origin);

        // W_SetupProjVelocity_Basic(gren, speed, 0).
        gren.Velocity = dir * speed;
        gren.Angles = QMath.VecToAngles(gren.Velocity);

        // right_vector is the portal's roll axis; we carry it on AVelocity and reflect it on each bounce so
        // portal orientation tracks through reflections.
        QMath.AngleVectors(aimAngles, out _, out Vector3 right, out _);
        gren.AVelocity = right;

        // nextthink = time + lifetime; W_Porto_Think self-destructs the unspent projectile.
        // QC W_Porto_Think: if the owner reconnected/respawned as a different player (playerid mismatch) it just
        // delete()s with no fail behaviour; otherwise W_Porto_Fail(false). We carry the firing slot so the
        // success/fail cleanup clears the right per-slot porto_current latch.
        gren.Think = self => PortoThink(self, slot);
        gren.NextThink = Api.Clock.Time + bal.Lifetime;
        gren.Touch = (self, other) => OnTouch(self, other, slot);

        // MUTATOR_CALLHOOK(EditProjectile, actor, gren) (porto.qc).
        var ep = new MutatorHooks.EditProjectileArgs(actor, gren);
        MutatorHooks.EditProjectile.Call(ref ep);

        st.PortoCurrent = gren; // porto_current registration (single portal in flight)
        Api.Sound.Play(actor, SoundChannel.Weapon, "porto/fire.wav");
    }

    // Commit only after the entire opening has been validated.
    private void OnTouch(Entity self, Entity other, WeaponSlot slot)
    {
        // QC: if (toucher.classname == "portal") return; — a portal collision is handled by the portal itself.
        if (other.ClassName == "portal") return;

        bool isCreature = other.TakeDamage != DamageMode.No || (other.Flags & EntFlags.Client) != 0;
        if (isCreature)
        {
            // Never attach a window to a player.
            self.Angles = QMath.VecToAngles(self.Velocity);
            return;
        }

        // QC: not-owner — if the firing player is gone/changed, drop the projectile with the unsupported cue and
        // place nothing. We key ownership on the live owner reference (the port has no stable playerid; see TODO).
        if (self.Owner is null || self.Owner.IsFreed)
        {
            Api.Sound.Play(self, SoundChannel.ShotsAuto, "porto/unsupported.wav");
            CleanupProjectile(self, slot);
            return;
        }

        // Physics publishes the incoming impact before BounceMissile reflects velocity.
        // A moving brush cannot support a stationary portal.
        if (!TouchTrace.TryGet(out var impact) || other.ClassName != "worldspawn"
            || (impact.DpHitQ3SurfaceFlags & Q3SurfaceFlagNoImpact) != 0
            || !PortalAperture.Fits(Api.Trace, self.Origin, impact.PlaneNormal, self.Owner)
            || WarpzoneTrace.AmbientManager?.OverlapsPortal(self.Origin, impact.PlaneNormal, self.Owner,
                self.Count == 0 || self.Count < 0 && (self.Effects & EffectRed) != 0) == true)
        {
            Api.Sound.Play(self, SoundChannel.ShotsAuto, "porto/unsupported.wav");
            PortoFail(self, slot, failhard: false, planeNormal: impact.PlaneNormal);
            return;
        }

        // Portal placement decision tree:
        //   type 0  -> in-portal only;  type 1 -> out-portal only;
        //   type -1 -> red->blue: place the in-portal then continue as blue to place the out-portal.
        if (self.Count == 0 || self.Count == 1)
        {
            bool isIn = self.Count == 0;
            PlacePortal(self, impact.PlaneNormal, isInPortal: isIn);
            Api.Sound.Play(self, SoundChannel.ShotsAuto, "porto/create.wav");
            // QC Send_Notification(NOTIF_ONE, realowner, MSG_CENTER, CENTER_PORTO_CREATED_IN/OUT).
            NotifyOwner(self, isIn ? "PORTO_CREATED_IN" : "PORTO_CREATED_OUT");
            PortoSuccess(self, slot);
        }
        else if ((self.Effects & EffectRed) != 0)
        {
            // combined red shot: place the in-portal, flip to blue, reflect, keep flying to place the out-portal.
            self.Effects &= ~EffectRed;
            self.Effects |= EffectBlue;
            PlacePortal(self, impact.PlaneNormal, isInPortal: true);
            Api.Sound.Play(self, SoundChannel.ShotsAuto, "porto/create.wav");
            NotifyOwner(self, "PORTO_CREATED_IN"); // QC CENTER_PORTO_CREATED_IN on the in-portal of a combined shot
            self.AVelocity = ReflectAbout(self.AVelocity, impact.PlaneNormal); // QC: right_vector reflected off in-portal plane
            // BounceMissile reflects the velocity once after touch.
        }
        else
        {
            // blue shot landed: place the out-portal and finish. QC (porto.qc:263) first verifies the owner's
            // current in-portal is the one THIS shot placed (realowner.portal_in.portal_id == this.portal_id);
            // on a mismatch (the in-portal was torn down/replaced mid-flight) it plays the unsupported cue, clears
            // ALL owner portals, and fails — never leaving a dangling out-portal.
            // When the host hook is unwired we can't verify the in-portal slot, so degrade to the prior
            // unconditional placement; when wired, a null return means "owner has no in-portal" → mismatch → fail.
            bool inMatches = PortalInId is null
                || PortalInId.Invoke(self.Owner) is { } inId && inId == (int)self.LTime;
            if (inMatches)
            {
                PlacePortal(self, impact.PlaneNormal, isInPortal: false);
                Api.Sound.Play(self, SoundChannel.ShotsAuto, "porto/create.wav");
                NotifyOwner(self, "PORTO_CREATED_OUT"); // QC CENTER_PORTO_CREATED_OUT
                PortoSuccess(self, slot);
            }
            else
            {
                Api.Sound.Play(self, SoundChannel.ShotsAuto, "porto/unsupported.wav");
                PortalClearAll?.Invoke(self.Owner); // QC Portal_ClearAll_PortalsOnly(realowner)
                PortoFail(self, slot, failhard: false, planeNormal: impact.PlaneNormal);
            }
        }
    }

    /// <summary>QC reflect: v -= 2*n*(v·n).</summary>
    private static Vector3 ReflectAbout(Vector3 v, Vector3 n)
        => v - 2f * n * Vector3.Dot(v, n);

    /// <summary>
    /// A request to realise a Porto portal as a warpzone (QC Portal_SpawnIn/OutPortalAtTrace). The host wires
    /// <see cref="PortalSpawner"/> to its <see cref="WarpzoneManager"/>: an in-portal creates a warpzone IN at
    /// the surface; the matching out-portal creates the linked OUT (paired by <see cref="PortalId"/> + owner).
    /// </summary>
    public readonly struct PortalRequest
    {
        public readonly System.Numerics.Vector3 Origin;        // the wall hit point
        public readonly System.Numerics.Vector3 SurfaceNormal; // the wall normal (warpzone forward, into the room)
        public readonly System.Numerics.Vector3 RightVector;   // QC right_vector — the portal's roll axis (carried/reflected on the projectile)
        public readonly bool IsInPortal;                       // in (entry) vs out (exit) portal
        public readonly int PortalId;                          // pairs the in/out of one shot
        public readonly Entity? Owner;
        public PortalRequest(System.Numerics.Vector3 origin, System.Numerics.Vector3 normal, System.Numerics.Vector3 rightVector, bool isIn, int id, Entity? owner)
        { Origin = origin; SurfaceNormal = normal; RightVector = rightVector; IsInPortal = isIn; PortalId = id; Owner = owner; }
    }

    /// <summary>
    /// The host's portal realiser (QC the warpzone portal subsystem). Null = no warpzone host wired (the
    /// projectile lifecycle still runs; it just places no walkable portal). Set by the server to create a
    /// warpzone from each <see cref="PortalRequest"/>.
    /// </summary>
    public static System.Action<PortalRequest>? PortalSpawner;

    /// <summary>
    /// Host hook for QC Portal_ClearWithID(owner, portal_id) — clears just the in/out portals of one shot (used
    /// when a combined cnt&lt;0 shot fails after already placing its in-portal). Null = no host wired (no-op).
    /// </summary>
    public static System.Action<Entity, int>? PortalClearWithId;

    /// <summary>
    /// Host hook for QC Portal_ClearAll_PortalsOnly(owner) — clears ALL of an owner's portals (used on
    /// player death/reset, and on a combined-shot noimpact/blue-stage hard fail). Null = no host wired (no-op).
    /// </summary>
    public static System.Action<Entity>? PortalClearAll;

    /// <summary>
    /// Host hook for QC <c>realowner.portal_in.portal_id</c> — the portal_id of the owner's CURRENT in-portal slot, or
    /// null when the owner has no in-portal placed. Used by the combined-shot (cnt&lt;0) blue stage to verify the
    /// out-portal pairs with the in-portal THIS shot just placed before committing it (porto.qc:263). Null host =
    /// unwired (the check then degrades to the prior unconditional placement).
    /// </summary>
    public static System.Func<Entity, int?>? PortalInId;

    /// <summary>
    /// Realise the validated wall hit in the owning world.
    /// </summary>
    private void PlacePortal(Entity self, Vector3 normal, bool isInPortal)
        => PortalSpawner?.Invoke(new PortalRequest(self.Origin, normal, self.AVelocity, isInPortal, (int)self.LTime, self.Owner));

    /// <summary>QC Send_Notification(NOTIF_ONE, this.realowner, MSG_CENTER, CENTER_PORTO_*): center-print the
    /// portal create/fail status to the firing player (skipped if the owner is gone). No-op headless (no Sink wired).</summary>
    private static void NotifyOwner(Entity self, string centerName)
    {
        if (self.Owner is { IsFreed: false } owner)
            NotificationSystem.Center(owner, centerName);
    }

    // W_Porto_Success — portal placed: clear the single-portal latch and remove the projectile.
    private void PortoSuccess(Entity self, WeaponSlot slot) => CleanupProjectile(self, slot);

    // W_Porto_Think — the lifetime ran out with the projectile still unspent.
    //   QC: if the owner reconnected/respawned as a different player -> plain delete (no fail behaviour);
    //       else W_Porto_Fail(this, false). W_Porto_Fail itself plays NO sound (the unsupported cue belongs to
    //       the touch-fail path only) — so a pure lifetime expiry is silent.
    private void PortoThink(Entity self, WeaponSlot slot)
    {
        // QC W_Porto_Think: a plain delete (no fail) if the owner is gone/reconnected as a different player.
        if (self.Owner is null || self.Owner.IsFreed)
        {
            CleanupProjectile(self, slot);
            return;
        }
        // QC sets trace_plane_normal = '0 0 0' before W_Porto_Fail, so the timeout-drop's setorigin adds no offset.
        PortoFail(self, slot, failhard: false, planeNormal: Vector3.Zero);
    }

    // W_Porto_Fail(this, failhard) — porto.qc:114. Soft-fail teardown for a combined (cnt<0) shot: clear any
    // in-portal this shot already placed, drop the single-portal latch, and — if this is a SOFT fail, the owner
    // is the same player, alive, and NO LONGER owns porto — drop the porto as a tossed pickup arcing back toward
    // the player (CENTER_PORTO_FAILED) when it would land within 128qu of them. A hard fail (death/reset) skips
    // the drop. The projectile is always removed at the end.
    private void PortoFail(Entity self, WeaponSlot slot, bool failhard, Vector3 planeNormal)
    {
        // QC: if (this.cnt < 0) Portal_ClearWithID(realowner, portal_id);  (clear the already-placed in-portal)
        if (self.Count < 0 && self.Owner is { IsFreed: false })
            PortalClearWithId?.Invoke(self.Owner, (int)self.LTime);

        Entity? owner = self.Owner;
        // QC soft-fail throwable-drop gate (porto.qc:128): cnt<0 && !failhard && playerid match && !dead &&
        // the player no longer owns porto. (The port keys "playerid match" on the live owner reference.)
        if (self.Count < 0 && !failhard
            && owner is { IsFreed: false }
            && owner.DeadState == DeadFlag.No
            && Registry<Weapon>.ByName("porto") is { } portoWep && !Inventory.HasWeapon(owner, portoWep))
        {
            TryThrowableDrop(self, slot, owner, planeNormal, portoWep);
        }

        CleanupProjectile(self, slot);
    }

    /// <summary>ITEM_D_MINS / ITEM_D_MAXS (common/items/item.qh:82-83) — the dropped-item hull the porto takes on
    /// before the toss so its tracetoss/nudge sees an item-sized box.</summary>
    private static readonly Vector3 ItemDropMins = new(-30f, -30f, 0f);
    private static readonly Vector3 ItemDropMaxs = new(30f, 30f, 48f);

    // QC W_Porto_Fail soft-fail drop body (porto.qc:131-146): size the projectile as a dropped item, nudge it
    // out of solid, compute the toss velocity that arcs it back toward the owner (trigger_push_calculatevelocity,
    // height 128), and — if the ballistic arc would land within 128qu of the owner — spawn the porto as tossed
    // loot (W_ThrowNewWeapon) and center-print CENTER_PORTO_FAILED.
    private void TryThrowableDrop(Entity self, WeaponSlot slot, Entity owner, Vector3 planeNormal, Weapon portoWep)
    {
        // setsize(this, ITEM_D_MINS, ITEM_D_MAXS); setorigin(this, this.origin + trace_plane_normal);
        Api.Entities.SetSize(self, ItemDropMins, ItemDropMaxs);
        Api.Entities.SetOrigin(self, self.Origin + planeNormal);
        // (QC nudgeoutofsolid_OrFallback gate: the engine extrication isn't reachable from this layer; after a
        // free-flight timeout the projectile origin is in open air, so proceed as if the nudge succeeded.)

        // velocity = trigger_push_calculatevelocity(origin, realowner, 128, this).
        self.Velocity = Jumppads.CalculateVelocity(self.Origin, owner, 128f, self);

        // tracetoss(this, this): does the arc land within 128qu of the owner? (QC vdist(trace_endpos-org,<,128))
        Vector3 landing = TraceTossEnd(self, self.Velocity);
        if ((landing - owner.Origin).Length() >= 128f)
            return;

        // W_ThrowNewWeapon(realowner, WEP_PORTO, 0, origin, velocity, weaponentity) — spawn the tossed pickup, then
        // CENTER_PORTO_FAILED. doreduce=false (the porto carries no ammo). The projectile `self` is removed by the
        // caller; ThrowNewWeapon spawns a fresh loot entity (QC spawns a new weapon_info, never reusing the gren).
        WeaponThrowing.ThrowNewWeapon(owner, portoWep, doreduce: false, self.Origin, self.Velocity, slot);
        NotifyOwner(self, "PORTO_FAILED");
    }

    /// <summary>Approximate QC <c>tracetoss</c> (mirrors MonsterAI.TraceToss): stepped ballistic integration of
    /// <paramref name="self"/> launched at <paramref name="vel"/> under gravity; returns the first contact point
    /// (or the end of the arc on a miss). Used to gate the soft-fail drop on "lands near the owner".</summary>
    private static Vector3 TraceTossEnd(Entity self, Vector3 vel)
    {
        float g = (Api.Services is not null ? Api.Cvars.GetFloat("sv_gravity") : 800f);
        if (g <= 0f) g = 800f;
        g *= self.Gravity != 0f ? self.Gravity : 1f;
        Vector3 pos = self.Origin;
        Vector3 v = vel;
        const float step = 0.05f;
        for (int i = 0; i < 80; i++) // ~4s of flight
        {
            Vector3 next = pos + v * step;
            TraceResult tr = Api.Trace.Trace(pos, self.Mins, self.Maxs, next, MoveFilter.Normal, self);
            if (tr.Fraction < 1f) return tr.EndPos;
            pos = next;
            v.Z -= g * step;
        }
        return pos;
    }

    // Shared teardown: clear the owner's per-slot porto_current latch for THIS projectile, then delete it.
    private void CleanupProjectile(Entity self, WeaponSlot slot)
    {
        if (self.Owner is not null)
        {
            var st = self.Owner.WeaponState(slot);
            if (ReferenceEquals(st.PortoCurrent, self)) st.PortoCurrent = null;
        }
        self.Touch = null;
        self.Think = null;
        Api.Entities.Remove(self);
    }

    /// <summary>autocvar_g_balance_powerup_strength_force — Strength powerup speed multiplier (default 3, seeded
    /// from the cvar in <see cref="Configure"/>).</summary>
    public float StrengthForce = 3f;
    // DP canonical EF_RED / EF_BLUE (dpextensions.qc:179 / :101) — the same bits networked in Entity.Effects
    // and read by the client to render the red (in-portal) vs blue (out-portal) porto projectile mid-flight.
    // (Previously 1<<14 / 1<<15, which collide with EF_SELECTABLE / EF_DOUBLESIDED and the client never saw.)
    private const int EffectRed = 128;   // EF_RED
    private const int EffectBlue = 64;   // EF_BLUE

    // METHOD(PortoLaunch, wr_resetplayer) — porto.qc:409. On respawn/reset, drop the single-portal latch so the
    // player can fire a fresh porto (QC: actor.porto_current = NULL).
    public override void WrResetPlayer(Entity actor, WeaponSlot slot)
    {
        WeaponSlotState st = actor.WeaponState(slot);
        st.PortoCurrent = null;
    }

    // W_Porto_Remove (porto.qc:151) — driven on player death by the QC Portal_ClearAll path
    // (server/portals.qc:586-590 → MakePlayerObserver / ClientDisconnect). On the owner's death we tear down ALL
    // of their live portals (Portal_ClearAll_PortalsOnly) and HARD-fail the in-flight projectile if it's still
    // theirs: clear the porto_current latch, clear this shot's in-portal if combined (cnt<0), and delete it. A hard
    // fail (failhard=true) skips the throwable-drop branch — a dead player can't drop the porto as a pickup.
    public override void WrPlayerDeath(Entity actor, WeaponSlot slot)
    {
        // Portal_ClearAll: remove every portal this owner placed (QC Portal_ClearAll_PortalsOnly).
        PortalClearAll?.Invoke(actor);

        WeaponSlotState st = actor.WeaponState(slot);
        Entity? gren = st.PortoCurrent;
        if (gren is null || gren.IsFreed) { st.PortoCurrent = null; return; }

        // W_Porto_Fail(this, failhard:true): a combined (cnt<0) shot's pending in-portal was already cleared by the
        // ClearAll above; clear the latch and delete the projectile (no sound, no throwable-drop on a hard fail).
        st.PortoCurrent = null;
        gren.Touch = null;
        gren.Think = null;
        Api.Entities.Remove(gren);
    }

    // METHOD(PortoLaunch, wr_checkammo1/2) — porto.qc (infinite ammo).
    public bool CheckAmmoPrimary(Entity actor) => true;
    public bool CheckAmmoSecondary(Entity actor) => true;

    /// <summary>
    /// Whether the Portal Gun (<c>porto</c>) is expected to be usable in a match, given the server cvars,
    /// active gametype, map entity classnames, and any already-spawned world entities. Used by client GPU
    /// shader prewarming so matches without the Portal Gun pay zero prewarm cost.
    /// </summary>
    public static bool IsExpectedInMatch(
        ICvarService? cvars,
        string? gametype = null,
        IEnumerable<string>? mapEntityClassNames = null,
        IEnumerable<Entity>? liveEntities = null)
    {
        if (liveEntities is not null)
        {
            foreach (Entity ent in liveEntities)
                if (!ent.IsFreed && string.Equals(ent.ClassName, "weapon_porto", StringComparison.OrdinalIgnoreCase))
                    return true;
        }

        if (cvars is null)
            return HasMapPortoPickup(mapEntityClassNames);

        // Replacement mutators suppress normal start loadouts and map weapon pickups.
        if (cvars.GetFloat("g_instagib") != 0f
            || cvars.GetFloat("g_overkill") != 0f
            || cvars.GetFloat("g_nix") != 0f
            || cvars.GetFloat("g_melee_only") != 0f)
            return false;

        // Weapon arena (explicit g_weaponarena or gametype default arena) replaces start loadout & map pickups.
        string arena = ResolveEffectiveWeaponArena(cvars, gametype);
        if (!string.IsNullOrEmpty(arena)
            && arena != "0"
            && !arena.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            if (arena.Equals("all", StringComparison.OrdinalIgnoreCase)
                || arena == "1"
                || arena.Equals("all_available", StringComparison.OrdinalIgnoreCase)
                || arena.Equals("devall", StringComparison.OrdinalIgnoreCase)
                || arena.Equals("devall_available", StringComparison.OrdinalIgnoreCase))
                return true;

            if (arena.Equals("most", StringComparison.OrdinalIgnoreCase)
                || arena.Equals("most_available", StringComparison.OrdinalIgnoreCase)
                || arena.Equals("none", StringComparison.OrdinalIgnoreCase))
                return false;

            return ContainsWeaponToken(arena, "porto");
        }

        // Start loadout (g_balance_porto_weaponstartoverride overrides g_balance_porto_weaponstart when >= 0).
        string ovRaw = cvars.GetString("g_balance_porto_weaponstartoverride");
        bool startHasPorto = !string.IsNullOrWhiteSpace(ovRaw)
            && float.TryParse(ovRaw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float over)
            && over >= 0f
            ? (((int)over & 1) != 0)
            : cvars.GetFloat("g_balance_porto_weaponstart") != 0f;
        if (startHasPorto)
            return true;

        // Warmup stage with all-guns enabled grants every non-hidden, non-mutator-blocked weapon (including porto).
        if (cvars.GetFloat("g_warmup") != 0f)
        {
            string allGunsRaw = cvars.GetString("g_warmup_allguns");
            if (string.IsNullOrWhiteSpace(allGunsRaw) || cvars.GetFloat("g_warmup_allguns") != 0f)
                return true;
        }

        // Random start weapons pool.
        if (cvars.GetFloat("g_random_start_weapons_count") > 0f
            && ContainsWeaponToken(cvars.GetString("g_random_start_weapons"), "porto"))
            return true;

        // Random items / random loot mutators.
        if (cvars.GetFloat("g_random_items") != 0f
            && cvars.GetFloat("g_random_items_weapon_porto_probability") > 0f)
            return true;
        if (cvars.GetFloat("g_random_loot") != 0f
            && cvars.GetFloat("g_random_loot_weapon_porto_probability") > 0f)
            return true;

        // Map weapon pickups and per-weapon replacement cvars.
        if (mapEntityClassNames is not null)
        {
            const string prefix = "weapon_";
            foreach (string cls in mapEntityClassNames)
            {
                if (string.IsNullOrEmpty(cls) || !cls.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string wep = cls.Substring(prefix.Length);
                string replace = cvars.GetString($"g_balance_{wep}_weaponreplace");
                if (wep.Equals("porto", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(replace) || ContainsWeaponToken(replace, "porto"))
                        return true;
                }
                else if (ContainsWeaponToken(replace, "porto"))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasMapPortoPickup(IEnumerable<string>? mapEntityClassNames)
    {
        if (mapEntityClassNames is null) return false;
        foreach (string cls in mapEntityClassNames)
            if (string.Equals(cls, "weapon_porto", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static string ResolveEffectiveWeaponArena(ICvarService cvars, string? gametype)
    {
        string arena = cvars.GetString("g_weaponarena").Trim();
        if (!string.IsNullOrEmpty(arena) && arena != "0" && !arena.Equals("off", StringComparison.OrdinalIgnoreCase))
            return arena;

        if (string.IsNullOrWhiteSpace(gametype))
            return string.Empty;

        string gt = gametype.Trim().ToLowerInvariant();
        (string? cvar, string fallback) = gt switch
        {
            "ca" => ("g_ca_weaponarena", "most"),
            "ft" or "freezetag" => ("g_freezetag_weaponarena", "most_available"),
            "lms" => ("g_lms_weaponarena", "most_available"),
            "mayhem" => ("g_mayhem_weaponarena", "most_available"),
            "tmayhem" => ("g_tmayhem_weaponarena", "most_available"),
            "editor" => (null, "most"),
            _ => (null, string.Empty),
        };
        if (string.IsNullOrEmpty(fallback))
            return string.Empty;
        if (cvar is not null)
        {
            string val = cvars.GetString(cvar).Trim();
            if (!string.IsNullOrEmpty(val))
                return val;
        }
        return fallback;
    }

    private static bool ContainsWeaponToken(string? list, string weaponNetName)
    {
        if (string.IsNullOrWhiteSpace(list)) return false;
        string prefixed = "weapon_" + weaponNetName;
        foreach (string tok in list.Split(new[] { ' ', '\t', ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok.Equals(weaponNetName, StringComparison.OrdinalIgnoreCase)
                || tok.Equals(prefixed, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

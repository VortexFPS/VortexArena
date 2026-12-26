using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Particles;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Regression tests for weapon firing, projectile crossing, splash damage/LOS, melee/beam/combo weapons,
/// particle visibility, and positional sound near and inside warpzones.
/// </summary>
[Collection("GlobalState")]
public sealed class WarpzoneCombatTests
{
    // Mirrors Stormkeep's portal pair geometry:
    // Portal 0: y = 208, x in [1152, 1280], z in [-32, 96], facing +Y (yaw 90), 64u pocket back to y = 144.
    // Portal 1: x = -592, y in [160, 288], z in [16, 144], facing -X (yaw 180), 64u pocket back to x = -528.
    private static readonly Vector3 Portal0Origin = new(1216, 208, 32);
    private static readonly Vector3 Portal1Origin = new(-592, 224, 80);

    private sealed class CombatEnv : IDisposable
    {
        public readonly SimulationLoop Loop;
        public readonly WarpzoneManager Zones;
        private readonly IEngineServices _prevServices;
        private readonly IDamageSystem _prevDamage;
        private readonly WarpzoneManager? _prevAmbientZones;
        private readonly IEffectSink _prevEffectSink;

        public CombatEnv(CollisionWorld? world = null, WarpzoneManager? existingZones = null)
        {
            _prevServices = Api.Services;
            _prevDamage = Combat.System;
            _prevAmbientZones = WarpzoneTrace.AmbientManager;
            _prevEffectSink = EffectEmitter.Sink;

            EffectsList.RegisterAll();
            Loop = new SimulationLoop(world ?? BuildSyntheticStormkeepWorld());
            Loop.InstallAsAmbient();
            Combat.System = new DamageSystem();
            EffectEmitter.Sink = EffectEmitter.Recorder;
            EffectEmitter.Recorder.Clear();
            WeaponFiring.ClearMuzzleOffsets();

            if (existingZones is not null)
            {
                Zones = existingZones;
            }
            else
            {
                Zones = new WarpzoneManager();
                // Real trigger brushes matching Stormkeep's *5 and *6 pockets (origin = 0, mins/maxs = world box).
                var wz0 = Zones.Spawn(Portal0Origin, new Vector3(0, 90, 0), "wz0", "wz1",
                    new Vector3(-64, -64, -64), new Vector3(64, 0, 64));
                var wz1 = Zones.Spawn(Portal1Origin, new Vector3(0, 180, 0), "wz1", "wz0",
                    new Vector3(0, -64, -64), new Vector3(64, 64, 64));
                Zones.Link();
                _ = wz0;
                _ = wz1;
            }

            Loop.Services.TraceImpl.SetWarpzoneManager(Zones);
            Loop.Physics.Warpzones = Zones;
            Loop.Tick();
            Loop.Tick(); // advance Api.Clock.Time > 0 so NextThink = Api.Clock.Time schedules properly
            EffectEmitter.Recorder.Clear();
        }

        public Entity SpawnTarget(Vector3 origin, float health = 100f)
        {
            Entity e = Api.Entities.Spawn();
            e.ClassName = "player";
            e.Flags = EntFlags.Client;
            e.Solid = Solid.BBox;
            e.TakeDamage = DamageMode.Aim;
            e.DeadState = DeadFlag.No;
            e.Health = health;
            e.MaxHealth = health;
            e.SetResource(ResourceType.Health, health);
            e.ViewOfs = new Vector3(0, 0, 24);
            Api.Entities.SetSize(e, new Vector3(-16, -16, -24), new Vector3(16, 16, 45));
            Api.Entities.SetOrigin(e, origin);
            return e;
        }

        public void Dispose()
        {
            WeaponFiring.ClearMuzzleOffsets();
            Loop.Services.TraceImpl.SetWarpzoneManager(null);
            WarpzoneTrace.AmbientManager = _prevAmbientZones;
            EffectEmitter.Sink = _prevEffectSink;
            Combat.System = _prevDamage;
            Api.Services = _prevServices;
        }
    }

    // Minimal solid brushes mirroring Stormkeep's portal pockets:
    // - Portal 0 pocket has solid backdrop at y <= 144, side walls at x <= 1152 and x >= 1280, floor at z <= -32.
    // - Portal 1 pocket has solid backdrop at x >= -528, floor at z <= 16.
    // - Solid far wall in Portal 1 room at x <= -900 so trueaim/rays have a real surface to hit.
    private static CollisionWorld BuildSyntheticStormkeepWorld()
    {
        const int solid = SuperContents.Solid;
        var brushes = new List<Brush>
        {
            // Portal 0 backdrop wall (solid behind y = 144)
            Brush.FromBox(new Vector3(1100, 80, -64), new Vector3(1340, 144, 160), solid),
            // Portal 0 pocket left & right walls
            Brush.FromBox(new Vector3(1100, 144, -64), new Vector3(1152, 208, 160), solid),
            Brush.FromBox(new Vector3(1280, 144, -64), new Vector3(1340, 208, 160), solid),
            // Portal 0 floor
            Brush.FromBox(new Vector3(1100, 144, -64), new Vector3(1340, 500, -32), solid),
            // Portal 1 backdrop wall (solid behind x = -528)
            Brush.FromBox(new Vector3(-528, 100, -32), new Vector3(-400, 350, 200), solid),
            // Portal 1 floor
            Brush.FromBox(new Vector3(-1000, 100, -32), new Vector3(-528, 350, 16), solid),
            // Portal 1 far wall at x = -900
            Brush.FromBox(new Vector3(-940, 100, -32), new Vector3(-900, 350, 200), solid),
        };
        var world = new CollisionWorld();
        world.AddBrushes(brushes);
        return world;
    }

    [Theory]
    [InlineData(5f)]
    [InlineData(15f)]
    [InlineData(30f)]
    public void SetupShot_NearWarpzoneWithLargeMuzzleOffset_ClampsBeforePlaneAndPreservesTrueAim(float distFromPortal)
    {
        using var env = new CombatEnv();
        var dev = new Devastator();
        dev.Configure();
        // Real Devastator v_rl.md3 tag_shot offset (~40.9qu forward from the eye).
        WeaponFiring.RegisterMuzzleOffset(dev.RegistryId, new Vector3(40.9f, -9f, -17f));

        Entity shooter = env.SpawnTarget(new Vector3(1216f, 208f + distFromPortal, 8f));
        shooter.ActiveWeaponId = dev.RegistryId;
        shooter.Angles = new Vector3(0f, -90f, 0f); // looking -Y straight into Portal 0
        QMath.AngleVectors(shooter.Angles, out Vector3 fwd, out _, out _);

        ShotInfo shot = WeaponFiring.SetupShot(shooter, fwd, new Vector3(-3, -3, -3), new Vector3(3, 3, 3));

        // Muzzle origin must stay strictly on the IN side of Portal 0 (y > 208), never inside the pocket.
        Assert.True(shot.Origin.Y > 208f,
            $"shot.Origin crossed portal un-warped at dist={distFromPortal}: {shot.Origin}");

        // Trueaim hit Portal 1's far wall at x = -900 (308u past Portal 1), so shot.End in shooter's frame
        // must sit at y = 208 - 308 = -100 (NOT 32,768u away).
        Assert.InRange(shot.End.Y, -102f, -98f);

        // A hitscan ray from shot.Origin along shot.Dir must cross Portal 0 and reach Portal 1's room,
        // NOT stop on Portal 0's hidden backdrop wall at y = 144.
        WarpzoneTraceResult ray = Api.Trace.TraceLineWarpzone(shot.Origin, shot.Origin + shot.Dir * 1000f,
            MoveFilter.NoMonsters, shooter);
        Assert.True(ray.ZonesCrossed >= 1, $"ray failed to cross warpzone from {shot.Origin} dir={shot.Dir}");
        Assert.True(ray.Trace.EndPos.X < -890f, $"ray did not reach Portal 1's far wall: {ray.Trace.EndPos}");
    }

    [Fact]
    public void Devastator_FiredNearWarpzone_CrossesAndExplodesOnOutSide()
    {
        using var env = new CombatEnv();
        var dev = new Devastator();
        dev.Configure();
        WeaponFiring.RegisterMuzzleOffset(dev.RegistryId, new Vector3(40.9f, -9f, -17f));

        // Shooter stands only 12u in front of Portal 0 — previously the 40.9u muzzle offset spawned the rocket
        // 26u behind y = 208 inside the "in" pocket.
        Entity shooter = env.SpawnTarget(new Vector3(1216f, 220f, 8f));
        shooter.ActiveWeaponId = dev.RegistryId;
        shooter.SetResource(ResourceType.Rockets, 10f);
        shooter.Angles = new Vector3(0f, -90f, 0f);

        // Target sits 40u past Portal 1 on the OUT side.
        Entity target = env.SpawnTarget(new Vector3(-632f, 224f, 56f));
        float initialHp = target.GetResource(ResourceType.Health);

        var slot = new WeaponSlot(0);
        shooter.WeaponState(slot).CurrentWeaponId = dev.RegistryId;
        shooter.WeaponState(slot).State = WeaponFireState.Ready;
        dev.WrSetup(shooter, slot);
        shooter.WeaponState(slot).ButtonAttack = true;
        dev.WrThink(shooter, slot, FireMode.Primary);

        Entity rocket = Assert.Single(Api.Entities.FindByClass("rocket"));
        Assert.True(rocket.Origin.Y > 208f, $"rocket spawned behind portal plane on IN side: {rocket.Origin}");

        // Step simulation until the rocket crosses Portal 0 and detonates on the OUT-side target.
        for (int tick = 0; tick < 20 && !rocket.IsFreed; tick++)
            env.Loop.Tick();

        Assert.True(rocket.IsFreed, "rocket should have detonated on the OUT-side target");
        EffectRequest blast = Assert.Single(EffectEmitter.Recorder.Log,
            e => string.Equals(e.EffectName, "ROCKET_EXPLODE", StringComparison.OrdinalIgnoreCase)
              || string.Equals(e.Effect?.Name, "ROCKET_EXPLODE", StringComparison.OrdinalIgnoreCase));

        Assert.True(blast.Origin.X < -592f,
            $"ROCKET_EXPLODE triggered on the IN side instead of the OUT side: {blast.Origin}");
        Assert.True(target.GetResource(ResourceType.Health) < initialHp,
            "OUT-side target took no damage from rocket fired near warpzone");
    }

    [Fact]
    public void PushEntity_ProjectileStartingInsideWarpzonePocket_WarpsToExitBeforeSweeping()
    {
        using var env = new CombatEnv();
        Entity rocket = Api.Entities.Spawn();
        rocket.ClassName = "rocket";
        rocket.MoveType = MoveType.Fly;
        Projectiles.MakeTrigger(rocket);
        Api.Entities.SetSize(rocket, new Vector3(-3, -3, -3), new Vector3(3, 3, 3));
        // Placed inside Portal 0's pocket only 11u in front of the solid backdrop wall at y = 144.
        Api.Entities.SetOrigin(rocket, new Vector3(1216f, 155f, 32f));
        rocket.Velocity = new Vector3(0f, -1000f, 0f);

        bool exploded = false;
        rocket.Touch = (_, _) => exploded = true;

        // Sweep 25u along -Y: without pre-sweep warping, the rocket hits Portal 0's backdrop wall at y = 144!
        bool moved = env.Loop.Physics.PushEntity(out TraceResult tr, rocket, new Vector3(0f, -25f, 0f), doTouch: true);

        Assert.True(moved);
        Assert.False(exploded, "rocket hit Portal 0's hidden backdrop wall instead of warping to exit space");
        Assert.Equal(1f, tr.Fraction);
        Assert.True(rocket.Origin.X < -660f, $"rocket did not continue in Portal 1's exit room: {rocket.Origin}");
        Assert.True(rocket.Velocity.X < -900f, $"rocket velocity was not rotated to -X: {rocket.Velocity}");
    }

    [Fact]
    public void SplashDamage_CornerBlastDeepLosAndBackWallIsolation_WorkAcrossWarpzone()
    {
        using var env = new CombatEnv();
        Entity inflictor = Api.Entities.Spawn();
        Entity attacker = env.SpawnTarget(new Vector3(1216f, 350f, 8f));

        // 1) Corner/floor Blaster blast (radius = 60): 80.7u from Portal 0's center InOrigin (1216,208,32),
        //    but only 2u from the portal opening corner and 15u through the portal from the victim.
        Entity cornerVictim = env.SpawnTarget(new Vector3(-605f, 170f, 40f), health: 100f);
        WeaponSplash.RadiusDamage(inflictor, new Vector3(1270f, 210f, -28f),
            damage: 50f, edgeDamage: 10f, radius: 60f, attacker: attacker, deathType: 0);
        Assert.True(cornerVictim.GetResource(ResourceType.Health) < 100f,
            "Corner/floor Blaster blast failed to cross warpzone opening");

        // 2) Deep (>64u) Devastator blast (radius = 110): 72u in front of Portal 0 -> transformed blastOrg
        //    lands at x = -520, INSIDE solid stone behind Portal 1's backdrop at x = -528. Victim at x = -612
        //    has completely unobstructed LOS through the portal and must take FULL linear damage (no 0.75 penalty).
        Entity deepVictim = env.SpawnTarget(new Vector3(-612f, 224f, 80f), health: 200f);
        // Nearest bbox point to blastOrg (-520,224,80) is (-596,224,80) -> dist = 76u, frac = 1 - 76/110.
        float expectedDmg = 100f * (1f - 76f / 110f);
        WeaponSplash.RadiusDamage(inflictor, new Vector3(1216f, 280f, 32f),
            damage: 100f, edgeDamage: 0f, radius: 110f, attacker: attacker, deathType: 0);
        float dealt = 200f - deepVictim.GetResource(ResourceType.Health);
        Assert.True(MathF.Abs(dealt - expectedDmg) < 1.0f,
            $"Deep blast LOS was falsely occluded by exit backdrop stone: dealt={dealt:F2}, expected={expectedDmg:F2}");

        // 3) Blast behind Portal 0's solid backdrop wall (y = 130, outside trigger y in [144,208]) must NOT leak.
        Entity isolatedVictim = env.SpawnTarget(new Vector3(-612f, 224f, 80f), health: 100f);
        WeaponSplash.RadiusDamage(inflictor, new Vector3(1216f, 130f, 32f),
            damage: 100f, edgeDamage: 0f, radius: 110f, attacker: attacker, deathType: 0);
        Assert.Equal(100f, isolatedVictim.GetResource(ResourceType.Health));
    }

    [Fact]
    public void FireBullet_ThroughWarpzone_UsesPortalDistanceForFalloff()
    {
        using var env = new CombatEnv();
        Entity shooter = env.SpawnTarget(new Vector3(1216f, 240f, 8f));
        Entity victim = env.SpawnTarget(new Vector3(-620f, 224f, 56f), health: 100f);

        // True portal distance is ~60u (32u to Portal 0 + 28u past Portal 1); world distance is ~1,836u.
        WeaponFiring.FireBullet(shooter, new Vector3(1216f, 240f, 32f), new Vector3(0f, -1f, 0f),
            range: 500f, damage: 100f, deathType: 0, spread: 0f, solidPenetration: -1f,
            falloffHalflife: 200f, falloffMinDist: 0f, falloffMaxDist: 1000f);

        float dealt = 100f - victim.GetResource(ResourceType.Health);
        // At 60u with halflife 200u, falloff is 0.5^(60/200) ~= 0.812; at 1,836u it would be < 0.01.
        Assert.True(dealt > 75f, $"FireBullet used raw world distance instead of portal distance: dealt={dealt:F2}");
    }

    [Fact]
    public void FireRailgunBullet_PiercesBothSidesWithPerRoomKnockbackDirection()
    {
        using var env = new CombatEnv();
        Entity shooter = env.SpawnTarget(new Vector3(1216f, 280f, 8f));
        Entity nearVictim = env.SpawnTarget(new Vector3(1216f, 240f, 8f), health: 200f);
        Entity farVictim = env.SpawnTarget(new Vector3(-630f, 224f, 56f), health: 200f);

        WeaponFiring.FireRailgunBullet(shooter, new Vector3(1216f, 270f, 32f), new Vector3(1216f, -300f, 32f),
            damage: 50f, deathType: 0, force: 400f);

        Assert.True(nearVictim.GetResource(ResourceType.Health) < 200f, "near victim not hit");
        Assert.True(farVictim.GetResource(ResourceType.Health) < 200f, "far victim not hit");
        // Near room beam travels along -Y; far room beam rotates to -X.
        Assert.True(nearVictim.Velocity.Y < -50f && MathF.Abs(nearVictim.Velocity.X) < 1f,
            $"near victim knockback had wrong direction: {nearVictim.Velocity}");
        Assert.True(farVictim.Velocity.X < -50f && MathF.Abs(farVictim.Velocity.Y) < 1f,
            $"far victim knockback was not rotated through portal: {farVictim.Velocity}");
    }

    [Fact]
    public void ArcTurnStopsAtStockFractionalSweepDistance()
    {
        using var env = new CombatEnv(new CollisionWorld());
        var arc = new Arc();
        arc.Configure();
        var shooter = env.SpawnTarget(Vector3.Zero);
        shooter.Flags = 0;
        shooter.ViewOfs = Vector3.Zero;
        shooter.SetResource(ResourceType.Cells, 100f);
        var slot = new WeaponSlot(0);
        var state = shooter.WeaponState(slot);
        state.CurrentWeaponId = arc.RegistryId;
        state.ButtonAttack = true;
        state.BeamInitialized = true;
        state.BeamDir = Vector3.Normalize(new Vector3(1, .026f, 0));

        // A turn of about 1.49 degrees used to stop at t = 1 / 1.49.
        float segments = (Vector3.UnitX - state.BeamDir).Length() * QMath.Rad2Deg;
        float t = 1 / segments;
        arc.WrThink(shooter, slot, FireMode.Primary);
        Vector3 control = Vector3.UnitX * (1 - arc.Beam.Tightness) * arc.Beam.Range;
        Vector3 last = (state.BeamDir * arc.Beam.Range - 2 * control) * (t * t) + 2 * control * t;
        var shot = Assert.Single(EffectEmitter.Recorder.Log, e => e.ArcPath is not null);
        Assert.InRange(MathF.Abs((shot.Velocity - shot.Origin).Length() - last.Length()), 0, .002f);
        Assert.True(last.Length() < .75f * arc.Beam.Range);
    }

    [Fact]
    public void ArcRippleHitsAndMissesAGrazingTargetAtSteadyAim()
    {
        using var env = new CombatEnv(new CollisionWorld());
        var arc = new Arc();
        arc.Configure();
        Entity shooter = env.SpawnTarget(Vector3.Zero);
        shooter.Flags = 0;
        shooter.ViewOfs = Vector3.Zero;
        shooter.SetResource(ResourceType.Cells, 1000f);
        var slot = new WeaponSlot(0);
        shooter.WeaponState(slot).CurrentWeaponId = arc.RegistryId;
        shooter.WeaponState(slot).ButtonAttack = true;
        Entity edge = env.SpawnTarget(new Vector3(480, 0, 0), 10000);
        Api.Entities.SetSize(edge, new Vector3(0, -12, .35f), new Vector3(4, 12, 12));
        Api.Entities.SetOrigin(edge, edge.Origin);
        int hits = 0;
        for (int i = 0; i < 32; ++i)
        {
            env.Loop.Tick();
            EffectEmitter.Recorder.Clear();
            float health = edge.GetResource(ResourceType.Health);
            arc.WrThink(shooter, slot, FireMode.Primary);
            var line = Assert.Single(EffectEmitter.Recorder.Log, e => e.ArcPath is not null);
            var end = line.ArcPath!.Points[^1];
            Assert.Equal(line.Velocity, end);
            bool hit = edge.GetResource(ResourceType.Health) < health;
            if (hit) hits++;
            Assert.InRange(end.X, hit ? 479f : 1499f, hit ? 485f : 1501f);
        }
        Assert.InRange(hits, 1, 31);
    }

    [Fact]
    public void ArcBeam_ShotgunMelee_ElectroCombo_And_DevastatorRemote_WorkAcrossWarpzone()
    {
        using var env = new CombatEnv();

        // 1) Arc primary beam crosses warpzone, damages far-side target, and emits split beam segments.
        var arc = new Arc();
        arc.Configure();
        Entity shooter = env.SpawnTarget(new Vector3(1216f, 235f, 8f));
        shooter.Angles = new Vector3(0f, -90f, 0f);
        shooter.SetResource(ResourceType.Cells, 100f);
        Entity farTarget = env.SpawnTarget(new Vector3(-630f, 224f, 56f), health: 200f);
        var slot = new WeaponSlot(0);
        shooter.WeaponState(slot).CurrentWeaponId = arc.RegistryId;
        shooter.WeaponState(slot).ButtonAttack = true;
        EffectEmitter.Recorder.Clear();
        arc.WrThink(shooter, slot, FireMode.Primary);
        Assert.True(farTarget.GetResource(ResourceType.Health) < 200f, "Arc beam did not hit target through warpzone");
        var sections = EffectEmitter.Recorder.Log.Where(e => e.Effect?.Name == "ARC_BEAM_LINE").ToArray();
        Assert.Equal(2, sections.Length);
        for (int i = 0; i < sections.Length; i++)
        {
            var path = Assert.IsType<ArcPath>(sections[i].ArcPath);
            Assert.Equal((shooter.Index, slot.Index, i), (path.Shooter, path.Slot, path.Section));
            Assert.Equal(sections[i].Origin, path.Points[0]);
            Assert.Equal(sections[i].Velocity, path.Points[^1]);
            Assert.All(path.Points, p => Assert.True(i == 0 ? p.X > 1100 : p.X < -550));
        }

        // 2) Shotgun melee reaches across portal and rotates knockback to -X.
        var shotgun = new Shotgun();
        shotgun.Configure();
        Entity meleeShooter = env.SpawnTarget(new Vector3(1216f, 215f, 8f));
        meleeShooter.Angles = new Vector3(0f, -90f, 0f);
        Entity meleeVictim = env.SpawnTarget(new Vector3(-615f, 224f, 56f), health: 200f);
        meleeShooter.WeaponState(slot).CurrentWeaponId = shotgun.RegistryId;
        meleeShooter.WeaponState(slot).State = WeaponFireState.Ready;
        meleeShooter.WeaponState(slot).ButtonAttack2 = true;
        shotgun.WrThink(meleeShooter, slot, FireMode.Secondary);
        for (int t = 0; t < 40 && meleeVictim.GetResource(ResourceType.Health) >= 200f; t++)
            env.Loop.Tick();
        Assert.True(meleeVictim.GetResource(ResourceType.Health) < 200f, "Shotgun melee did not hit across warpzone");
        Assert.True(meleeVictim.Velocity.X < -10f, $"Shotgun melee knockback was not rotated: {meleeVictim.Velocity}");

        // 3) Electro combo chains to an orb on the far side of the warpzone.
        var electro = new Electro();
        electro.Configure();
        Entity orb = Api.Entities.Spawn();
        orb.ClassName = "electro_orb";
        orb.Owner = shooter;
        Api.Entities.SetOrigin(orb, new Vector3(-615f, 224f, 80f));
        // Fire a primary bolt near Portal 0 and detonate it on contact; ExplodeBolt -> TriggerCombo must chain across Portal 1.
        Entity electroShooter = env.SpawnTarget(new Vector3(1216f, 230f, 8f));
        electroShooter.Angles = new Vector3(0f, -90f, 0f);
        electroShooter.SetResource(ResourceType.Cells, 100f);
        electroShooter.WeaponState(slot).CurrentWeaponId = electro.RegistryId;
        electroShooter.WeaponState(slot).State = WeaponFireState.Ready;
        electroShooter.WeaponState(slot).ButtonAttack = true;
        electro.WrThink(electroShooter, slot, FireMode.Primary);
        Entity bolt = Assert.Single(Api.Entities.FindByClass("electro_bolt"));
        Api.Entities.SetOrigin(bolt, new Vector3(1216f, 220f, 32f));
        bolt.Touch!(bolt, new Entity { ClassName = "worldspawn", Solid = Solid.Bsp });
        Assert.Equal("electro_orb_chain", orb.ClassName);
    }

    [Fact]
    public void Devastator_RemoteProximitySafety_UsesWarpzoneDistance()
    {
        using var env = new CombatEnv();
        var dev = new Devastator();
        dev.Configure();
        dev.Cvars.DetonateDelay = -1f; // proximity safety mode
        dev.Cvars.RemoteRadius = 110f;

        var slot = new WeaponSlot(0);
        Entity rlOwner = env.SpawnTarget(new Vector3(1216f, 225f, 8f));
        rlOwner.Angles = new Vector3(0f, -90f, 0f);
        rlOwner.SetResource(ResourceType.Rockets, 10f);
        rlOwner.WeaponState(slot).CurrentWeaponId = dev.RegistryId;
        rlOwner.WeaponState(slot).State = WeaponFireState.Ready;
        dev.WrSetup(rlOwner, slot);
        rlOwner.WeaponState(slot).ButtonAttack = true;
        dev.WrThink(rlOwner, slot, FireMode.Primary);

        Entity rocket = Assert.Single(Api.Entities.FindByClass("rocket"));
        // Step rocket just across Portal 0 into Portal 1 (~45u total from owner through portal, < 110u RemoteRadius).
        for (int t = 0; t < 3 && !rocket.IsFreed; t++)
            env.Loop.Tick();
        Assert.False(rocket.IsFreed);
        Assert.True(rocket.Origin.X < -592f, $"rocket did not cross Portal 0: {rocket.Origin}");

        // Request remote detonation: must be BLOCKED while rocket is within RemoteRadius through the portal!
        rlOwner.WeaponState(slot).ButtonAttack = false;
        rlOwner.WeaponState(slot).ButtonAttack2 = true;
        dev.WrThink(rlOwner, slot, FireMode.Secondary);
        Assert.Equal(DeadFlag.Dying, rocket.DeadState);
        env.Loop.Tick();
        Assert.False(rocket.IsFreed,
            $"Devastator proximity safety failed across warpzone: remote detonation fired at {rocket.Origin}");

        // Advance until rocket is >110u away through the portal -> now remote detonation fires on OUT side!
        for (int t = 0; t < 15 && !rocket.IsFreed; t++)
            env.Loop.Tick();
        Assert.True(rocket.IsFreed, "Devastator remote detonation did not fire once clear of proximity radius");
        EffectRequest blast = Assert.Single(EffectEmitter.Recorder.Log,
            e => string.Equals(e.EffectName, "ROCKET_EXPLODE", StringComparison.OrdinalIgnoreCase)
              || string.Equals(e.Effect?.Name, "ROCKET_EXPLODE", StringComparison.OrdinalIgnoreCase));
        Assert.True(blast.Origin.X < -680f, $"Expected remote blast past proximity safety on OUT side, got {blast.Origin}");
    }

    [Fact]
    public void ParticleVisibility_And_ClosestSoundOrigin_WorkAcrossWarpzone()
    {
        using var env = new CombatEnv();

        // Main camera stands near Portal 0 looking -Y; explosion particle sits on OUT side past Portal 1.
        Vector3 mainEye = new(1216f, 215f, 26f);
        Vector3 mainFwd = new(0f, -1f, 0f);
        Vector3 explosionOrg = new(-610f, 224f, 50f);
        float nearMin = 4f, nearMax = 16f, drawDistSq = 2000f * 2000f;
        float planeStart = Vector3.Dot(mainEye, mainFwd) + nearMin;
        float planeEnd = Vector3.Dot(mainEye, mainFwd) + nearMax;

        // Without portal cameras, the explosion on the far side is culled by BOTH near-clip and drawDist.
        Assert.False(ParticleGeometry.IsVisible(explosionOrg, 0.5f, mainEye, mainFwd, planeStart, drawDistSq,
            ReadOnlySpan<ParticleView>.Empty, nearMin));

        // With active Portal 0 camera looking out of Portal 1, the explosion is visible with full positive alpha.
        ParticleView[] portalViews = { new(new Vector3(-585f, 224f, 74f), new Vector3(-1f, 0f, 0f)) };
        Assert.True(ParticleGeometry.IsVisible(explosionOrg, 0.5f, mainEye, mainFwd, planeStart, drawDistSq,
            portalViews, nearMin));
        float fade = ParticleGeometry.NearFade(explosionOrg, 0.5f, mainEye, mainFwd, planeStart, planeEnd,
            drawDistSq, portalViews, nearMin, nearMax);
        Assert.Equal(1f, fade, 4);
        Assert.Equal(portalViews[0].Origin, ParticleGeometry.NearestViewOrigin(explosionOrg, mainEye, portalViews));

        // Acoustic origin for an explosion past Portal 1 maps straight through Portal 0 (~60u instead of 1,826u).
        Vector3 listener = new(1216f, 250f, 26f);
        Vector3 soundPos = WarpzoneView.ClosestSoundOrigin(env.Zones, listener, explosionOrg);
        Assert.True(Vector3.Distance(listener, soundPos) < 80f,
            $"Expected virtual sound origin near Portal 0, got {soundPos} (dist={Vector3.Distance(listener, soundPos):F1})");
        Assert.True(soundPos.Y < 208f && MathF.Abs(soundPos.X - 1216f) < 1f, $"Unexpected virtual origin {soundPos}");

        // Same-room sound stays at its real position.
        Vector3 localSound = new(1216f, 300f, 26f);
        Assert.Equal(localSound, WarpzoneView.ClosestSoundOrigin(env.Zones, listener, localSound));
    }

    [Fact]
    public void RealStormkeepBsp_DevastatorFiredAtPortalThreshold_ExplodesOnOutSide()
    {
        string path = Path.Combine(TestPaths.Data, "maps", "stormkeep.pk3");
        if (!File.Exists(path)) return;

        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("maps/stormkeep.bsp");
        if (entry is null) return;
        using var file = entry.Open();
        using var buffer = new MemoryStream();
        file.CopyTo(buffer);
        BspData bsp = BspReader.Read(buffer.ToArray());
        CollisionWorld world = BspCollisionBuilder.Build(bsp).World;

        var tempServices = new EngineServices(world);
        BspSurfaceBuilder.BuildAndAttach(bsp, tempServices.ModelsImpl);
        WarpzoneManager realZones = BspWarpzoneViews.StaticZones(bsp, new("dm", false, false), tempServices.Surfaces);
        Assert.Equal(2, realZones.Zones.Count);

        using var env = new CombatEnv(world, realZones);
        var dev = new Devastator();
        dev.Configure();
        WeaponFiring.RegisterMuzzleOffset(dev.RegistryId, new Vector3(40.9f, -9f, -17f));

        // Stand 10u in front of Stormkeep's real Portal 0 looking through it at an enemy past Portal 1.
        Entity shooter = env.SpawnTarget(new Vector3(1216f, 218f, -7f));
        shooter.ActiveWeaponId = dev.RegistryId;
        shooter.SetResource(ResourceType.Rockets, 10f);
        shooter.Angles = new Vector3(0f, -90f, 0f);

        Entity target = env.SpawnTarget(new Vector3(-632f, 224f, 40f), health: 100f);

        var slot = new WeaponSlot(0);
        shooter.WeaponState(slot).CurrentWeaponId = dev.RegistryId;
        shooter.WeaponState(slot).State = WeaponFireState.Ready;
        dev.WrSetup(shooter, slot);
        shooter.WeaponState(slot).ButtonAttack = true;
        dev.WrThink(shooter, slot, FireMode.Primary);

        Entity rocket = Assert.Single(Api.Entities.FindByClass("rocket"));
        Assert.True(rocket.Origin.Y > 208f, $"Real Stormkeep rocket spawned inside pocket: {rocket.Origin}");

        for (int tick = 0; tick < 25 && !rocket.IsFreed; tick++)
            env.Loop.Tick();

        Assert.True(rocket.IsFreed, "Rocket on real Stormkeep did not detonate");
        EffectRequest blast = Assert.Single(EffectEmitter.Recorder.Log,
            e => string.Equals(e.EffectName, "ROCKET_EXPLODE", StringComparison.OrdinalIgnoreCase)
              || string.Equals(e.Effect?.Name, "ROCKET_EXPLODE", StringComparison.OrdinalIgnoreCase));
        Assert.True(blast.Origin.X < -592f,
            $"Real Stormkeep ROCKET_EXPLODE triggered on IN side: {blast.Origin}");
        Assert.True(target.GetResource(ResourceType.Health) < 100f,
            "Target past Portal 1 on real Stormkeep took no damage");
    }
}

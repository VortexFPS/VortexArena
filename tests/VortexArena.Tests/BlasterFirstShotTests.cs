using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class BlasterFirstShotTests
{
    private static CollisionWorld WorldWith(params Brush[] brushes)
    {
        var cw = new CollisionWorld();
        foreach (Brush b in brushes)
            cw.AddBrush(b);
        return cw;
    }

    [Fact]
    public void SetupShot_IgnoresPlayerClipBrush_SoFirstBlasterShotPassesThroughClip()
    {
        // Floor at z=0 plus a PlayerClip-only brush directly in front of the shooter (x in [10, 20]).
        var floor = Brush.FromBox(new Vector3(-500, -500, -64), new Vector3(500, 500, 0), SuperContents.Solid);
        var clipWall = Brush.FromBox(new Vector3(10, -100, 0), new Vector3(20, 100, 128), SuperContents.PlayerClip);
        var farWall = Brush.FromBox(new Vector3(200, -100, 0), new Vector3(220, 100, 128), SuperContents.Solid);

        var world = new GameWorld(WorldWith(floor, clipWall, farWall));
        world.Boot();
        world.Services.Cvars.Set("g_warmup", "0");

        Player p = world.Clients.ClientConnect(isBot: false, netName: "BlasterTester").Player;
        p.IsObserver = false;
        p.TakeDamage = DamageMode.Aim;
        p.ViewOfs = new Vector3(0, 0, 35);
        p.Angles = new Vector3(0, 0, 0); // looking +X
        Api.Entities.SetOrigin(p, new Vector3(0, 0, 24));

        var blaster = (Blaster)Weapons.ByName("blaster")!;
        WeaponFiring.RegisterMuzzleOffset(blaster.RegistryId, new Vector3(24.23f, -5.8f, -8.9f));
        try
        {
            p.ActiveWeaponId = blaster.RegistryId;
            ShotInfo shot = WeaponFiring.SetupShot(p, Vector3.UnitX, wep: blaster);

            // Trueaim end must reach the real solid wall at x=200, NOT stop at the playerclip at x=10!
            Assert.True(shot.End.X > 195f, $"Expected trueaim to pass PlayerClip and hit wall at x=200, got x={shot.End.X}");
            // Muzzle origin must also advance past the PlayerClip at x=10..20!
            Assert.True(shot.Origin.X > 20f, $"Expected muzzle origin to pass PlayerClip, got x={shot.Origin.X}");
        }
        finally
        {
            WeaponFiring.ClearMuzzleOffsets();
        }
    }

    [Fact]
    public void FirstBlasterShot_PointBlankWall_BacksOffAndDeliversImpactAndKnockback()
    {
        // Solid floor at z=0 and a solid wall right in front of the player at x=12 (closer than Blaster's 24.23qu muzzle!).
        var floor = Brush.FromBox(new Vector3(-500, -500, -64), new Vector3(500, 500, 0), SuperContents.Solid);
        var nearWall = Brush.FromBox(new Vector3(12, -100, 0), new Vector3(40, 100, 128), SuperContents.Solid);

        var world = new GameWorld(WorldWith(floor, nearWall));
        world.Boot();
        world.Services.Cvars.Set("g_warmup", "0");

        Player p = world.Clients.ClientConnect(isBot: false, netName: "WallJumper").Player;
        p.IsObserver = false;
        p.TakeDamage = DamageMode.Aim;
        p.ViewOfs = new Vector3(0, 0, 35);
        p.Angles = new Vector3(0, 0, 0); // facing the near wall at +X
        p.SetResourceExplicit(ResourceType.Health, 100f);
        p.SetResourceExplicit(ResourceType.Armor, 0f);
        Api.Entities.SetOrigin(p, new Vector3(-8, 0, 24)); // 20 qu from near wall

        var blaster = (Blaster)Weapons.ByName("blaster")!;
        WeaponFiring.RegisterMuzzleOffset(blaster.RegistryId, new Vector3(24.23f, -5.8f, -8.9f));
        try
        {
            Inventory.GiveWeapon(p, blaster);
            Inventory.SwitchWeapon(p, blaster);

            // Fire the very first Blaster bolt directly into the close wall.
            blaster.FirePrimaryDirect(p, new WeaponSlot(0));

            // Advance 3 ticks so the bolt hits the wall and detonates.
            float minVx = 0f;
            for (int t = 0; t < 3; t++)
            {
                world.Frame(SimulationLoop.TicRate);
                minVx = MathF.Min(minVx, p.Velocity.X);
            }

            // Must NOT be absorbed: player gets pushed back (-X) from the wall blast and takes self-splash damage.
            Assert.True(minVx < -200f, $"Expected strong backward knockback from point-blank blaster shot, got vx={minVx}");
            Assert.True(p.GetResource(ResourceType.Health) < 100f, "Expected point-blank blaster self-splash to register");
        }
        finally
        {
            WeaponFiring.ClearMuzzleOffsets();
        }
    }

    [Fact]
    public void Blaster_FirePrimaryDirect_ClearsSpawnShield_AndNoImpactSkyDoesNotExplode()
    {
        var floor = Brush.FromBox(new Vector3(-500, -500, -64), new Vector3(500, 500, 0), SuperContents.Solid);
        var skyWall = Brush.FromBox(new Vector3(40, -100, 0), new Vector3(60, 100, 128), SuperContents.Solid,
            surfaceFlags: Projectiles.Q3SurfaceFlagNoImpact);

        var world = new GameWorld(WorldWith(floor, skyWall));
        world.Boot();
        world.Services.Cvars.Set("g_warmup", "0");

        Player p = world.Clients.ClientConnect(isBot: false, netName: "SkyShooter").Player;
        p.IsObserver = false;
        p.TakeDamage = DamageMode.Aim;
        p.ViewOfs = new Vector3(0, 0, 35);
        p.Angles = new Vector3(0, 0, 0);
        p.SpawnShieldExpire = world.Time + 10f;
        p.SetResourceExplicit(ResourceType.Health, 100f);
        Api.Entities.SetOrigin(p, new Vector3(0, 0, 24));

        var blaster = (Blaster)Weapons.ByName("blaster")!;
        blaster.FirePrimaryDirect(p, new WeaponSlot(0));

        // Direct/offhand Blaster shot must drop spawn shield just like PrepareAttack.
        Assert.Equal(0f, p.SpawnShieldExpire);

        for (int t = 0; t < 4; t++)
            world.Frame(SimulationLoop.TicRate);

        // Sky / Q3SURFACEFLAG_NOIMPACT hit removes the bolt without splash damage.
        Assert.Equal(100f, p.GetResource(ResourceType.Health));
    }
}

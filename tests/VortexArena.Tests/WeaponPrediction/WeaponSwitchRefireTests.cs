using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests.WeaponPrediction;

/// <summary>
/// Every weapon has its own refire timer (Base INDEPENDENT_ATTACK_FINISHED): the one just fired does not hold back
/// the one switched to, on the server and in the client's prediction alike.
/// </summary>
[Collection("GlobalState")]
public class WeaponSwitchRefireTests
{
    private static readonly WeaponSlot Slot = new(0);

    private static PredictedWeaponsRig Rig(double oneWay, string from, string to, string delay = "0.2")
    {
        var rig = new PredictedWeaponsRig(cvars =>
        {
            foreach (string weapon in (string[])[from, to])
            {
                cvars.Set($"g_balance_{weapon}_switchdelay_drop", delay);
                cvars.Set($"g_balance_{weapon}_switchdelay_raise", delay);
            }
        }) { Latency = oneWay, Jitter = oneWay * 0.1 };
        rig.Arm(from, to);
        return rig;
    }

    /// <summary>Press a weapon key and wait until both sides hold that weapon: a shot's animation runs out first.</summary>
    private static void SwitchTo(PredictedWeaponsRig rig, string weapon, int impulse)
    {
        int id = Weapons.ByName(weapon)!.RegistryId;
        double start = rig.Now;
        rig.Frame(0, impulse);
        while (rig.Client.State.HeldWeaponId != id || rig.Shooter.WeaponState(Slot).CurrentWeaponId != id)
        {
            Assert.True(rig.Now < start + 2);
            rig.Frame();
        }
    }

    [Theory]
    [InlineData("devastator", InputButtons.Attack, 0.0)]
    [InlineData("devastator", InputButtons.Attack, 0.05)]
    [InlineData("devastator", InputButtons.Attack, 0.12)]
    [InlineData("mortar", InputButtons.Attack, 0.05)]
    [InlineData("shotgun", InputButtons.Attack, 0.05)]
    [InlineData("electro", InputButtons.Attack, 0.05)]
    [InlineData("crylink", InputButtons.Attack, 0.05)]
    public void The_Next_Weapon_Fires_As_Soon_As_It_Is_Up(string from, InputButtons fire, double oneWay)
    {
        PredictedWeaponsRig rig = Rig(oneWay, from, "vortex");
        int vortex = Weapons.ByName("vortex")!.RegistryId;
        rig.Run(0.05, fire);
        Assert.True(rig.Client.State.AttackFinished > 0f);
        int corrections = rig.Client.Corrections;

        double start = rig.Now, held = -1, shot = -1, serverShot = -1;
        float cells = 0f, serverCells = 0f;
        for (bool first = true; rig.Now < start + 3 && serverShot < 0; first = false)
        {
            rig.Frame(InputButtons.Attack, first ? 7 : 0);
            if (held < 0 && rig.Client.State.HeldWeaponId == vortex)
                (held, cells) = (rig.Now, rig.Client.State.Cells);
            if (shot < 0 && held >= 0 && rig.Client.State.Cells < cells - 1f)
                shot = rig.Now;
            if (rig.Shooter.WeaponState(Slot).CurrentWeaponId != vortex)
                serverCells = rig.Shooter.GetResource(ResourceType.Cells);
            else if (rig.Shooter.GetResource(ResourceType.Cells) < serverCells - 1f)
                serverShot = rig.Now;
        }

        Assert.True(held >= 0 && shot >= 0 && serverShot >= 0, $"held {held - start}, shot {shot - start}, server {serverShot - start}");
        Assert.InRange(shot - held, 0.15, 0.25); // the raise, and nothing more
        Assert.InRange(serverShot - shot, -0.03, oneWay * 1.1 + 0.05);
        rig.Run(0.5);
        Assert.Equal(corrections, rig.Client.Corrections);
    }

    [Fact]
    public void Switching_Away_And_Back_Does_Not_Shorten_The_Refire()
    {
        PredictedWeaponsRig rig = Rig(0.05, "vortex", "machinegun", "0.1");
        rig.Run(0.05, InputButtons.Attack);
        double fired = rig.Now;
        float cells = rig.Client.State.Cells;
        float refire = rig.Client.State.AttackFinished - (float)rig.Client.Player.WeaponClock;
        Assert.True(refire > 1.2f, $"{refire}");
        int corrections = rig.Client.Corrections;

        SwitchTo(rig, "machinegun", 3);
        SwitchTo(rig, "vortex", 7);
        Assert.True(rig.Now - fired < refire - 0.2, $"{rig.Now - fired}"); // back in hand well before it may fire
        while (rig.Now < fired + 4 && rig.Client.State.Cells >= cells - 1f)
            rig.Frame(InputButtons.Attack);

        Assert.InRange(rig.Now - fired, refire - 0.03, refire + 0.05);
        rig.Run(0.5);
        Assert.Equal(corrections, rig.Client.Corrections);
    }

    [Fact]
    public void The_Timers_Of_Stowed_Weapons_Survive_The_Wire()
    {
        PredictedWeaponsRig rig = Rig(0, "devastator", "vortex");
        rig.Run(0.05, InputButtons.Attack);
        SwitchTo(rig, "vortex", 7);
        int devastator = Weapons.ByName("devastator")!.RegistryId;
        WeaponSlotState slot = rig.Shooter.WeaponState(Slot);
        float timer = slot.StowedAttackFinished[devastator];
        Assert.True(timer > 0f);

        var sent = new OwnerWeaponState { PerCommand = true, Active = true };
        sent.Capture(rig.Shooter);
        var writer = new BitWriter();
        sent.Write(writer);
        writer.WriteByte(99);
        var got = new OwnerWeaponState();
        var reader = new BitReader(writer.WrittenSpan);
        got.Read(ref reader);
        got.SetInventory(sent.ToInventory());
        Assert.Equal(99, reader.ReadByte());
        Assert.Null(got.FirstDifference(sent));

        slot.StowedAttackFinished[devastator] = timer + 0.5f;
        sent.Capture(rig.Shooter);
        Assert.Equal("StowedAttackFinished", got.FirstDifference(sent));
        got.Apply(rig.Shooter);
        Assert.Equal(timer, slot.StowedAttackFinished[devastator]);
    }

    [Fact]
    public void Firing_The_Last_Rocket_Leaves_The_Next_Weapon_Ready()
    {
        PredictedWeaponsRig rig = Rig(0.05, "devastator", "vortex");
        rig.Shooter.SetResourceExplicit(ResourceType.Rockets, 4f);
        rig.Run(0.5);
        int vortex = Weapons.ByName("vortex")!.RegistryId;
        double held = -1, start = rig.Now;
        float cells = rig.Client.State.Cells;
        while (rig.Now < start + 5 && rig.Client.State.Cells >= cells - 1f)
        {
            rig.Frame(InputButtons.Attack);
            if (held < 0 && rig.Client.State.HeldWeaponId == vortex)
                held = rig.Now;
        }
        Assert.True(held >= 0);
        Assert.InRange(rig.Now - held, 0.15, 0.3);
    }

    private static PredictedWeaponsRig RunDry(string priority, float bullets, float cells)
    {
        PredictedWeaponsRig rig = Rig(0.05, "hagar", "vortex");
        Inventory.GiveWeapon(rig.Shooter, Weapons.ByName("machinegun")!);
        rig.World.Commands.Execute($"sentcvar cl_weaponpriority \"{priority}\"", isServerConsole: false, caller: rig.Shooter);
        rig.Client.Context.PlayerCvars!.Set("cl_weaponpriority", priority);
        rig.Shooter.SetResourceExplicit(ResourceType.Bullets, bullets);
        rig.Shooter.SetResourceExplicit(ResourceType.Cells, cells);
        rig.Shooter.SetResourceExplicit(ResourceType.Rockets, 3f);
        rig.Run(0.5);
        int corrections = rig.Client.Corrections;
        rig.Run(0.8, InputButtons.Attack);
        rig.Run(1.0);
        Assert.Equal(corrections, rig.Client.Corrections);
        Assert.Equal(rig.Shooter.WeaponState(Slot).CurrentWeaponId, rig.Client.State.HeldWeaponId);
        return rig;
    }

    [Theory]
    [InlineData("machinegun vortex hagar", 100f, 100f, "machinegun")]
    [InlineData("vortex machinegun hagar", 100f, 100f, "vortex")]
    [InlineData("hagar machinegun vortex", 100f, 100f, "machinegun")] // the dry gun itself does not count
    [InlineData("machinegun vortex hagar", 0f, 100f, "vortex")]       // nor does one without ammo
    [InlineData("machinegun vortex hagar", 0f, 0f, "hagar")]          // nothing to switch to
    public void A_Dry_Gun_Gives_Way_To_The_Next_In_The_Players_Priority(string priority, float bullets, float cells, string expected)
        => Assert.Equal(Weapons.ByName(expected)!.RegistryId, RunDry(priority, bullets, cells).Client.State.HeldWeaponId);
}

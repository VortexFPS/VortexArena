using System;
using VortexArena.Common.Config;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Xonotic defines weapon_vortex / weapon_electro as empty placeholders in
/// xonotic-client.cfg and updates them after CSQC connects. The native client
/// must resolve those names to the same by-id C2S impulses itself.
/// </summary>
[Collection("GlobalState")]
public class NamedWeaponCommandTests
{
    public NamedWeaponCommandTests() => GameRegistries.Bootstrap();

    [Theory]
    [InlineData("weapon_blaster", 230)]
    [InlineData("weapon_machinegun", 232)]
    [InlineData("weapon_electro", 235)]
    [InlineData("weapon_vortex", 237)]
    [InlineData("WEAPON_VORTEX", 237)]
    [InlineData("weapon_devastator", 239)]
    [InlineData("weapon_okmachinegun", 250)]
    public void NamedCommandResolvesToExistingUniqueWeaponImpulse(string command, int expected)
    {
        int impulse = WeaponOrder.NamedWeaponImpulse(command);
        Assert.Equal(expected, impulse);
        Assert.Equal(command["weapon_".Length..], WeaponOrder.WeaponByIdIndex(impulse - 230)!.NetName,
            ignoreCase: true);
    }

    [Theory]
    [InlineData("weapon_nosuch")]
    [InlineData("weapon_group_7")]
    [InlineData("weapon_byid_7")]
    [InlineData("weapon_last")]
    [InlineData("weapnext")]
    [InlineData("weapon_")]
    [InlineData("")]
    public void NonNamedWeaponsDoNotAccidentallySelectOtherWeapon(string command)
    {
        Assert.Equal(0, WeaponOrder.NamedWeaponImpulse(command));
    }

    [Fact]
    public void HostDispatchCanOverrideEmptyShippedXonoticWeaponAlias()
    {
        var cv = new CvarService();
        var interpreter = new ConfigInterpreter(cv, _ => null);
        interpreter.DefineAlias("weapon_vortex", "");

        int selected = 0;
        interpreter.HostCommandHandler = (verb, _) =>
        {
            int impulse = WeaponOrder.NamedWeaponImpulse(verb);
            if (impulse == 0) return false;
            selected = impulse;
            return true;
        };

        interpreter.ExecuteLine("weapon_vortex");
        Assert.Equal(237, selected);
    }
}

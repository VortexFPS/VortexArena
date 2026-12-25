using VortexArena.Common.Gameplay;
using VortexArena.Engine.Particles;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The table of the effects that belong to a gun names effects that exist, and misses no gun's flash.</summary>
[Collection("GlobalState")]
public class MuzzleEffectsTests
{
    public MuzzleEffectsTests() => GameRegistries.Bootstrap();

    [Fact]
    public void EveryNameIsAnEffectOfItsKind()
    {
        foreach (string name in MuzzleEffects.Names)
        {
            if (name == WeaponFlash.HeavyMachinegunEffect) continue; // goes by its effectinfo name
            Effect? effect = Effects.ByName(name);
            Assert.True(effect is not null, $"{name} is not a registered effect");
            bool line = MuzzleEffects.For(name).Kind is MuzzleEffectKind.Tracer or MuzzleEffectKind.Beam;
            Assert.True(effect!.IsTrail == line, $"{name}: a line needs a trail effect, and nothing else does");
        }
    }

    [Fact]
    public void EveryWeaponsFlashIsTiedToItsGun()
    {
        foreach (Weapon weapon in Weapons.All)
            foreach (FireMode mode in new[] { FireMode.Primary, FireMode.Secondary })
            {
                string flash = WeaponFlash.For(weapon, mode).Effect;
                if (flash.Length == 0) continue;
                Assert.True(MuzzleEffects.For(flash).Kind == MuzzleEffectKind.Flash, $"{weapon.NetName}: {flash}");
            }
    }

    [Fact]
    public void AnythingElseIsNot()
    {
        Assert.Equal(MuzzleEffectKind.None, MuzzleEffects.For("ROCKET_EXPLODE").Kind);
        Assert.Equal(MuzzleEffectKind.None, MuzzleEffects.For("").Kind);
    }
}

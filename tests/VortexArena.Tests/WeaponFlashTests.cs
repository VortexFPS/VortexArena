using VortexArena.Common.Gameplay;
using VortexArena.Net;
using VortexArena.Common.Framework;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public class WeaponFlashTests
{
    [Theory]
    [InlineData(typeof(Machinegun), "uzi_muzzleflash", "models/uziflash.md3")]
    [InlineData(typeof(Shotgun), "shotgun_muzzleflash", "models/uziflash.md3")]
    [InlineData(typeof(OkMachinegun), "uzi_muzzleflash", "models/uziflash.md3")]
    [InlineData(typeof(OkHmg), "hmg_muzzleflash", "models/uziflash.md3")]
    [InlineData(typeof(Devastator), "rocketlauncher_muzzleflash", "models/flash.md3")]
    [InlineData(typeof(Minelayer), "rocketlauncher_muzzleflash", "models/flash.md3")]
    [InlineData(typeof(OkRpc), "rocketlauncher_muzzleflash", "models/flash.md3")]
    [InlineData(typeof(Vortex), "nex_muzzleflash")]
    [InlineData(typeof(Vaporizer), "nex_muzzleflash")]
    [InlineData(typeof(OkNex), "nex_muzzleflash")]
    [InlineData(typeof(Blaster), "laser_muzzleflash")]
    [InlineData(typeof(Hook), "grapple_muzzleflash")]
    [InlineData(typeof(Hlac), "hlac_muzzleflash")]
    [InlineData(typeof(Mortar), "grenadelauncher_muzzleflash")]
    [InlineData(typeof(Electro), "electro_muzzleflash")]
    [InlineData(typeof(Crylink), "crylink_muzzleflash")]
    [InlineData(typeof(Rifle), "rifle_muzzleflash")]
    [InlineData(typeof(Hagar), "hagar_muzzleflash")]
    [InlineData(typeof(Fireball), "fireball_muzzleflash")]
    [InlineData(typeof(OkShotgun), "")]
    [InlineData(typeof(Porto), "")]
    [InlineData(typeof(Tuba), "")]
    [InlineData(typeof(BallStealer), "")]
    [InlineData(typeof(Arc), "")]
    public void PrimaryUsesWeaponDefinition(Type type, string particle, string model = "")
    {
        Effects.RegisterAll();
        var weapon = (Weapon)Activator.CreateInstance(type)!;
        var flash = WeaponFlash.For(weapon, FireMode.Primary);
        Assert.Equal(model, flash.Model);
        Assert.Equal(particle, Effects.ByName(flash.Effect)?.NetName ?? flash.Effect);
    }

    [Fact]
    public void AlternateShotsUseTheirOwnFlash()
    {
        foreach (Weapon weapon in new Weapon[] { new OkMachinegun(), new OkHmg(), new OkRpc(), new OkShotgun(), new OkNex() })
            Assert.Equal(new WeaponFlash("BLASTER_MUZZLEFLASH"), WeaponFlash.For(weapon, FireMode.Secondary));

        Assert.Equal(new WeaponFlash("MACHINEGUN_MUZZLEFLASH", "models/uziflash.md3"),
            WeaponFlash.For(new Machinegun(), FireMode.Secondary));
        Assert.Equal(new WeaponFlash("ARC_MUZZLEFLASH"), WeaponFlash.For(new Arc(), FireMode.Secondary));
        Assert.Equal(new WeaponFlash(""), WeaponFlash.For(new Arc { BoltEnabled = false }, FireMode.Secondary));
        var seeker = new Seeker { Type = 0 };
        Assert.Equal(new WeaponFlash(""), WeaponFlash.For(seeker, FireMode.Primary));
        Assert.Equal(new WeaponFlash("HAGAR_MUZZLEFLASH"), WeaponFlash.For(seeker, FireMode.Secondary));
        seeker.Type = 1;
        Assert.Equal(new WeaponFlash("SEEKER_MUZZLEFLASH"), WeaponFlash.For(seeker, FireMode.Primary));
        Assert.Equal(new WeaponFlash(""), WeaponFlash.For(seeker, FireMode.Secondary));
    }

    [Fact]
    public void ExteriorShotKeepsShooterAndAttackAcrossWeaponSwitch()
    {
        Effects.RegisterAll();
        var old = EffectEmitter.Sink;
        var sink = new EffectEmitter.RecordingSink();
        try
        {
            EffectEmitter.Sink = sink;
            var gun = new Machinegun { RegistryId = 7 };
            var actor = new Entity { ActiveWeaponId = 7 };
            EffectEmitter.EmitWeaponFlash(gun, actor, new WeaponSlot(1), default);
            Assert.Empty(sink.Log);
            EffectEmitter.EmitWeaponFlash(gun, actor, new WeaponSlot(0), default, FireMode.Secondary);
            actor.ActiveWeaponId = 2;
            var request = Assert.Single(sink.Log);
            Assert.Same(actor, request.Except);
            Assert.Same(gun, request.FlashWeapon);
            Assert.Equal(FireMode.Secondary, request.FlashMode);
            Assert.Equal("uzi_muzzleflash", request.EffectName);
        }
        finally { EffectEmitter.Sink = old; }
    }

    [Fact]
    public void ExteriorFlashTailIsOptionalAndRejectsTruncation()
    {
        var writer = new BitWriter();
        var shot = new MuzzleFlashSource(301, 17, FireMode.Secondary);
        shot.Write(writer);
        Assert.Equal(MuzzleFlashSource.Size, writer.Length);
        var reader = new BitReader(writer.WrittenSpan);
        Assert.Equal(default, MuzzleFlashSource.Read(ref reader, 0));
        Assert.Equal(shot, MuzzleFlashSource.Read(ref reader, MuzzleFlashSource.Flag));
        Assert.False(reader.CanRead);
        Assert.False(reader.BadRead);
        reader = new BitReader(writer.WrittenSpan[..^1]);
        Assert.Equal(default, MuzzleFlashSource.Read(ref reader, MuzzleFlashSource.Flag));
        Assert.True(reader.BadRead);
    }
}

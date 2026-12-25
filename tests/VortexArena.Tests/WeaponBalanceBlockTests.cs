using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using VortexArena.Common;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Prediction;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The server's weapon settings on their way to a client that predicts its own shots.</summary>
[Collection("GlobalState")]
public class WeaponBalanceBlockTests
{
    public WeaponBalanceBlockTests()
    {
        var services = new EngineServices(new CollisionWorld());
        GameInit.Boot(services);
    }

    private static EngineServices Store(params (string, string)[] values)
    {
        var services = new EngineServices(new CollisionWorld());
        foreach ((string name, string value) in values)
            services.Cvars.Set(name, value);
        return services;
    }

    private static string Capture(EngineServices s) => WeaponBalanceBlock.Capture(s.CvarsImpl.Names, s.Cvars);

    [Theory]
    [InlineData("g_balance_vortex_primary_refire", true)]
    [InlineData("g_balance_machinegun_burst_animtime", true)]
    [InlineData("g_projectiles_newton_style", true)]
    [InlineData("sv_predict_hits", true)]
    [InlineData("g_balance_health_start", false)]
    [InlineData("g_balance_vortex", false)]
    [InlineData("g_balance_vortex_", false)]
    [InlineData("g_balance_vortex_a;quit", false)]
    [InlineData("rcon_password", false)]
    [InlineData("name", false)]
    public void Filter_Covers_Weapon_Settings_Only(string name, bool covered)
        => Assert.Equal(covered, PredictedWeaponSettings.Covers(name));

    [Fact]
    public void Values_Arrive_As_The_Exact_Text()
    {
        EngineServices server = Store(
            ("g_balance_vortex_primary_refire", "1.10000001"),
            ("g_balance_blaster_primary_speed", "6000"),
            ("g_shootfromfixedorigin", "0 0 5"),
            ("g_balance_shotgun_primary_bullets", ""),
            ("rcon_password", "secret"));

        var values = WeaponBalanceBlock.Unpack(WeaponBalanceBlock.Pack(Capture(server)));

        Assert.NotNull(values);
        var map = values!.ToDictionary(v => v.Key, v => v.Value);
        Assert.Equal("1.10000001", map["g_balance_vortex_primary_refire"]);
        Assert.Equal("0 0 5", map["g_shootfromfixedorigin"]);
        Assert.Equal("", map["g_balance_shotgun_primary_bullets"]);
        Assert.False(map.ContainsKey("rcon_password"));
    }

    [Fact]
    public void Hash_Changes_With_A_Value_And_Not_With_Unrelated_Settings()
    {
        EngineServices server = Store(("g_balance_vortex_primary_refire", "1.5"), ("sv_gravity", "800"));
        uint before = WeaponBalanceBlock.Hash(Capture(server));
        server.Cvars.Set("sv_gravity", "400");
        Assert.Equal(before, WeaponBalanceBlock.Hash(Capture(server)));
        server.Cvars.Set("g_balance_vortex_primary_refire", "1.6");
        Assert.NotEqual(before, WeaponBalanceBlock.Hash(Capture(server)));
    }

    [Fact]
    public void Client_Uses_The_Servers_Balance_And_Gets_Its_Own_Back()
    {
        EngineServices server = Store(("g_balance_blaster_primary_damage", "77"), ("g_balance_blaster_primary_speed", "1234"));
        EngineServices client = Store(("g_balance_blaster_primary_damage", "25"));
        Api.Services = client;
        Weapons.ConfigureAll();
        var blaster = (Blaster)Weapons.ByName("blaster")!;
        float ownSpeed = blaster.Primary.Speed;

        var overlay = new WeaponBalanceOverlay();
        overlay.Apply(client.Cvars, WeaponBalanceBlock.Unpack(WeaponBalanceBlock.Pack(Capture(server)))!);
        Assert.Equal(77f, blaster.Primary.Damage);
        Assert.Equal(1234f, blaster.Primary.Speed);

        // A second update must not mistake the server's first values for the player's own.
        server.Cvars.Set("g_balance_blaster_primary_damage", "88");
        overlay.Apply(client.Cvars, WeaponBalanceBlock.Unpack(WeaponBalanceBlock.Pack(Capture(server)))!);
        Assert.Equal(88f, blaster.Primary.Damage);

        overlay.Restore(client.Cvars);
        Assert.Equal(25f, blaster.Primary.Damage);
        Assert.Equal(ownSpeed, blaster.Primary.Speed);
        Assert.False(overlay.Active);
    }

    /// <summary>The menu saves the mutators picked for one's own games, and quitting saves while still connected.</summary>
    [Theory]
    [InlineData("0", "1")]
    [InlineData("1", "0")]
    public void The_Servers_Values_Are_Never_Saved_As_The_Players_Own(string own, string servers)
    {
        EngineServices client = Store(("g_instagib", "0"));
        Api.Services = client;
        client.CvarsImpl.LockDefaults();
        client.Cvars.Set("g_instagib", own);
        client.CvarsImpl.MarkArchived("g_instagib");
        string[] saved = client.CvarsImpl.ArchivedNamesToPersist.ToArray();

        var overlay = new WeaponBalanceOverlay();
        overlay.Apply(client.Cvars, [new("g_instagib", servers), new("g_balance_vortex_not_known_here", "5")]);
        Assert.Equal(servers, client.Cvars.GetString("g_instagib"));
        Assert.Equal("5", client.Cvars.GetString("g_balance_vortex_not_known_here"));
        Assert.Equal(own, client.CvarsImpl.GetPersistentString("g_instagib"));
        Assert.Equal(saved, client.CvarsImpl.ArchivedNamesToPersist);

        overlay.Restore(client.Cvars);
        Assert.Equal(own, client.Cvars.GetString("g_instagib"));
        Assert.Equal("", client.Cvars.GetString("g_balance_vortex_not_known_here"));
        Assert.Equal(saved, client.CvarsImpl.ArchivedNamesToPersist);
    }

    [Fact]
    public void Every_Shared_Setting_Is_Sent_Again_When_It_Changes()
    {
        var world = new VortexArena.Server.GameWorld(new CollisionWorld());
        world.Boot();
        string[] names = PredictedWeaponSettings.ExtraNames.Append("g_balance_vortex_primary_refire").ToArray();
        foreach (string name in names)
        {
            int before = world.WeaponSettingsVersion;
            world.Services.Cvars.Set(name, "0.125");
            Assert.True(world.WeaponSettingsVersion > before, $"a change of {name} went unnoticed");
        }

        int still = world.WeaponSettingsVersion;
        world.Services.Cvars.Set("rcon_password", "x");
        Assert.Equal(still, world.WeaponSettingsVersion);
    }

    private static byte[] Deflate(string text)
    {
        using var output = new MemoryStream();
        using (var d = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
            d.Write(Encoding.UTF8.GetBytes(text));
        return output.ToArray();
    }

    [Fact]
    public void Hostile_Messages_Are_Refused_Whole()
    {
        Assert.Null(WeaponBalanceBlock.Unpack(Deflate("g_balance_vortex_primary_refire 1\nrcon_password x\n")));
        Assert.Null(WeaponBalanceBlock.Unpack(Deflate("g_balance_vortex_primary_refire 1"))); // cut short
        Assert.Null(WeaponBalanceBlock.Unpack(Deflate("g_balance_vortex_primary_refire " + new string('9', 1000) + "\n")));
        Assert.Null(WeaponBalanceBlock.Unpack(Deflate(new string('\n', WeaponBalanceBlock.MaxTextBytes + 1))));
        Assert.Null(WeaponBalanceBlock.Unpack(new byte[] { 0xff, 0xff, 0xff, 0xff }));
        Assert.Null(WeaponBalanceBlock.Unpack(System.ReadOnlySpan<byte>.Empty));
    }
}

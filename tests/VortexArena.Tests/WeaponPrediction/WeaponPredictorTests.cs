using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.WeaponPrediction;

/// <summary>
/// The client runs its own weapons ahead of the server. These tests hold it to the promise that matters: for the
/// same commands it gets the same shots, ammo and weapon in hand as the server, at any delay
/// (planning/specs/predicted-weapons.md, sections 4.1 to 4.3).
/// </summary>
[Collection("GlobalState")]
public class WeaponPredictorTests
{
    private readonly ITestOutputHelper _out;
    public WeaponPredictorTests(ITestOutputHelper output) => _out = output;

    public static IEnumerable<object[]> CoreWeapons()
        => new[]
        {
            "blaster", "shotgun", "machinegun", "mortar", "electro", "crylink", "vortex", "hagar", "devastator", "vaporizer",
        }.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(CoreWeapons))]
    public void Core_Weapon_Fires_The_Same_On_Both_Sides(string weapon)
    {
        foreach (InputButtons fire in new[] { InputButtons.Attack, InputButtons.Attack2, InputButtons.Attack | InputButtons.Attack2 })
        {
            var rig = new PredictedWeaponsRig { Latency = 0.05, Jitter = 0.002 };
            rig.Arm(weapon);
            Assert.True(rig.Client.Active);
            int before = rig.Client.Corrections;
            float ammo = Ammo(rig.Shooter);

            rig.Run(2.0, fire);
            rig.Run(0.7);
            rig.Run(0.3, fire);
            rig.Run(1.0);

            _out.WriteLine($"{weapon} {fire}: ammo {ammo} -> {Ammo(rig.Shooter)}, corrections "
                + $"{rig.Client.Corrections - before} (last: {rig.Client.LastDifference ?? "none"})");
            Assert.Equal(before, rig.Client.Corrections);
            Assert.Equal(Ammo(rig.Shooter), Ammo(rig.Client.Player), 3);
        }
    }

    [Theory]
    [InlineData(0.0, 144)]
    [InlineData(0.025, 60)]
    [InlineData(0.05, 300)]
    [InlineData(0.1, 144)]
    [InlineData(0.1, 40)]
    public void Switching_And_Firing_Agree_At_Any_Delay_And_Frame_Rate(double oneWay, double frameRate)
    {
        var rig = new PredictedWeaponsRig { Latency = oneWay, Jitter = oneWay * 0.2, FrameRate = frameRate };
        rig.Arm("machinegun", "vortex", "mortar", "hagar", "shotgun", "electro");
        int before = rig.Client.Corrections;
        var order = new Random(7);
        int[] impulses = [10, 11, 12, 13, 15, 16, 2, 3, 4, 5, 6, 7, 8, 9, 20];
        var held = new HashSet<int>();
        for (int i = 0; i < 60; i++)
        {
            rig.Run(0.05 + order.NextDouble() * 0.5, (InputButtons)(order.Next(4) switch
            {
                0 => 0, 1 => (int)InputButtons.Attack, 2 => (int)InputButtons.Attack2,
                _ => (int)(InputButtons.Attack | InputButtons.Attack2),
            }), impulses[order.Next(impulses.Length)]);
            held.Add(rig.Client.State.HeldWeaponId);
        }
        rig.Run(1.0);

        _out.WriteLine($"{held.Count} weapons used, corrections {rig.Client.Corrections - before} (last: {rig.Client.LastDifference})");
        Assert.True(held.Count >= 5);
        Assert.Equal(before, rig.Client.Corrections);
    }

    [Fact]
    public void A_Switch_Is_Shown_On_The_Frame_Of_The_Key_Press()
    {
        var rig = new PredictedWeaponsRig { Latency = 0.1 };
        rig.Arm("machinegun", "vortex");
        int vortex = Weapons.ByName("vortex")!.RegistryId;

        rig.Frame(impulse: 7);

        Assert.Equal(vortex, rig.Client.State.ActiveWeaponId);
        Assert.NotEqual(vortex, rig.Shooter.ActiveWeaponId); // the server has not even heard of it yet
        rig.Run(1.0);
        Assert.Equal(vortex, rig.Shooter.ActiveWeaponId);
    }

    [Fact]
    public void Ammo_Is_Gone_On_The_Frame_Of_The_Shot()
    {
        var rig = new PredictedWeaponsRig { Latency = 0.1 };
        rig.Arm("vortex");
        float before = rig.Client.State.Cells;

        rig.Frame(InputButtons.Attack);

        Assert.True(rig.Client.State.Cells < before);
        Assert.Equal(before, rig.Shooter.GetResource(ResourceType.Cells));
    }

    [Fact]
    public void Lost_Commands_Are_Made_Good_By_The_Server()
    {
        var rig = new PredictedWeaponsRig { Latency = 0.05, Loss = 0.1 };
        rig.Arm("machinegun", "vortex");
        for (int i = 0; i < 10; i++)
            rig.Run(0.4, i % 2 == 0 ? InputButtons.Attack : 0, i % 3 == 0 ? 10 : 0);
        Assert.True(rig.Client.Corrections > 0);

        rig.Loss = 0;
        rig.Run(1.0);

        Assert.Equal(Ammo(rig.Shooter), Ammo(rig.Client.Player), 3);
        Assert.Equal(rig.Shooter.ActiveWeaponId, rig.Client.State.ActiveWeaponId);
    }

    [Fact]
    public void Ammo_Picked_Up_Reaches_The_Prediction_Without_Repeating_Shots()
    {
        var rig = new PredictedWeaponsRig { Latency = 0.05 };
        rig.Arm("machinegun");
        rig.Shooter.SetResourceExplicit(ResourceType.Bullets, 5f);
        rig.Run(0.5);
        var heard = new CountingEffects();
        rig.Client.Context.Effects = heard;

        rig.Run(0.3, InputButtons.Attack);
        int shots = heard.Count;
        rig.Shooter.SetResourceExplicit(ResourceType.Bullets, 100f);
        rig.Run(0.3);

        Assert.True(shots > 0);
        Assert.Equal(shots, heard.Count);
        Assert.Equal(rig.Shooter.GetResource(ResourceType.Bullets), rig.Client.State.Bullets, 3);
    }

    [Fact]
    public void The_Server_Turns_It_Off_And_On()
    {
        var rig = new PredictedWeaponsRig { Latency = 0.05 };
        rig.Arm("vortex");
        Assert.True(rig.Client.Active);

        float before = Ammo(rig.Shooter);
        rig.World.Services.Cvars.Set("sv_predict_weapons", "0");
        rig.Run(0.5, InputButtons.Attack);
        Assert.True(Ammo(rig.Shooter) < before, "the server fires as it used to");
        Assert.False(rig.Client.Running);
        Assert.False(rig.Shooter.HasWeaponClock);

        rig.World.Services.Cvars.Set("sv_predict_weapons", "1");
        rig.Run(1.0, InputButtons.Attack);
        rig.Run(0.2); // the client is a shot ahead at times: let the server catch up
        Assert.True(rig.Client.Active);
        Assert.Equal(Ammo(rig.Shooter), Ammo(rig.Client.Player), 3);
    }

    [Fact]
    public void No_Command_Means_No_Shot()
    {
        var rig = new PredictedWeaponsRig();
        rig.Arm("machinegun");
        rig.Run(0.2, InputButtons.Attack);
        rig.Loss = 1.0; // the connection drops while the trigger is down
        rig.Run(0.2, InputButtons.Attack);
        float left = Ammo(rig.Shooter);
        rig.Run(1.0, InputButtons.Attack);
        Assert.Equal(left, Ammo(rig.Shooter));
    }

    /// <summary>
    /// A server that cannot keep up leaves time out, so the client's weapon clock reaches its limit. It must be set
    /// right once and then left alone, not nudged again with every packet.
    /// </summary>
    [Fact]
    public void A_Server_That_Falls_Behind_Corrects_The_Clock_Only_Now_And_Then()
    {
        var rig = new PredictedWeaponsRig { Latency = 0.1, Jitter = 0.01 };
        rig.Arm("machinegun");
        rig.Run(1.0, InputButtons.Attack2);
        int before = rig.Client.Corrections;
        for (int i = 0; i < 20; i++)
        {
            rig.ServerFallsBehind(0.03);
            rig.Run(0.25, InputButtons.Attack2);
        }
        rig.Run(1.0, InputButtons.Attack2);
        _out.WriteLine($"{rig.Client.Corrections - before} corrections for 20 delays");
        Assert.InRange(rig.Client.Corrections - before, 1, 6);
        Assert.Equal(Ammo(rig.Shooter), Ammo(rig.Client.Player), 6f);
    }

    /// <summary>A client that claims more time than passed must not fire faster for it.</summary>
    [Fact]
    public void Counting_Time_Too_Fast_Gains_One_Head_Start_And_No_Fire_Rate()
    {
        float honest = Fire(1f), cheating = Fire(1.5f);
        _out.WriteLine($"honest {honest}, cheating {cheating}");
        Assert.True(cheating <= honest + 4f, $"{cheating} shots against {honest}");

        static float Fire(float speed)
        {
            var rig = new PredictedWeaponsRig { TimeClaimed = speed };
            rig.Arm("machinegun");
            float before = Ammo(rig.Shooter);
            rig.Run(5.0, InputButtons.Attack2);
            return before - Ammo(rig.Shooter);
        }
    }

    /// <summary>
    /// The server takes up to a quarter second of commands per tick. What a weapon does over time must not speed up
    /// with them any more than its fire rate does.
    /// </summary>
    [Fact]
    public void Flooding_The_Server_With_Commands_Does_Not_Stretch_Time()
    {
        var player = new Entity();
        double total = 0;
        for (int tick = 0; tick < 640; tick++)
            for (int i = 0; i < 7; i++)
            {
                WeaponTime.Advance(player, i == 3 ? 0.0005f : 0.05f, 100 + tick / 64.0);
                total += WeaponTime.Frame(player);
            }
        Assert.InRange(total, 9.9, 10 + 2 * WeaponTime.MaxLead);
    }

    [Fact]
    public void An_Honest_Command_Counts_In_Full()
    {
        var player = new Entity();
        double now = 100;
        for (int i = 0; i < 2000; i++)
        {
            float dt = i % 3 == 0 ? 0.004f : 0.0071f;
            WeaponTime.Advance(player, dt, (now += dt) + (i % 50 < 25 ? 0.1 : 0) + (i > 1000 ? 5 : 0));
            Assert.Equal(dt, WeaponTime.Frame(player));
        }
    }

    [Fact]
    public void Counting_Time_Too_Fast_Does_Not_Charge_The_Vortex_Faster()
    {
        float honest = SecondsToCharge(1f), cheating = SecondsToCharge(5f);
        _out.WriteLine($"full after {honest:F2} s, counting too fast {cheating:F2} s");
        Assert.InRange(cheating, honest - WeaponTime.MaxLead - 0.1f, honest);

        static float SecondsToCharge(float speed)
        {
            var rig = new PredictedWeaponsRig { TimeClaimed = speed };
            rig.Arm("vortex");
            rig.Run(2);
            WeaponSlotState slot = rig.Shooter.WeaponState(new WeaponSlot(0));
            slot.VortexCharge = 0f;
            double start = rig.Now;
            while (slot.VortexCharge < 0.9f && rig.Now < start + 10)
                rig.Frame(0);
            return (float)(rig.Now - start);
        }
    }

    /// <summary>The client does this in every rendered frame, so waiting to fire must leave no garbage behind.</summary>
    [Theory]
    [MemberData(nameof(CoreWeapons))]
    public void Holding_A_Weapon_Takes_No_Memory(string weapon) => Assert.Equal(0, BytesTaken(weapon, 0));

    [Theory]
    [InlineData("devastator")]
    [InlineData("blaster")]
    public void Holding_Secondary_Without_A_Target_Takes_No_Memory(string weapon)
        => Assert.Equal(0, BytesTaken(weapon, InputButtons.Attack2));

    /// <summary>Projectiles are new entities and cost memory, bullets are not.</summary>
    [Theory]
    [InlineData("machinegun")]
    [InlineData("shotgun")]
    public void Firing_Bullets_Takes_No_Memory(string weapon) => Assert.Equal(0, BytesTaken(weapon, InputButtons.Attack));

    /// <summary>One bullet in twenty is heard to ricochet, too few for the test above to count on.</summary>
    [Fact]
    public void Picking_A_Ricochet_Takes_No_Memory()
    {
        _ = new PredictedWeaponsRig(); // registers the sounds
        Assert.Equal(0, Least(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
                Assert.NotNull(SoundVariantGroups.Ric());
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }));
    }

    /// <summary>What it takes when nothing is made for the first time, such as the note about a setting nobody declared.</summary>
    private static long Least(Func<long> bytes) => Enumerable.Range(0, 5).Min(_ => bytes());

    private static long BytesTaken(string weapon, InputButtons buttons) => Least(() => BytesTakenOnce(weapon, buttons));

    private static long BytesTakenOnce(string weapon, InputButtons buttons)
    {
        var rig = new PredictedWeaponsRig { Latency = 0.05 };
        rig.Arm(weapon);
        rig.Run(2, buttons);
        float ammo = Ammo(rig.Client.Player);
        long bytes = 0;
        for (double end = rig.Now + 2; rig.Now < end;)
        {
            rig.Frame(buttons);
            bytes += rig.BytesPerCommand + rig.BytesPerAnswer;
        }
        Assert.Equal(buttons == InputButtons.Attack, Ammo(rig.Client.Player) < ammo);
        return bytes;
    }

    [Fact]
    public void Weapon_State_Survives_The_Wire()
    {
        var rig = new PredictedWeaponsRig();
        rig.Arm("hagar", "vortex", "machinegun");
        rig.Run(0.4, InputButtons.Attack2);
        var sent = new OwnerWeaponState { PerCommand = true, Active = true, RateFactor = 1.5f };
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
        Assert.True(got.PerCommand && got.Active && !got.FireForbidden && !got.Locked);
        Assert.Equal(1.5f, got.RateFactor);
        Assert.Equal(1f, got.SpeedFactor);
        _out.WriteLine($"{writer.WrittenSpan.Length - 1} bytes");
    }

    [Fact]
    public void Disabling_And_Reenabling_Prediction_Produces_No_Spurious_Corrections()
    {
        var rig = new PredictedWeaponsRig { Latency = 0.05 };
        rig.Arm("machinegun");
        rig.Run(0.5, InputButtons.Attack);
        int before = rig.Client.Corrections;

        rig.Client.Enabled = false;
        rig.Run(0.6, InputButtons.Attack);
        Assert.True(rig.Client.ServerNamesShots);
        Assert.False(rig.Client.Running);
        Assert.Equal(before, rig.Client.Corrections);

        rig.Client.Enabled = true;
        rig.Run(0.6, InputButtons.Attack);
        Assert.True(rig.Client.Running);
        Assert.Equal(before, rig.Client.Corrections);
    }

    private sealed class CountingEffects : IEffectSink
    {
        public int Count;
        public void Emit(in EffectRequest request) => Count++;
        public void Emit(FireballBlastEffect effect) => Count++;
        public void Emit(AttachedDamageHit hit) => Count++;
    }

    private static float Ammo(Player p)
        => p.GetResource(ResourceType.Shells) + p.GetResource(ResourceType.Bullets) + p.GetResource(ResourceType.Rockets)
            + p.GetResource(ResourceType.Cells);
}

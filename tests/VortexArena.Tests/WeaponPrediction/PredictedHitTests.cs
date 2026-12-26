using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Prediction;
using VortexArena.Net;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.WeaponPrediction;

/// <summary>
/// The client's guess at its own hits and how the server's word settles it (planning/specs/predicted-weapons.md,
/// section 5): every hit is heard once, at the moment of the shot when the client saw it coming.
/// </summary>
[Collection("GlobalState")]
public sealed class PredictedHitTests(ITestOutputHelper output)
{
    /// <summary>The client's ears: the hit sound logic of the game, run on the ledger's numbers.</summary>
    private sealed class Ears(PredictedHitLedger ledger)
    {
        private readonly HitSoundLogic _logic = new();
        public readonly List<(double At, float Pitch)> Hits = new();
        public readonly List<double> Kills = new();
        public int TypeHits;

        public void Listen(double now)
        {
            if (!ledger.Seeded)
                return;
            HitSoundCues cues = _logic.Update((float)now, 1, 0.05f, 1.5f, 0.75f, 25f, false, 0,
                ledger.HitTime, ledger.DamageTotal, ledger.TypeHitTime, ledger.KillTime, prompt: true);
            if (cues.PlayHit)
                Hits.Add((now, cues.HitPitch));
            if (cues.PlayKill)
                Kills.Add(now);
            if (cues.PlayTypeHit)
                TypeHits++;
        }
    }

    private const int Enemy = 7, Vortex = 3;

    private static (PredictedHitLedger Ledger, Ears Ears) Started()
    {
        var ledger = new PredictedHitLedger();
        ledger.OnServer(1, 0.0, 10f, 100f, 0f, 0f);
        var ears = new Ears(ledger);
        ears.Listen(1.0);
        ears.Listen(2.0);
        return (ledger, ears);
    }

    [Fact]
    public void A_Predicted_Hit_Is_Heard_Once_At_The_Shot()
    {
        var (ledger, ears) = Started();
        ledger.Add(10, 1.0, Enemy, Vortex, 80f, 80f, default);
        ears.Listen(3.0);
        Assert.Single(ears.Hits);

        ledger.OnServer(10, 1.0, 12f, 180f, 0f, 0f);
        ears.Listen(3.1);
        Assert.Single(ears.Hits);

        // The next hit is a new one, whether predicted or not.
        ledger.OnServer(20, 2.0, 13f, 230f, 0f, 0f);
        ears.Listen(4.0);
        Assert.Equal(2, ears.Hits.Count);
    }

    [Fact]
    public void A_Wrong_Guess_Makes_No_Second_Sound_And_Does_Not_Swallow_The_Next_Hit()
    {
        var (ledger, ears) = Started();
        ledger.Add(10, 1.0, Enemy, Vortex, 80f, 80f, default);
        ears.Listen(3.0);
        PredictedHitLedger.Number shown = Assert.Single(ledger.Numbers);
        ledger.Numbers.Clear();

        ledger.OnServer(10, 1.0, 10f, 100f, 0f, 0f);
        Assert.Empty(ledger.Numbers); // its number may still be on the way
        ledger.OnServer(40, 1.5, 10f, 100f, 0f, 0f);
        PredictedHitLedger.Number taken = Assert.Single(ledger.Numbers);
        Assert.Equal((PredictedHitLedger.NumberChange.TakeBack, shown.Id), (taken.Change, taken.Id));

        ledger.OnServer(60, 2.0, 14f, 180f, 0f, 0f);
        ears.Listen(4.0);
        Assert.Equal(2, ears.Hits.Count);
        Assert.Empty(ears.Kills);
    }

    [Fact]
    public void Slightly_Different_Damage_Is_Still_The_Same_Hit()
    {
        var (ledger, ears) = Started();
        ledger.Add(10, 1.0, Enemy, Vortex, 79.4f, 79.4f, default);
        ears.Listen(3.0);
        ledger.OnServer(10, 1.0, 12f, 180f, 0f, 0f); // rounded up
        ears.Listen(3.1);
        ledger.Add(20, 2.0, Enemy, Vortex, 20f, 20f, default); // two of the pellets
        ears.Listen(3.2);
        ledger.OnServer(20, 2.0, 13f, 210f, 0f, 0f); // three of them
        ears.Listen(3.3);
        Assert.Equal(2, ears.Hits.Count);

        // Much more than predicted is something else landing in the same moment.
        ledger.Add(30, 3.0, Enemy, Vortex, 10f, 10f, default);
        ears.Listen(3.4);
        ledger.OnServer(30, 3.0, 14f, 310f, 0f, 0f);
        ears.Listen(3.5);
        Assert.Equal(4, ears.Hits.Count);
    }

    [Fact]
    public void The_Kill_Is_The_Servers_To_Announce()
    {
        var (ledger, ears) = Started();
        ledger.Add(10, 1.0, Enemy, Vortex, 80f, 80f, default);
        ears.Listen(3.0);
        Assert.Single(ears.Hits);
        Assert.Empty(ears.Kills);
        // For the killing blow the server reports a kill and no hit.
        ledger.OnServer(10, 1.0, 10f, 100f, 0f, 50f);
        ears.Listen(3.1);
        Assert.Single(ears.Hits);
        Assert.Single(ears.Kills);

        // The unanswered part of that hit is not held against a later one.
        ledger.OnServer(12, 1.05, 12f, 150f, 0f, 50f);
        ears.Listen(3.2);
        Assert.Equal(2, ears.Hits.Count);
    }

    [Fact]
    public void A_Predicted_Kill_Is_Heard_Once_Instead_Of_The_Hit()
    {
        var (ledger, ears) = Started();
        ledger.Add(10, 1.0, Enemy, Vortex, 80f, 80f, default);
        ledger.AddKill(10, 1.0, Enemy);
        Assert.True(ledger.IsKilled(Enemy));
        ears.Listen(3.0);
        Assert.Empty(ears.Hits);
        Assert.Single(ears.Kills);

        ledger.OnServer(10, 1.0, 10f, 100f, 0f, 50f);
        ears.Listen(3.1);
        Assert.Empty(ears.Hits);
        Assert.Single(ears.Kills);
        Assert.False(ledger.IsKilled(Enemy));

        ledger.OnServer(20, 1.6, 10f, 100f, 0f, 51f); // someone else, by a trap
        ears.Listen(4.0);
        Assert.Equal(2, ears.Kills.Count);
    }

    /// <summary>The spikes of one Crylink shot arrive one after the other.</summary>
    [Fact]
    public void A_Kill_Leaves_What_The_Same_Shot_Hit_Before_Alone()
    {
        var (ledger, ears) = Started();
        ledger.Add(10, 1.0, Enemy, Vortex, 20f, 20f, default);
        ears.Listen(3.0);
        ledger.Add(10, 1.1, Enemy, Vortex, 20f, 20f, default);
        ledger.AddKill(10, 1.1, Enemy);
        ears.Listen(3.1);
        Assert.Single(ears.Hits);
        Assert.Single(ears.Kills);

        ledger.OnServer(12, 1.05, 11f, 120f, 0f, 0f);
        ears.Listen(3.2);
        ledger.OnServer(14, 1.15, 11f, 120f, 0f, 50f);
        ears.Listen(3.3);
        Assert.Single(ears.Hits);
        Assert.Single(ears.Kills);
    }

    [Fact]
    public void A_Kill_That_Did_Not_Happen_Is_Forgotten()
    {
        var (ledger, ears) = Started();
        ledger.AddKill(10, 1.0, Enemy);
        ears.Listen(3.0);
        ledger.OnServer(30, 1.4, 10f, 100f, 0f, 0f);
        Assert.False(ledger.IsKilled(Enemy));
        ears.Listen(3.5);
        ledger.OnServer(40, 2.0, 10f, 100f, 0f, 60f);
        ears.Listen(4.0);
        Assert.Equal(2, ears.Kills.Count);
    }

    [Fact]
    public void The_Servers_Number_Finds_The_Predicted_One()
    {
        var (ledger, _) = Started();
        ledger.Add(10, 1.0, Enemy, Vortex, 80f, 80f, default);
        ledger.Add(11, 1.01, Enemy + 1, Vortex, 80f, 80f, default);
        int[] ids = ledger.Numbers.Select(n => n.Id).ToArray();

        Assert.Equal(0, ledger.Confirm(0, null, Enemy, Vortex));               // not a shot of ours
        Assert.Equal(0, ledger.Confirm(10, 1.0, Enemy, Vortex + 1));           // another weapon
        Assert.Equal(ids[1], ledger.Confirm(14, 1.05, Enemy + 1, Vortex));     // a command or two later on the server
        Assert.Equal(ids[0], ledger.Confirm(10, 1.0, Enemy, Vortex));
        Assert.Equal(0, ledger.Confirm(10, 1.0, Enemy, Vortex));               // only once
        ledger.Numbers.Clear();
        ledger.OnServer(90, 3.0, 12f, 260f, 0f, 0f);
        Assert.Empty(ledger.Numbers);
    }

    [Fact]
    public void Numbers_That_Start_Over_Are_Adopted_Silently()
    {
        var (ledger, ears) = Started();
        ledger.Add(10, 1.0, Enemy, Vortex, 80f, 80f, default);
        ears.Listen(3.0);
        ledger.OnServer(1, null, 0f, 0f, 0f, 0f);
        ears.Listen(4.0);
        Assert.Single(ears.Hits);
        Assert.Equal((0f, 0f), (ledger.DamageTotal, ledger.HitTime));
    }

    public static IEnumerable<object[]> HitscanWeapons()
        => from weapon in new[] { "vortex", "machinegun", "shotgun", "vaporizer" }
           from latency in new[] { 0.0, 0.05, 0.1 }
           select new object[] { weapon, latency };

    [Theory]
    [MemberData(nameof(HitscanWeapons))]
    public void The_Client_Knows_What_Its_Shots_Do(string weapon, double latency)
    {
        var rig = new PredictedWeaponsRig { Latency = latency, Jitter = latency > 0 ? 0.004 : 0 };
        rig.World.Services.Cvars.Set("g_balance_armor_blockpercent", "0.7");
        // The timing assertion needs the first shot to hit. A random shotgun fan can miss entirely.
        // Keep real spread and replicate a repeatable key to the client during setup.
        rig.Shooter.WeaponSpreadKey = 12345;
        rig.Arm(weapon);
        Player other = rig.AddOther("other", new Vector3(400f, 6f, 25f));
        rig.ServerTicked = () => Steady(rig, other);
        rig.ShowToClient(other);
        rig.Run(0.3);
        rig.Hits.Enabled = true;
        rig.Confirmed.Clear();
        var ears = new Ears(rig.Client.Hits);
        var numbers = new List<PredictedHitLedger.Number>();
        rig.ClientDrew = () =>
        {
            ears.Listen(rig.Now);
            numbers.AddRange(rig.Client.Hits.Numbers);
            rig.Client.Hits.Numbers.Clear();
        };

        rig.Run(0.5);
        double shot = rig.Now;
        rig.Run(2.0, InputButtons.Attack);
        rig.Run(1.0);

        PredictedHitLedger hits = rig.Client.Hits;
        output.WriteLine($"{weapon} at {latency * 2000:0} ms: {hits.PredictedCount} predicted, {hits.ConfirmedCount} confirmed, "
            + $"{hits.TakenBackCount} taken back, {ears.Hits.Count} sounds, total {hits.DamageTotal} against {rig.Shooter.HitsoundDamageDealtTotal}");
        Assert.True(hits.PredictedCount > 1);
        Assert.Equal(0, hits.TakenBackCount);
        Assert.Equal(hits.PredictedCount, hits.ConfirmedCount);
        Assert.InRange(ears.Hits[0].At - shot, 0.0, 0.03);
        Assert.Empty(ears.Kills);

        // Every number the server sent has a predicted one with the same amount.
        foreach (var hit in rig.Confirmed.GroupBy(c => c.Predicted))
        {
            Assert.NotEqual(0, hit.Key);
            float predicted = numbers.Where(n => n.Id == hit.Key).Sum(n => n.Amount);
            Assert.Equal(hit.Sum(c => c.Damage.Health + c.Damage.Armor), predicted, 0.01f);
        }
    }

    [Fact]
    public void The_Same_Sounds_As_Without_Prediction_Only_Sooner()
    {
        List<(double At, float Pitch)> Listen(bool predict)
        {
            var rig = new PredictedWeaponsRig { Latency = 0.08 };
            rig.Arm("vortex");
            Player other = rig.AddOther("other", new Vector3(400f, 6f, 25f));
            rig.ServerTicked = () => Steady(rig, other);
            rig.ShowToClient(other);
            rig.Run(0.3);
            rig.Hits.Enabled = predict;
            var ears = new Ears(rig.Client.Hits);
            rig.ClientDrew = () => ears.Listen(rig.Now);
            rig.Run(0.5);
            rig.Run(4.0, InputButtons.Attack);
            rig.Run(1.0);
            return ears.Hits;
        }

        List<(double At, float Pitch)> plain = Listen(false), predicted = Listen(true);
        Assert.True(plain.Count > 2);
        Assert.Equal(plain.Count, predicted.Count);
        foreach (var (late, early) in plain.Zip(predicted))
        {
            Assert.InRange(late.At - early.At, 0.15, 0.2);
            Assert.Equal(late.Pitch, early.Pitch, 0.01f);
        }
    }

    [Fact]
    public void Strength_And_Shields_Count()
    {
        var rig = new PredictedWeaponsRig { Latency = 0.05 };
        rig.Arm("vortex");
        Player other = rig.AddOther("other", new Vector3(400f, 6f, 25f));
        rig.ServerTicked = () => Steady(rig, other);
        StatusEffectsCatalog.Apply(rig.Shooter, StatusEffectsCatalog.ByName("strength")!, 60f);
        rig.ShowToClient(other);
        rig.Run(0.5);
        rig.Hits.Enabled = true;
        rig.Run(0.5, InputButtons.Attack);
        rig.Run(0.5);

        var (damage, predicted) = Assert.Single(rig.Confirmed);
        Assert.NotEqual(0, predicted);
        float amount = Assert.Single(rig.Client.Hits.Numbers).Amount;
        Assert.Equal(damage.Health + damage.Armor, amount, 0.01f);
        Assert.True(amount > 100f, $"{amount} is not a strengthened shot");
    }

    [Fact]
    public void A_Kill_Is_Predicted_Only_When_Asked_For()
    {
        foreach (bool kills in new[] { false, true })
        {
            var rig = new PredictedWeaponsRig { Latency = 0.05 };
            rig.Arm("vortex");
            Player other = rig.AddOther("other", new Vector3(400f, 6f, 25f));
            other.SetResourceExplicit(ResourceType.Health, 60f);
            other.SetResourceExplicit(ResourceType.Armor, 0f);
            rig.ShowToClient(other);
            rig.Run(0.4);
            (rig.Hits.Enabled, rig.Hits.Kills) = (true, kills);
            var victims = new List<int>();
            rig.Hits.Killed = (id, _) => victims.Add(id);
            var ears = new Ears(rig.Client.Hits);
            rig.ClientDrew = () => ears.Listen(rig.Now);
            rig.Run(0.3);
            double shot = rig.Now;
            rig.Run(0.3, InputButtons.Attack);
            rig.Run(0.5);

            Assert.True(other.IsDead);
            Assert.Equal(kills ? [2] : [], victims);
            double heard = Assert.Single(ears.Kills);
            Assert.InRange(heard - shot, kills ? 0.0 : 0.09, kills ? 0.03 : 0.2);
            Assert.Equal(kills ? 0 : 1, ears.Hits.Count);
        }
    }

    [Fact]
    public void Shots_With_Secret_Spread_Leave_The_Hit_To_The_Server()
    {
        foreach ((string weapon, bool predicted) in new[] { ("machinegun", false), ("shotgun", false), ("vortex", true) })
        {
            var rig = new PredictedWeaponsRig(cvars => cvars.Set("sv_predict_spread", "0")) { Latency = 0.05 };
            rig.Arm(weapon);
            Player other = rig.AddOther("other", new Vector3(200f, 6f, 25f));
            rig.ServerTicked = () => Steady(rig, other);
            rig.ShowToClient(other);
            rig.Run(0.3);
            rig.Hits.Enabled = true;
            rig.Run(1.0, InputButtons.Attack);
            rig.Run(0.5);
            Assert.NotEmpty(rig.Confirmed);
            Assert.Equal(predicted, rig.Client.Hits.PredictedCount > 0);
        }
    }

    /// <summary>Nobody dies or is pushed away: the client's picture of them stands still.</summary>
    private static void Steady(PredictedWeaponsRig rig, Player other)
    {
        other.SetResourceExplicit(ResourceType.Health, 200f);
        other.SetResourceExplicit(ResourceType.Armor, 100f);
        other.Velocity = Vector3.Zero;
        rig.World.Services.Entities.SetOrigin(other, new Vector3(other.Origin.X > 300f ? 400f : 200f, 6f, 25f));
    }

    [Fact]
    public void A_Damage_Number_Survives_The_Wire()
    {
        foreach (DamageNumberWire sent in new[]
                 {
                     new DamageNumberWire(5, 3, 0, 24.5f, 55.5f, 80f, new Vector3(1.5f, -2f, 3f), 0),
                     new DamageNumberWire(5, 3, 0, 24.5f, 55.5f, 80f, Vector3.One, ShotTag.For(70000, 12)),
                     new DamageNumberWire(300, -1, DamageTextWire.FlagNoArmor | DamageTextWire.FlagSameTeam, 10f, 0f, 12f, Vector3.Zero, ShotTag.For(77)),
                     new DamageNumberWire(5, 0, DamageTextWire.FlagNoArmor | DamageTextWire.FlagNoPotential, 10f, 0f, 10f, Vector3.One, ShotTag.For(70000)),
                 })
        {
            var writer = new BitWriter();
            sent.Write(writer);
            Assert.InRange(writer.WrittenSpan.Length, 1, DamageNumberWire.MaxLength);
            var reader = new BitReader(writer.WrittenSpan);
            Assert.Equal(sent, DamageNumberWire.Read(ref reader));
            var cut = new BitReader(writer.WrittenSpan[..^1]);
            Assert.Null(DamageNumberWire.Read(ref cut));
        }
    }

    [Theory]
    [InlineData(0f, true, false)]
    [InlineData(1f, true, true)]
    [InlineData(1f, false, false)]
    [InlineData(2f, false, true)]
    public void The_Server_Decides_Or_Leaves_It_To_The_Player(float server, bool player, bool expected)
        => Assert.Equal(expected, PredictedWeaponSettings.Allows(server, player));

    [Theory]
    [InlineData(1, 1, 0, 1, 1, 1, 0)]
    [InlineData(1, 1, 1, 1, 1, 1, 1)]
    [InlineData(1, 0, 2, 1, 1, 0, 0)]
    [InlineData(0, 2, 2, 0, 0, 0, 0)]
    [InlineData(2, 2, 2, 2, 1, 2, 2)]
    public void The_Menu_Shows_What_The_Server_Decided(int weapons, int hits, int kills,
        int fire, int projectiles, int hit, int kill)
    {
        float Server(string name) => name switch
        {
            "sv_predict_weapons" => weapons, "sv_predict_hits" => hits, "sv_predict_kills" => kills, _ => 0f,
        };
        Assert.Equal(fire, PredictedWeaponSettings.RuleFor("cl_predict_weapons", Server));
        Assert.Equal(projectiles, PredictedWeaponSettings.RuleFor("cl_predict_projectiles", Server));
        Assert.Equal(projectiles, PredictedWeaponSettings.RuleFor("cl_predict_push", Server));
        Assert.Equal(hit, PredictedWeaponSettings.RuleFor("cl_predict_hits", Server));
        Assert.Equal(hit, PredictedWeaponSettings.RuleFor("cl_predict_projectile_hits", Server));
        Assert.Equal(kill, PredictedWeaponSettings.RuleFor("cl_predict_kills", Server));
        Assert.Equal(1, PredictedWeaponSettings.RuleFor("cl_hitsound", Server));
    }

    [Fact]
    public void Enemy_Health_Is_Sent_Only_When_Kills_May_Be_Predicted()
    {
        var hidden = new NetEntityState { Kind = NetEntityKind.Player, Health = 80, Armor = 40 };
        NetEntityState known = hidden;
        Assert.True(hidden.ApplyPlayerVisibility(modelVisible: true, privateData: false));
        Assert.True(known.ApplyPlayerVisibility(modelVisible: true, privateData: false, health: true));
        Assert.Equal((0, 0), (hidden.Health, hidden.Armor));
        Assert.Equal((80, 40), (known.Health, known.Armor));
        Assert.False(known.ApplyPlayerVisibility(modelVisible: false, privateData: false, health: true));
    }

    [Fact]
    public void Stale_Move_Negation_Scales_Predicted_Damage_To_Match_Server()
    {
        var rig = new PredictedWeaponsRig(cvars => cvars.Set("g_smneg", "1")) { Latency = 0.05 };
        rig.Arm("vortex", "vaporizer");
        Player other = rig.AddOther("other", new Vector3(400f, 6f, 25f));
        rig.ServerTicked = () => Steady(rig, other);
        rig.ShowToClient(other);
        rig.Run(0.4);
        rig.Hits.Enabled = true;

        var numbers = new List<PredictedHitLedger.Number>();
        rig.ClientDrew = () =>
        {
            numbers.AddRange(rig.Client.Hits.Numbers);
            rig.Client.Hits.Numbers.Clear();
        };

        // Fire three spaced Vortex shots so each snapshot delivers the updated stale-move multiplier before the next shot.
        var vortexAmounts = new List<(float Predicted, float Server)>();
        for (int i = 0; i < 3; i++)
        {
            rig.Confirmed.Clear();
            numbers.Clear();
            rig.Run(0.05, InputButtons.Attack);
            rig.Run(1.8); // wait past refire + RTT so snapshot carries updated DamageFactor
            var (damage, predicted) = Assert.Single(rig.Confirmed);
            Assert.NotEqual(0, predicted);
            float predAmount = numbers.Where(n => n.Id == predicted).Sum(n => n.Amount);
            float srvAmount = damage.Health + damage.Armor;
            vortexAmounts.Add((predAmount, srvAmount));
        }

        // Each repeated Vortex hit should drop in damage, and predicted damage must match server damage.
        output.WriteLine("smneg vortex: " + string.Join(", ", vortexAmounts.Select(a => $"pred={a.Predicted:F2}/srv={a.Server:F2}")));
        Assert.Equal(vortexAmounts[0].Server, vortexAmounts[0].Predicted, 0.05f);
        Assert.Equal(vortexAmounts[1].Server, vortexAmounts[1].Predicted, 0.05f);
        Assert.Equal(vortexAmounts[2].Server, vortexAmounts[2].Predicted, 0.05f);
        Assert.True(vortexAmounts[1].Predicted < vortexAmounts[0].Predicted - 5f, "second Vortex shot should be weakened by g_smneg");
        Assert.True(vortexAmounts[2].Predicted < vortexAmounts[1].Predicted - 5f, "third Vortex shot should be weakened further");

        // Switch to Vaporizer: its weight decayed below 0 while Vortex fired, so with g_smneg_bonus=1 it gets a damage bonus (> 100).
        Inventory.SwitchWeapon(rig.Shooter, Weapons.ByName("vaporizer")!);
        rig.Run(1.0);
        rig.Confirmed.Clear();
        numbers.Clear();
        rig.Run(0.05, InputButtons.Attack);
        rig.Run(1.2);
        var (vapDmg, vapPred) = Assert.Single(rig.Confirmed);
        Assert.NotEqual(0, vapPred);
        float vapPredicted = numbers.Where(n => n.Id == vapPred).Sum(n => n.Amount);
        float vapServer = vapDmg.Health + vapDmg.Armor;
        output.WriteLine($"smneg vaporizer: pred={vapPredicted:F2}/srv={vapServer:F2}");
        Assert.Equal(vapServer, vapPredicted, 0.05f);
        Assert.True(vapPredicted > 105f, $"expected fresh Vaporizer bonus > 105, got {vapPredicted:F2}");
    }
}

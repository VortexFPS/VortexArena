using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Net;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.WeaponPrediction;

/// <summary>
/// The player's own projectiles between the click and their end (planning/specs/predicted-weapons.md, section 6):
/// each shot is one projectile on the screen, it moves without a jump, and what becomes of it is the server's word.
/// </summary>
[Collection("GlobalState")]
public sealed class PredictedProjectileTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly IEffectSink _savedSink = EffectEmitter.Sink;

    public PredictedProjectileTests(ITestOutputHelper output) => _out = output;

    public void Dispose() => EffectEmitter.Sink = _savedSink;

    /// <summary>What a player would see of their projectiles, frame by frame.</summary>
    private sealed class Screen
    {
        private readonly PredictedWeaponsRig _rig;
        private readonly Dictionary<int, (Vector3 At, float Speed, double Time)> _last = new();
        /// <summary>The most projectiles seen at once, and how much further than its speed allows one moved in a frame.</summary>
        public int Most;
        public float WorstJump;
        public double WorstLead, LastLead;
        public int DoubledFrames;

        public Screen(PredictedWeaponsRig rig)
        {
            _rig = rig;
            rig.ClientDrew += Look;
        }

        private void Look()
        {
            int seen = 0;
            foreach (PredictedProjectiles.Flight flight in _rig.Flights.Flights)
            {
                if (flight.IsGone)
                    continue;
                seen++;
                if (_last.TryGetValue(flight.Id, out var last))
                {
                    float speed = MathF.Max(last.Speed, flight.Velocity.Length());
                    float moved = Vector3.Distance(last.At, flight.Origin);
                    WorstJump = MathF.Max(WorstJump, moved - speed * 1.3f * (float)(_rig.Now - last.Time));
                }
                _last[flight.Id] = (flight.Origin, flight.Velocity.Length(), _rig.Now);
                if (flight.ServerId != 0)
                {
                    WorstLead = Math.Max(WorstLead, flight.Lead);
                    LastLead = flight.Lead;
                }
            }
            int copies = _rig.ServerFlights.Keys.Count(id => !_rig.Flights.Hides(id));
            if (seen > 0 && copies > 0)
                DoubledFrames++;
            Most = Math.Max(Most, seen + copies);
        }
    }

    private static PredictedWeaponsRig Rig(string weapon, double latency, double jitter = 0.004, float headStart = 0f)
    {
        var rig = new PredictedWeaponsRig(s => s.Set("sv_projectile_forward_max", headStart.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            { Latency = latency, Jitter = jitter };
        rig.Shooter.TakeDamage = rig.Client.Player.TakeDamage = DamageMode.No;
        rig.World.Services.Entities.SetOrigin(rig.Shooter, new Vector3(-2000f, 0f, 25f));
        rig.Arm(weapon);
        return rig;
    }

    public static IEnumerable<object[]> Flights()
        => from weapon in new[] { "blaster", "mortar", "electro", "crylink", "hagar", "devastator" }
           from latency in new[] { 0.0, 0.025, 0.05, 0.1 }
           select new object[] { weapon, latency };

    [Theory]
    [MemberData(nameof(Flights))]
    public void One_Shot_Is_One_Projectile_That_Never_Jumps(string weapon, double latency)
    {
        foreach (InputButtons fire in new[] { InputButtons.Attack, InputButtons.Attack2 })
        {
            if (fire == InputButtons.Attack2 && weapon is "blaster" or "devastator")
                continue;
            PredictedWeaponsRig rig = Rig(weapon, latency);
            var screen = new Screen(rig);
            rig.Pitch = -3f;
            rig.Run(weapon == "hagar" ? 0.35 : 0.1, fire);
            rig.Run(0.02);
            int fired = rig.Flights.FiredCount;
            rig.Run(0.6);

            _out.WriteLine($"{weapon} {fire}: fired {fired}, at most {screen.Most} seen, jump {screen.WorstJump:F2}, "
                + $"lead {screen.WorstLead * 1000:F0} -> {screen.LastLead * 1000:F0} ms, corrected {rig.Flights.CorrectedCount}, "
                + $"refused {rig.Flights.RefusedCount}, wrong ends {rig.Flights.WrongEndCount}");
            Assert.True(fired > 0);
            Assert.Equal(fired, screen.Most);
            Assert.Equal(0, screen.DoubledFrames);
            Assert.Equal(0, rig.Flights.RefusedCount);
            Assert.Equal(0, rig.Flights.WrongEndCount);
            Assert.True(screen.WorstJump < 3f, $"moved {screen.WorstJump} units further than its speed allows");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.05)]
    [InlineData(0.1)]
    public void Turning_After_Firing_Does_Not_Steer_The_Electro_Bolt(double latency)
    {
        PredictedWeaponsRig rig = Rig("electro", latency);
        rig.Frame(InputButtons.Attack);
        var bolt = Assert.Single(rig.Flights.Flights);
        Vector3 start = bolt.Origin, direction = Vector3.Normalize(bolt.Velocity);
        bool sawServer = false;
        for (double end = rig.Now + 0.4; rig.Now < end;)
        {
            rig.Yaw += 3f;
            rig.Frame();
            Assert.False(bolt.IsGone);
            Assert.InRange(Vector3.Cross(bolt.Origin - start, direction).Length(), 0f, 0.1f);
            if (rig.ServerFlights.TryGetValue(bolt.ServerId, out var server))
            {
                sawServer = true;
                Assert.InRange(Vector3.Distance(bolt.Velocity, server.Velocity), 0f, 0.1f);
            }
        }
        Assert.True(sawServer);
    }

    [Theory]
    [InlineData(0, 18)]
    [InlineData(100, 18)]
    [InlineData(200, 18)]
    [InlineData(100, 300)] // a discontinuity must snap even with blending enabled
    public void Electro_Corrections_Blend_Only_The_Drawn_Path(float ms, float shift)
    {
        var rig = Rig("electro", 0.05, 0);
        rig.Flights.BlendMs = ms;
        rig.Flights.Mode = 2; // same speed on both clocks
        rig.Frame(InputButtons.Attack);
        var bolt = Assert.Single(rig.Flights.Flights);
        Vector3 start = bolt.Origin, original = bolt.Velocity;
        Vector3 delta = new(0, 60, 0);
        bool changed = false;
        rig.ServerTicked = () =>
        {
            if (changed) return;
            foreach (Entity e in rig.World.Services.EntityTable.All)
            {
                if (e.IsFreed || e.ClassName != "electro_bolt") continue;
                rig.World.Services.Entities.SetOrigin(e, e.Origin + Vector3.UnitY * shift);
                e.Velocity += delta;
                changed = true;
                break;
            }
        };

        for (int i = 0; i < 40 && rig.Flights.CorrectedCount == 0; i++) rig.Frame();
        Assert.True(changed);
        Assert.Equal(1, rig.Flights.CorrectedCount);
        Assert.InRange(Vector3.Distance(original + delta, bolt.Entity.Velocity), 0f, 0.1f);
        float lateral = Vector3.Cross(bolt.Origin - start, Vector3.Normalize(original)).Length();
        if (ms > 0 && shift < 160)
        {
            Assert.InRange(lateral, 0f, 1f);
            Assert.True(Vector3.Distance(bolt.Velocity, bolt.Entity.Velocity) > 1f);
            rig.Run(ms * 0.00045);
            lateral = Vector3.Cross(bolt.Origin - start, Vector3.Normalize(original)).Length();
            Assert.InRange(lateral, 3f, shift);
            rig.Run(ms * 0.0006);
        }

        Assert.Equal(bolt.Entity.Velocity, bolt.Velocity);
        Assert.InRange(Vector3.Cross(bolt.Origin - bolt.Entity.Origin, Vector3.Normalize(bolt.Velocity)).Length(), 0f, 0.1f);
        Assert.Equal(1, rig.Flights.CorrectedCount);
    }

    [Theory]
    [InlineData(1, "blaster", true)]
    [InlineData(2, "blaster", false)]
    [InlineData(1, "devastator", false)] // it is still guided while the button is held
    public void A_Projectile_Returns_To_The_Servers_Time_Unless_It_Is_Controlled(int mode, string weapon, bool returns)
    {
        PredictedWeaponsRig rig = Rig(weapon, 0.075, 0);
        rig.World.Services.Cvars.Set("g_balance_blaster_primary_speed", "1500");
        rig.Flights.Mode = mode;
        var screen = new Screen(rig);
        rig.Pitch = -3f;
        rig.Run(0.6, weapon == "devastator" ? InputButtons.Attack : 0);
        if (weapon != "devastator")
        {
            rig.Run(0.02, InputButtons.Attack);
            rig.Run(0.5);
        }

        _out.WriteLine($"lead {screen.WorstLead * 1000:F0} -> {screen.LastLead * 1000:F0} ms");
        Assert.InRange(screen.WorstLead, 0.12, 0.2);
        if (returns)
            Assert.InRange(screen.LastLead, 0, 0.03);
        else
            Assert.InRange(screen.LastLead, 0.12, 0.2);
    }

    [Theory]
    [InlineData("mortar", 0.1f, 0.1)]
    [InlineData("electro", 0.1f, 0.1)]
    [InlineData("crylink", 0.1f, 0.1)]
    [InlineData("hagar", 0.1f, 0.1)]
    [InlineData("devastator", 0.1f, 0.1)]
    [InlineData("devastator", 0.05f, 0.05)] // no more than the server allows
    [InlineData("devastator", 1f, 0.1)] // no more than half the round trip
    [InlineData("devastator", 0f, 0)]
    public void The_Servers_Head_Start_Shrinks_The_Lead(string weapon, float allowed, double given)
    {
        PredictedWeaponsRig rig = Rig(weapon, 0.1, 0, allowed);
        rig.Flights.Mode = 2; // stay ahead, so that the lead stays what it is at first
        var screen = new Screen(rig);
        rig.Pitch = -3f;
        rig.Run(0.02, InputButtons.Attack);
        rig.Run(0.6);

        _out.WriteLine($"{weapon}: fired {rig.Flights.FiredCount}, lead {screen.WorstLead * 1000:F0} -> {screen.LastLead * 1000:F0} ms, "
            + $"corrected {rig.Flights.CorrectedCount}, jump {screen.WorstJump:F1}, wrong ends {rig.Flights.WrongEndCount}");
        double tick = rig.World.Simulation.TickSeconds;
        Assert.InRange(screen.LastLead, 0.2 - given - tick, 0.2 - given + 2 * tick);
        Assert.Equal(0, rig.Flights.WrongEndCount);
        Assert.Equal(0, rig.Flights.RefusedCount);
        Assert.Equal(0, screen.DoubledFrames);
        if (weapon != "crylink") // its spikes are steered by the button's release, which nothing brings forward
            Assert.Equal(0, rig.Flights.CorrectedCount);
    }

    [Theory]
    [InlineData("mortar", InputButtons.Attack2)] // with a fuse
    [InlineData("electro", InputButtons.Attack2)]
    [InlineData("devastator", InputButtons.Attack)]
    [InlineData("crylink", InputButtons.Attack)]
    public void A_Head_Start_Uses_Up_The_Projectiles_Life(string weapon, InputButtons fire)
    {
        double Life(float allowed)
        {
            PredictedWeaponsRig rig = Rig(weapon, 0.1, 0, allowed);
            foreach (string name in new[] { "g_balance_devastator_lifetime", "g_balance_electro_secondary_lifetime",
                         "g_balance_mortar_secondary_lifetime", "g_balance_crylink_primary_middle_lifetime",
                         "g_balance_crylink_primary_middle_fadetime", "g_balance_crylink_primary_other_lifetime",
                         "g_balance_crylink_primary_other_fadetime" })
                rig.World.Services.Cvars.Set(name, "0.5");
            foreach (string name in new[] { "g_balance_devastator_speed", "g_balance_devastator_speedstart" })
                rig.World.Services.Cvars.Set(name, "200");
            Weapons.ConfigureAll();
            rig.Pitch = -60f;
            double born = 0, gone = 0;
            rig.ServerTicked = () =>
            {
                bool any = rig.World.Services.EntityTable.All.Any(e => !e.IsFreed && e.ShotIndex != 0);
                if (any && born == 0)
                    born = rig.World.Time;
                if (!any && born != 0 && gone == 0)
                    gone = rig.World.Time;
            };
            rig.Run(0.02, fire);
            rig.Run(5.0);
            Assert.True(gone > born && born > 0);
            return gone - born;
        }

        double without = Life(0f), with = Life(0.1f);
        _out.WriteLine($"{weapon}: {without:F3} s, with a head start {with:F3} s");
        Assert.InRange(without - with, 0.07, 0.115);
    }

    [Fact]
    public void A_Head_Start_Does_Not_Go_Through_Walls()
    {
        PredictedWeaponsRig rig = Rig("devastator", 0.1, 0, 0.1f);
        rig.World.Services.Entities.SetOrigin(rig.Shooter, new Vector3(1900f, 0f, 25f));
        rig.Run(0.5);
        int seen = 0;
        rig.ServerTicked = () => seen += rig.World.Services.EntityTable.All.Count(e => !e.IsFreed && e.ShotIndex != 0);
        float ammo = rig.Shooter.GetResource(ResourceType.Rockets);
        rig.Run(0.02, InputButtons.Attack);
        rig.Run(0.6);

        Assert.True(rig.Shooter.GetResource(ResourceType.Rockets) < ammo);
        Assert.Equal(0, seen); // it hit the wall in the very tick it was fired
        Assert.Equal(1, rig.Flights.FiredCount);
        Assert.Equal(0, rig.Flights.WrongEndCount);
    }

    [Theory]
    [InlineData(0.2)]
    [InlineData(0.4)]
    [InlineData(1.0)]
    public void After_A_Stall_The_Copy_Catches_Up_With_The_Server(double stall)
    {
        PredictedWeaponsRig rig = Rig("electro", 0.05);
        rig.Pitch = -20f;
        rig.Run(0.02, InputButtons.Attack2); // an orb, which stays for seconds
        rig.Run(0.2);
        rig.Stall(stall);
        rig.Run(0.1); // time to catch up in, at a quarter faster than usual
        int behind = rig.Flights.BehindCount;
        double least = 1, most = -1;
        rig.ClientDrew = () =>
        {
            foreach (PredictedProjectiles.Flight flight in rig.Flights.Flights)
                if (!flight.IsGone)
                {
                    // Against the newest tick the client has heard of.
                    double lead = flight.Time - flight.Entity.ShotBorn - (rig.HeardServerTime - rig.ServerFlights[flight.ServerId].Shot.Born);
                    least = Math.Min(least, lead);
                    most = Math.Max(most, lead);
                }
        };
        rig.Run(0.5);

        _out.WriteLine($"behind {behind} -> {rig.Flights.BehindCount} times, lead {least * 1000:F0} to {most * 1000:F0} ms, "
            + $"corrected {rig.Flights.CorrectedCount}, wrong ends {rig.Flights.WrongEndCount}");
        Assert.Contains(rig.Flights.Flights, f => !f.IsGone);
        Assert.Equal(behind, rig.Flights.BehindCount);
        Assert.InRange(least, 0, 0.05);
        Assert.InRange(most, 0, 0.05);
        Assert.Equal(0, rig.Flights.WrongEndCount);
    }

    [Fact]
    public void A_Projectile_The_Server_Refuses_Fades_Without_Exploding()
    {
        PredictedWeaponsRig rig = Rig("devastator", 0.05);
        var output = new PredictedShotOutput(rig.Client.Shots, rig.Client.Player, rig.Flights.Events);
        rig.Client.Context.Effects = output;
        rig.Shooter.SetResourceExplicit(ResourceType.Rockets, 0f); // the client hears of it too late

        rig.Run(0.03, InputButtons.Attack);
        Assert.Single(rig.Flights.Flights);
        PredictedProjectiles.Flight flight = rig.Flights.Flights[0];
        rig.Run(0.12);
        Assert.Equal(PredictedProjectiles.FlightState.Refused, flight.State);
        Assert.InRange(flight.Alpha, 0f, 0.99f);
        rig.Run(0.2);

        Assert.True(flight.IsGone);
        Assert.Equal(1, rig.Flights.RefusedCount);
        Assert.DoesNotContain(output.Effects, e => e.EffectName.Contains("explode"));
    }

    [Fact]
    public void A_Refused_Projectile_Does_Not_Wait_In_Front_Of_Anybody()
    {
        PredictedWeaponsRig rig = Rig("devastator", 0.05);
        Player other = rig.AddOther("other", rig.Shooter.Origin + new Vector3(230f, 0f, 0f));
        rig.Run(0.3);
        rig.ShowToClient(other);
        rig.Shooter.SetResourceExplicit(ResourceType.Rockets, 0f);

        rig.Run(0.03, InputButtons.Attack);
        PredictedProjectiles.Flight flight = Assert.Single(rig.Flights.Flights);
        for (int i = 0; i < 60; i++)
        {
            rig.Frame();
            Assert.NotEqual(PredictedProjectiles.FlightState.Waiting, flight.State);
        }

        Assert.True(flight.IsGone);
        Assert.InRange(flight.Origin.X, rig.Shooter.Origin.X + 150f, other.Origin.X); // it came close enough to be stopped
        Assert.Equal(1, rig.Flights.RefusedCount);
    }

    [Theory]
    [InlineData("devastator", 0.05)]
    [InlineData("blaster", 0.05)]
    [InlineData("electro", 0.1)]
    public void Far_Away_The_Server_Decides_Who_Is_Hit(string weapon, double latency)
    {
        PredictedWeaponsRig rig = Rig(weapon, latency);
        rig.Hits.Enabled = true;
        Player other = rig.AddOther("other", new Vector3(-400f, 0f, 25f));
        rig.Run(0.3);
        rig.ShowToClient(other);
        var output = new PredictedShotOutput(rig.Client.Shots, rig.Client.Player, rig.Flights.Events) { Others = rig.Others };
        rig.Client.Context.Effects = output;
        rig.Client.Services.SoundOutput = output;
        float health = other.Health;
        float closest = 1e9f;
        bool waited = false;
        rig.ClientDrew = () =>
        {
            foreach (PredictedProjectiles.Flight flight in rig.Flights.Flights)
                if (!flight.IsGone)
                {
                    closest = MathF.Min(closest, other.Origin.X - flight.Origin.X);
                    waited |= flight.State == PredictedProjectiles.FlightState.Waiting;
                }
        };

        rig.Run(0.02, InputButtons.Attack);
        rig.Run(2.0);

        _out.WriteLine($"closest {closest:F1}, waited {waited}, health {health} -> {other.Health}");
        Assert.True(other.Health < health || other.IsDead);
        Assert.True(closest > 0f, "it flew through them");
        Assert.Equal(0, rig.Client.Hits.PredictedCount);
        Assert.DoesNotContain(output.Effects, e => e.EffectName.Contains("explode") || e.EffectName.Contains("impact"));
        Assert.All(rig.Flights.Flights, f => Assert.True(f.IsGone));
        Assert.Equal(0, rig.Flights.WrongEndCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Close_Projectile_Hits_Wait_For_The_Server_Unless_Enabled(bool predict)
    {
        PredictedWeaponsRig rig = Rig("blaster", 0.1);
        rig.Hits.Enabled = true;
        if (predict)
            rig.Hits.ProjectileHits = true;
        Player other = rig.AddOther("other", new Vector3(-1700f, 0f, 25f));
        rig.Run(0.3);
        rig.ShowToClient(other);

        rig.Run(0.02, InputButtons.Attack);
        rig.Run(0.1);
        Assert.Equal(predict ? 1 : 0, rig.Client.Hits.PredictedCount);
        Assert.Empty(rig.Confirmed);
        rig.Run(0.6);

        Assert.Equal(predict, Assert.Single(rig.Confirmed).Predicted != 0);
        Assert.Equal(predict ? 1 : 0, rig.Client.Hits.ConfirmedCount);
        Assert.Equal(0, rig.Client.Hits.TakenBackCount);
    }

    [Fact]
    public void Dodged_Electro_Bolt_Shows_The_Explosion_Without_A_False_Hit()
    {
        PredictedWeaponsRig rig = Rig("electro", 0.05, 0);
        rig.Hits.Enabled = rig.Hits.Kills = true;
        Player other = rig.AddOther("other", new Vector3(-1860f, 0f, 25f));
        rig.Run(0.3);
        rig.ShowToClient(other);
        rig.World.Services.Entities.SetOrigin(other, other.Origin + new Vector3(0f, 900f, 0f));
        var output = new PredictedShotOutput(rig.Client.Shots, rig.Client.Player, rig.Flights.Events) { Others = rig.Others };
        rig.Client.Context.Effects = output;
        rig.Client.Services.SoundOutput = output;

        rig.Run(0.02, InputButtons.Attack);
        rig.Run(0.065);
        Assert.Contains(output.Sounds, sound => sound.Sample == "weapons/electro_impact.wav");
        Assert.Empty(output.Marks);
        Assert.Equal(0, rig.Client.Hits.PredictedCount);
        Assert.Equal(0f, rig.Client.Hits.DamageTotal);

        rig.Run(0.6);
        Assert.Empty(rig.Confirmed);
        Assert.Equal(0, rig.Client.Hits.TakenBackCount);
        Assert.Equal(0f, rig.Client.Hits.DamageTotal);
    }

    [Fact]
    public void Somebody_Who_Stepped_Aside_On_The_Server_Is_Flown_Past()
    {
        PredictedWeaponsRig rig = Rig("devastator", 0.05);
        Player other = rig.AddOther("other", new Vector3(-400f, 0f, 25f));
        rig.Run(0.3);
        rig.ShowToClient(other); // and the client never hears that they left
        rig.World.Services.Entities.SetOrigin(other, new Vector3(-400f, 900f, 25f));
        bool waited = false;
        float furthest = -1e9f;
        rig.ClientDrew = () =>
        {
            foreach (PredictedProjectiles.Flight flight in rig.Flights.Flights)
                if (!flight.IsGone)
                {
                    waited |= flight.State == PredictedProjectiles.FlightState.Waiting;
                    furthest = MathF.Max(furthest, flight.Origin.X);
                }
        };

        rig.Run(0.02, InputButtons.Attack);
        rig.Run(3.5);

        Assert.True(waited);
        Assert.True(furthest > 1000f, $"it stayed at {furthest}");
        Assert.Equal(0, rig.Flights.WrongEndCount);
    }

    [Theory]
    [InlineData("mortar")]
    [InlineData("electro")]
    [InlineData("crylink")]
    [InlineData("hagar")]
    [InlineData("devastator")]
    [InlineData("blaster")]
    public void Lost_And_Late_Packets_Leave_Nothing_Behind(string weapon)
    {
        PredictedWeaponsRig rig = Rig(weapon, 0.05, 0.02);
        rig.Loss = 0.04;
        var screen = new Screen(rig);
        InputButtons[] buttons = { InputButtons.Attack, 0, InputButtons.Attack2, InputButtons.Attack | InputButtons.Attack2, 0 };
        for (int i = 0; i < 40; i++)
        {
            rig.Yaw = i * 2f;
            rig.Pitch = -10f + i % 7 * 3f;
            rig.Run(0.13, buttons[i % buttons.Length]);
        }
        rig.Loss = 0;
        rig.Run(11.0); // some fly out of the arena and live for ten seconds

        _out.WriteLine($"{weapon}: fired {rig.Flights.FiredCount}, corrected {rig.Flights.CorrectedCount}, refused "
            + $"{rig.Flights.RefusedCount}, wrong ends {rig.Flights.WrongEndCount}, jump {screen.WorstJump:F1}, doubled {screen.DoubledFrames}");
        Assert.True(rig.Flights.FiredCount >= 5);
        Assert.Empty(rig.Flights.Flights);
        Assert.Empty(rig.ServerFlights);
        Assert.DoesNotContain(rig.ClientWorld.EntityTable.All, e => !e.IsFreed && e.ShotIndex != 0);
    }

    private sealed class ServerEffectSpy(PredictedWeaponsRig rig, string watchName) : IEffectSink
    {
        private readonly Queue<(double Arrives, uint Seq, int Index, long Key, Vector3 Origin)> _wire = new();
        public int Emitted, Covered;
        public double FirstServerArrival;
        public readonly List<Vector3> ServerOrigins = new();

        public void Emit(in EffectRequest request)
        {
            string name = request.Effect?.Name ?? request.EffectName;
            if (!string.Equals(name, watchName, StringComparison.OrdinalIgnoreCase))
                return;
            Emitted++;
            ServerOrigins.Add(request.Origin);
            long key = PredictedShotLedger.EffectKey(request.Effect, request.EffectName);
            _wire.Enqueue((rig.Now + rig.Latency, WeaponShot.Seq, WeaponShot.Index, key, request.Origin));
        }

        public void Deliver()
        {
            while (_wire.TryPeek(out var ev) && ev.Arrives <= rig.Now)
            {
                _wire.Dequeue();
                if (FirstServerArrival == 0)
                    FirstServerArrival = rig.Now;
                if (ev.Seq != 0 && ev.Index != 0 && rig.Client.Covers(ev.Seq, ev.Index, ev.Key, ev.Origin))
                    Covered++;
            }
        }

        public void Emit(AttachedDamageHit hit) { }
        public void Emit(FireballBlastEffect effect) { }
    }

    [Fact]
    public void Hagar_Rockets_Setting_Each_Other_Off_Are_Predicted()
    {
        var rig = new PredictedWeaponsRig(c =>
        {
            c.Set("g_projectiles_damage", "-1");
            c.Set("g_balance_hagar_primary_speed", "600");
            c.Set("g_balance_hagar_primary_refire", "0.1");
            c.Set("g_balance_hagar_primary_radius", "200");
            c.Set("g_balance_hagar_primary_damage", "30");
            c.Set("g_balance_hagar_primary_edgedamage", "20");
            c.Set("g_balance_hagar_primary_health", "15");
        }) { Latency = 0.05, Jitter = 0 };
        rig.Shooter.TakeDamage = rig.Client.Player.TakeDamage = DamageMode.No;
        rig.World.Services.Entities.SetOrigin(rig.Shooter, new Vector3(1750f, 0f, 25f));
        rig.Arm("hagar");
        var output = new PredictedShotOutput(rig.Client.Shots, rig.Client.Player, rig.Flights.Events);
        rig.Client.Context.Effects = output;
        rig.Client.Services.SoundOutput = output;
        var spy = new ServerEffectSpy(rig, "HAGAR_EXPLODE");
        EffectEmitter.Sink = spy;

        double firstClientExplode = 0;
        int clientExplodes = 0;
        var explodedX = new List<float>();
        rig.ClientDrew = () =>
        {
            spy.Deliver();
            foreach (EffectRequest fx in output.Effects)
                if ((fx.Effect?.Name ?? fx.EffectName) == "HAGAR_EXPLODE")
                {
                    clientExplodes++;
                    explodedX.Add(fx.Origin.X);
                    if (firstClientExplode == 0)
                        firstClientExplode = rig.Now;
                }
            output.Clear();
        };

        // Fire two rockets in quick succession toward the wall at x=2000; the first rocket's blast sets off the second in midair.
        rig.Run(0.15, InputButtons.Attack);
        rig.Run(1.2);

        _out.WriteLine($"hagar chain: fired {rig.Flights.FiredCount}, client explodes {clientExplodes} at X=[{string.Join(", ", explodedX.Select(x => x.ToString("F0")))}], "
            + $"server {spy.Emitted} at X=[{string.Join(", ", spy.ServerOrigins.Select(o => o.X.ToString("F0")))}] (covered {spy.Covered}), wrong ends {rig.Flights.WrongEndCount}");
        Assert.True(rig.Flights.FiredCount >= 2);
        Assert.True(clientExplodes >= 2, $"expected >= 2 predicted HAGAR_EXPLODE, got {clientExplodes}");
        Assert.Contains(explodedX, x => x < 1970f); // second rocket detonated in midair before reaching the wall at x=2000
        Assert.True(firstClientExplode < spy.FirstServerArrival);
        Assert.Equal(spy.Emitted, spy.Covered);
        Assert.Equal(0, rig.Flights.WrongEndCount);
    }

    [Fact]
    public void Crylink_Primary_LinkJoin_Effect_Is_Predicted_And_Covered()
    {
        PredictedWeaponsRig rig = Rig("crylink", 0.05, 0);
        var output = new PredictedShotOutput(rig.Client.Shots, rig.Client.Player, rig.Flights.Events);
        rig.Client.Context.Effects = output;
        rig.Client.Services.SoundOutput = output;
        var spy = new ServerEffectSpy(rig, "CRYLINK_JOINEXPLODE");
        EffectEmitter.Sink = spy;

        double firstClientJoin = 0;
        int clientJoins = 0;
        rig.ClientDrew = () =>
        {
            spy.Deliver();
            foreach (EffectRequest fx in output.Effects)
                if ((fx.Effect?.Name ?? fx.EffectName) == "CRYLINK_JOINEXPLODE")
                {
                    clientJoins++;
                    if (firstClientJoin == 0)
                        firstClientJoin = rig.Now;
                }
            output.Clear();
        };

        // Hold primary past joindelay (0.1s), then release so spikes converge and trigger CRYLINK_JOINEXPLODE.
        rig.Run(0.15, InputButtons.Attack);
        rig.Run(1.5);

        _out.WriteLine($"crylink join: client {clientJoins} at {firstClientJoin:F3}s, server {spy.Emitted} (covered {spy.Covered}) at {spy.FirstServerArrival:F3}s, wrong ends {rig.Flights.WrongEndCount}");
        Assert.Equal(1, clientJoins);
        Assert.Equal(1, spy.Emitted);
        Assert.Equal(1, spy.Covered);
        Assert.True(firstClientJoin < spy.FirstServerArrival);
        Assert.Equal(0, rig.Flights.WrongEndCount);
        Assert.DoesNotContain(rig.ClientWorld.EntityTable.All, e => !e.IsFreed && e.ClassName == "linkjoineffect");
    }

    [Fact]
    public void Crylink_Secondary_LinkExplode_Chain_Is_Predicted()
    {
        PredictedWeaponsRig rig = Rig("crylink", 0.08, 0);
        rig.Hits.Enabled = true;
        Player other = rig.AddOther("other", rig.Shooter.Origin + new Vector3(180f, 0f, 0f));
        rig.Run(0.3);
        rig.ShowToClient(other);
        var output = new PredictedShotOutput(rig.Client.Shots, rig.Client.Player, rig.Flights.Events) { Others = rig.Others };
        rig.Client.Context.Effects = output;
        rig.Client.Services.SoundOutput = output;
        var spy = new ServerEffectSpy(rig, "crylink_linkexplode");
        EffectEmitter.Sink = spy;

        int clientLinks = 0;
        rig.ClientDrew = () =>
        {
            spy.Deliver();
            foreach (EffectRequest fx in output.Effects)
                if ((fx.Effect?.Name ?? fx.EffectName) == "crylink_linkexplode")
                    clientLinks++;
            output.Clear();
        };

        rig.Run(0.02, InputButtons.Attack2);
        rig.Run(0.8);

        _out.WriteLine($"crylink linkexplode: client {clientLinks}, server {spy.Emitted} (covered {spy.Covered}), other hp {other.Health:F1}, wrong ends {rig.Flights.WrongEndCount}");
        Assert.True(clientLinks > 0, "expected predicted crylink_linkexplode bridges");
        Assert.True(spy.Emitted > 0);
        Assert.Equal(spy.Emitted, spy.Covered);
        Assert.Equal(0, rig.Flights.WrongEndCount);
        Assert.True(other.Health < 100f || other.IsDead);
    }
}

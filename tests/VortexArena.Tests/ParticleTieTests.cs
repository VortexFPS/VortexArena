using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Particles;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Particles tied to a gun's muzzle (<c>ParticleSim.Ties</c>): what is held moves with the muzzle, what is let go
/// keeps the player's velocity until air drag has taken it, and a spawn without a tie is the plain spawn.
/// </summary>
public class ParticleTieTests
{
    private const float Frame = 1f / 64f;

    private static ParticleEmitterInfo Glow() => new()
    {
        Type = ParticleType.Smoke, Blend = ParticleBlend.Add, CountAbsolute = 1f, AlphaMin = 256f, AlphaMax = 256f, AlphaFade = 512f,
        SizeMin = 15f, SizeMax = 15f, SizeIncrease = -10f, Tex0 = 65, Tex1 = 65,
    };

    private static ParticleEmitterInfo Sparks() => new()
    {
        Type = ParticleType.Spark, Orientation = ParticleOrientation.Spark, Blend = ParticleBlend.Add, CountAbsolute = 8f,
        AlphaMin = 256f, AlphaMax = 256f, AlphaFade = 1024f, SizeMin = 1f, SizeMax = 1f, Tex0 = 40, Tex1 = 40,
        VelocityMultiplier = 0.5f, VelocityJitter = new Vector3(100f), OriginJitter = new Vector3(2f),
    };

    private static ParticleEmitterInfo Smoke(float count = 5f) => new()
    {
        Type = ParticleType.Smoke, Blend = ParticleBlend.Alpha, CountAbsolute = count, AlphaMin = 256f, AlphaMax = 256f, AlphaFade = 128f,
        SizeMin = 5f, SizeMax = 5f, SizeIncrease = 12f, Tex0 = 0, Tex1 = 8,
    };

    private static ParticleCarrier Muzzle(Vector3 origin, float yaw = 0f, Vector3 velocity = default, int serial = 1)
    {
        float s = MathF.Sin(yaw), c = MathF.Cos(yaw);
        return new ParticleCarrier
        {
            Serial = serial, Origin = origin, Velocity = velocity,
            Forward = new Vector3(c, s, 0f), Left = new Vector3(-s, c, 0f), Up = Vector3.UnitZ,
        };
    }

    private static readonly ParticleTie AtMuzzle = new()
    {
        Mode = ParticleTieMode.Muzzle, Carrier = 0, Serial = 1, Emit = 0.1f, Hold = 0.25f, Inherit = 1f, Drag = 4f,
    };

    private sealed class Rig : IDisposable
    {
        public readonly ParticleSim Sim;
        public readonly ParticleSimRunner Runner;
        public float Time = 1f;

        public Rig(bool threaded = false, int capacity = 256)
        {
            ICvarService cvars = new ParticleTestServices(new ParticleAnalyticWorld(), new MutableClock(), collisions: false).Cvars;
            Sim = new ParticleSim(new XorShiftParticleRng(5u), capacity, 4096) { Cvars = cvars, Trace = new TraceService(new CollisionWorld()) };
            Runner = new ParticleSimRunner(Sim) { Threaded = threaded };
            Step();
        }

        public void Step(params ParticleCarrier[] carriers)
        {
            Time += Frame;
            Runner.Begin(Time, Sim.ReadUpdateSettings(), null, carriers);
            Runner.Join();
        }

        public void Spawn(ParticleEmitterInfo block, in ParticleTie tie, Vector3 origin = default, Vector3 velocity = default) =>
            Runner.Spawn([block], 1f, origin, origin, velocity, velocity, tie: tie);

        public List<Particle> Live()
        {
            var live = new List<Particle>();
            for (int i = 0; i < Sim.HighWater; i++)
                if (Sim.Pool[i].Active) live.Add(Sim.Pool[i]);
            return live;
        }

        public void Dispose() => Runner.Dispose();
    }

    private static void Near(Vector3 expected, Vector3 actual, float within = 0.01f) =>
        Assert.True(Vector3.Distance(expected, actual) <= within, $"expected {expected}, got {actual}");

    [Fact]
    public void A_light_frame_uses_the_current_muzzle_before_packing_inline()
    {
        using var rig = new Rig(threaded: true);
        Vector3 at = new(30f, 5f, 12f);
        rig.Spawn(Glow(), AtMuzzle);
        rig.Runner.Begin(rig.Time += Frame, rig.Sim.ReadUpdateSettings(), carriers: [Muzzle(at)], runInline: true);
        Assert.False(rig.Runner.InFlight);
        Assert.Equal(0f, rig.Runner.PendingParticleEstimate);
        Near(at, Assert.Single(rig.Live()).Org);
        rig.Step(Muzzle(at + Vector3.UnitX));
        Near(at + Vector3.UnitX, Assert.Single(rig.Live()).Org);
    }

    [Fact]
    public void A_glow_stays_on_the_muzzle_for_its_whole_life()
    {
        using var rig = new Rig();
        // Asked for somewhere else: the muzzle's place counts, not the one given.
        rig.Spawn(Glow(), AtMuzzle with { Hold = 1f }, origin: new Vector3(-500f, 0f, 0f), velocity: new Vector3(1000f, 0f, 0f));
        for (int i = 0; i < 30; i++)
        {
            Vector3 at = new(i * 7f, i * -3f, 40f + i);
            rig.Step(Muzzle(at, yaw: i * 0.1f));
            Near(at, Assert.Single(rig.Live()).Org);
            Near(at, Assert.Single(rig.Live()).SortOrg);
        }
    }

    [Fact]
    public void Sparks_turn_with_the_gun()
    {
        using var turning = new Rig();
        using var still = new Rig();
        foreach (Rig rig in new[] { turning, still })
        {
            rig.Spawn(Sparks(), AtMuzzle, velocity: new Vector3(1000f, 0f, 0f));
            rig.Step(Muzzle(Vector3.Zero));
        }
        for (int i = 1; i <= 10; i++)
        {
            ParticleCarrier gun = Muzzle(new Vector3(0f, 20f * i, 0f), yaw: 0.15f * i);
            turning.Step(gun);
            still.Step(Muzzle(Vector3.Zero));
            List<Particle> a = turning.Live(), b = still.Live();
            Assert.Equal(8, a.Count);
            for (int n = 0; n < a.Count; n++)
            {
                // The same burst as the gun that stood still made, seen from the gun.
                Vector3 rel = a[n].Org - gun.Origin;
                Near(b[n].Org, new Vector3(Vector3.Dot(rel, gun.Forward), Vector3.Dot(rel, gun.Left), rel.Z), 0.05f);
                Near(b[n].Vel, new Vector3(Vector3.Dot(a[n].Vel, gun.Forward), Vector3.Dot(a[n].Vel, gun.Left), a[n].Vel.Z), 0.05f);
            }
        }
    }

    [Fact]
    public void Smoke_leaves_the_moving_muzzle_puff_by_puff_and_drifts_on()
    {
        using var rig = new Rig();
        Vector3 velocity = new(0f, 400f, 0f);
        rig.Spawn(Smoke(), AtMuzzle);
        rig.Step(Muzzle(Vector3.Zero, velocity: velocity));
        float began = rig.Time;
        List<Particle> puffs = rig.Live();
        Assert.Equal(5, puffs.Count);
        Assert.Equal(1, puffs.FindAll(p => p.DelayedSpawn <= began).Count);     // the first is there at once
        Assert.All(puffs, p => Assert.InRange(p.DelayedSpawn - began, -Frame - 0.001f, 0.1f));

        // For the first tenth of a second each puff that shows has left from where the muzzle was at that moment.
        for (int i = 1; i <= 8; i++)
        {
            Vector3 at = velocity * (i * Frame);
            rig.Step(Muzzle(at, velocity: velocity));
            foreach (Particle p in rig.Live())
                if (p.DelayedSpawn > rig.Time) Near(at, p.Org);
        }
        // Then the player stops dead. The puffs go on, slower and slower: 400 units a second at a drag of 4 a
        // second carries a puff 100 units from where it was let go.
        for (int i = 0; i < 100; i++) rig.Step(Muzzle(velocity * (8 * Frame)));
        foreach (Particle p in rig.Live())
        {
            float left = MathF.Max(p.DelayedSpawn - began + Frame, 0f) * 400f;
            Assert.InRange(p.Org.Y - left, 85f, 112f);
            Near(new Vector3(0f, p.Org.Y, 0f), p.Org);
        }
        Assert.Equal(5, rig.Live().Count);
    }

    [Fact]
    public void Smoke_that_inherits_nothing_stays_where_it_left_the_gun()
    {
        using var rig = new Rig();
        rig.Spawn(Smoke(1f), AtMuzzle with { Inherit = 0f });
        for (int i = 0; i < 20; i++) rig.Step(Muzzle(new Vector3(i * 10f, 0f, 0f), velocity: new Vector3(640f, 0f, 0f)));
        Assert.InRange(Assert.Single(rig.Live()).Org.X, 0f, 10f);
        Assert.Equal(0, rig.Sim.TiedCount);
    }

    [Fact]
    public void What_a_gun_held_goes_its_own_way_when_the_gun_is_gone()
    {
        using var rig = new Rig();
        rig.Spawn(Glow(), AtMuzzle with { Hold = 1f });
        rig.Step(Muzzle(Vector3.Zero, velocity: new Vector3(100f, 0f, 0f)));
        rig.Step(Muzzle(new Vector3(500f, 0f, 0f), serial: 2));       // the slot now belongs to another gun
        for (int i = 0; i < 10; i++) rig.Step(Muzzle(new Vector3(900f, 0f, 0f), serial: 2));
        Assert.InRange(Assert.Single(rig.Live()).Org.X, 5f, 20f);
    }

    [Fact]
    public void A_burst_whose_gun_is_gone_is_the_plain_burst()
    {
        using var tied = new Rig();
        using var plain = new Rig();
        Vector3 at = new(10f, 20f, 30f), speed = new(200f, 0f, 0f);
        tied.Spawn(Sparks(), AtMuzzle, at, speed);
        plain.Spawn(Sparks(), default, at, speed);
        for (int i = 0; i < 5; i++)
        {
            tied.Step();
            plain.Step();
            Assert.Equal(8, tied.Live().Count);
            Assert.True(MemoryMarshal.AsBytes(tied.Sim.Pool.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(plain.Sim.Pool.AsSpan())));
        }
    }

    [Fact]
    public void A_trail_is_joined_to_the_muzzle_less_the_further_it_is()
    {
        using var rig = new Rig();
        ParticleEmitterInfo block = Smoke(0f);
        block.CountMultiplier = 0f;
        block.TrailSpacing = 10f;
        rig.Step(Muzzle(Vector3.Zero));
        rig.Runner.Spawn([block], 1f, Vector3.Zero, new Vector3(100f, 0f, 0f), default, default, wantTrail: true, tie: new ParticleTie
        {
            Mode = ParticleTieMode.Trail, Carrier = 0, Serial = 1, Hold = 0.1f, StartWeight = 1f, EndWeight = 0f, Drag = 4f,
        });
        // The muzzle has moved on already when the segment is made, and goes on moving.
        for (int i = 1; i <= 4; i++)
        {
            rig.Step(Muzzle(new Vector3(0f, 8f * i, 0f)));
            List<Particle> trail = rig.Live();
            Assert.Equal(10, trail.Count);
            for (int n = 0; n < trail.Count; n++)
                Near(new Vector3(10f * n, 8f * i * (1f - n / 10f), 0f), trail[n].Org, 0.05f);
        }
        // A tenth of a second after it was made it lets go; nothing was inherited, so it stays.
        for (int i = 5; i <= 8; i++) rig.Step(Muzzle(new Vector3(0f, 8f * i, 0f)));
        float first = rig.Live()[0].Org.Y;
        rig.Step(Muzzle(new Vector3(0f, 500f, 0f)));
        Assert.Equal(first, rig.Live()[0].Org.Y);
        Assert.Equal(0, rig.Sim.TiedCount);
    }

    /// <summary>
    /// The projectile code moves the end of the trail it has laid out along with the muzzle, and starts the next
    /// piece there. The particles must follow for exactly the same frames, or the trail gets a gap.
    /// </summary>
    [Fact]
    public void A_trail_follows_the_muzzle_in_every_frame_that_begins_within_its_hold()
    {
        using var rig = new Rig();
        ParticleEmitterInfo block = Smoke(0f);
        block.CountMultiplier = 0f;
        block.TrailSpacing = 10f;
        rig.Runner.Spawn([block], 1f, Vector3.Zero, new Vector3(20f, 0f, 0f), default, default, wantTrail: true, tie: new ParticleTie
        {
            Mode = ParticleTieMode.Trail, Carrier = 0, Serial = 1, Hold = 1.3f * Frame, StartWeight = 1f, EndWeight = 1f,
        });
        rig.Step(Muzzle(Vector3.Zero));
        float[] expected = [8f, 16f, 16f];
        for (int i = 0; i < expected.Length; i++)
        {
            rig.Step(Muzzle(new Vector3(0f, 8f * (i + 1), 0f)));
            Near(new Vector3(0f, expected[i], 0f), rig.Live()[0].Org);
        }
    }

    [Fact]
    public void A_pool_slot_used_again_moves_once()
    {
        using var rig = new Rig(capacity: 64);
        ParticleEmitterInfo brief = Glow();
        brief.AlphaFade = 256f * 64f;       // gone after a frame
        for (int i = 0; i < 200; i++)
        {
            rig.Spawn(brief, AtMuzzle);
            rig.Runner.Flush();             // applied at once, before the ties of the frame before were swept
            rig.Step(Muzzle(new Vector3(i * 10f, 0f, 0f)));
        }
        rig.Spawn(Glow(), AtMuzzle);
        rig.Step(Muzzle(Vector3.Zero));
        rig.Step(Muzzle(new Vector3(50f, 0f, 0f)));
        Near(new Vector3(50f, 0f, 0f), Assert.Single(rig.Live()).Org);
        Assert.Equal(1, rig.Sim.TiedCount);
        rig.Sim.Clear();
        Assert.Equal(0, rig.Sim.TiedCount);
    }

    [Fact]
    public void The_worker_ties_as_the_main_thread_does()
    {
        using var worker = new Rig(threaded: true, capacity: 64);
        using var main = new Rig(threaded: false, capacity: 64);
        var script = new Random(8);
        int most = 0;
        for (int i = 0; i < 400; i++)
        {
            var guns = new ParticleCarrier[3];
            for (int g = 0; g < 3; g++)
                guns[g] = Muzzle(new Vector3(i * 4f, g * 100f, MathF.Sin(i * 0.1f) * 30f), i * 0.05f * g, new Vector3(256f, 0f, 0f), serial: i / 90 * 3 + g + 1);
            for (int n = script.Next(3); n > 0; n--)
            {
                int gun = script.Next(3);
                ParticleTie tie = AtMuzzle with { Carrier = gun, Serial = guns[gun].Serial };
                ParticleEmitterInfo block = script.Next(3) switch { 0 => Glow(), 1 => Sparks(), _ => Smoke() };
                worker.Spawn(block, tie);
                main.Spawn(block, tie);
            }
            worker.Step(guns);
            main.Step(guns);
            most = Math.Max(most, worker.Sim.TiedCount);
            Assert.True(MemoryMarshal.AsBytes(worker.Sim.Pool.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(main.Sim.Pool.AsSpan())), $"frame {i}");
        }
        Assert.True(most > 64, $"{most} at most");
    }
}

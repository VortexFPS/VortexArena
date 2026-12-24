using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The rules that let a client run the shared weapon code beside a listen server: inside a prediction context
/// the process-wide globals answer from the context, on that thread only, and nothing done there reaches the
/// real game (planning/specs/predicted-weapons.md, section 4.2).
/// </summary>
[Collection("GlobalState")]
public class PredictionContextTests
{
    private sealed class CountingDamage : IDamageSystem
    {
        public int Calls;
        public float Apply(in DamageInfo info) { Calls++; return info.Amount; }
    }

    private sealed class CountingEffects : IEffectSink
    {
        public int Calls;
        public void Emit(in EffectRequest request) => Calls++;
        public void Emit(FireballBlastEffect effect) => Calls++;
        public void Emit(AttachedDamageHit hit) => Calls++;
    }

    [Fact]
    public void Globals_Answer_From_The_Context_On_The_Entering_Thread_Only()
    {
        var real = new EngineServices(new CollisionWorld());
        var own = new EngineServices(new CollisionWorld());
        Api.Services = real;
        var context = new PredictionContext(own);

        using (context.Enter())
        {
            Assert.True(PredictionContext.Active);
            Assert.Same(own, Api.Services);

            bool activeElsewhere = true;
            IEngineServices? servicesElsewhere = null;
            var other = new Thread(() =>
            {
                activeElsewhere = PredictionContext.Active;
                servicesElsewhere = Api.Services;
            });
            other.Start();
            other.Join();
            Assert.False(activeElsewhere);
            Assert.Same(real, servicesElsewhere);
        }

        Assert.False(PredictionContext.Active);
        Assert.Same(real, Api.Services);
    }

    [Fact]
    public void Contexts_Nest_And_Restore()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        var outer = new PredictionContext(new EngineServices(new CollisionWorld()));
        var inner = new PredictionContext(new EngineServices(new CollisionWorld()));
        using (outer.Enter())
        {
            using (inner.Enter())
                Assert.Same(inner, PredictionContext.Current);
            Assert.Same(outer, PredictionContext.Current);
            Assert.Same(outer.Services, Api.Services);
        }
        Assert.Null(PredictionContext.Current);
    }

    [Fact]
    public void Damage_And_Effects_Go_To_The_Context_And_Nowhere_When_Silent()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        var serverDamage = new CountingDamage();
        var serverEffects = new CountingEffects();
        IDamageSystem savedDamage = Combat.System;
        IEffectSink savedEffects = EffectEmitter.Sink;
        Combat.System = serverDamage;
        EffectEmitter.Sink = serverEffects;
        try
        {
            var damage = new CountingDamage();
            var effects = new CountingEffects();
            var context = new PredictionContext(new EngineServices(new CollisionWorld())) { Damage = damage, Effects = effects };
            var target = new Entity { TakeDamage = DamageMode.Aim };
            using (context.Enter())
            {
                Combat.System.Apply(new DamageInfo { Target = target, Amount = 10f });
                EffectEmitter.Sink.Emit(new EffectRequest());
                context.Silent = true;
                Combat.System.Apply(new DamageInfo { Target = target, Amount = 10f });
                EffectEmitter.Sink.Emit(new EffectRequest());
            }

            Assert.Equal(1, damage.Calls);
            Assert.Equal(1, effects.Calls);
            Assert.Equal(0, serverDamage.Calls);
            Assert.Equal(0, serverEffects.Calls);
        }
        finally
        {
            Combat.System = savedDamage;
            EffectEmitter.Sink = savedEffects;
        }
    }

    private struct ProbeArgs { public int Seen; }

    [Fact]
    public void Mutator_Hooks_Do_Not_Run_While_Predicting()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        int runs = 0;
        var chain = new HookChain<ProbeArgs>();
        chain.Add((ref ProbeArgs a) => { runs++; return true; });

        var args = new ProbeArgs();
        Assert.True(chain.Call(ref args));
        using (new PredictionContext(new EngineServices(new CollisionWorld())).Enter())
            Assert.False(chain.Call(ref args));
        Assert.Equal(1, runs);
    }

    [Fact]
    public void Shot_Seed_Alone_Decides_The_Random_Numbers()
    {
        var server = new PrandomContext();
        var client = new PrandomContext();
        // Different histories, including a spare Gaussian value waiting on one side only.
        server.Seed(1);
        server.Gaussian();
        client.Seed(99);
        client.Float();

        server.SeedShot(1234);
        client.SeedShot(1234);
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(server.Gaussian(), client.Gaussian());
            Assert.Equal(server.Vec(), client.Vec());
        }
    }

    [Fact]
    public void Predicted_Draws_Leave_The_Shared_Stream_Alone()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        PrandomContext saved = Prandom.Active;
        try
        {
            var shared = new PrandomContext();
            var reference = new PrandomContext();
            shared.Seed(7);
            reference.Seed(7);
            Prandom.Active = shared;

            using (new PredictionContext(new EngineServices(new CollisionWorld())).Enter())
                for (int i = 0; i < 5; i++)
                    Prandom.Float();
            using (Prandom.Use(new PrandomContext()))
                Prandom.Float();

            Assert.Equal(reference.Float(), Prandom.Float());
        }
        finally { Prandom.Active = saved; }
    }
}

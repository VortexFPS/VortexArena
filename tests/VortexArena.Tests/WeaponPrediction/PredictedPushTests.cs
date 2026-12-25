using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Net;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.WeaponPrediction;

/// <summary>
/// Blaster and rocket jumps (planning/specs/predicted-weapons.md, section 6): the player's own explosion moves
/// them when it happens on their screen, and the server's answer finds them where it would have put them.
/// </summary>
[Collection("GlobalState")]
public sealed class PredictedPushTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly IEffectSink _savedSink = EffectEmitter.Sink;

    public PredictedPushTests(ITestOutputHelper output) => _out = output;

    public void Dispose() => EffectEmitter.Sink = _savedSink;

    private static PredictedWeaponsRig Rig(string weapon, double latency, double jitter = 0.004, string headStart = "0")
    {
        var rig = new PredictedWeaponsRig(s => s.Set("sv_projectile_forward_max", headStart)) { Latency = latency, Jitter = jitter };
        rig.Hits.PushSelf = true;
        rig.Hits.Pushes = rig.Client.Pushes;
        rig.Shooter.SetResourceExplicit(ResourceType.Health, 1000f);
        rig.Arm(weapon);
        rig.Pitch = 89f; // straight down
        rig.Run(0.3);
        rig.WorstBodyCorrection = 0f;
        return rig;
    }

    [Theory]
    [InlineData("blaster", 0.0)]
    [InlineData("blaster", 0.05)]
    [InlineData("blaster", 0.1)]
    [InlineData("devastator", 0.0)]
    [InlineData("devastator", 0.05)]
    [InlineData("devastator", 0.1)]
    [InlineData("mortar", 0.1)]
    [InlineData("electro", 0.1)]
    [InlineData("hagar", 0.1)]
    public void The_Player_Is_Pushed_When_Their_Shot_Explodes(string weapon, double latency)
    {
        PredictedWeaponsRig rig = Rig(weapon, latency);
        double fired = rig.Now, rose = 0, serverRose = 0;
        float top = 0f, serverTop = 0f;
        rig.ClientDrew = () =>
        {
            if (rose == 0 && rig.ShownBody.Velocity.Z > 50f)
                rose = rig.Now;
            top = MathF.Max(top, rig.ShownBody.Origin.Z);
        };
        rig.ServerTicked = () =>
        {
            if (serverRose == 0 && rig.Shooter.Velocity.Z > 50f)
                serverRose = rig.Now;
            serverTop = MathF.Max(serverTop, rig.Shooter.Origin.Z);
        };
        rig.Run(0.02, InputButtons.Attack);
        rig.Run(1.2);

        PredictedPushes pushes = rig.Client.Pushes;
        _out.WriteLine($"{weapon}: client after {(rose - fired) * 1000:F0} ms, server after {(serverRose - fired) * 1000:F0} ms, "
            + $"top {top:F1} / {serverTop:F1}, pushes {pushes.PredictedCount}/{pushes.ConfirmedCount}/{pushes.TakenBackCount}, "
            + $"worst correction {rig.WorstBodyCorrection:F1}");
        Assert.True(pushes.PredictedCount > 0);
        Assert.Equal(pushes.PredictedCount, pushes.ConfirmedCount);
        Assert.Equal(0, pushes.TakenBackCount);
        Assert.InRange(rose - fired, 0, serverRose - fired - latency + 0.02);
        Assert.InRange(top, serverTop - 3f, serverTop + 3f);
        // The server explodes it on a tick and between two of the player's commands, the client after one.
        Assert.True(rig.WorstBodyCorrection < 16f, $"the server's word moved the player by {rig.WorstBodyCorrection} units");
    }

    /// <summary>With a head start the server's explosion comes a little sooner than the client's.</summary>
    [Theory]
    [InlineData("blaster")]
    [InlineData("devastator")]
    [InlineData("mortar")]
    public void A_Head_Start_Does_Not_Push_Twice(string weapon)
    {
        PredictedWeaponsRig rig = Rig(weapon, 0.1, headStart: "0.1");
        float top = 0f, serverTop = 0f;
        rig.ClientDrew = () => top = MathF.Max(top, rig.ShownBody.Origin.Z);
        rig.ServerTicked = () => serverTop = MathF.Max(serverTop, rig.Shooter.Origin.Z);
        rig.Run(0.02, InputButtons.Attack);
        rig.Run(3.0); // until they have landed

        PredictedPushes pushes = rig.Client.Pushes;
        _out.WriteLine($"{weapon}: top {top:F1} / {serverTop:F1}, pushes {pushes.PredictedCount}/{pushes.ConfirmedCount}/"
            + $"{pushes.TakenBackCount}, worst correction {rig.WorstBodyCorrection:F1}");
        Assert.Equal(1, pushes.PredictedCount);
        Assert.Equal(1, pushes.ConfirmedCount);
        Assert.InRange(top, serverTop - 20f, serverTop + 20f);
        Assert.InRange(Vector3.Distance(rig.ShownBody.Origin, rig.Shooter.Origin), 0f, 1f);
    }

    [Fact]
    public void A_Push_The_Server_Does_Not_Know_Is_Taken_Back()
    {
        PredictedWeaponsRig rig = Rig("devastator", 0.05);
        rig.Shooter.SetResourceExplicit(ResourceType.Rockets, 0f); // the client hears of it too late
        rig.Run(0.03, InputButtons.Attack);
        rig.Run(0.06);
        Assert.Equal(1, rig.Client.Pushes.PredictedCount);
        Assert.True(rig.ShownBody.Velocity.Z > 50f);

        rig.Run(0.3);
        Assert.Equal(1, rig.Client.Pushes.TakenBackCount);
        Assert.Equal(0, rig.Client.Pushes.ConfirmedCount);
        Assert.InRange(rig.ShownBody.Origin.Z, rig.Shooter.Origin.Z - 1f, rig.Shooter.Origin.Z + 1f);
    }

    [Fact]
    public void Switched_Off_The_Push_Comes_From_The_Server()
    {
        PredictedWeaponsRig rig = Rig("blaster", 0.1);
        rig.Hits.PushSelf = false;
        double fired = rig.Now, rose = 0;
        rig.ClientDrew = () => rose = rose == 0 && rig.ShownBody.Velocity.Z > 50f ? rig.Now : rose;
        rig.Run(0.02, InputButtons.Attack);
        rig.Run(0.5);

        Assert.Equal(0, rig.Client.Pushes.PredictedCount);
        Assert.InRange(rose - fired, 0.2, 0.3);
    }

    [Theory]
    [InlineData("blaster")]
    [InlineData("devastator")]
    [InlineData("hagar")]
    [InlineData("crylink")]
    public void Lost_And_Late_Packets_Leave_No_Push_Behind(string weapon)
    {
        PredictedWeaponsRig rig = Rig(weapon, 0.05, 0.02);
        rig.Loss = 0.04;
        for (int i = 0; i < 10; i++)
        {
            rig.Shooter.SetResourceExplicit(ResourceType.Health, 1000f);
            rig.Run(0.05, InputButtons.Attack);
            rig.Run(2.2); // long enough to land again
        }
        rig.Loss = 0;
        rig.Run(1.0);

        PredictedPushes pushes = rig.Client.Pushes;
        _out.WriteLine($"{weapon}: pushes {pushes.PredictedCount}/{pushes.ConfirmedCount}/{pushes.TakenBackCount}, "
            + $"worst correction {rig.WorstBodyCorrection:F1}, refused {rig.Flights.RefusedCount} of {rig.Flights.FiredCount}, client {rig.ShownBody.Origin}, server {rig.Shooter.Origin}");
        Assert.True(pushes.PredictedCount >= 10);
        Assert.Equal(pushes.PredictedCount, pushes.ConfirmedCount);
        Assert.Equal(0, pushes.TakenBackCount);
        Assert.InRange(Vector3.Distance(rig.ShownBody.Origin, rig.Shooter.Origin), 0f, 1f);
    }

    /// <summary>
    /// A shot in mid-air at the edge of its blast can push on one side and not on the other, since the server's
    /// player only moves when a command arrives. Whatever was wrong is gone soon after.
    /// </summary>
    [Fact]
    public void Shots_In_Mid_Air_End_In_The_Same_Place()
    {
        PredictedWeaponsRig rig = Rig("blaster", 0.05, 0.02);
        rig.Loss = 0.04;
        for (int i = 0; i < 25; i++)
        {
            rig.Run(0.05, InputButtons.Attack);
            rig.Run(0.25);
        }
        rig.Loss = 0;
        rig.Run(2.0);

        PredictedPushes pushes = rig.Client.Pushes;
        Assert.Equal(pushes.PredictedCount, pushes.ConfirmedCount + pushes.TakenBackCount);
        Assert.InRange(Vector3.Distance(rig.ShownBody.Origin, rig.Shooter.Origin), 0f, 1f);
    }

    private sealed class Drift : IMovementStep
    {
        public void Step(ref PredictedState state, in InputCommand cmd, in PlayerState vars)
        {
            state.Velocity = state.Velocity * 0.98f + new Vector3(cmd.Forward, 0f, -5f);
            state.Origin += state.Velocity * cmd.DeltaTime;
            state.OnGround = true;
        }
    }

    [Fact]
    public void Running_The_Commands_Again_Puts_The_Push_In_The_Same_Place()
    {
        var input = new PredictionBuffer();
        var shots = new PredictedShotLedger();
        var pushes = new PredictedPushes(shots);
        var reconciler = new Reconciler(input, new Drift()) { Pushes = pushes };
        var vars = new PlayerState();
        var server = new PredictedState();
        for (int i = 0; i < 12; i++)
        {
            uint seq = input.Push(new InputCommand { Forward = i, DeltaTime = 0.01f });
            shots.CommandRan(seq, i * 0.01);
            reconciler.Predict(server, 0, vars, 0f);
            pushes.Command = seq;
            if (i != 6)
                continue;
            Assert.True(pushes.Add(seq - 2, 1, new Vector3(0f, 0f, 400f)));
            Assert.True(pushes.TakeFresh(out Vector3 push));
            Assert.False(pushes.TakeFresh(out _));
            reconciler.Push(push);
            Assert.False(reconciler.Predicted.OnGround);
        }
        PredictedState once = reconciler.Predicted;

        // The server has got as far as command 3, which was before the push.
        var acked = new PredictedState();
        for (uint seq = 1; seq <= 3; seq++)
            if (input.TryGet(seq, out InputCommand command))
                new Drift().Step(ref acked, command, vars);
        pushes.OnServer(new OwnerWeaponState(), 3, 12);
        PredictedState again = reconciler.Reconcile(acked, 3, vars, 0f, once);
        Assert.Equal(once.Origin, again.Origin);
        Assert.Equal(once.Velocity, again.Velocity);
        Assert.Equal(0, pushes.TakenBackCount);
    }

    [Fact]
    public void The_Servers_List_Survives_The_Wire_And_Counts_Once()
    {
        var log = new OwnPushLog();
        log.Add(70000, 2, 10f);
        log.Add(70000, 2, 10.2f); // the same projectile, after a bounce
        log.Add(70003, 63, 10.3f);
        var sent = new OwnerWeaponState { PerCommand = true };
        sent.CapturePushes(log, 10.4f);
        var writer = new BitWriter();
        sent.Write(writer);
        var reader = new BitReader(writer.WrittenSpan);
        var state = new OwnerWeaponState();
        state.Read(ref reader);
        Assert.False(reader.BadRead);
        Assert.Equal(3, state.PushCount);
        Assert.Equal((unchecked((ushort)70000), 2, 1), state.PushAt(1));
        Assert.Equal((unchecked((ushort)70003), 63, 0), state.PushAt(2));

        var shots = new PredictedShotLedger();
        for (uint seq = 69990; seq <= 70020; seq++)
            shots.CommandRan(seq, seq * 0.01);
        var pushes = new PredictedPushes(shots) { Command = 70001 };
        Assert.True(pushes.Add(70000, 2, Vector3.UnitZ));
        pushes.OnServer(state, 70005, 70020);
        pushes.OnServer(state, 70006, 70020); // still listed
        Assert.Equal(1, pushes.ConfirmedCount);
        // The server was first with the other two, so its state has them already.
        Assert.False(pushes.Add(70000, 2, Vector3.UnitZ));
        Assert.False(pushes.Add(70003, 63, Vector3.UnitZ));
        Assert.True(pushes.Add(70003, 63, Vector3.UnitZ));

        sent.CapturePushes(log, 10.65f);
        Assert.Equal(2, sent.PushCount); // the first is too old
    }
}

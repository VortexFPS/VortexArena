using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using VortexArena.Tests.Camera;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// A remote client runs each command again after every snapshot. A repeated command must see the time and the
/// movement timers it saw the first time, or the prediction differs from the server with no packet lost.
/// </summary>
[Collection("GlobalState")]
public class PredictedBodyHistoryTests : IDisposable
{
    private const float Dt = 1f / 72f;
    private const int Delay = 5; // commands the server's answer is behind
    private static readonly Vector3 Mins = new(-16, -16, -24), Maxs = new(16, 16, 45);

    private readonly CvarService _cvars = new();

    public PredictedBodyHistoryTests() => ClearHooks();

    public void Dispose() => ClearHooks();

    private static void ClearHooks()
    {
        MutatorHooks.PlayerJump.Clear();
        MutatorHooks.PlayerPhysics.Clear();
        MutatorHooks.PlayerCanCrouch.Clear();
    }

    private sealed class ReplayStep : IMovementStep
    {
        public readonly PlayerPhysicsStep Body = new(Mins, Maxs);
        private readonly PredictedBodyHistory? _history;
        public ReplayStep(ISettableClock? clock, bool history)
        {
            Body.Carrier.MoveType = MoveType.Walk;
            _history = history ? new PredictedBodyHistory(Body.Carrier, clock) : null;
        }

        public void Step(ref PredictedState state, in InputCommand cmd, in PlayerState vars)
        {
            _history?.Begin(cmd.Seq);
            Body.Step(ref state, in cmd, in vars);
            _history?.End(cmd.Seq);
        }
    }

    private sealed class RemoteClock : ISettableClock
    {
        public float Time { get; set; }
        public float FrameTime => Dt;
    }

    /// <summary>A floor at 0 and a wall at x = 200, in services that read <paramref name="clock"/>.</summary>
    private void Boot(IGameClock clock)
    {
        static (int, float[]) Box(Vector3 lo, Vector3 hi) => (AnalyticWorld.ContSolid, new[]
        {
            1f, 0, 0, hi.X, -1f, 0, 0, -lo.X, 0, 1f, 0, hi.Y, 0, -1f, 0, -lo.Y, 0, 0, 1f, hi.Z, 0, 0, -1f, -lo.Z,
        });
        var world = AnalyticWorld.FromPlanes(new[]
        {
            Box(new(-8192, -8192, -64), new(8192, 8192, 0)),
            Box(new(200, -8192, 0), new(264, 8192, 4096)),
        });
        Api.Services = new ClockedServices(new MovementTestServices(world, new MutableClock(), _cvars), clock);
    }

    private sealed class ClockedServices(IEngineServices inner, IGameClock clock) : IEngineServices
    {
        public ITraceService Trace => inner.Trace;
        public IEntityService Entities => inner.Entities;
        public ICvarService Cvars => inner.Cvars;
        public ISoundService Sound => inner.Sound;
        public IModelService Models => inner.Models;
        public IGameClock Clock => clock;
    }

    /// <summary>The largest distance between what the client predicted for a command and what the server made of it.
    /// Without the history the client's clock also stands still, as it did before remote clients had a running one.</summary>
    private float WorstError(PredictedState start, InputCommand[] commands, bool history, Action? serverDone = null)
    {
        var clock = new RemoteClock();
        Boot(clock);
        PlayerState vars = default;

        // The server runs each command once, at its own time.
        var server = new ReplayStep(null, history: false);
        var truth = new List<PredictedState> { start };
        PredictedState s = start;
        for (int i = 0; i < commands.Length; i++)
        {
            clock.Time = 10f + i * Dt;
            server.Step(ref s, in commands[i], in vars);
            truth.Add(s);
        }

        serverDone?.Invoke();
        var input = new PredictionBuffer();
        var reconciler = new Reconciler(input, new ReplayStep(clock, history));
        float worst = 0f;
        for (int i = 0; i < commands.Length; i++)
        {
            clock.Time = history ? 10f + i * Dt : 0f;
            float frame = clock.Time;
            uint seq = input.Push(commands[i]);
            int acked = Math.Max(0, (int)seq - Delay);
            PredictedState at = truth[acked];
            PredictedState predicted = reconciler.Reconcile(in at, (uint)acked, in vars, clock.Time, reconciler.Predicted);
            Assert.Equal(frame, clock.Time); // the frame gets its own time back
            worst = MathF.Max(worst, (predicted.Origin - truth[(int)seq].Origin).Length());
        }
        return worst;
    }

    /// <summary>
    /// The server runs with <paramref name="serverCvars"/>, then a client whose own settings have the three extra moves
    /// off predicts the same commands, with the server's settings as the network carries them or without.
    /// </summary>
    private float WorstErrorWithServerSettings(PredictedState start, InputCommand[] commands, bool sent,
        params (string, string)[] serverCvars)
    {
        VortexArena.Common.GameInit.Boot(new EngineServices(new VortexArena.Engine.Collision.CollisionWorld()));
        MutatorActivation.DeactivateAll();
        MovementMutatorBlock.Reset();
        Boot(new RemoteClock());
        foreach ((string name, string value) in serverCvars)
            _cvars.Set(name, value);
        foreach (MutatorBase mutator in Mutators.All)
            if (mutator is WalljumpMutator or DodgingMutator or MultijumpMutator && mutator.IsEnabled)
                MutatorActivation.Add(mutator);
        try
        {
            return WorstError(start, commands, history: true, serverDone: () =>
            {
                var message = new BitWriter();
                Span<float> values = stackalloc float[MovementMutatorBlock.Count];
                MovementMutatorBlock.Capture(values);
                MovementMutatorBlock.Write(message, values);
                foreach ((string name, _) in serverCvars)
                    _cvars.Set(name, name == "sv_track_canjump" ? "1" : "0");
                MovementMutatorBlock.Reset();
                if (!sent)
                    return;
                var reader = new BitReader(message.WrittenSpan);
                values.Clear();
                Assert.True(MovementMutatorBlock.TryRead(ref reader, values));
                MovementMutatorBlock.Apply(values);
            });
        }
        finally
        {
            MovementMutatorBlock.Reset();
            DodgingMutator.TimeoutProvider = null;
            MultijumpMutator.ClientMultijumpProvider = null;
            DodgingMutator.ClientDodgingProvider = null;
        }
    }

    [Fact]
    public void AWallJump_IsPredictedWithTheServersSettings()
    {
        InputCommand[] commands = Run(160, i => i % 12 < 4);
        (string, string)[] server = [("g_walljump", "1"), ("g_walljump_force", "500"), ("g_walljump_velocity_z_factor", "0.5")];
        Assert.InRange(WorstErrorWithServerSettings(OnFloor(180), commands, sent: true, server), 0f, 0.01f);
        Assert.True(WorstErrorWithServerSettings(OnFloor(180), commands, sent: false, server) > 1f);
    }

    private static NetEntityState Other(Vector3 origin, NetEntityFlags flags = 0) => new()
    {
        Kind = NetEntityKind.Player, Origin = origin, Flags = flags,
    };

    [Theory]
    [InlineData("0", true)]
    [InlineData("1", false)]
    public void WithoutSoftCollision_AnotherPlayerStopsThePrediction(string soft, bool stops)
    {
        var services = new EngineServices(MovementFloor());
        Api.Services = services;
        services.Cvars.Set("sv_player_softcollision", soft);
        var step = new ReplayStep(null, history: false);
        var others = new RemotePlayerCollision(services.Entities, step.Body.Carrier);
        var states = new Dictionary<int, NetEntityState> { [1] = Other(new(0, 0, 24.03f)), [2] = Other(new(200, 0, 24.03f)) };

        Assert.Equal(stops, others.Sync(states, ownId: 1, playing: true));
        Assert.Null(others.Of(1)); // never the player this client moves
        float stopped = Walk(step);
        if (stops)
            Assert.InRange(stopped, 160f, 168.1f); // two bodies 32 wide, side by side
        else
            Assert.True(stopped > 300f, $"stopped at {stopped}");

        // Dead, or watched by a spectator: nobody in the way.
        states[2] = Other(new(200, 0, 24.03f), NetEntityFlags.Dead);
        Assert.Equal(stops, others.Sync(states, 1, playing: true));
        Assert.True(Walk(step) > 300f);
        states[2] = Other(new(200, 0, 24.03f)) with { Alpha = NetEntityState.HiddenAlpha }; // invisible, still solid
        Assert.Equal(stops, others.Sync(states, 1, playing: true));
        Assert.Equal(stops, others.Of(2) is not null);
        others.Sync(states, 1, playing: false);
        Assert.Null(others.Of(2));
        Assert.True(Walk(step) > 300f);
    }

    /// <summary>Two seconds of running along x from the origin. Returns where it ended.</summary>
    private static float Walk(ReplayStep step)
    {
        PredictedState s = OnFloor(0);
        PlayerState vars = default;
        foreach (InputCommand cmd in Run(144, _ => false))
            step.Step(ref s, in cmd, in vars);
        return s.Origin.X;
    }

    private static VortexArena.Engine.Collision.CollisionWorld MovementFloor()
    {
        var world = new VortexArena.Engine.Collision.CollisionWorld();
        world.AddBrush(VortexArena.Engine.Collision.Brush.FromBox(new Vector3(-4096f, -4096f, -64f), new Vector3(4096f, 4096f, 0f),
            VortexArena.Engine.Collision.SuperContents.Solid));
        world.BuildGrid();
        return world;
    }

    [Fact]
    public void AMultijump_IsPredictedWithTheServersSettings()
    {
        MultijumpMutator.ClientMultijumpProvider = null;
        InputCommand[] commands = Run(160, i => i % 20 < 4);
        (string, string)[] server = [("g_multijump", "2"), ("g_multijump_add", "1"), ("g_multijump_speed", "-999999"), ("g_multijump_client", "1")];
        Assert.InRange(WorstErrorWithServerSettings(OnFloor(-4000), commands, sent: true, server), 0f, 0.01f);
        Assert.True(WorstErrorWithServerSettings(OnFloor(-4000), commands, sent: false, server) > 1f);
    }

    [Fact]
    public void ADodge_IsPredictedWithTheServersSettings()
    {
        DodgingMutator.TimeoutProvider = _ => 0.2f;
        // Right, released, right again: a double tap, twice.
        InputCommand[] commands = Run(160, _ => false, forward: 0f);
        for (int i = 0; i < commands.Length; i++)
            commands[i].Side = i % 80 is >= 10 and < 14 or >= 18 and < 24 ? 1f : 0f;
        (string, string)[] server = [("g_dodging", "1"), ("sv_dodging_horiz_force_slowest", "700"), ("sv_dodging_up_speed", "300"), ("sv_dodging_maxspeed", "450")];
        Assert.InRange(WorstErrorWithServerSettings(OnFloor(-4000), commands, sent: true, server), 0f, 0.01f);
        DodgingMutator.TimeoutProvider = _ => 0.2f;
        Assert.True(WorstErrorWithServerSettings(OnFloor(-4000), commands, sent: false, server) > 1f);
    }

    [Fact]
    public void TheServersMovementSettings_EndWithTheConnection()
    {
        VortexArena.Common.GameInit.Boot(new EngineServices(new VortexArena.Engine.Collision.CollisionWorld()));
        MutatorActivation.DeactivateAll();
        Span<float> values = stackalloc float[MovementMutatorBlock.Count];
        values[0] = 1f;
        values[1] = 5000f;
        MovementMutatorBlock.Apply(values);
        WalljumpMutator wall = Mutators.All.OfType<WalljumpMutator>().Single();
        Assert.True(wall.Added);
        Assert.Equal(5000f, wall.WallForce);
        Assert.Equal("", Api.Cvars.GetString("g_walljump_force") ?? "");

        MovementMutatorBlock.Reset();
        Assert.False(wall.Added);
        Assert.Equal(new WalljumpMutator().WallForce, wall.WallForce);
        Assert.Equal(0, MutatorHooks.PlayerJump.Count);
    }

    [Fact]
    public void AShortOrBrokenMovementSettingsMessage_IsRefused()
    {
        Span<float> values = stackalloc float[MovementMutatorBlock.Count];
        var message = new BitWriter();
        MovementMutatorBlock.Write(message, values);
        var cut = new BitReader(message.WrittenSpan[..^2]);
        Assert.False(MovementMutatorBlock.TryRead(ref cut, values));
        values.Clear();
        values[3] = float.NaN;
        message.Reset();
        MovementMutatorBlock.Write(message, values);
        var broken = new BitReader(message.WrittenSpan);
        Assert.False(MovementMutatorBlock.TryRead(ref broken, values));
    }

    private static InputCommand[] Run(int count, Func<int, bool> jump, float forward = 1f)
    {
        var all = new InputCommand[count];
        for (int i = 0; i < count; i++)
        {
            all[i] = new InputCommand { Forward = forward, DeltaTime = Dt };
            if (jump(i))
                all[i].Buttons |= (int)InputButtons.Jump;
        }
        return all;
    }

    private static PredictedState OnFloor(float x) => new() { Origin = new Vector3(x, 0, 24.03f), OnGround = true };

    [Fact]
    public void AJumpPressedInARepeatedCommand_IsPredicted()
    {
        _cvars.Set("sv_track_canjump", "1"); // one press for every jump, as in the Quake physics
        InputCommand[] commands = Run(200, i => i % 70 is >= 20 and < 40);
        Assert.True(WorstError(OnFloor(-4000), commands, history: false) > 1f); // the press looked held already
        Assert.InRange(WorstError(OnFloor(-4000), commands, history: true), 0f, 0.01f);
    }

    [Fact]
    public void AWallJump_IsPredictedOncePerDelay()
    {
        _cvars.Set("g_walljump", "1");
        _cvars.Set("g_walljump_delay", "1");
        var mutator = new WalljumpMutator();
        // Against the wall, tapping jump: the first jump leaves the ground, the next tap bounces, later ones wait.
        InputCommand[] commands = Run(160, i => i % 12 < 4);
        Boot(new RemoteClock());
        mutator.Hook();
        PredictedState start = OnFloor(180);
        Assert.InRange(WorstError(start, commands, history: true), 0f, 0.01f);
        Assert.True(WorstError(start, commands, history: false) > 1f);
    }

    [Fact]
    public void ARepeatedCommand_RunsAtItsFirstTime()
    {
        var clock = new RemoteClock();
        var body = new Entity();
        var history = new PredictedBodyHistory(body, clock);
        for (uint seq = 1; seq <= 3; seq++)
        {
            clock.Time = 10f + seq;
            history.Begin(seq);
            body.LastGroundTime = clock.Time;
            history.End(seq);
        }
        clock.Time = 20f;
        history.Begin(2);
        Assert.Equal(12f, clock.Time);
        Assert.Equal(11f, body.LastGroundTime);
        history.End(2);
        Assert.Equal(20f, clock.Time);
    }

    [Fact]
    public void AServerThatStartsAgain_LeavesNoTimerInTheFuture()
    {
        var clock = new RemoteClock { Time = 900f };
        var body = new Entity();
        var history = new PredictedBodyHistory(body, clock);
        history.Begin(1);
        body.LastWallJumpTime = clock.Time;
        history.End(1);
        clock.Time = 2f;
        history.Begin(2);
        Assert.Equal(0f, body.LastWallJumpTime);
    }
}

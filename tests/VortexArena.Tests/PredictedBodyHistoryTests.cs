using System;
using System.Collections.Generic;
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
    private float WorstError(PredictedState start, InputCommand[] commands, bool history)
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

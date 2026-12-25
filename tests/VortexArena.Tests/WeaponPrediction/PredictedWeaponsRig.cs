using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using VortexArena.Server;
using VortexArena.Tests.Camera;

namespace VortexArena.Tests.WeaponPrediction;

/// <summary>
/// A real server world and one predicting client in the same process, with a delay between them. The client issues
/// a command per rendered frame, moves and shoots at once, and compares notes when the server's answer arrives,
/// the way ClientNet and ServerNet do it. Both sides exchange commands and weapon states through their wire form.
/// </summary>
internal sealed class PredictedWeaponsRig
{
    private readonly record struct Answer(double Arrives, uint Acked, PredictedState Body, byte[] Weapons, OwnerInventory Inventory);

    private readonly Queue<(double Arrives, InputCommand Command)> _toServer = new();
    private readonly Queue<Answer> _toClient = new();
    private readonly List<IMovementInput> _batch = new();
    private readonly PlayerPhysicsStep _movement;
    private readonly Random _jitter = new(1234);
    private double _serverTimeOwed;
    private double _now;
    private uint _acked;
    private PredictedState _body;

    public GameWorld World { get; }
    /// <summary>The player as the server knows them.</summary>
    public Player Shooter { get; }
    public WeaponPredictor Client { get; }
    public PredictionBuffer Inputs { get; } = new();
    public EngineServices ClientWorld { get; }

    /// <summary>One way, in seconds.</summary>
    public double Latency { get; init; }
    public double Jitter { get; init; }
    /// <summary>The share of commands that never arrive. The game repeats commands, so there this is rare.</summary>
    public double Loss { get; set; }
    /// <summary>Commands the client issues per second.</summary>
    public double FrameRate { get; init; } = 144;
    /// <summary>How much time each command claims to cover, relative to the time that passed.</summary>
    public float TimeClaimed { get; init; } = 1f;
    public float Yaw { get; set; }
    public float Pitch { get; set; }

    /// <summary>Called on the server after each tick, before the answer is sent.</summary>
    public Action? ServerTicked { get; set; }

    /// <summary>The other players in the client's world, updated by hand (<see cref="ShowToClient"/>).</summary>
    public RemotePlayerStandIns Others { get; }

    public double Now => _now;

    public static CollisionWorld Arena()
    {
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new Vector3(-4096f, -4096f, -64f), new Vector3(4096f, 4096f, 0f), SuperContents.Solid));
        world.AddBrush(Brush.FromBox(new Vector3(2000f, -4096f, 0f), new Vector3(2064f, 4096f, 1024f), SuperContents.Solid));
        world.BuildGrid();
        return world;
    }

    public PredictedWeaponsRig(Action<ICvarService>? settings = null)
    {
        CollisionWorld map = Arena();
        World = new GameWorld(map, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 32f)),
            new("info_player_deathmatch", new Vector3(-1000f, 0f, 32f)),
        });
        World.Boot("dm");
        World.Services.Cvars.Set("sv_spectate", "0");
        World.Services.Cvars.Set("g_warmup", "0");
        settings?.Invoke(World.Services.Cvars);
        Weapons.ConfigureAll();

        Shooter = World.Clients.ClientConnect(isBot: false, netName: "shooter").Player;
        World.Clients.Join(Shooter);
        World.InputProvider = _ => new MovementInput { FrameTime = SimulationLoop.TicRate };
        World.TickMovementBatch = p => ReferenceEquals(p, Shooter) ? _batch : null;
        for (int t = 0; t < 72 * 4; t++)
            World.Frame(World.Simulation.TickSeconds);
        World.Services.Entities.SetOrigin(Shooter, new Vector3(0f, 0f, 25f));
        Shooter.Velocity = Vector3.Zero;
        Shooter.SpawnShieldExpire = 0f;

        // The client: the same map, its own settings store holding what the server sent, its own player.
        var store = new CvarService();
        foreach ((string name, string value) in WeaponBalanceBlock.Unpack(WeaponBalanceBlock.Pack(
                     WeaponBalanceBlock.Capture(World.Services.CvarsImpl.Names, World.Services.Cvars)))!)
            store.Set(name, value);
        ClientWorld = EngineServices.ForPrediction(World.Services, [], store);
        var services = new PredictionServices(ClientWorld);
        Client = new WeaponPredictor(new PredictionContext(services) { PlayerCvars = store }, services);
        Others = new RemotePlayerStandIns(ClientWorld.Entities);
        _movement = new PlayerPhysicsStep(new Vector3(-16f, -16f, -24f), new Vector3(16f, 16f, 45f));
        _body = Body(Shooter);
    }

    /// <summary>Put <paramref name="weapon"/> in the shooter's hand with plenty of ammo, and let everyone settle.</summary>
    public void Arm(string weapon, params string[] others)
    {
        Shooter.OwnedWeaponSet.Clear();
        foreach (string name in (string[])[weapon, .. others])
            Inventory.GiveWeapon(Shooter, Weapons.ByName(name) ?? throw new ArgumentException(name));
        foreach (ResourceType ammo in (ResourceType[])[ResourceType.Shells, ResourceType.Bullets, ResourceType.Rockets,
                     ResourceType.Cells])
            Shooter.SetResourceExplicit(ammo, 150f);
        Inventory.SwitchWeapon(Shooter, Weapons.ByName(weapon)!);
        Run(1.5);
    }

    /// <summary>Another player, standing still at <paramref name="origin"/> on the server.</summary>
    public Player AddOther(string name, Vector3 origin)
    {
        Player other = World.Clients.ClientConnect(isBot: false, netName: name).Player;
        World.Clients.Join(other);
        World.Services.Entities.SetOrigin(other, origin);
        other.Velocity = Vector3.Zero;
        other.SpawnShieldExpire = 0f;
        return other;
    }

    /// <summary>Tell the client about these players, the way the game does before each frame's commands.</summary>
    public void ShowToClient(params Player[] others)
    {
        Others.Begin();
        for (int i = 0; i < others.Length; i++)
        {
            Player p = others[i];
            var state = new NetEntityState
            {
                Kind = NetEntityKind.Player, Origin = p.Origin, Velocity = p.Velocity, Colormap = (int)p.Team,
                Flags = (p.IsDead ? NetEntityFlags.Dead : 0) | (p.IsDucked ? NetEntityFlags.Crouched : 0),
            };
            Others.Place(i + 2, state, p.Origin);
        }
        Others.End();
    }

    /// <summary>Let <paramref name="seconds"/> pass with the given buttons held.</summary>
    public void Run(double seconds, InputButtons buttons = 0, int impulse = 0, float forward = 0f)
    {
        double end = _now + seconds;
        while (_now < end)
        {
            Frame(buttons, impulse, forward);
            impulse = 0;
        }
    }

    /// <summary>One rendered frame of the client, with the server ticks and packets that fall into it.</summary>
    public void Frame(InputButtons buttons = 0, int impulse = 0, float forward = 0f)
    {
        double dt = 1.0 / FrameRate * (0.8 + 0.4 * _jitter.NextDouble());
        _now += dt;
        ServeUntil(dt);
        while (_toClient.TryPeek(out Answer answer) && answer.Arrives <= _now)
        {
            _toClient.Dequeue();
            var state = new OwnerWeaponState();
            var reader = new BitReader(answer.Weapons);
            state.Read(ref reader);
            if (reader.BadRead)
                throw new InvalidOperationException("the weapon state was cut short");
            state.SetInventory(answer.Inventory);
            Client.OnServerState(state, answer.Acked, Inputs);
            // Movement is reconciled by its own code in the game. Here the server's body simply replays the rest.
            _body = answer.Body;
            for (uint seq = answer.Acked + 1; seq < Inputs.NextSeq; seq++)
                if (Inputs.TryGet(seq, out InputCommand old))
                    Move(old);
        }

        uint next = Inputs.Push(new InputCommand
        {
            ViewAngles = new Vector3(Pitch, Yaw, 0f), Buttons = (int)buttons, Impulse = impulse, Forward = forward,
            DeltaTime = (float)dt * TimeClaimed,
        });
        Inputs.TryGet(next, out InputCommand command);
        Move(command);
        Client.Step(command, _body, _movement.Carrier);

        var writer = new BitWriter();
        command.Serialize(writer);
        var wire = new BitReader(writer.WrittenSpan);
        double arrives = _now + Latency + Jitter * _jitter.NextDouble();
        if (_jitter.NextDouble() >= Loss)
            _toServer.Enqueue((arrives, InputCommand.Deserialize(ref wire)));
    }

    private void Move(in InputCommand command)
    {
        using (Client.Context.Enter())
            _movement.Step(ref _body, command, default);
    }

    private void ServeUntil(double dt)
    {
        _serverTimeOwed += dt;
        float tick = World.Simulation.TickSeconds;
        while (_serverTimeOwed >= tick)
        {
            _serverTimeOwed -= tick;
            _batch.Clear();
            while (_toServer.TryPeek(out var item) && item.Arrives <= _now - _serverTimeOwed)
            {
                InputCommand c = _toServer.Dequeue().Command;
                _acked = c.Seq;
                InputButtons b = c.TypedButtons;
                _batch.Add(new MovementInput
                {
                    ViewAngles = c.ViewAngles, FrameTime = c.DeltaTime, CommandSeq = c.Seq, Impulse = c.Impulse,
                    MoveValues = new Vector3(c.Forward, c.Side, c.Up) * 360f,
                    ButtonJump = (b & InputButtons.Jump) != 0, ButtonCrouch = (b & InputButtons.Crouch) != 0,
                    ButtonAttack1 = (b & InputButtons.Attack) != 0, ButtonAttack2 = (b & InputButtons.Attack2) != 0,
                });
            }
            World.Frame(tick);
            ServerTicked?.Invoke();
            if (_acked != 0)
                SendAnswer();
        }
    }

    private void SendAnswer()
    {
        var state = new OwnerWeaponState
        {
            PerCommand = Shooter.HasWeaponClock,
            Active = World.WeaponsFollowCommands(Shooter),
            FireForbidden = WeaponFireDriver.WeaponUseForbidden(Shooter),
            Locked = WeaponFireDriver.WeaponLocked(Shooter),
            RateFactor = Weapon.WeaponRateFactor(Shooter),
            SpeedFactor = WeaponFiring.WeaponSpeedFactor(Shooter),
            SpreadKey = Shooter.WeaponSpreadKey,
        };
        state.Capture(Shooter);
        var writer = new BitWriter();
        state.Write(writer);
        _toClient.Enqueue(new Answer(_now + Latency + Jitter * _jitter.NextDouble(), _acked, Body(Shooter),
            writer.WrittenSpan.ToArray(), state.ToInventory()));
    }

    private static PredictedState Body(Player p)
        => new() { Origin = p.Origin, Velocity = p.Velocity, OnGround = p.OnGround, WarpFrame = p.WarpFrame };
}

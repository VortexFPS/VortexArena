using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Gameplay.Scoring;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Each gameplay site that raises a replay <see cref="MatchEvent"/> (<see cref="MatchEvents.Raised"/>) raises the
/// right kind, actor, other, objective, team and detail when the real gametype/item/damage method runs.
/// </summary>
[Collection("GlobalState")]
public sealed class MatchEventRaiseTests : IDisposable
{
    private readonly IEngineServices? _prevServices = Api.Services;
    private readonly IDamageSystem? _prevDamage = Combat.System;

    // The mutator hook chains are static: a mutator another test left active would decide these tests' outcome.
    // Start and end with none active, as the mutator tests do. (Gametypes clean up their own: InvasionVariantsTests.)
    public MatchEventRaiseTests() => MutatorActivation.DeactivateAll();

    public void Dispose()
    {
        MutatorActivation.DeactivateAll();
        Combat.System = _prevDamage!;
        Api.Services = _prevServices!;
    }

    // ---------------------------------------------------------------------------------------------
    //  Harness
    // ---------------------------------------------------------------------------------------------

    /// <summary>Run <paramref name="body"/> with a collecting subscriber; always unsubscribes.</summary>
    private static List<MatchEvent> Capture(Action body)
    {
        var events = new List<MatchEvent>();
        Action<MatchEvent> handler = events.Add;
        MatchEvents.Raised += handler;
        try { body(); }
        finally { MatchEvents.Raised -= handler; }
        return events;
    }

    private static EngineServices Facade()
    {
        var es = new EngineServices(new CollisionWorld());
        Api.Services = es;
        return es;
    }

    private static void SetTime(EngineServices es, float t) =>
        typeof(GameClock).GetProperty(nameof(GameClock.Time))!.SetValue(es.ClockImpl, t);

    private static Player NewPlayer(int team, string name = "", Vector3 origin = default) =>
        new Player { Team = team, Flags = EntFlags.Client, NetName = name, Origin = origin };

    private static Player LivePlayer(int team, string name)
    {
        var p = new Player
        {
            Team = team, Flags = EntFlags.Client, NetName = name, TakeDamage = DamageMode.Yes,
            DeadState = DeadFlag.No, Mins = new Vector3(-16, -16, -24), Maxs = new Vector3(16, 16, 45),
        };
        p.SetResource(ResourceType.Health, 100f);
        p.MaxHealth = 100f;
        return p;
    }

    private static void AssertEvent(MatchEvent e, MatchEventKind kind, Entity? actor, Entity? other = null,
        ObjectiveType obj = ObjectiveType.None, int team = 0, string detail = "")
    {
        Assert.Equal(kind, e.Kind);
        Assert.Same(actor, e.Actor);
        Assert.Same(other, e.Other);
        Assert.Equal(obj, e.Object);
        Assert.Equal(team, e.ObjectTeam);
        Assert.Equal(detail, e.Detail);
    }

    // ---------------------------------------------------------------------------------------------
    //  MatchEvents itself
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void NoSubscriber_NothingThrowsAndNotListening()
    {
        Assert.False(MatchEvents.Listening);
        Facade();
        var p = NewPlayer(Teams.Red);
        MatchEvents.Raise(MatchEventKind.Frag, p, p, detail: "x");
        MatchEvents.Raise(new MatchEvent(MatchEventKind.Item, p));
        MatchEvents.RaiseDeath(p, null, DeathTypes.Fall);
        MatchEvents.RaiseItem(new Entity { ClassName = "item_health_mega" }, p);
        Assert.False(MatchEvents.Listening);

        var events = Capture(() => Assert.True(MatchEvents.Listening));
        Assert.Empty(events);
        Assert.False(MatchEvents.Listening);
    }

    // ---------------------------------------------------------------------------------------------
    //  CTF
    // ---------------------------------------------------------------------------------------------

    private static Ctf TwoFlagCtf(out FlagState red, out FlagState blue)
    {
        var ctf = new Ctf();
        red = ctf.SpawnFlag(Teams.Red, new Vector3(100, 0, 0));
        blue = ctf.SpawnFlag(Teams.Blue, new Vector3(-100, 0, 0));
        ctf.DelayedInit();
        ctf.Activate();
        return ctf;
    }

    [Fact]
    public void Ctf_PickupThenCapture()
    {
        Facade();
        Ctf ctf = TwoFlagCtf(out FlagState redFlag, out FlagState blueFlag);
        try
        {
            var red = NewPlayer(Teams.Red, "r");
            var events = Capture(() =>
            {
                ctf.FlagTouch(blueFlag.Entity!, red);
                ctf.FlagTouch(redFlag.Entity!, red);
            });
            Assert.Equal(1, ctf.GetTeamCaps(Teams.Red));
            Assert.Equal(2, events.Count);
            AssertEvent(events[0], MatchEventKind.ObjectivePickup, red, obj: ObjectiveType.Flag, team: Teams.Blue);
            AssertEvent(events[1], MatchEventKind.ObjectiveScore, red, obj: ObjectiveType.Flag, team: Teams.Blue);
        }
        finally { ctf.Deactivate(); }
    }

    [Fact]
    public void Ctf_DropThenPlayerReturn()
    {
        Facade();
        Ctf ctf = TwoFlagCtf(out _, out FlagState blueFlag);
        try
        {
            var red = NewPlayer(Teams.Red, "r");
            var blue = NewPlayer(Teams.Blue, "b");
            Assert.True(ctf.Pickup(red, blueFlag));
            var events = Capture(() =>
            {
                ctf.DropFlag(red);
                ctf.ReturnFlag(blue, blueFlag);
            });
            Assert.Equal(FlagStatus.AtBase, blueFlag.Status);
            Assert.Equal(2, events.Count);
            AssertEvent(events[0], MatchEventKind.ObjectiveDrop, red, obj: ObjectiveType.Flag, team: Teams.Blue);
            AssertEvent(events[1], MatchEventKind.ObjectiveReturn, blue, obj: ObjectiveType.Flag, team: Teams.Blue);
        }
        finally { ctf.Deactivate(); }
    }

    [Fact]
    public void Ctf_ThrowThenAutoReturn()
    {
        Facade();
        Ctf ctf = TwoFlagCtf(out _, out FlagState blueFlag);
        try
        {
            var red = NewPlayer(Teams.Red, "r");
            Assert.True(ctf.Pickup(red, blueFlag));
            var events = Capture(() =>
            {
                Assert.True(ctf.ThrowFlag(red));
                ctf.AutoReturnFlag(blueFlag);
            });
            Assert.Equal(FlagStatus.AtBase, blueFlag.Status);
            Assert.Equal(2, events.Count);
            AssertEvent(events[0], MatchEventKind.ObjectiveDrop, red, obj: ObjectiveType.Flag, team: Teams.Blue, detail: "throw");
            AssertEvent(events[1], MatchEventKind.ObjectiveReturn, null, obj: ObjectiveType.Flag, team: Teams.Blue, detail: "TIMEOUT");
        }
        finally { ctf.Deactivate(); }
    }

    [Fact]
    public void Ctf_CarrierKill_NamesKillerVictimAndFlagTeam_ThenDrop()
    {
        Facade();
        Ctf ctf = TwoFlagCtf(out _, out FlagState blueFlag);
        try
        {
            var red = NewPlayer(Teams.Red, "r");
            var blue = NewPlayer(Teams.Blue, "b");
            Assert.True(ctf.Pickup(red, blueFlag));
            var events = Capture(() =>
            {
                var ev = new DeathEvent { Victim = red, Attacker = blue, DeathType = DeathTypes.FromWeapon("vortex") };
                Combat.Death.Call(ref ev);
            });
            Assert.Equal(2, events.Count);
            AssertEvent(events[0], MatchEventKind.CarrierKill, blue, red, ObjectiveType.Flag, Teams.Blue);
            AssertEvent(events[1], MatchEventKind.ObjectiveDrop, red, obj: ObjectiveType.Flag, team: Teams.Blue);

            // A suicide carrier is no carrier kill: just the drop.
            Assert.True(ctf.Pickup(blue, ctf.FlagOf(Teams.Red)!));
            var self = Capture(() =>
            {
                var ev = new DeathEvent { Victim = blue, Attacker = blue, DeathType = DeathTypes.Kill };
                Combat.Death.Call(ref ev);
            });
            AssertEvent(Assert.Single(self), MatchEventKind.ObjectiveDrop, blue, obj: ObjectiveType.Flag, team: Teams.Red);
        }
        finally { ctf.Deactivate(); }
    }

    // ---------------------------------------------------------------------------------------------
    //  Key Hunt
    // ---------------------------------------------------------------------------------------------

    private static KeyHunt TwoTeamKeyHunt(out Player red, out Player blue)
    {
        NotificationSystem.WarmupStage = false;
        Api.Cvars.Set("g_keyhunt_teams", "2");
        var kh = new KeyHunt();
        red = NewPlayer(Teams.Red, "r");
        blue = NewPlayer(Teams.Blue, "b", Vector3.UnitX * 64f);
        kh.SetRoster(new[] { red, blue });
        kh.Activate();
        kh.StartRound();
        Assert.Equal(KeyHunt.RoundPhase.InProgress, kh.Phase);
        Assert.Same(red, kh.Keys[Teams.Red].Carrier);
        Assert.Same(blue, kh.Keys[Teams.Blue].Carrier);
        return kh;
    }

    [Fact]
    public void KeyHunt_CarrierKill_Lost_Pickup_Capture()
    {
        bool prevWarmup = NotificationSystem.WarmupStage;
        Facade();
        KeyHunt kh = TwoTeamKeyHunt(out Player red, out Player blue);
        try
        {
            KeyState blueKey = kh.Keys[Teams.Blue];
            var kill = Capture(() =>
            {
                var ev = new DeathEvent { Victim = blue, Attacker = red, DeathType = DeathTypes.FromWeapon("vortex") };
                Combat.Death.Call(ref ev);
            });
            Assert.Equal(2, kill.Count);
            AssertEvent(kill[0], MatchEventKind.CarrierKill, red, blue, ObjectiveType.Key, detail: "1");
            AssertEvent(kill[1], MatchEventKind.ObjectiveDrop, blue, obj: ObjectiveType.Key, team: Teams.Blue, detail: "lost");

            // Red collects the blue key: red now holds every key, close together → capture.
            var cap = Capture(() => kh.CollectKey(red, blueKey));
            Assert.Equal(2, cap.Count);
            AssertEvent(cap[0], MatchEventKind.ObjectivePickup, red, obj: ObjectiveType.Key, team: Teams.Blue);
            AssertEvent(cap[1], MatchEventKind.ObjectiveScore, red, obj: ObjectiveType.Key, team: Teams.Red);
        }
        finally { kh.Deactivate(); NotificationSystem.WarmupStage = prevWarmup; }
    }

    [Fact]
    public void KeyHunt_DropOne_HasNoDetail()
    {
        bool prevWarmup = NotificationSystem.WarmupStage;
        Facade();
        KeyHunt kh = TwoTeamKeyHunt(out Player red, out _);
        try
        {
            var events = Capture(() => Assert.True(kh.DropOneKey(red)));
            AssertEvent(Assert.Single(events), MatchEventKind.ObjectiveDrop, red, obj: ObjectiveType.Key, team: Teams.Red);
        }
        finally { kh.Deactivate(); NotificationSystem.WarmupStage = prevWarmup; }
    }

    [Fact]
    public void KeyHunt_KeyDestroyed_AndPushed()
    {
        bool prevWarmup = NotificationSystem.WarmupStage;
        Facade();
        KeyHunt kh = TwoTeamKeyHunt(out Player red, out Player blue);
        try
        {
            KeyState redKey = kh.Keys[Teams.Red];
            kh.DropAllKeys(red, suicide: true);
            var destroyed = Capture(() => kh.AutoReturnKey(redKey));
            var pd = Assert.Single(destroyed, e => e.Kind == MatchEventKind.PointDestroyed);
            AssertEvent(pd, MatchEventKind.PointDestroyed, red, null, ObjectiveType.Key, Teams.Red, "destroyed");
        }
        finally { kh.Deactivate(); }

        Facade();
        kh = TwoTeamKeyHunt(out red, out blue);
        try
        {
            KeyState redKey = kh.Keys[Teams.Red];
            kh.DropAllKeys(red, suicide: true);
            redKey.Pusher = blue; // what DropAllKeys records when red was pushed within the protect window
            var pushed = Capture(() => kh.AutoReturnKey(redKey));
            var pd = Assert.Single(pushed, e => e.Kind == MatchEventKind.PointDestroyed);
            AssertEvent(pd, MatchEventKind.PointDestroyed, blue, red, ObjectiveType.Key, Teams.Red, "pushed");
        }
        finally { kh.Deactivate(); NotificationSystem.WarmupStage = prevWarmup; }
    }

    // ---------------------------------------------------------------------------------------------
    //  Keepaway / Team Keepaway
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Keepaway_PickupDropAndCarrierKill()
    {
        Facade();
        var ka = new Keepaway();
        ka.Activate();
        try
        {
            var a = NewPlayer(Teams.None, "a");
            var b = NewPlayer(Teams.None, "b");
            var events = Capture(() =>
            {
                Assert.True(ka.PickUp(a));
                ka.Drop();
                Assert.True(ka.PickUp(b));
                var ev = new DeathEvent { Victim = b, Attacker = a, DeathType = DeathTypes.FromWeapon("vortex") };
                Combat.Death.Call(ref ev);
            });
            Assert.Equal(5, events.Count);
            AssertEvent(events[0], MatchEventKind.ObjectivePickup, a, obj: ObjectiveType.Ball);
            AssertEvent(events[1], MatchEventKind.ObjectiveDrop, a, obj: ObjectiveType.Ball);
            AssertEvent(events[2], MatchEventKind.ObjectivePickup, b, obj: ObjectiveType.Ball);
            AssertEvent(events[3], MatchEventKind.CarrierKill, a, b, ObjectiveType.Ball);
            AssertEvent(events[4], MatchEventKind.ObjectiveDrop, b, obj: ObjectiveType.Ball);
        }
        finally { ka.Deactivate(); }
    }

    [Fact]
    public void TeamKeepaway_PickupDropAndCarrierKill()
    {
        Facade();
        var tka = new TeamKeepaway();
        tka.Activate();
        try
        {
            var red = NewPlayer(Teams.Red, "r");
            var blue = NewPlayer(Teams.Blue, "b");
            var events = Capture(() =>
            {
                tka.GiveBall(red);
                tka.DropBall();
                tka.GiveBall(blue);
                var ev = new DeathEvent { Victim = blue, Attacker = red, DeathType = DeathTypes.FromWeapon("vortex") };
                Combat.Death.Call(ref ev);
            });
            Assert.Equal(5, events.Count);
            AssertEvent(events[0], MatchEventKind.ObjectivePickup, red, obj: ObjectiveType.Ball);
            AssertEvent(events[1], MatchEventKind.ObjectiveDrop, red, obj: ObjectiveType.Ball);
            AssertEvent(events[2], MatchEventKind.ObjectivePickup, blue, obj: ObjectiveType.Ball);
            AssertEvent(events[3], MatchEventKind.CarrierKill, red, blue, ObjectiveType.Ball);
            AssertEvent(events[4], MatchEventKind.ObjectiveDrop, blue, obj: ObjectiveType.Ball);
        }
        finally { tka.Deactivate(); }
    }

    // ---------------------------------------------------------------------------------------------
    //  Nexball
    // ---------------------------------------------------------------------------------------------

    private static Nexball NexballWithGoal(int goalTeam, out Entity goal)
    {
        GameScores.ResetTeams();
        var nb = new Nexball();
        Assert.NotNull(nb.SpawnBall(Vector3.Zero));
        goal = nb.SpawnGoal(goalTeam, new Vector3(500, 0, 0))!;
        nb.SpawnGoal(goalTeam == Teams.Blue ? Teams.Red : Teams.Blue, new Vector3(-500, 0, 0));
        nb.Activate();
        return nb;
    }

    [Theory]
    [InlineData(Teams.Blue, MatchEventKind.ObjectiveScore, "")]
    [InlineData(Teams.Red, MatchEventKind.Foul, "own goal")]
    [InlineData(Nexball.GoalFault, MatchEventKind.Foul, "fault")]
    [InlineData(Nexball.GoalOut, MatchEventKind.Foul, "out")]
    public void Nexball_PickupThenGoalKinds(int goalTeam, MatchEventKind kind, string detail)
    {
        Facade();
        Nexball nb = NexballWithGoal(goalTeam, out Entity goal);
        try
        {
            var red = NewPlayer(Teams.Red, "r");
            var events = Capture(() =>
            {
                nb.GiveBall(red);
                nb.GoalTouch(goal);
            });
            Assert.Equal(2, events.Count);
            AssertEvent(events[0], MatchEventKind.ObjectivePickup, red, obj: ObjectiveType.Ball, team: Teams.Red);
            AssertEvent(events[1], kind, red, obj: ObjectiveType.Ball, team: Teams.Red, detail: detail);
        }
        finally { nb.Deactivate(); }
    }

    [Fact]
    public void Nexball_CarrierKill_AndHeldTooLong()
    {
        var es = Facade();
        Nexball nb = NexballWithGoal(Teams.Blue, out _);
        try
        {
            var red = NewPlayer(Teams.Red, "r");
            var blue = NewPlayer(Teams.Blue, "b");
            nb.GiveBall(red);
            var kill = Capture(() =>
            {
                var ev = new DeathEvent { Victim = red, Attacker = blue, DeathType = DeathTypes.FromWeapon("vortex") };
                Combat.Death.Call(ref ev);
            });
            AssertEvent(Assert.Single(kill), MatchEventKind.CarrierKill, blue, red, ObjectiveType.Ball);

            SetTime(es, 10f);
            nb.GiveBall(blue);
            SetTime(es, 10f + 61f); // past g_nexball_basketball_delay_hold_forteam (60)
            var held = Capture(nb.CarryFrame);
            AssertEvent(Assert.Single(held), MatchEventKind.ObjectiveReturn, null, blue, ObjectiveType.Ball, Teams.Blue,
                "held too long");
        }
        finally { nb.Deactivate(); }
    }

    // ---------------------------------------------------------------------------------------------
    //  Domination / Onslaught / Assault
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Domination_CapturePoint()
    {
        Facade();
        var dom = new Domination();
        ControlPoint a = dom.AddControlPoint(new Vector3(100, 0, 0));
        dom.Activate();
        try
        {
            var red = NewPlayer(Teams.Red, "r");
            var events = Capture(() => dom.CapturePoint(red, a));
            AssertEvent(Assert.Single(events), MatchEventKind.PointCaptured, red, obj: ObjectiveType.Point, team: Teams.Red);
        }
        finally { dom.Deactivate(); }
    }

    [Fact]
    public void Onslaught_ControlPointCapturedThenDestroyed()
    {
        Facade();
        Combat.System = new DamageSystem();
        var ons = new Onslaught();
        Onslaught.OnsNode gen = ons.AddGenerator(Teams.Red);
        Onslaught.OnsNode cp = ons.AddControlPoint(1);
        ons.Link(gen, cp);
        ons.UpdateLinks();
        ons.Activate();
        try
        {
            var red = NewPlayer(Teams.Red, "r");
            var blue = NewPlayer(Teams.Blue, "b");
            Entity cpEnt = ons.CpCombat.SpawnControlPoint(1, new Vector3(100, 0, 0))!;
            ons.CpCombat.ControlPointTouch(cpEnt, red);
            Entity icon = ons.CpCombat.IconFor(1)!;

            var built = Capture(() =>
            {
                for (int i = 0; i < 200 && !icon.GtIconBuilt; i++)
                    ons.CpCombat.IconBuildThink(icon);
            });
            Assert.True(cp.Captured);
            AssertEvent(Assert.Single(built), MatchEventKind.PointCaptured, red, obj: ObjectiveType.Point, team: Teams.Red);

            cp.Shielded = false;
            var destroyed = Capture(() =>
                Combat.Damage(icon, null, blue, icon.GtObjHealth + 1f, DeathTypes.Generic, icon.Origin, Vector3.Zero));
            Assert.Null(ons.CpCombat.IconFor(1));
            AssertEvent(Assert.Single(destroyed), MatchEventKind.PointDestroyed, blue, obj: ObjectiveType.Point, team: Teams.Red);
        }
        finally { ons.Deactivate(); }
    }

    [Fact]
    public void Onslaught_GeneratorDestroyed()
    {
        Facade();
        Combat.System = new DamageSystem();
        var ons = new Onslaught();
        ons.AddGenerator(Teams.Red);
        Onslaught.OnsNode blueGen = ons.AddGenerator(Teams.Blue);
        ons.UpdateLinks();
        ons.Activate();
        try
        {
            ons.Handler!.CanRoundStart = () => true;
            ons.Handler.Init(0f, 0f, 0f);
            ons.Handler.Tick();
            ons.Handler.Tick();
            Assert.True(ons.Handler.IsRoundStarted);
            Entity genEnt = ons.CpCombat.SpawnGenerator(Teams.Blue, new Vector3(-500, 0, 0))!;
            blueGen.Shielded = false;

            var red = NewPlayer(Teams.Red, "r");
            var events = Capture(() =>
                Combat.Damage(genEnt, null, red, 99999f, DeathTypes.Generic, genEnt.Origin, Vector3.Zero));
            Assert.True(blueGen.Gen!.Destroyed);
            var e = Assert.Single(events, x => x.Kind == MatchEventKind.PointDestroyed);
            AssertEvent(e, MatchEventKind.PointDestroyed, red, obj: ObjectiveType.Generator, team: Teams.Blue);
        }
        finally { ons.Deactivate(); }
    }

    [Fact]
    public void Assault_ObjectiveDestroyed_CreditsActorAndDefenderTeam()
    {
        Facade();
        var asl = new Assault();
        Assault.Objective core1 = asl.AddObjective("core1", "core2");
        Assault.Objective core2 = asl.AddObjective("core2");
        Assault.Decreaser dec = asl.AddDecreaser("core1", 100f, "dec1");
        asl.Activate();
        try
        {
            asl.ActivateObjective(core1);
            var red = NewPlayer(asl.AttackerTeam, "r");
            var events = Capture(() => asl.DecreaseObjective(dec, asl.AttackerTeam, red));
            AssertEvent(Assert.Single(events), MatchEventKind.PointDestroyed, red, obj: ObjectiveType.Target,
                team: asl.DefenderTeam, detail: "core1");
            Assert.True(core2.Health > 0f);

            // A decreaser for the defenders' team does nothing (and raises nothing).
            Assault.Decreaser dec2 = asl.AddDecreaser("core2", 100f, "dec2");
            Assert.Empty(Capture(() => asl.DecreaseObjective(dec2, asl.DefenderTeam, red)));
        }
        finally { asl.Deactivate(); }
    }

    // ---------------------------------------------------------------------------------------------
    //  Freeze Tag / LMS
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void FreezeTag_ReviveByTeammate_NamesReviver()
    {
        Facade();
        GameScores.RegisterAll();
        var ft = new FreezeTag();
        Player frozen = NewPlayer(Teams.Red, "f");
        Player reviver = NewPlayer(Teams.Red, "r");
        ft.Freeze(frozen, attacker: null);
        ft.SetRoster(new[] { frozen, reviver });
        var events = Capture(() =>
        {
            for (int i = 0; i < 10 && ft.IsFrozen(frozen); i++)
                ft.ReviveTick(0.5f);
        });
        Assert.False(ft.IsFrozen(frozen));
        AssertEvent(Assert.Single(events), MatchEventKind.Revive, frozen, reviver);
    }

    [Fact]
    public void FreezeTag_AutoRevive()
    {
        var es = Facade();
        GameScores.RegisterAll();
        Api.Cvars.Set("g_freezetag_revive_auto", "1");
        Api.Cvars.Set("g_freezetag_frozen_maxtime", "2");
        var ft = new FreezeTag();
        Player frozen = NewPlayer(Teams.Red, "f");
        SetTime(es, 5f);
        ft.Freeze(frozen, attacker: null);
        ft.SetRoster(new[] { frozen });
        SetTime(es, 8f);
        var events = Capture(() => ft.ReviveTick(0.1f));
        Assert.False(ft.IsFrozen(frozen));
        AssertEvent(Assert.Single(events), MatchEventKind.Revive, frozen, detail: "auto");
    }

    [Fact]
    public void FreezeTag_FallAndNadeRevive()
    {
        var es = Facade();
        GameScores.RegisterAll();
        Api.Cvars.Set("g_frozen_revive_falldamage", "50");
        Api.Cvars.Set("g_freezetag_revive_nade", "1");
        SetTime(es, 5f);
        var ft = new FreezeTag();
        ft.Activate();
        try
        {
            Player p = NewPlayer(Teams.Red, "p");
            ft.SetRoster(new[] { p });
            ft.Freeze(p, attacker: null);
            var fall = Capture(() =>
            {
                var a = new MutatorHooks.DamageCalculateArgs(null, null, p, DeathTypes.Fall, 80f, 0f, Vector3.Zero, null);
                MutatorHooks.DamageCalculate.Call(ref a);
            });
            Assert.False(ft.IsFrozen(p));
            AssertEvent(Assert.Single(fall), MatchEventKind.Revive, p, detail: "fall");

            ft.Freeze(p, attacker: null);
            var nade = new Entity { NadeTossTime = 5f };
            var self = Capture(() =>
            {
                var a = new MutatorHooks.DamageCalculateArgs(nade, p, p, VortexArena.Common.Gameplay.Nades.NadeDeathTypes.Nade, 50f, 0f, Vector3.Zero, null);
                MutatorHooks.DamageCalculate.Call(ref a);
            });
            Assert.False(ft.IsFrozen(p));
            AssertEvent(Assert.Single(self), MatchEventKind.Revive, p, detail: "nade");
        }
        finally { ft.Deactivate(); }
    }

    [Fact]
    public void Lms_LastLifeLost_Eliminates()
    {
        Facade();
        var lms = new LastManStanding { GameStartTime = -1f };
        lms.Activate();
        try
        {
            var a = NewPlayer(Teams.None, "a");
            var b = NewPlayer(Teams.None, "b");
            lms.GetState(a).Lives = 2;
            lms.GetState(b).Lives = 5;
            var first = Capture(() =>
            {
                var ev = new DeathEvent { Victim = a, Attacker = b, DeathType = DeathTypes.FromWeapon("vortex") };
                Combat.Death.Call(ref ev);
            });
            Assert.DoesNotContain(first, e => e.Kind == MatchEventKind.Eliminated);
            var last = Capture(() =>
            {
                var ev = new DeathEvent { Victim = a, Attacker = b, DeathType = DeathTypes.FromWeapon("vortex") };
                Combat.Death.Call(ref ev);
            });
            AssertEvent(Assert.Single(last, e => e.Kind == MatchEventKind.Eliminated), MatchEventKind.Eliminated, a);
        }
        finally { lms.Deactivate(); }
    }

    // ---------------------------------------------------------------------------------------------
    //  Race / CTS
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("", MatchEventKind.RaceFinish, "12.500")]
    [InlineData("uid-racer", MatchEventKind.RaceRecord, "12.500 1")]
    public void Race_LapRaisesFinishOrRecord(string uid, MatchEventKind kind, string detail)
    {
        var es = Facade();
        RaceRecords.Clear();
        Api.Cvars.Set("mapname", "matchevent-race-test");
        Api.Cvars.Set("g_race_qualifying", "1");
        Api.Cvars.Set("g_race_teams", "0");
        var race = new Race();
        race.Activate();
        try
        {
            var p = NewPlayer(Teams.None, "racer");
            p.PersistentId = uid;
            race.AddPlayer(p);
            SetTime(es, 1f); race.CrossCheckpoint(p, 0, true);
            var events = Capture(() => { SetTime(es, 13.5f); race.CrossCheckpoint(p, 0, true); });
            AssertEvent(Assert.Single(events), kind, p, detail: detail);
        }
        finally { race.Deactivate(); RaceRecords.Clear(); }
    }

    [Theory]
    [InlineData("", MatchEventKind.RaceFinish, "12.500")]
    [InlineData("uid-runner", MatchEventKind.RaceRecord, "12.500 1")]
    public void Cts_RunRaisesFinishOrRecord(string uid, MatchEventKind kind, string detail)
    {
        var es = Facade();
        RaceRecords.Clear();
        Api.Cvars.Set("mapname", "matchevent-cts-test");
        var cts = new Cts();
        cts.Activate();
        try
        {
            var p = NewPlayer(Teams.None, "runner");
            p.PersistentId = uid;
            cts.AddPlayer(p);
            SetTime(es, 10f);
            cts.StartTimer(p);
            var events = Capture(() => { SetTime(es, 22.5f); Assert.Equal(12.5f, cts.FinishStage(p), 3); });
            AssertEvent(Assert.Single(events), kind, p, detail: detail);
        }
        finally { cts.Deactivate(); RaceRecords.Clear(); }
    }

    // ---------------------------------------------------------------------------------------------
    //  Items / buffs
    // ---------------------------------------------------------------------------------------------

    private sealed class ItemFacade : IEngineServices
    {
        public EngineServices Inner { get; } = new(new CollisionWorld());
        public MutableClock GameClock { get; } = new() { FrameTime = 1f / 60f };
        public ITraceService Trace => Inner.Trace;
        public IEntityService Entities => Inner.Entities;
        public ICvarService Cvars => Inner.Cvars;
        public ISoundService Sound => Inner.Sound;
        public IModelService Models => Inner.Models;
        public IGameClock Clock => GameClock;
    }

    private static ItemFacade BootItems(params (string name, string value)[] cvars)
    {
        var f = new ItemFacade();
        Api.Services = f;
        GameRegistries.Reset();
        StatusEffectsCatalog.RegisterAll();
        GameRegistries.Bootstrap();
        Combat.System = new DamageSystem();
        Movement.System = new PlayerPhysics();
        ItemSpawnFuncs.Register();
        void S(string n, string v) => f.Cvars.Set(n, v);
        S("g_pickup_items", "1");
        S("g_powerups", "1");
        S("g_powerups_strength", "1"); S("g_powerups_shield", "1"); S("g_powerups_speed", "1");
        S("g_powerups_stack", "0");
        S("g_weapon_stay", "0");
        S("g_balance_powerup_strength_time", "30");
        S("g_balance_powerup_invincible_time", "30");
        S("g_pickup_healthbig", "25"); S("g_pickup_healthbig_max", "200");
        S("g_pickup_healthmega", "100"); S("g_pickup_healthmega_max", "200");
        S("g_pickup_armormega", "100"); S("g_pickup_armormega_max", "200");
        S("g_balance_health_limit", "200"); S("g_balance_armor_limit", "200");
        foreach (var (n, v) in cvars) S(n, v);
        return f;
    }

    private static Player ItemPlayer() => new()
    {
        Flags = EntFlags.Client, CanPickupItems = true, DeadState = DeadFlag.No, Health = 50f,
        Origin = Vector3.Zero, Mins = new Vector3(-16, -16, -24), Maxs = new Vector3(16, 16, 45),
    };

    private static List<MatchEvent> TouchItem(string className, Player p)
    {
        var item = Api.Services!.Entities.Spawn();
        item.Origin = Vector3.Zero;
        Assert.True(SpawnFuncs.TrySpawn(className, item), className);
        Assert.NotNull(item.Touch);
        if (!item.ItemAvailable)
            ItemPickupRules.Show(item, 1); // powerups and superweapons start hidden until their first spawn
        return Capture(() => item.Touch!(item, p));
    }

    [Theory]
    [InlineData("item_health_mega", "health_mega")]
    [InlineData("item_armor_mega", "armor_mega")]
    [InlineData("item_armor_large", "armor_mega")]
    [InlineData("item_strength", "strength")]
    [InlineData("item_shield", "shield")]
    public void Item_NamedPickupsRaise(string className, string detail)
    {
        BootItems();
        var p = ItemPlayer();
        var events = TouchItem(className, p);
        AssertEvent(Assert.Single(events), MatchEventKind.Item, p, detail: detail);
    }

    [Fact]
    public void Item_SuperweaponPickupRaises_OrdinaryHealthDoesNot()
    {
        BootItems();
        var p = ItemPlayer();
        Assert.Empty(TouchItem("item_health_big", p));

        Weapon sw = Weapons.All.First(w => w.IsSuperWeapon);
        var events = TouchItem("weapon_" + sw.NetName, ItemPlayer());
        var e = Assert.Single(events);
        Assert.Equal(MatchEventKind.Item, e.Kind);
        Assert.Equal("superweapon:" + sw.NetName, e.Detail);
    }

    [Fact]
    public void Buff_PickupRaisesShortBuffName()
    {
        var f = BootItems(("g_buffs", "1"), ("g_buffs_resistance", "1"));
        MutatorActivation.Apply();
        try
        {
            var buff = Api.Entities.Spawn();
            buff.Origin = Vector3.Zero;
            Assert.True(SpawnFuncs.TrySpawn("item_buff_resistance", buff));
            f.GameClock.Time = buff.NextThink;
            buff.Think!(buff);
            var p = ItemPlayer();
            var events = Capture(() => buff.Touch!(buff, p));
            Assert.True(StatusEffectsCatalog.Has(p, StatusEffectsCatalog.ByName("buff_resistance")!));
            // The replay UI reads "buff:<short name>" (ReplayEventText: "buff_" + short → the icon).
            AssertEvent(Assert.Single(events), MatchEventKind.Item, p, detail: "buff:resistance");
        }
        finally { MutatorActivation.DeactivateAll(); }
    }

    // ---------------------------------------------------------------------------------------------
    //  DamageSystem: frag vs death
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Damage_KillByOtherPlayer_IsFragWithWeapon()
    {
        Facade();
        Combat.System = new DamageSystem();
        var victim = LivePlayer(Teams.Red, "v");
        var killer = LivePlayer(Teams.Blue, "k");
        var events = Capture(() =>
            Combat.Damage(victim, killer, killer, 10000f, DeathTypes.FromWeapon("vortex"), victim.Origin, Vector3.Zero));
        Assert.True(victim.IsDead);
        AssertEvent(Assert.Single(events), MatchEventKind.Frag, killer, victim, detail: "vortex");
    }

    [Fact]
    public void Damage_SuicideAndWorldDeath_AreDeaths()
    {
        Facade();
        Combat.System = new DamageSystem();
        var self = LivePlayer(Teams.Red, "s");
        var suicide = Capture(() =>
            Combat.Damage(self, null, self, 10000f, DeathTypes.Kill, self.Origin, Vector3.Zero));
        Assert.True(self.IsDead);
        AssertEvent(Assert.Single(suicide), MatchEventKind.Death, self, detail: DeathTypes.Kill);

        var faller = LivePlayer(Teams.Red, "f");
        var world = Capture(() =>
            Combat.Damage(faller, null, null, 10000f, DeathTypes.Fall, faller.Origin, Vector3.Zero));
        Assert.True(faller.IsDead);
        AssertEvent(Assert.Single(world), MatchEventKind.Death, faller, detail: DeathTypes.Fall);
    }

    // ---- players joining and leaving (2026-12-21) ----

    private static VortexArena.Server.GameWorld BootWorld(string gametype, Action<VortexArena.Engine.Simulation.CvarService>? cvars = null)
    {
        var world = new VortexArena.Server.GameWorld(new CollisionWorld(),
        [
            new VortexArena.Server.EntityDict("worldspawn"),
            new VortexArena.Server.EntityDict("info_player_deathmatch", new Vector3(0, 0, 64)),
            new VortexArena.Server.EntityDict("info_player_deathmatch", new Vector3(256, 0, 64)),
        ]);
        world.Boot(gametype, applyStartupOverrides: c =>
        {
            c.Set("g_warmup", "0");
            c.Set("g_start_delay", "0");
            cvars?.Invoke(c);
        });
        return world;
    }

    [Fact]
    public void Join_And_Leave_In_A_Team_Game_Name_The_Player_And_Team()
    {
        var previous = Api.Services;
        var world = BootWorld("tdm", c => c.Set("g_tdm_teams_override", "2"));
        try
        {
            Player p = world.Clients.ClientConnect(netName: "^1Lion").Player;
            for (int i = 0; i < 80; i++) world.Frame(1f / 64f);
            List<MatchEvent> joined = Capture(() => world.Commands.Execute("join", isServerConsole: false, caller: p));
            MatchEvent j = Assert.Single(joined, e => e.Kind == MatchEventKind.PlayerJoin);
            Assert.Same(p, j.Actor);
            Assert.Equal((int)p.Team, j.ObjectTeam);
            Assert.NotEqual(0, j.ObjectTeam);
            Assert.Equal("^1Lion", j.Detail);

            int other = p.Team == Teams.Red ? Teams.Blue : Teams.Red;
            List<MatchEvent> switched = Capture(() => world.Teamplay.SetTeam(p, other));
            MatchEvent s = Assert.Single(switched, e => e.Kind == MatchEventKind.PlayerJoin);
            Assert.Equal(other, s.ObjectTeam);
            Assert.Equal("switch ^1Lion", s.Detail);

            List<MatchEvent> left = Capture(() => world.Clients.ClientDisconnect(p));
            MatchEvent l = Assert.Single(left, e => e.Kind == MatchEventKind.PlayerLeave);
            Assert.Same(p, l.Actor);
            Assert.Equal(other, l.ObjectTeam);
            Assert.Equal("^1Lion", l.Detail);
        }
        finally
        {
            world.Shutdown();
            Api.Services = previous;
        }
    }

    [Fact]
    public void Join_In_Ffa_Has_No_Team()
    {
        var previous = Api.Services;
        var world = BootWorld("dm");
        try
        {
            Player p = world.Clients.ClientConnect(netName: "Toxic").Player;
            for (int i = 0; i < 80; i++) world.Frame(1f / 64f);
            List<MatchEvent> joined = Capture(() => world.Commands.Execute("join", isServerConsole: false, caller: p));
            MatchEvent j = Assert.Single(joined, e => e.Kind == MatchEventKind.PlayerJoin);
            Assert.Equal(0, j.ObjectTeam);
            Assert.Equal("Toxic", j.Detail);
        }
        finally
        {
            world.Shutdown();
            Api.Services = previous;
        }
    }
}

using System.Collections.Generic;
using VortexArena.Common;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Tests for §4.12: the spectate-enemies restriction (an in-game eliminated player may follow only teammates)
/// and the ClanArena no-friendly-fire damage filter (a live player takes no team/self/fall damage).
/// </summary>
[Collection("GlobalState")]
public class SpectatorRulesTests
{
    private static Player NewPlayer(int team) => new Player { Team = team, Flags = EntFlags.Client };

    [Fact]
    public void TeammatesOnly_BlocksEnemyButAllowsTeammate()
    {
        var spec = NewPlayer(Teams.Red);
        var ally = NewPlayer(Teams.Red);
        var enemy = NewPlayer(Teams.Blue);

        // in-game (eliminated, still on a team), teammates-only mode, team game
        Assert.True(SpectatorRules.CanSpectate(spec, ally, spectatorInGame: true, SpectatorRules.SpectateTeammatesOnly, teamGame: true));
        Assert.False(SpectatorRules.CanSpectate(spec, enemy, spectatorInGame: true, SpectatorRules.SpectateTeammatesOnly, teamGame: true));
    }

    [Fact]
    public void Observer_OrAnyoneMode_CanSpectateEnemies()
    {
        var spec = NewPlayer(Teams.Red);
        var enemy = NewPlayer(Teams.Blue);

        // a pure observer (not in-game) may watch anyone even in teammates-only mode
        Assert.True(SpectatorRules.CanSpectate(spec, enemy, spectatorInGame: false, SpectatorRules.SpectateTeammatesOnly, teamGame: true));
        // mode 1 (anyone) lets even an in-game player watch enemies
        Assert.True(SpectatorRules.CanSpectate(spec, enemy, spectatorInGame: true, SpectatorRules.SpectateAnyone, teamGame: true));
    }

    [Fact]
    public void Cycle_SkipsEnemiesWhenRestricted()
    {
        var spec = NewPlayer(Teams.Red);
        var ally1 = NewPlayer(Teams.Red);
        var enemy = NewPlayer(Teams.Blue);
        var ally2 = NewPlayer(Teams.Red);
        var players = new List<Player> { ally1, enemy, ally2 };

        // starting at ally1, the next allowed teammate (skipping the enemy) is ally2
        Player? next = SpectatorRules.CycleSpectatee(spec, players, ally1, spectatorInGame: true,
            SpectatorRules.SpectateTeammatesOnly, teamGame: true, forward: true);
        Assert.Same(ally2, next);
    }

    [Fact]
    public void PreviousWrapsAndSkipsDeadPlayersObserversAndOpponents()
    {
        var spec = NewPlayer(Teams.Red);
        var first = NewPlayer(Teams.Red);
        var last = NewPlayer(Teams.Red);
        var dead = NewPlayer(Teams.Red);
        dead.DeadState = DeadFlag.Dead;
        var observer = NewPlayer(Teams.Red);
        observer.IsObserver = true;
        Player[] players = [spec, first, last, dead, observer, NewPlayer(Teams.Blue)];
        Player? Previous(Player? current) => SpectatorRules.CycleSpectatee(spec, players, current, true,
            SpectatorRules.SpectateTeammatesOnly, teamGame: true, forward: false, skipObservers: true);
        Assert.Same(last, Previous(first));
        Assert.Same(first, Previous(last));
        Assert.Same(last, Previous(null));
        Assert.Same(last, SpectatorRules.CycleSpectatee(spec, [first, last], null, false,
            SpectatorRules.SpectateAnyone, teamGame: false, forward: false));
    }

    [Theory]
    [InlineData(10, 1)]
    [InlineData(12, -1)]
    [InlineData(15, 1)]
    [InlineData(16, -1)]
    [InlineData(18, 1)]
    [InlineData(19, -1)]
    [InlineData(200, 1)]
    [InlineData(209, 1)]
    [InlineData(220, -1)]
    [InlineData(229, -1)]
    [InlineData(11, 0)]
    [InlineData(230, 0)]
    public void WheelImpulseDirection(int impulse, int expected)
        => Assert.Equal(expected, SpectatorRules.FollowStep(impulse));

    [Fact]
    public void ClanArena_NoFriendlyFireOrSelfDamage()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        GameInit.InstallGameplaySystems();
        var ca = new ClanArena();
        ca.Activate();

        var a = NewPlayer(Teams.Red); a.Health = 100; a.MaxHealth = 100; a.TakeDamage = DamageMode.Aim;
        var mate = NewPlayer(Teams.Red); mate.Health = 100; mate.MaxHealth = 100; mate.TakeDamage = DamageMode.Aim;
        var foe = NewPlayer(Teams.Blue); foe.Health = 100; foe.MaxHealth = 100; foe.TakeDamage = DamageMode.Aim;

        // team damage → 0
        Combat.Damage(mate, a, a, 50f, "blaster", mate.Origin, System.Numerics.Vector3.Zero);
        Assert.Equal(100f, mate.Health);
        // self damage → 0
        Combat.Damage(a, a, a, 50f, "blaster", a.Origin, System.Numerics.Vector3.Zero);
        Assert.Equal(100f, a.Health);
        // enemy damage → applies
        Combat.Damage(foe, a, a, 40f, "blaster", foe.Origin, System.Numerics.Vector3.Zero);
        Assert.True(foe.Health < 100f);

        ca.Deactivate();
    }
}

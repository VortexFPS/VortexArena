using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using VortexArena.Server.Bot;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class BotTypingImmunityTests
{
    private sealed class MutableInput : IMovementInput
    {
        public Vector3 ViewAngles { get; set; }
        public Vector3 MoveValues { get; set; }
        public float FrameTime { get; set; } = SimulationLoop.TicRate;
        public bool ButtonJump { get; set; }
        public bool ButtonCrouch { get; set; }
        public bool ButtonAttack1 { get; set; }
        public bool ButtonAttack2 { get; set; }
        public bool ButtonUse { get; set; }
        public bool ButtonHook { get; set; }
        public bool ButtonZoom { get; set; }
        public bool ButtonDrag { get; set; }
        public bool ButtonJetpack { get; set; }
        public bool Typing { get; set; }
        public int Impulse { get; set; }
    }

    private static GameWorld NewFlatWorld()
    {
        var cw = new CollisionWorld();
        cw.AddBrush(Brush.FromBox(new Vector3(-4096f, -4096f, -64f), new Vector3(4096f, 4096f, 0f), SuperContents.Solid));
        var world = new GameWorld(cw);
        world.Boot();
        world.Services.Cvars.Set("g_warmup", "0");
        world.Services.Cvars.Set("bot_typefrag", "0");
        world.Services.Cvars.Set("bot_neural", "0");
        return world;
    }

    [Fact]
    public void ShouldAttack_SparesTypingPlayer_ByDefault_AndAllowsWhenBotTypefragEnabled()
    {
        var world = NewFlatWorld();
        Player bot = world.Clients.ClientConnect(isBot: true, netName: "BotShooter").Player;
        Player human = world.Clients.ClientConnect(isBot: false, netName: "Typist").Player;
        bot.IsObserver = false;
        human.IsObserver = false;
        human.TakeDamage = DamageMode.Aim;
        human.DeadState = DeadFlag.No;

        human.ButtonChat = false;
        Assert.True(BotBrain.ShouldAttack(bot, human));

        human.ButtonChat = true;
        Assert.False(BotBrain.ShouldAttack(bot, human));

        world.Services.Cvars.Set("bot_typefrag", "1");
        Assert.True(BotBrain.ShouldAttack(bot, human));
    }

    [Fact]
    public void Bot_StopsFiringImmediately_IncludingOnThrottledTicks_WhenTargetStartsTyping()
    {
        var world = NewFlatWorld();
        var humanInput = new MutableInput();
        world.InputProvider = _ => humanInput;

        Player human = world.Clients.ClientConnect(isBot: false, netName: "ChatPlayer").Player;
        Player bot = world.Clients.ClientConnect(isBot: true, netName: "HavocBot").Player;
        human.IsObserver = false;
        bot.IsObserver = false;
        human.TakeDamage = DamageMode.Aim;
        bot.TakeDamage = DamageMode.Aim;
        human.DeadState = DeadFlag.No;
        bot.DeadState = DeadFlag.No;
        human.SetResourceExplicit(ResourceType.Health, 500f);
        bot.SetResourceExplicit(ResourceType.Health, 100f);

        Api.Entities.SetOrigin(human, new Vector3(200f, 0f, 24f));
        Api.Entities.SetOrigin(bot, new Vector3(0f, 0f, 24f));
        bot.ViewAngles = new Vector3(0f, 0f, 0f);
        bot.Angles = new Vector3(0f, 0f, 0f);

        var blaster = Weapons.ByName("blaster")!;
        Inventory.GiveWeapon(bot, blaster);
        Inventory.SwitchWeapon(bot, blaster);

        // Wide think interval (0.2s = ~14 ticks) so the tick after acquisition is a throttled repeat tick.
        world.Services.Cvars.Set("bot_ai_thinkinterval", "0.2");
        world.Services.Cvars.Set("skill", "10");

        // Step until the bot acquires the non-typing human and begins firing (ButtonAttack1 == true).
        BotBrain brain = world.Bots.BrainOf(bot)!;
        bool sawFire = false;
        for (int t = 0; t < 60 && !sawFire; t++)
        {
            world.Frame(SimulationLoop.TicRate);
            if (ReferenceEquals(bot.Enemy, human) && (brain.LastInput.ButtonAttack1 || brain.LastInput.ButtonAttack2))
                sawFire = true;
        }
        Assert.True(sawFire, "Expected bot to acquire and fire at non-typing human first");

        // Immediately on the very next tick (still inside the 0.2s think throttle!), the human opens chat!
        humanInput.Typing = true;
        world.Frame(SimulationLoop.TicRate);

        Assert.True(human.ButtonChat);
        Assert.Null(bot.Enemy);
        Assert.False(brain.LastInput.ButtonAttack1);
        Assert.False(brain.LastInput.ButtonAttack2);
    }

    [Fact]
    public void GameWorld_PropagatesTypingInput_ToButtonChat_AndBotsNeverFireWhileTyping()
    {
        var world = NewFlatWorld();
        var humanInput = new MutableInput { Typing = true };
        world.InputProvider = _ => humanInput;

        Player human = world.Clients.ClientConnect(isBot: false, netName: "ChatPlayer").Player;
        Player bot = world.Clients.ClientConnect(isBot: true, netName: "GuardBot").Player;
        human.IsObserver = false;
        bot.IsObserver = false;
        human.TakeDamage = DamageMode.Aim;
        bot.TakeDamage = DamageMode.Aim;
        human.SetResourceExplicit(ResourceType.Health, 100f);
        bot.SetResourceExplicit(ResourceType.Health, 100f);
        Api.Entities.SetOrigin(human, new Vector3(160f, 0f, 24f));
        Api.Entities.SetOrigin(bot, new Vector3(0f, 0f, 24f));

        var blaster = Weapons.ByName("blaster")!;
        Inventory.GiveWeapon(bot, blaster);
        Inventory.SwitchWeapon(bot, blaster);

        float hpBefore = human.GetResource(ResourceType.Health);
        for (int t = 0; t < 40; t++)
            world.Frame(SimulationLoop.TicRate);

        Assert.True(human.ButtonChat);
        Assert.Equal(hpBefore, human.GetResource(ResourceType.Health));
    }
}

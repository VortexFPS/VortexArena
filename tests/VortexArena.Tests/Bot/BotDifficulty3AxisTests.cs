using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class BotDifficulty3AxisTests
{
    private static EngineServices SetupWorld(CollisionWorld? world = null)
    {
        var cw = world ?? new CollisionWorld();
        var es = new EngineServices(cw);
        Api.Services = es;
        GameRegistries.Bootstrap();
        Cvars.RegisterDefaults();
        Cvars.Set(BotDifficultyProfile.TacticsCvar, "0");
        Cvars.Set(BotDifficultyProfile.WeaponCvar, "0");
        Cvars.Set(BotDifficultyProfile.MovementCvar, "0");
        Cvars.Set("bot_ai_timeitems", "1");
        Cvars.Set("bot_nofire", "0");
        return es;
    }

    private static CollisionWorld BuildArenaWithCoverWall()
    {
        // Flat floor [-1600..1600] x [-1200..1200] at Z=0, plus two thick cover pillars flanking Red base
        // at (1000, 0, 0) so a carrier sheltering behind them has blocked LOS from enemy approach (-1000, 0, 0).
        var cw = new CollisionWorld();
        cw.AddBrush(Brush.FromBox(new Vector3(-1600, -1200, -64), new Vector3(1600, 1200, 0), SuperContents.Solid));
        // North cover wall at X=880..930, Y=140..420, Z=0..160
        cw.AddBrush(Brush.FromBox(new Vector3(880, 140, 0), new Vector3(930, 420, 160), SuperContents.Solid));
        // South cover wall at X=880..930, Y=-420..-140, Z=0..160
        cw.AddBrush(Brush.FromBox(new Vector3(880, -420, 0), new Vector3(930, -140, 160), SuperContents.Solid));
        cw.BuildGrid();
        return cw;
    }

    private static Player MakePlayer(int team, Vector3 origin, bool isBot = true, float health = 100f, float armor = 0f)
    {
        var p = new Player
        {
            Team = team,
            IsBot = isBot,
            Flags = EntFlags.Client | EntFlags.OnGround,
            TakeDamage = DamageMode.Aim,
            Solid = Solid.SlideBox,
            Origin = origin,
            ViewOfs = new Vector3(0, 0, 22),
            Health = health,
            MaxHealth = 100f,
        };
        if (armor > 0f)
            p.SetResourceExplicit(ResourceType.Armor, armor);
        return p;
    }

    [Fact]
    public void ProfileResolvesAutoFromSkillAndIndependentAxisOverrides()
    {
        SetupWorld();

        var low = BotDifficultyProfile.Resolve(1f);
        Assert.Equal(BotTacticsGrade.Low, low.Tactics);
        Assert.Equal(BotWeaponGrade.Novice, low.Weapon);
        Assert.Equal(BotMovementGrade.Basic, low.Movement);

        var mid = BotDifficultyProfile.Resolve(5f);
        Assert.Equal(BotTacticsGrade.Medium, mid.Tactics);
        Assert.Equal(BotWeaponGrade.Skilled, mid.Weapon);
        Assert.Equal(BotMovementGrade.Fast, mid.Movement);

        var high = BotDifficultyProfile.Resolve(9f);
        Assert.Equal(BotTacticsGrade.High, high.Tactics);
        Assert.Equal(BotWeaponGrade.Aimbot, high.Weapon);
        Assert.Equal(BotMovementGrade.Speedrunner, high.Movement);

        // Mix and match: Low tactics + Aimbot weapons + Basic movement regardless of skill=5.
        Cvars.Set(BotDifficultyProfile.TacticsCvar, "1");
        Cvars.Set(BotDifficultyProfile.WeaponCvar, "5");
        Cvars.Set(BotDifficultyProfile.MovementCvar, "1");
        var custom = BotDifficultyProfile.Resolve(5f);
        Assert.Equal(BotTacticsGrade.Low, custom.Tactics);
        Assert.Equal(BotWeaponGrade.Aimbot, custom.Weapon);
        Assert.Equal(BotMovementGrade.Basic, custom.Movement);

        // Reset overrides back to Auto.
        Cvars.Set(BotDifficultyProfile.TacticsCvar, "0");
        Cvars.Set(BotDifficultyProfile.WeaponCvar, "0");
        Cvars.Set(BotDifficultyProfile.MovementCvar, "0");
    }

    [Fact]
    public void WeaponSkillGradesScaleAimTrackingAccuracyFromNoviceToAimbot()
    {
        SetupWorld();
        float MeasureAvgErr(BotWeaponGrade grade)
        {
            BotWeaponTuning wt = BotDifficultyProfile.GetWeaponTuning(grade);
            var aim = new BotAim(seed: 42);
            aim.ViewOffset = new Vector3(0, 0, 22);
            aim.ViewAngles = new Vector3(0, 90, 0); // start 90 deg off target
            aim.Reset(0f);

            var enemy = MakePlayer(Teams.Blue, new Vector3(450, 0, 24), isBot: false);
            float yawRate = 0f, pitchRate = 0f;
            float errSum = 0f;
            int samples = 0;
            const float dt = 1f / 64f;
            Vector3 shooterOrg = new(0, 0, 24);

            for (int tick = 0; tick < 64 * 3; tick++)
            {
                float now = tick * dt;
                // Enemy strafing laterally at 320 qu/s
                float phase = MathF.Sin(now * 2.5f);
                enemy.Origin = new Vector3(450f, phase * 180f, 24f);
                enemy.Velocity = new Vector3(0f, MathF.Cos(now * 2.5f) * 180f * 2.5f, 0f);
                Vector3 dir = (enemy.Origin + new Vector3(0, 0, 12)) - (shooterOrg + aim.ViewOffset);

                aim.AdvanceCombatTrack(dir, shooterOrg, in wt, skill: (int)grade * 2f, dt, now,
                    maxFireDeviation: 0.08f, ref yawRate, ref pitchRate, targetAcquiredTime: 0f, enemy: enemy);

                if (tick >= 32) // after initial 0.5s acquisition
                {
                    Vector3 exact = QMath.VecToAngles(QMath.Normalize(dir));
                    float dy = MathF.Abs(TraversalController.WrapAngle180(aim.ViewAngles.Y - exact.Y));
                    errSum += dy;
                    samples++;
                }
            }
            return errSum / samples;
        }

        float noviceErr = MeasureAvgErr(BotWeaponGrade.Novice);
        float skilledErr = MeasureAvgErr(BotWeaponGrade.Skilled);
        float aimbotErr = MeasureAvgErr(BotWeaponGrade.Aimbot);

        Assert.True(aimbotErr < 2.5f, $"Grade 5 Aimbot should lock tightly onto a strafing target, got {aimbotErr:F2} deg");
        Assert.True(skilledErr < noviceErr, $"Skilled ({skilledErr:F2}) should beat Novice ({noviceErr:F2})");
        Assert.True(aimbotErr < skilledErr, $"Aimbot ({aimbotErr:F2}) should beat Skilled ({skilledErr:F2})");
    }

    [Fact]
    public void CtfHighTacticsDetectsHumanDefenderAndSendsBotToAttack()
    {
        var previous = Api.Services;
        SetupWorld();
        Cvars.Set(BotDifficultyProfile.TacticsCvar, "3"); // High
        var ctf = new Ctf();
        var red = ctf.SpawnFlag(Teams.Red, new Vector3(1000, 0, 24));
        var blue = ctf.SpawnFlag(Teams.Blue, new Vector3(-1000, 0, 24));
        ctf.Activate();
        try
        {
            // Human teammate is actively defending Red home base; 2 bots are on Red team.
            var human = MakePlayer(Teams.Red, new Vector3(920, 40, 24), isBot: false);
            var bot1 = MakePlayer(Teams.Red, new Vector3(850, 0, 24), isBot: true);
            var bot2 = MakePlayer(Teams.Red, new Vector3(500, 0, 24), isBot: true);
            var players = new List<Player> { human, bot1, bot2 };

            Assert.Equal(CtfBotRole.Defender, BotObjectiveRoles.InferHumanCtfRole(human, ctf, red, blue));

            var brain1 = new BotBrain(bot1, skill: 9f) { GameType = ctf, GameTypeNetName = "ctf", PlayerProvider = () => players };
            var brain2 = new BotBrain(bot2, skill: 9f) { GameType = ctf, GameTypeNetName = "ctf", PlayerProvider = () => players };
            BotObjectiveRoles.RoleCtf(brain1, new GoalRater());
            BotObjectiveRoles.RoleCtf(brain2, new GoalRater());

            // Because the human is already defending, NEITHER bot duplicates Defender — both attack!
            Assert.NotEqual(CtfBotRole.Defender, brain1.CtfRole);
            Assert.NotEqual(CtfBotRole.Defender, brain2.CtfRole);
            Assert.Equal(CtfBotRole.Attacker, brain1.CtfRole);
            Assert.Equal(CtfBotRole.Attacker, brain2.CtfRole);

            // Contrast: on Low tactics (no human role detection), bot1 still defaults to Defender.
            Cvars.Set(BotDifficultyProfile.TacticsCvar, "1");
            var brainLow = new BotBrain(bot1, skill: 1f) { GameType = ctf, GameTypeNetName = "ctf", PlayerProvider = () => players };
            BotObjectiveRoles.RoleCtf(brainLow, new GoalRater());
            Assert.Equal(CtfBotRole.Defender, brainLow.CtfRole);
        }
        finally
        {
            ctf.Deactivate();
            Api.Services = previous;
        }
    }

    [Fact]
    public void CtfGuaranteesAtLeastOneBotHunterWhenEnemyHasOurFlag()
    {
        var previous = Api.Services;
        SetupWorld();
        Cvars.Set(BotDifficultyProfile.TacticsCvar, "3"); // High
        var ctf = new Ctf();
        var red = ctf.SpawnFlag(Teams.Red, new Vector3(1000, 0, 24));
        var blue = ctf.SpawnFlag(Teams.Blue, new Vector3(-1000, 0, 24));
        ctf.Activate();
        try
        {
            // Standoff: Red bot0 holds Blue flag, Blue thief holds Red flag, plus 3 non-carrier Red bots & 1 human.
            var human = MakePlayer(Teams.Red, new Vector3(250, 0, 24), isBot: false);
            var carrierBot = MakePlayer(Teams.Red, new Vector3(800, 0, 24), isBot: true);
            var bot1 = MakePlayer(Teams.Red, new Vector3(400, 0, 24), isBot: true);
            var bot2 = MakePlayer(Teams.Red, new Vector3(100, 0, 24), isBot: true);
            var bot3 = MakePlayer(Teams.Red, new Vector3(-200, 0, 24), isBot: true);
            var thief = MakePlayer(Teams.Blue, new Vector3(200, 0, 24), isBot: true);
            var players = new List<Player> { human, carrierBot, bot1, bot2, bot3, thief };

            ctf.FlagTouch(blue.Entity!, carrierBot);
            ctf.FlagTouch(red.Entity!, thief);

            var brains = new[]
            {
                new BotBrain(carrierBot, skill: 9f) { GameType = ctf, GameTypeNetName = "ctf", PlayerProvider = () => players },
                new BotBrain(bot1, skill: 9f) { GameType = ctf, GameTypeNetName = "ctf", PlayerProvider = () => players },
                new BotBrain(bot2, skill: 9f) { GameType = ctf, GameTypeNetName = "ctf", PlayerProvider = () => players },
                new BotBrain(bot3, skill: 9f) { GameType = ctf, GameTypeNetName = "ctf", PlayerProvider = () => players },
            };
            foreach (var b in brains)
                BotObjectiveRoles.RoleCtf(b, new GoalRater());

            Assert.Equal(CtfBotRole.Carrier, brains[0].CtfRole);
            int hunters = 0;
            for (int i = 1; i < brains.Length; i++)
                if (brains[i].CtfRole == CtfBotRole.Interceptor) hunters++;

            // High tactics guarantees at least 1 bot hunter (and 2 with 3+ non-carrier bots: pursuer + cutoff).
            Assert.True(hunters >= 2, $"Expected >=2 hunters on High tactics with 3 non-carrier bots, got {hunters}");
        }
        finally
        {
            ctf.Deactivate();
            Api.Services = previous;
        }
    }

    [Fact]
    public void CtfCarrierTakesOccludedCoverWhenHomeFlagTakenAndRushesHomeWhenReturned()
    {
        var previous = Api.Services;
        var cw = BuildArenaWithCoverWall();
        SetupWorld(cw);
        var ctf = new Ctf();
        var red = ctf.SpawnFlag(Teams.Red, new Vector3(1000, 0, 24));
        var blue = ctf.SpawnFlag(Teams.Blue, new Vector3(-1000, 0, 24));
        ctf.Activate();
        try
        {
            // Carrier is already near Red home base while Red's flag is held by a Blue thief.
            var carrier = MakePlayer(Teams.Red, new Vector3(700, 0, 24), isBot: true);
            var thief = MakePlayer(Teams.Blue, new Vector3(-400, 0, 24), isBot: true);
            var players = new List<Player> { carrier, thief };

            ctf.FlagTouch(blue.Entity!, carrier);
            ctf.FlagTouch(red.Entity!, thief);

            // Low tactics: carrier sits exposed right on the empty home pedestal.
            Cvars.Set(BotDifficultyProfile.TacticsCvar, "1");
            var lowBrain = new BotBrain(carrier, skill: 1f) { GameType = ctf, GameTypeNetName = "ctf", PlayerProvider = () => players };
            var lowRater = new GoalRater();
            BotObjectiveRoles.RoleCtf(lowBrain, lowRater);
            Assert.True(lowRater.HasGoal);
            Assert.Equal(red.HomeOrigin, lowRater.Best.Position);

            // High tactics: carrier shelters away from the exposed pedestal behind the cover wall (blocked LOS from enemy approach).
            Cvars.Set(BotDifficultyProfile.TacticsCvar, "3");
            var highBrain = new BotBrain(carrier, skill: 9f) { GameType = ctf, GameTypeNetName = "ctf", PlayerProvider = () => players };
            var highRater = new GoalRater();
            BotObjectiveRoles.RoleCtf(highBrain, highRater);
            Assert.True(highRater.HasGoal);
            Assert.True(highBrain.CtfCarrierSheltering);
            float distFromPedestal = Vector3.Distance(highRater.Best.Position, red.HomeOrigin);
            Assert.InRange(distFromPedestal, 175f, 650f);

            // Verify the chosen cover spot actually blocks line-of-sight from the enemy approach!
            Vector3 approachEye = new Vector3(400, 0, 46);
            var coverTr = Api.Trace.Trace(approachEye, Vector3.Zero, Vector3.Zero,
                highRater.Best.Position + new Vector3(0, 0, 22), MoveFilter.NoMonsters, carrier);
            Assert.True(coverTr.Fraction < 0.99f, $"Carrier shelter at {highRater.Best.Position} should be occluded behind cover wall");

            // Dynamic evade: if an enemy closes directly on the shelter spot, High tactics immediately picks a different cover spot.
            Vector3 firstShelter = highRater.Best.Position;
            thief.Origin = firstShelter + new Vector3(-120, 0, 0);
            var evadeRater = new GoalRater();
            BotObjectiveRoles.RoleCtf(highBrain, evadeRater);
            Assert.True(evadeRater.HasGoal);
            Assert.True(Vector3.Distance(evadeRater.Best.Position, firstShelter) > 150f,
                $"High carrier should relocate when enemy threatens shelter (first={firstShelter}, next={evadeRater.Best.Position})");

            // The instant our home flag returns to base, carrier immediately rushes home.HomeOrigin to capture!
            ctf.DropFlag(thief);
            ctf.FlagTouch(red.Entity!, carrier); // carrier touches own dropped flag to return it
            Assert.Equal(FlagStatus.AtBase, red.Status);
            var capRater = new GoalRater();
            BotObjectiveRoles.RoleCtf(highBrain, capRater);
            Assert.False(highBrain.CtfCarrierSheltering);
            Assert.Equal(red.HomeOrigin, capRater.Best.Position);
        }
        finally
        {
            ctf.Deactivate();
            Api.Services = previous;
        }
    }

    [Fact]
    public void DuelHighTacticsTimesMajorItemRespawnsAndAdaptsToStackDifferential()
    {
        var es = SetupWorld();
        var duel = new Duel();

        var bot = MakePlayer(Teams.None, Vector3.Zero, isBot: true, health: 100f, armor: 0f);
        var opponent = MakePlayer(Teams.None, new Vector3(1200, 0, 0), isBot: false, health: 180f, armor: 100f);
        var players = new List<Player> { bot, opponent };

        Entity mega = es.EntityTable.Spawn();
        mega.ClassName = "item_health_mega";
        mega.Flags = EntFlags.Item;
        mega.Solid = Solid.Not; // already taken by opponent!
        mega.RespawnTime = 30f;
        mega.ScheduledRespawnTime = 4.0f; // respawns in 4 seconds (clock starts at 0)
        mega.Origin = new Vector3(400, 0, 24);
        mega.SetResourceExplicit(ResourceType.Health, 100f);

        // Low tactics: does NOT time taken items.
        Cvars.Set(BotDifficultyProfile.TacticsCvar, "1");
        var lowBrain = new BotBrain(bot, skill: 1f) { GameType = duel, GameTypeNetName = "duel", PlayerProvider = () => players };
        var lowRater = new GoalRater();
        lowRater.Start();
        BotRoles.GoalrateItems(lowBrain, lowRater, bot.Origin, 10000f);
        Assert.False(lowRater.HasGoal);

        // High tactics: hears/tracks opponent's taken Mega Health and pre-positions 4s early!
        Cvars.Set(BotDifficultyProfile.TacticsCvar, "3");
        var highBrain = new BotBrain(bot, skill: 9f) { GameType = duel, GameTypeNetName = "duel", PlayerProvider = () => players };
        var highRater = new GoalRater();
        highRater.Start();
        BotRoles.GoalrateItems(highBrain, highRater, bot.Origin, 10000f);
        Assert.True(highRater.HasGoal);
        Assert.Same(mega, highRater.Best.Target);

        // Stack-aware Duel engagement:
        // Weak stack (70 HP vs 280 enemy stack) -> prioritize items over chasing enemy.
        bot.Health = 70f;
        bot.SetResourceExplicit(ResourceType.Armor, 0f);
        BotTacticsTuning highTactics = BotDifficultyProfile.GetTacticsTuning(BotTacticsGrade.High);
        BotDuelTactics.ComputeStackFactors(highBrain, in highTactics, out float weakItemScale, out float weakEnemyScale);
        Assert.True(weakItemScale > 1.4f && weakEnemyScale < 0.6f);

        // Heavy stack (190 HP + 100 AP vs 100 enemy stack) -> press enemy aggressively!
        bot.Health = 190f;
        bot.SetResourceExplicit(ResourceType.Armor, 100f);
        opponent.Health = 100f;
        opponent.SetResourceExplicit(ResourceType.Armor, 0f);
        BotDuelTactics.ComputeStackFactors(highBrain, in highTactics, out float strongItemScale, out float strongEnemyScale);
        Assert.True(strongEnemyScale > 1.4f && strongEnemyScale > weakEnemyScale);
    }

    [Fact]
    public void AuditF1_ExpertAndAimbotAcquireLongRangeTargetsAt1200Units()
    {
        SetupWorld();
        var bot = MakePlayer(Teams.Red, new Vector3(0, 0, 24), isBot: true);
        var farEnemy = MakePlayer(Teams.Blue, new Vector3(1200, 0, 24), isBot: false, health: 100f, armor: 100f);
        var players = new List<Player> { bot, farEnemy };

        foreach (int grade in new[] { 4, 5 })
        {
            Cvars.Set(BotDifficultyProfile.WeaponCvar, grade.ToString());
            bot.Enemy = null;
            var brain = new BotBrain(bot, skill: 9f) { PlayerProvider = () => players };
            brain.Think(bot, 1f / 64f);
            Assert.Same(farEnemy, bot.Enemy);
        }
    }

    [Fact]
    public void AuditF3F5F6_ExplicitWeaponGradeDecoupledFromLegacySkillAndDryComboReselects()
    {
        SetupWorld();
        // F6: Grade 1 Novice with legacy skill=101 must NOT snap-fire like a Superbot.
        Cvars.Set(BotDifficultyProfile.WeaponCvar, "1");
        BotWeaponTuning novice = BotDifficultyProfile.GetWeaponTuning(BotWeaponGrade.Novice);
        var aim = new BotAim(seed: 42) { ViewAngles = new Vector3(0, 90, 0) };
        aim.Reset(0f);
        float yr = 0f, pr = 0f;
        aim.AdvanceCombatTrack(new Vector3(1, 0, 0), Vector3.Zero, in novice, skill: 101f, 1f / 64f, 0.01f, 0.05f, ref yr, ref pr, 0f, null);
        Assert.True(MathF.Abs(TraversalController.WrapAngle180(aim.ViewAngles.Y - 0f)) > 50f,
            $"Explicit Grade 1 Novice must not instant-snap at legacy skill=101 (yaw={aim.ViewAngles.Y})");

        // F5: Combo lockout must NOT retain a weapon whose ammo just ran dry.
        Cvars.Set(BotDifficultyProfile.WeaponCvar, "5");
        var bot = MakePlayer(Teams.Red, Vector3.Zero, isBot: true);
        var enemy = MakePlayer(Teams.Blue, new Vector3(500, 0, 24), isBot: false);
        var blaster = Weapons.ByName("blaster")!;
        var vortex = Weapons.ByName("vortex")!;
        bot.OwnedWeaponSet = WepSet.FromWeapon(blaster) | WepSet.FromWeapon(vortex);
        bot.SetResourceExplicit(ResourceType.Cells, 20f);
        var brain = new BotBrain(bot, skill: 9f) { PlayerProvider = () => new List<Player> { bot, enemy } };
        brain.ChooseWeapon(enemy);
        Assert.Same(vortex, brain.ChosenWeapon);
        // Drain cells completely and re-choose immediately: must switch off dry Vortex even inside combo window.
        bot.SetResourceExplicit(ResourceType.Cells, 0f);
        brain.ChooseWeapon(enemy);
        Assert.Same(blaster, brain.ChosenWeapon);
    }

    [Fact]
    public void AuditF10F11_CarrierShelterRequiresGroundAndMediumDuelIgnoresUnobservedFarMajor()
    {
        var previous = Api.Services;
        // F10: Floor ends at X=1100; Red home is at X=1000 -> shelter must NEVER land on unsupported void past X=1100.
        var cw = new CollisionWorld();
        cw.AddBrush(Brush.FromBox(new Vector3(-1200, -800, -64), new Vector3(1100, 800, 0), SuperContents.Solid));
        cw.BuildGrid();
        var es = SetupWorld(cw);
        Cvars.Set(BotDifficultyProfile.TacticsCvar, "3");
        var ctf = new Ctf();
        var red = ctf.SpawnFlag(Teams.Red, new Vector3(1000, 0, 24));
        var blue = ctf.SpawnFlag(Teams.Blue, new Vector3(-1000, 0, 24));
        ctf.Activate();
        try
        {
            var carrier = MakePlayer(Teams.Red, new Vector3(800, 0, 24), isBot: true);
            var thief = MakePlayer(Teams.Blue, new Vector3(-200, 0, 24), isBot: true);
            ctf.FlagTouch(blue.Entity!, carrier);
            ctf.FlagTouch(red.Entity!, thief);
            var brain = new BotBrain(carrier, skill: 9f) { GameType = ctf, GameTypeNetName = "ctf", PlayerProvider = () => new List<Player> { carrier, thief } };
            var rater = new GoalRater();
            BotObjectiveRoles.RoleCtf(brain, rater);
            Assert.True(rater.HasGoal);
            var down = Api.Trace.Trace(rater.Best.Position + new Vector3(0, 0, 16), Vector3.Zero, Vector3.Zero,
                rater.Best.Position - new Vector3(0, 0, 128), MoveFilter.NoMonsters, carrier);
            Assert.True(down.Fraction < 1f && down.PlaneNormal.Z >= 0.7f,
                $"Shelter spot {rater.Best.Position} must have solid supporting floor beneath it");

            // F11: Medium Duel tactics must NOT read authoritative ScheduledRespawnTime for an unobserved 1200-unit Mega.
            Cvars.Set(BotDifficultyProfile.TacticsCvar, "2");
            var duel = new Duel();
            var duelBot = MakePlayer(Teams.None, Vector3.Zero, isBot: true);
            Entity farMega = es.EntityTable.Spawn();
            farMega.ClassName = "item_health_mega";
            farMega.Flags = EntFlags.Item;
            farMega.Solid = Solid.Not;
            farMega.RespawnTime = 30f;
            farMega.ScheduledRespawnTime = 2.0f;
            farMega.Origin = new Vector3(1200, 0, 24);
            farMega.SetResourceExplicit(ResourceType.Health, 100f);

            var medBrain = new BotBrain(duelBot, skill: 5f) { GameType = duel, GameTypeNetName = "duel", PlayerProvider = () => new List<Player> { duelBot } };
            var medRater = new GoalRater();
            medRater.Start();
            BotRoles.GoalrateItems(medBrain, medRater, duelBot.Origin, 10000f);
            Assert.False(medRater.HasGoal, "Medium tactics must not time an unobserved major item 1200 units away");
        }
        finally
        {
            ctf.Deactivate();
            Api.Services = previous;
        }
    }
}

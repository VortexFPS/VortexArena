using System;
using System.Numerics;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

/// <summary>Per-player movement shots. A policy chooses launches in training. Remote
/// detonation runs at physics frequency even when one decision spans several inputs.</summary>
internal struct MovementWeaponController
{
    internal bool Claimed;
    internal float PitchLimit;
    internal int Launches, Detonations, Pulls;
    private bool _awaitingRocket;
    private Entity? _rescueRocket;
    private int _rescueCooldown;
    private float _recoveryPitch;
    private Vector3 _rescueDirection;

    // WeaponFireDriver runs after the bot command. Bind only the rocket spawned
    // on our own primary tick, before the next decision or repeat tick.
    internal void AfterPhysics(Player bot)
    {
        if (!_awaitingRocket && _rescueRocket == null && _rescueCooldown == 0) return;
        if (bot.IsDead || bot.OnGround || bot.IsObserver)
        {
            _rescueRocket = null;
            _rescueCooldown = 0;
        }
        else if (_awaitingRocket)
        {
            var rocket = bot.WeaponState(new WeaponSlot(0)).LastRocket;
            if (rocket is { IsFreed: false } && ReferenceEquals(rocket.Owner, bot))
                _rescueRocket = rocket;
        }
        _awaitingRocket = false;
    }

    internal void Tick(BotBrain brain, NavField? field, in MoveIntent intent, float now, float dt,
        BotMovementGrade grade, CourseGenerator.Stage stage, ref MovementInput input)
    {
        using var scope = Prof.Sample("bot.nn.movementweapon");
        Player bot = brain.Bot;
        bool release = Claimed;
        Claimed = false;
        PitchLimit = 0;
        bool training = stage != 0;
        if (grade < BotMovementGrade.Pro || brain.LastControlMode != NeuralControlMode.FreeTraversal
            || !intent.WeaponMovementAllowed || intent.AimRequired || intent.StopAtGoal
            || field == null || Cvars.Bool("bot_nofire") || Cvars.Bool("_independent_players")
            || bot.IsDead || bot.WaterLevel != 0 || bot.UsingJetpack || bot.LadderEntity != null)
        {
            _awaitingRocket = false;
            _rescueRocket = null;
            _recoveryPitch = 0;
            if (release || training || Cvars.Bool("bot_nofire") || Cvars.Bool("_independent_players"))
                input.ButtonAttack1 = input.ButtonAttack2 = false;
            return;
        }
        NeuralLocomotor loco = brain.Locomotor!;
        NeuralAction action = loco.LastAction;
        float armor = bot.GetResource(ResourceType.Armor);
        if (training || release || bot.Health + armor <= BotBrain.WeaponMovementMinHealth)
            input.ButtonAttack1 = input.ButtonAttack2 = false;
        if (_recoveryPitch > 22)
        {
            _recoveryPitch = MathF.Max(22, _recoveryPitch - 960 * dt);
            PitchLimit = _recoveryPitch;
            input.ViewAngles = new(PitchLimit, input.ViewAngles.Y, 0);
            loco.AdoptMovementWeaponView(input.ViewAngles);
        }
        var slot = bot.WeaponState(new WeaponSlot(0));
        bool rocket = _rescueRocket is { IsFreed: false } && !bot.OnGround
            && ReferenceEquals(slot.LastRocket, _rescueRocket);
        _rescueRocket = null;
        if (bot.OnGround) _rescueCooldown = 0;
        bool canScan = _rescueCooldown == 0;
        if (!canScan) _rescueCooldown--;
        bool runner = grade == BotMovementGrade.Speedrunner;
        float speed = new Vector2(bot.Velocity.X, bot.Velocity.Y).Length();
        // Free traversal cannot bypass movement-shot validation via raw policy buttons.
        if (runner && BotBrain.ActualEquippedWeapon(bot) is (Devastator or Crylink))
            input.ButtonAttack1 = input.ButtonAttack2 = false;
        int index;
        bool secondary = false;
        Vector3 dir;
        float pitch;
        float trim = training ? action.PitchDelta / NeuralAction.MaxPitchRate : 0;
        if (runner && !bot.OnGround && (rocket || canScan && bot.Velocity.Z < -120)
            && NeuralObservation.MovementWeaponAt(2) is { } launcher && bot.OwnedWeaponSet.Has(launcher)
            && (rocket || slot.LastRocket is not { IsFreed: false } && bot.GetResource(ResourceType.Rockets) >= 4)
            && (!training || rocket || (action.WeaponSelect is -1 or 2 && action.Attack1)))
        {
            if (!rocket && !FindRescue(field, intent.Route, bot.Origin, out _rescueDirection))
            {
                _rescueCooldown = 3;
                return;
            }
            if (!CanSurviveRescue(bot, armor, _rescueDirection)
                || rocket && HasOtherRocket(bot, slot.LastRocket!)) return;
            index = 2;
            secondary = rocket;
            dir = -_rescueDirection;
            pitch = 82 + 3 * trim;
        }
        else if (bot.OnGround && bot.Health >= 45 && intent.Route != null
            && NeuralObservation.MovementWeaponAt(0) is { } blaster && bot.OwnedWeaponSet.Has(blaster)
            && intent.Route.InspectImmediateBlasterClimb(bot.Origin, out Vector3 launch, out Vector3 landing, out _)
            && Vector3.DistanceSquared(launch, bot.Origin) <= 160 * 160)
        {
            index = 0;
            dir = landing - bot.Origin;
            dir.Z = 0;
            input.ButtonAttack1 = input.ButtonAttack2 = false;
            float distanceSquared = Vector3.DistanceSquared(launch, bot.Origin);
            const float launchRadius = 48f;
            if (distanceSquared <= launchRadius * launchRadius) input.ButtonJump = false;
            if (training && (action.WeaponSelect is not (-1 or 0) || !action.Attack1)) return;
            if (distanceSquared > launchRadius * launchRadius)
            {
                Claimed = Hold(brain, index);
                return;
            }
            // The bot may be offset from the cell centre. Recheck the actual takeoff
            // shaft and the supporting surface, including dynamic obstructions.
            Vector3 start = bot.Origin + Vector3.UnitZ;
            Vector3 top = new(start.X, start.Y, landing.Z + 3);
            var shaft = Api.Trace.Trace(start, bot.Mins, bot.Maxs, top, MoveFilter.NoMonsters, bot);
            if (shaft.StartSolid || shaft.Fraction < 1) return;
            var over = Api.Trace.Trace(top, bot.Mins, bot.Maxs, landing + Vector3.UnitZ, MoveFilter.NoMonsters, bot);
            if (over.StartSolid || over.Fraction < 1) return;
            var floor = Api.Trace.Trace(start, Vector3.Zero, Vector3.Zero,
                bot.Origin + Vector3.UnitZ * (bot.Mins.Z - 4), MoveFilter.NoMonsters, bot);
            if (floor.StartSolid || floor.Fraction >= 1
                || (floor.DpHitContents & SuperContents.Solid) == 0) return;
            // On tall overhangs a running takeoff can carry the hull under the lip
            // before the upward impulse clears it. Brake only inside the launch zone.
            if (landing.Z - launch.Z > 256 && speed > 120 && Vector3.Dot(dir, bot.Velocity) > 0)
            {
                Claimed = Hold(brain, index);
                input.MoveValues = TraversalController.ProjectWorldWishToView(
                    new(-bot.Velocity.X / speed, -bot.Velocity.Y / speed, 0), input.ViewAngles.Y, brain.Nav.MaxSpeed);
                return;
            }
            pitch = 87.5f + 1.5f * trim;
        }
        else if (runner && bot.OnGround && speed is >= 320 and <= 980
            && (training || !intent.CarryingFlag)
            && NeuralObservation.MovementWeaponAt(1) is { } crylink && bot.OwnedWeaponSet.Has(crylink)
            && bot.Health >= 55 && bot.Health + armor >= 100 && bot.GetResource(ResourceType.Cells) >= 3
            && (!training || action.WeaponSelect is -1 or 1 && action.Attack2)
            // An active training shot owns traversal, so the optional hop check is inactive.
            && (stage == CourseGenerator.Stage.CrylinkSpeedPull || loco.Traversal.LastRunwaySafe)
            && Runway(field, bot, loco.Traversal.RouteDirection))
        {
            index = 1;
            secondary = true;
            dir = bot.Velocity;
            pitch = Math.Clamp(36.8f + (speed - 360) * (5.6f / 600) + 2 * trim, 37, 42);
        }
        else return;

        if (!Hold(brain, index)) return;
        Claimed = true;
        input.ButtonAttack1 = input.ButtonAttack2 = false;
        if (!brain.CanFireMovementWeapon(bot, intent, now, 0, secondary)
            || BotBrain.ActualEquippedWeapon(bot) != NeuralObservation.MovementWeaponAt(index)) return;
        if (secondary && index == 2)
        {
            input.ButtonAttack2 = true;
            Detonations++;
            return;
        }
        float yaw = MathF.Atan2(dir.Y, dir.X) * (180f / MathF.PI);
        if (training) yaw += Math.Clamp(action.YawDelta, -8, 8);
        input.ViewAngles = new(pitch, TraversalController.WrapAngle360(yaw), 0);
        PitchLimit = _recoveryPitch = pitch;
        input.MoveValues = new(index == 2 ? -brain.Nav.MaxSpeed : brain.Nav.MaxSpeed, 0, 0);
        input.ButtonJump = index != 2;
        input.ButtonAttack1 = !secondary;
        input.ButtonAttack2 = secondary;
        loco.AdoptMovementWeaponView(input.ViewAngles);
        _awaitingRocket = index == 2;
        if (index == 1) Pulls++;
        else Launches++;
    }

    private static bool Hold(BotBrain brain, int index)
    {
        var weapon = NeuralObservation.MovementWeaponAt(index);
        if (weapon == null || !brain.Bot.OwnedWeaponSet.Has(weapon)) return false;
        brain.HoldMovementWeapon(weapon);
        return true;
    }

    private static bool Runway(NavField field, Player bot, Vector3 route)
    {
        Vector3 dir = Vector3.Normalize(new Vector3(bot.Velocity.X, bot.Velocity.Y, 0));
        if (Vector3.Dot(route, dir) < 0.97f) return false;
        Vector3 start = bot.Origin + Vector3.UnitZ * 2;
        var tr = Api.Trace.Trace(start, bot.Mins, bot.Maxs, start + dir * 560, MoveFilter.NoMonsters, bot);
        if (tr.StartSolid || tr.Fraction < 1) return false;
        float floor = bot.Origin.Z + bot.Mins.Z;
        for (int i = 1; i <= 20; i++)
        {
            Vector3 p = bot.Origin + dir * (28 * i);
            if (!TraversalController.IsSafeCorridorSample(field, p.X, p.Y, floor, 72, out float z)
                || MathF.Abs(z - floor) > 8) return false;
        }
        Vector3 side = new(-dir.Y * 24, dir.X * 24, 0);
        for (int i = 1; i <= 2; i++)
        for (int sign = -1; sign <= 1; sign += 2)
        {
            Vector3 p = start + dir * (200 * i) + side * sign;
            if (!TraversalController.IsSafeCorridorSample(field, p.X, p.Y, floor, 72, out float z)
                || MathF.Abs(z - floor) > 8) return false;
            if (Api.Trace.TestBoxStartSolid(p, bot.Mins, bot.Maxs, MoveFilter.NoMonsters, bot)) return false;
        }
        Vector3 impact = start + dir * 80;
        var ground = Api.Trace.Trace(impact, Vector3.Zero, Vector3.Zero,
            impact + Vector3.UnitZ * (bot.Mins.Z - 12), MoveFilter.NoMonsters, bot);
        return !ground.StartSolid && ground.Fraction < 1 && ground.PlaneNormal.Z >= 0.7f
            && (ground.DpHitContents & SuperContents.Solid) != 0;
    }

    // Devastator secondary marks every owned rocket, including older ones no longer in the slot.
    private static bool HasOtherRocket(Player bot, Entity rescue)
    {
        if (Api.Entities.All is not { } entities) return true;
        for (int i = 0; i < entities.Count; i++)
        {
            Entity e = entities[i];
            if (!e.IsFreed && ReferenceEquals(e.Owner, bot) && e.ClassName == "rocket"
                && !ReferenceEquals(e, rescue)) return true;
        }
        return false;
    }

    private static bool CanSurviveRescue(Player bot, float armor, Vector3 direction)
    {
        var wall = Api.Trace.Trace(bot.Origin, Vector3.Zero, Vector3.Zero,
            bot.Origin - direction * 64, MoveFilter.NoMonsters, bot);
        // DamageSystem treats a zero balance value as the documented default.
        static float Balance(string name, float fallback)
        {
            float value = Cvars.FloatOr(name, fallback);
            return value == 0 ? fallback : value;
        }

        float damage = wall.StartSolid || wall.Fraction < 1
            ? Balance("g_balance_devastator_damage", 80f)
            : Balance("g_balance_devastator_remote_damage", 70f);
        damage *= Balance("g_weapondamagefactor", 1f);
        if (StatusEffectsCatalog.ByName("strength") is { } strength && StatusEffectsCatalog.Has(bot, strength))
            damage *= Cvars.FloatOr("g_balance_powerup_strength_selfdamage", 1.5f);
        damage *= Balance("g_balance_selfdamagepercent", 0.65f);
        float saved = Math.Clamp(damage * Balance("g_balance_armor_blockpercent", 0.7f), 0, MathF.Max(0, armor));
        return bot.Health - (damage - saved) >= 2f;
    }

    private static bool FindRescue(NavField field, NavDistanceField? route, Vector3 origin, out Vector3 direction)
    {
        direction = default;
        if (field.TrySampleBelow(origin, out var floor)
            && !floor.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void | NavContent.Lava | NavContent.Slime)
            && !field.SweptHullOverlapsLethalHurtBox(origin - Vector3.UnitZ * NavDistanceField.OriginAboveFloor,
                new(origin.X, origin.Y, floor.FloorZ), 16, 72)) return false;
        field.TryCell(origin, out int cx, out int cy);
        Span<(Vector3 Position, float DistanceSquared)> nearest = stackalloc (Vector3, float)[4];
        int count = 0;
        for (int y = cy - 8; y <= cy + 8; y++)
        for (int x = cx - 8; x <= cx + 8; x++)
        foreach (var span in field.Column(x, y))
        {
            if (!span.Has(NavContent.Standable) || span.Clearance < NavField.MinStandClearance
                || span.Has(NavContent.Harmful | NavContent.Void | NavContent.Lethal | NavContent.Lava | NavContent.Slime)
                || span.FloorZ - origin.Z is > 128 or < -256) continue;
            var p = field.CellCentre(x, y);
            p.Z = span.FloorZ + NavDistanceField.OriginAboveFloor;
            float d = Vector3.DistanceSquared(p, origin);
            if (d >= 256 * 256 || count == nearest.Length && d >= nearest[^1].DistanceSquared
                || Vector2.DistanceSquared(new(p.X, p.Y), new(origin.X, origin.Y)) <= 1
                || route != null && route.DistanceAt(p) >= NavDistanceField.Unreachable) continue;
            int j = Math.Min(count, nearest.Length - 1);
            while (j > 0 && d < nearest[j - 1].DistanceSquared)
            {
                nearest[j] = nearest[j - 1];
                j--;
            }
            nearest[j] = (p, d);
            if (count < nearest.Length) count++;
        }
        for (int i = 0; i < count; i++)
        {
            Vector3 p = nearest[i].Position;
            Vector3 high = origin;
            high.Z = MathF.Max(p.Z, origin.Z) + 4;
            var shaft = Api.Trace.Trace(origin, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                high, MoveFilter.NoMonsters, null);
            if (shaft.StartSolid || shaft.Fraction < 1) continue;
            var tr = Api.Trace.Trace(high, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                new(p.X, p.Y, high.Z), MoveFilter.NoMonsters, null);
            if (tr.StartSolid || tr.Fraction < 1) continue;
            direction = Vector3.Normalize(new Vector3(p.X - origin.X, p.Y - origin.Y, 0));
            return true;
        }
        return false;
    }
}

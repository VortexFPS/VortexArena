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
    private bool _pendingRemote;
    private float _recoveryPitch;
    private Vector3 _rescueDirection;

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
            _pendingRemote = false;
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
        }
        var slot = bot.WeaponState(new WeaponSlot(0));
        bool rocket = slot.LastRocket is { IsFreed: false };
        bool runner = grade == BotMovementGrade.Speedrunner;
        float speed = new Vector2(bot.Velocity.X, bot.Velocity.Y).Length();
        bool pending = _pendingRemote;
        _pendingRemote = false;
        int index;
        bool secondary = false;
        Vector3 dir;
        float pitch;
        float trim = training ? action.PitchDelta / NeuralAction.MaxPitchRate : 0;
        if (runner && !bot.OnGround && (pending && rocket || bot.Velocity.Z < -120)
            && NeuralObservation.MovementWeaponAt(2) is { } launcher && bot.OwnedWeaponSet.Has(launcher)
            && (bot.Health > 46 || bot.Health > 14 && bot.Health + MathF.Min(armor, 32) > 46)
            && (rocket || bot.GetResource(ResourceType.Rockets) >= 4)
            && (!training || pending || (action.WeaponSelect is -1 or 2 && (rocket ? action.Attack2 : action.Attack1)))
            && (pending && rocket || FindRescue(field, intent.Route, bot.Origin, out _rescueDirection)))
        {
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
            input.ButtonJump = false;
            if (training && (action.WeaponSelect is not (-1 or 0) || !action.Attack1)) return;
            if (Vector3.DistanceSquared(launch, bot.Origin) > 32 * 32 && stage != CourseGenerator.Stage.BlasterHighClimb)
            {
                Hold(brain, index);
                Claimed = true;
                input.ButtonAttack1 = input.ButtonAttack2 = false;
                return;
            }
            // The bot may be offset from the cell centre. Recheck the actual takeoff
            // shaft and the supporting surface, including dynamic obstructions.
            Vector3 start = bot.Origin + Vector3.UnitZ;
            var shaft = Api.Trace.Trace(start, bot.Mins, bot.Maxs, new(start.X, start.Y, landing.Z + 3),
                MoveFilter.NoMonsters, bot);
            var floor = Api.Trace.Trace(start, Vector3.Zero, Vector3.Zero,
                bot.Origin + Vector3.UnitZ * (bot.Mins.Z - 4), MoveFilter.NoMonsters, bot);
            if (shaft.StartSolid || shaft.Fraction < 1 || floor.StartSolid || floor.Fraction >= 1
                || (floor.DpHitContents & SuperContents.Solid) == 0) return;
            pitch = 87.5f + 1.5f * trim;
        }
        else if (runner && bot.OnGround && speed is >= 320 and <= 980
            && bot.Health >= 45 && bot.Health + armor >= 90 && bot.GetResource(ResourceType.Cells) >= 3
            && (!training || action.WeaponSelect is -1 or 1 && action.Attack2)
            && loco.Traversal.LastRunwaySafe && Runway(field, bot, loco.Traversal.RouteDirection))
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
        _pendingRemote = index == 2;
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
        var tr = Api.Trace.Trace(start, bot.Mins, bot.Maxs, start + dir * 420, MoveFilter.NoMonsters, bot);
        if (tr.StartSolid || tr.Fraction < 1) return false;
        float floor = bot.Origin.Z + bot.Mins.Z;
        for (int i = 1; i <= 15; i++)
        {
            Vector3 p = bot.Origin + dir * (28 * i);
            if (!TraversalController.IsSafeCorridorSample(field, p.X, p.Y, floor, 72, out float z)
                || MathF.Abs(z - floor) > 8) return false;
        }
        return true;
    }

    private static bool FindRescue(NavField field, NavDistanceField? route, Vector3 origin, out Vector3 direction)
    {
        direction = default;
        if (field.TrySampleBelow(origin, out var floor)
            && !floor.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void | NavContent.Lava | NavContent.Slime)
            && origin.Z - floor.FloorZ < 320
            && !field.SweptHullOverlapsLethalHurtBox(origin - Vector3.UnitZ * NavDistanceField.OriginAboveFloor,
                new(origin.X, origin.Y, floor.FloorZ), 16, 72)) return false;
        field.TryCell(origin, out int cx, out int cy);
        float best = 256 * 256;
        for (int y = cy - 8; y <= cy + 8; y++)
        for (int x = cx - 8; x <= cx + 8; x++)
        foreach (var span in field.Column(x, y))
        {
            if (!span.Has(NavContent.Standable) || span.Has(NavContent.Harmful | NavContent.Void | NavContent.Lethal)
                || span.FloorZ - origin.Z is > 128 or < -256) continue;
            var p = field.CellCentre(x, y);
            p.Z = span.FloorZ + NavDistanceField.OriginAboveFloor;
            float d = Vector3.DistanceSquared(p, origin);
            if (d >= best || route != null && route.DistanceAt(p) >= NavDistanceField.Unreachable) continue;
            Vector3 high = origin;
            high.Z = MathF.Max(p.Z, origin.Z) + 4;
            var shaft = Api.Trace.Trace(origin, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                high, MoveFilter.NoMonsters, null);
            if (shaft.StartSolid || shaft.Fraction < 1) continue;
            var tr = Api.Trace.Trace(high, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                new(p.X, p.Y, high.Z), MoveFilter.NoMonsters, null);
            if (tr.StartSolid || tr.Fraction < 1) continue;
            best = d;
            direction = p - origin;
            direction.Z = 0;
        }
        return direction.LengthSquared() > 1;
    }
}

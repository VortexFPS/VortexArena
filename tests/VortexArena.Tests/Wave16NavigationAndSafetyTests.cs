using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using VortexArena.Server.Bot.Neural;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Wave 16 C# Breakthrough Foundation tests covering F1 (physics death taxonomy &amp; metadata),
/// F2 (lateral missing-floor exposure, executable warp/pad/teleporter validation, layer-specific
/// edge bans, 2-loop forced distinct successor + 32-step safe breadcrumb backtrack with 0 B allocs),
/// and F3 (opt-in training-only forward physics trajectory safety verifier with 0 cost when off and
/// 0 reward perturbation on S12).
/// </summary>
[Collection("GlobalState")]
public sealed class Wave16NavigationAndSafetyTests
{
    private static void ResetWave16Cvars()
    {
        TrainingEnv.ExtraCvars.Remove("bot_neural_safety_verifier");
        TrainingEnv.ExtraCvars.Remove("bot_neural_failure_replay");
        if (Api.Services is not null)
        {
            Cvars.Set("bot_neural_safety_verifier", "0");
            Cvars.Set("bot_neural_failure_replay", "0");
        }
    }

    // =============================================================================================
    // Shared Contract: bot_neural_safety_verifier default 0, NavFieldIo.Version = 4, frozen 576/322
    // =============================================================================================

    [Fact]
    public void Wave16_SharedContract_SafetyVerifierCvarDefaultsZero_AndLayoutsFrozen()
    {
        var store = new CvarService();
        Cvars.RegisterDefaultsInto(store);

        Assert.True(store.Has("bot_neural_safety_verifier"));
        Assert.Equal("0", store.GetString("bot_neural_safety_verifier"));
        Assert.Equal(0f, store.GetFloat("bot_neural_safety_verifier"));

        Assert.Equal(4, NavFieldIo.Version);
        Assert.Equal(576, NeuralObservation.Size);
        Assert.Equal(322, NeuralObservation.LegacySize);
        Assert.Equal(0xc3ef4af651a12912UL, NeuralLayoutDescriptor.CurrentFingerprint);
        Assert.Equal(0x0a87e28dc85c9e5eUL, NeuralLayoutDescriptor.LegacyFingerprint);
        Assert.Equal(23, ActionSpace.Size);
        Assert.Equal(8, ActionEncoding.Size);
    }

    // =============================================================================================
    // F1 — Refined Physics Death Taxonomy & Backward-Compatible ReplayOutcomeEvent / Episode Record
    // =============================================================================================

    [Fact]
    public void Wave16_F1_DeathTaxonomy_SeparatesTriggerHurt_SkyDrop_DeepFall_Lava_Slime_Weapon_Unknown()
    {
        // Regression fix for FailureReplay.cs:601-624: Triggers.HurtTouch deals DeathTypes.Void,
        // so inflictor="trigger_hurt" MUST classify as TriggerHurt / lethal_trigger BEFORE generic "void"!
        Assert.Equal(
            ReplayDeathCause.TriggerHurt,
            FailureReplayJson.ClassifyDeathCause(2, DeathTypes.Void, "trigger_hurt"));
        Assert.Equal(
            ReplayDeathCause.TriggerHurt,
            FailureReplayJson.ClassifyDeathCause(2, "void", "trigger_hurt#36"));
        Assert.Equal(
            ReplayDeathSubtype.LethalTrigger,
            FailureReplayJson.ClassifyDeathSubtype(2, DeathTypes.Void, "trigger_hurt", inflictorDamage: 10000f, fallDistance: 12f, hitSkyOrOutOfBounds: false));
        Assert.Equal("lethal_trigger", FailureReplayJson.DeathSubtypeName(ReplayDeathSubtype.LethalTrigger));

        // Low-damage trigger_hurt (< 1000 dmg) -> damage_trigger.
        Assert.Equal(
            ReplayDeathSubtype.DamageTrigger,
            FailureReplayJson.ClassifyDeathSubtype(2, DeathTypes.Void, "trigger_hurt", inflictorDamage: 25f, fallDistance: 0f, hitSkyOrOutOfBounds: false));
        Assert.Equal("damage_trigger", FailureReplayJson.DeathSubtypeName(ReplayDeathSubtype.DamageTrigger));

        // Falling >= 512 qu into a sky/void kill trigger -> sky_drop (while preserving inflictor cause TriggerHurt).
        Assert.Equal(
            ReplayDeathSubtype.SkyDrop,
            FailureReplayJson.ClassifyDeathSubtype(2, DeathTypes.Void, "trigger_hurt", inflictorDamage: 10000f, fallDistance: 1200f, hitSkyOrOutOfBounds: true));

        // OutcomeCode 3 (fell below WorldMins.Z - 512) -> FallVoid + sky_drop.
        Assert.Equal(ReplayDeathCause.FallVoid, FailureReplayJson.ClassifyDeathCause(3, null, null));
        Assert.Equal(ReplayDeathSubtype.SkyDrop, FailureReplayJson.ClassifyDeathSubtype(3, null, null));
        Assert.Equal("sky_drop", FailureReplayJson.DeathSubtypeName(ReplayDeathSubtype.SkyDrop));

        // Fall damage impact onto solid floor -> FallVoid + deep_fall.
        Assert.Equal(ReplayDeathCause.FallVoid, FailureReplayJson.ClassifyDeathCause(2, DeathTypes.Fall, null));
        Assert.Equal(
            ReplayDeathSubtype.DeepFall,
            FailureReplayJson.ClassifyDeathSubtype(2, DeathTypes.Fall, null, inflictorDamage: 100f, fallDistance: 480f, hitSkyOrOutOfBounds: false));
        Assert.Equal("deep_fall", FailureReplayJson.DeathSubtypeName(ReplayDeathSubtype.DeepFall));

        // Lava, slime, weapon, turret, and unknown.
        Assert.Equal(ReplayDeathCause.Lava, FailureReplayJson.ClassifyDeathCause(2, DeathTypes.Lava, null));
        Assert.Equal(ReplayDeathSubtype.Lava, FailureReplayJson.ClassifyDeathSubtype(2, DeathTypes.Lava, null));
        Assert.Equal(ReplayDeathCause.Slime, FailureReplayJson.ClassifyDeathCause(2, DeathTypes.Slime, null));
        Assert.Equal(ReplayDeathSubtype.Slime, FailureReplayJson.ClassifyDeathSubtype(2, DeathTypes.Slime, null));
        Assert.Equal(ReplayDeathCause.Turret, FailureReplayJson.ClassifyDeathCause(2, "turret_plasma", "turret_projectile"));
        Assert.Equal(ReplayDeathSubtype.Weapon, FailureReplayJson.ClassifyDeathSubtype(2, "turret_plasma", "turret_projectile"));
        Assert.Equal(ReplayDeathCause.WeaponSelf, FailureReplayJson.ClassifyDeathCause(2, "devastator", null, isSelfKill: true));
        Assert.Equal(ReplayDeathSubtype.Weapon, FailureReplayJson.ClassifyDeathSubtype(2, "devastator", null, isWeaponKill: true));
        Assert.Equal(ReplayDeathCause.Unknown, FailureReplayJson.ClassifyDeathCause(2, null, null));
        Assert.Equal(ReplayDeathSubtype.Unknown, FailureReplayJson.ClassifyDeathSubtype(2, null, null));
        Assert.Equal(ReplayDeathSubtype.None, FailureReplayJson.ClassifyDeathSubtype(1, null, null));
        Assert.Null(FailureReplayJson.DeathSubtypeName(ReplayDeathSubtype.None));

        // Additive optional deathSubtype on ReplayOutcomeEvent round-trips cleanly AND remains backward compatible
        // with legacy Wave 15 JSONL lines lacking deathSubtype under FailureReplayJson.StrictOptions.
        var evWithSubtype = new ReplayOutcomeEvent(
            "w16-run", 0, 1, 1, "t-001", new string('a', 64), new string('b', 64),
            6, "afterslime", (byte)ReplaySource.FreshOrdinary, 0, 0, 2, (byte)ReplayDeathCause.TriggerHurt,
            120, 0f, 0.4f, 0.45f, 1500f, 0, 0, 0, null, DeathSubtype: "lethal_trigger");
        string jsonWith = System.Text.Json.JsonSerializer.Serialize(evWithSubtype, FailureReplayJson.StrictOptions);
        Assert.Contains("\"deathSubtype\":\"lethal_trigger\"", jsonWith, StringComparison.Ordinal);
        Assert.True(FailureReplayJson.TryDeserializeOutcomeEvent(jsonWith, out ReplayOutcomeEvent? parsedNew, out string? errNew), errNew);
        Assert.Equal("lethal_trigger", parsedNew!.DeathSubtype);

        // Strip deathSubtype to simulate a legacy Wave 15 JSONL event.
        string legacyJson = jsonWith.Replace(",\"deathSubtype\":\"lethal_trigger\"", "", StringComparison.Ordinal);
        Assert.True(FailureReplayJson.TryDeserializeOutcomeEvent(legacyJson, out ReplayOutcomeEvent? parsedLegacy, out string? errLegacy), errLegacy);
        Assert.Null(parsedLegacy!.DeathSubtype);

        // End-to-end live GameWorld + TrainingEnv trigger_hurt death emits death_subtype = "lethal_trigger"!
        var env = new TrainingEnv(new TrainingEnv.Config
        {
            Agents = 1,
            Stage = CourseGenerator.Stage.Flat,
            Seed = 1611,
            BenchMode = true,
            RecordEpisodes = true,
        });
        var obs = new float[TrainingEnv.ObservationSize];
        var rew = new float[1];
        var done = new byte[1];
        var trunc = new byte[1];
        var act = new float[ActionEncoding.Size];
        try
        {
            env.Reset(obs);
            Player bot = env.AgentPlayer(0);
            Entity hurt = Api.Entities.Spawn();
            hurt.ClassName = "trigger_hurt";
            hurt.Dmg = 10000f;
            Combat.Damage(bot, hurt, hurt, 10000f, DeathTypes.Void, bot.Origin, Vector3.Zero);
            env.Step(act, obs, rew, done, trunc);

            Assert.Single(env.CompletedEpisodes);
            Assert.Equal("died", env.CompletedEpisodes[0].Outcome);
            Assert.Equal("lethal_trigger", env.CompletedEpisodes[0].DeathSubtype);
            Assert.StartsWith("trigger_hurt#", env.CompletedEpisodes[0].Inflictor ?? "", StringComparison.Ordinal);
        }
        finally
        {
            env.Shutdown();
        }
    }

    // =============================================================================================
    // F2a — Missing Lateral Floor Exposure Fix (MapCourseSource.IsRouteExposed)
    // =============================================================================================

    [Fact]
    public void Wave16_F2a_MissingLateralFloorCountsAsExposure_UnlessSolidWallOrVerifiedTransit()
    {
        // 1. Narrow 32-qu bridge (1 cell wide) over completely empty void (missing lateral floor -> !TrySampleBelow).
        var bridgeCol = new CollisionWorld();
        bridgeCol.AddBrush(Brush.FromBox(new Vector3(-16f, -16f, -32f), new Vector3(656f, 16f, 0f), SuperContents.Solid));
        bridgeCol.BuildGrid();
        NavField bridgeField = NavFieldBaker.Bake(bridgeCol, "w16_bridge_open", bridgeCol.GetGeometryHash());
        Vector3 spawn = new(32f, 0f, 24f);
        Vector3 goal = new(608f, 0f, 24f);
        NavDistanceField bridgeDist = NavDistanceField.Build(bridgeField, goal);
        Assert.True(bridgeDist.DistanceAt(spawn) < NavDistanceField.Unreachable);

        // Missing lateral floor over open air MUST be classified as exposed both with and without CollisionWorld!
        Assert.True(MapCourseSource.IsRouteExposed(bridgeField, bridgeDist, spawn, world: null),
            "narrow walkway with missing lateral floor MUST be detected as exposed (no CollisionWorld)");
        Assert.True(MapCourseSource.IsRouteExposed(bridgeField, bridgeDist, spawn, world: bridgeCol),
            "narrow walkway with open-air missing lateral floor MUST be detected as exposed (with CollisionWorld)");

        // 2. Identical narrow corridor flanked by solid walls on both sides (Y < -16 and Y > +16):
        //    !TrySampleBelow still fails inside the walls, but solid walls physically protect the route!
        var walledCol = new CollisionWorld();
        walledCol.AddBrush(Brush.FromBox(new Vector3(-32f, -64f, -32f), new Vector3(672f, 64f, 0f), SuperContents.Solid));
        walledCol.AddBrush(Brush.FromBox(new Vector3(-32f, 16f, 0f), new Vector3(672f, 64f, 160f), SuperContents.Solid));
        walledCol.AddBrush(Brush.FromBox(new Vector3(-32f, -64f, 0f), new Vector3(672f, -16f, 160f), SuperContents.Solid));
        walledCol.BuildGrid();
        NavField walledField = NavFieldBaker.Bake(walledCol, "w16_corridor_walled", walledCol.GetGeometryHash());
        NavDistanceField walledDist = NavDistanceField.Build(walledField, goal);
        Assert.True(walledDist.DistanceAt(spawn) < NavDistanceField.Unreachable);
        Assert.False(MapCourseSource.IsRouteExposed(walledField, walledDist, spawn, world: walledCol),
            "solid walls beside a narrow corridor must NOT be falsely flagged as missing-floor exposure");

        // 3. Verified teleporter crossing across an empty void gap MUST NOT be flagged as exposed!
        var teleCol = new CollisionWorld();
        teleCol.AddBrush(Brush.FromBox(new Vector3(-160f, -160f, -32f), new Vector3(160f, 160f, 0f), SuperContents.Solid));
        teleCol.AddBrush(Brush.FromBox(new Vector3(840f, -160f, -32f), new Vector3(1160f, 160f, 0f), SuperContents.Solid));
        teleCol.BuildGrid();

        var gw = new GameWorld(teleCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_teleport", new Vector3(0f, 0f, 16f))
            {
                Fields =
                {
                    ["mins"] = "-64 -64 -16",
                    ["maxs"] = "64 64 48",
                    ["target"] = "dest_safe",
                },
            },
            new("info_teleport_destination", new Vector3(1000f, 0f, 24f))
            {
                Fields = { ["targetname"] = "dest_safe" },
            },
        });
        gw.Boot("dm");
        try
        {
            NavField teleField = NavFieldBaker.Bake(teleCol, "w16_tele_safe", teleCol.GetGeometryHash(), gw.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
            (int dests, int sources) = NavDistanceField.RegisterWarps(teleField, feats, teleCol);
            Assert.True(dests >= 1 && sources >= 1, "valid teleporter across void gap must register");

            NavDistanceField teleDist = NavDistanceField.Build(teleField, new Vector3(1000f, 0f, 24f));
            Assert.True(teleDist.DistanceAt(new Vector3(0f, 0f, 24f)) < NavDistanceField.Unreachable);
            Assert.True(teleDist.HasVerifiedTransitFrom(new Vector3(0f, 0f, 24f)));
            Assert.False(MapCourseSource.IsRouteExposed(teleField, teleDist, new Vector3(0f, 0f, 24f), teleCol));
        }
        finally
        {
            gw.Shutdown();
        }
    }

    // =============================================================================================
    // F2b — Executable Warp / Teleporter / Jump-Pad Validation (NavDistanceField.RegisterWarps)
    // =============================================================================================

    [Fact]
    public void Wave16_F2b_RegisterWarps_RejectsLethalBlockedTeleporterAndBrokenJumpPad_AcceptsValid()
    {
        // --- Part A: Teleporter exits (lethal hurt box, solid wall embedded, void drop, vs valid safe exit) ---
        var col = new CollisionWorld();
        // Pad A (source room): X in [-160, 160], Y in [-160, 160], floor Z = 0
        col.AddBrush(Brush.FromBox(new Vector3(-160f, -160f, -32f), new Vector3(160f, 160f, 0f), SuperContents.Solid));
        // Room B (lethal hurt exit): X in [400, 720], Y in [-160, 160], floor Z = 0
        col.AddBrush(Brush.FromBox(new Vector3(400f, -160f, -32f), new Vector3(720f, 160f, 0f), SuperContents.Solid));
        // Room C (blocked solid exit): X in [900, 1220], solid block filling [960..1160, -80..80, 0..128]
        col.AddBrush(Brush.FromBox(new Vector3(900f, -160f, -32f), new Vector3(1220f, 160f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(960f, -80f, 0f), new Vector3(1160f, 80f, 128f), SuperContents.Solid));
        // Room D (valid clear exit): X in [1400, 1720], Y in [-160, 160], floor Z = 0
        col.AddBrush(Brush.FromBox(new Vector3(1400f, -160f, -32f), new Vector3(1720f, 160f, 0f), SuperContents.Solid));
        col.BuildGrid();

        // Subtest 1: Teleporter into lethal trigger_hurt -> REJECTED!
        var gwHurt = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_teleport", new Vector3(0f, 0f, 16f))
            {
                Fields = { ["mins"] = "-64 -64 -16", ["maxs"] = "64 64 48", ["target"] = "dest_hurt" },
            },
            new("info_teleport_destination", new Vector3(560f, 0f, 24f))
            {
                Fields = { ["targetname"] = "dest_hurt" },
            },
            new("trigger_hurt", new Vector3(560f, 0f, 32f))
            {
                Fields = { ["mins"] = "-96 -96 -32", ["maxs"] = "96 96 96", ["dmg"] = "10000" },
            },
        });
        gwHurt.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w16_tele_hurt", col.GetGeometryHash(), gwHurt.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gwHurt.Services.EntityTable.All, gwHurt.Warpzones.Zones);
            (int dests, int sources) = NavDistanceField.RegisterWarps(field, feats, col);
            Assert.Equal(0, dests);
            Assert.Equal(0, sources);
        }
        finally { gwHurt.Shutdown(); }

        // Subtest 2: Teleporter embedded in solid wall -> REJECTED!
        var gwSolid = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_teleport", new Vector3(0f, 0f, 16f))
            {
                Fields = { ["mins"] = "-64 -64 -16", ["maxs"] = "64 64 48", ["target"] = "dest_solid" },
            },
            new("info_teleport_destination", new Vector3(1060f, 0f, 24f))
            {
                Fields = { ["targetname"] = "dest_solid" },
            },
        });
        gwSolid.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w16_tele_solid", col.GetGeometryHash(), gwSolid.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gwSolid.Services.EntityTable.All, gwSolid.Warpzones.Zones);
            (int dests, int sources) = NavDistanceField.RegisterWarps(field, feats, col);
            Assert.Equal(0, dests);
            Assert.Equal(0, sources);
        }
        finally { gwSolid.Shutdown(); }

        // Subtest 3: Teleporter onto clean occupiable standable floor -> ACCEPTED!
        var gwOk = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_teleport", new Vector3(0f, 0f, 16f))
            {
                Fields = { ["mins"] = "-64 -64 -16", ["maxs"] = "64 64 48", ["target"] = "dest_ok" },
            },
            new("info_teleport_destination", new Vector3(1560f, 0f, 24f))
            {
                Fields = { ["targetname"] = "dest_ok" },
            },
        });
        gwOk.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w16_tele_ok", col.GetGeometryHash(), gwOk.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gwOk.Services.EntityTable.All, gwOk.Warpzones.Zones);
            (int dests, int sources) = NavDistanceField.RegisterWarps(field, feats, col);
            Assert.Equal(1, dests);
            Assert.True(sources >= 1);
        }
        finally { gwOk.Shutdown(); }

        // --- Part B: Jump-pad trajectory validation (low blocking ceiling -> rejected; lethal landing -> rejected; clean arc -> accepted) ---
        var padBlockedCol = new CollisionWorld();
        padBlockedCol.AddBrush(Brush.FromBox(new Vector3(-160f, -160f, -32f), new Vector3(160f, 160f, 0f), SuperContents.Solid));
        padBlockedCol.AddBrush(Brush.FromBox(new Vector3(440f, -160f, 168f), new Vector3(760f, 160f, 200f), SuperContents.Solid));
        // Solid low ceiling directly over launch pad at Z in [96, 128] blocking the vertical launch!
        padBlockedCol.AddBrush(Brush.FromBox(new Vector3(-160f, -160f, 96f), new Vector3(160f, 160f, 128f), SuperContents.Solid));
        padBlockedCol.BuildGrid();

        var gwPadBlocked = new GameWorld(padBlockedCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_push", new Vector3(0f, 0f, 16f))
            {
                Fields = { ["mins"] = "-48 -48 -16", ["maxs"] = "48 48 32", ["target"] = "pad_tgt", ["height"] = "128" },
            },
            new("target_position", new Vector3(600f, 0f, 224f))
            {
                Fields = { ["targetname"] = "pad_tgt" },
            },
        });
        gwPadBlocked.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(padBlockedCol, "w16_pad_blocked", padBlockedCol.GetGeometryHash(), gwPadBlocked.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gwPadBlocked.Services.EntityTable.All, gwPadBlocked.Warpzones.Zones);
            (int dests, int sources) = NavDistanceField.RegisterWarps(field, feats, padBlockedCol);
            Assert.Equal(0, dests);
            Assert.Equal(0, sources);
        }
        finally { gwPadBlocked.Shutdown(); }

        // Clean unobstructed jump pad launching from floor Z=0 up to upper deck Z=200 -> ACCEPTED!
        var padClearCol = new CollisionWorld();
        padClearCol.AddBrush(Brush.FromBox(new Vector3(-160f, -160f, -32f), new Vector3(160f, 160f, 0f), SuperContents.Solid));
        padClearCol.AddBrush(Brush.FromBox(new Vector3(440f, -160f, 168f), new Vector3(760f, 160f, 200f), SuperContents.Solid));
        padClearCol.BuildGrid();

        var gwPadClear = new GameWorld(padClearCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_push", new Vector3(0f, 0f, 16f))
            {
                Fields = { ["mins"] = "-48 -48 -16", ["maxs"] = "48 48 32", ["target"] = "pad_tgt_ok", ["height"] = "128" },
            },
            new("target_position", new Vector3(600f, 0f, 224f))
            {
                Fields = { ["targetname"] = "pad_tgt_ok" },
            },
        });
        gwPadClear.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(padClearCol, "w16_pad_ok", padClearCol.GetGeometryHash(), gwPadClear.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gwPadClear.Services.EntityTable.All, gwPadClear.Warpzones.Zones);
            (int dests, int sources) = NavDistanceField.RegisterWarps(field, feats, padClearCol);
            Assert.Equal(1, dests);
            Assert.True(sources >= 1);

            NavDistanceField route = NavDistanceField.Build(field, new Vector3(600f, 0f, 224f));
            Assert.True(route.DistanceAt(new Vector3(0f, 0f, 24f)) < NavDistanceField.Unreachable);
        }
        finally { gwPadClear.Shutdown(); }
    }

    // =============================================================================================
    // F2c — Layer-Specific Span Bans, 2-Loop Forced Distinct Successor, 32-Step Safe Breadcrumb
    //       Backtrack, AND 0 B Hot-Path Allocations
    // =============================================================================================

    [Fact]
    public void Wave16_F2c_TwoLoopForcedDistinctSuccessor_Then32StepSafeBreadcrumbBacktrack_ZeroAllocs()
    {
        // Large open safe floor X in [-512, 512], Y in [-512, 512], Z = 0, with a trigger_hurt box on one side
        // so forced distinct successor and breadcrumb backtrack MUST avoid hurt geometry too.
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -32f), new Vector3(512f, 512f, 0f), SuperContents.Solid));
        col.BuildGrid();

        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-320f, 0f, 24f)),
            new("trigger_hurt", new Vector3(0f, -320f, 32f))
            {
                Fields = { ["mins"] = "-96 -96 -32", ["maxs"] = "96 96 96", ["dmg"] = "10000" },
            },
        });
        gw.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w16_antiloop", col.GetGeometryHash(), gw.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);

            Vector3 realGoal = new(448f, 0f, 24f);
            NavDistanceField route = NavDistanceField.Build(field, realGoal);

            Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w16loop").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Flags |= EntFlags.OnGround;

            var detour = new NeuralStagnantDetour();
            // Pin initial best distance very close (50 qu) so walking around X=0..128 never makes 96u net progress.
            detour.Reset(new Vector3(-288f, 0f, 24f), initialDist: 50f);

            // 1. Walk safe confirmed breadcrumb trail along Y = 0 from X = -288 to X = 0.
            for (int k = 0; k <= 4; k++)
            {
                bot.Origin = new Vector3(-288f + k * 64f, 0f, 24f);
                bot.Flags |= EntFlags.OnGround;
                detour.Update(bot, field, route, realGoal, enabled: true, out _, features);
            }
            Assert.True(detour.BreadcrumbCount >= 5);

            // 2. Simulate repeated span loops around X in [0, 96], Y in [0, 96] without making 96u net progress.
            Vector3[] loopPts =
            {
                new(0f, 0f, 24f),
                new(64f, 0f, 24f),
                new(64f, 64f, 24f),
                new(0f, 64f, 24f),
            };

            bool sawLoop1 = false;
            bool sawForcedSuccessor = false;
            Vector3 forcedPoint = Vector3.Zero;
            int plannedFromSpan = -1;
            int plannedToSpan = -1;
            Vector3 originAtForced = Vector3.Zero;

            for (int step = 0; step < 360; step++)
            {
                bot.Origin = loopPts[step % loopPts.Length];
                bot.Flags |= EntFlags.OnGround;
                bool active = detour.Update(bot, field, route, realGoal, enabled: true, out Vector3 dp, features);

                if (detour.SpanLoopDetections >= 1)
                    sawLoop1 = true;

                if (active && detour.IsForcedSuccessorActive)
                {
                    sawForcedSuccessor = true;
                    forcedPoint = dp;
                    originAtForced = bot.Origin;
                    route.TryGetPlannedEdge(originAtForced, out plannedFromSpan, out plannedToSpan, out _);
                    break;
                }
            }

            Assert.True(sawLoop1, "expected first span-loop detection to fire");
            Assert.True(sawForcedSuccessor, "expected 2 repeated loop detections without 96u net progress to force a distinct verified successor");
            Assert.True(detour.ForcedSuccessorTriggers >= 1);
            Assert.True(detour.LoopDetectionsWithoutNetProgress >= NeuralStagnantDetour.LoopDetectionsBeforeForcedSuccessor);

            // Layer-specific planned edge (plannedFromSpan -> plannedToSpan) MUST be banned!
            Assert.True(plannedFromSpan >= 0 && plannedToSpan >= 0);
            Assert.True(detour.IsSpanEdgeBanned(plannedFromSpan, plannedToSpan),
                "failing layer-specific (fromSpanIdx, toSpanIdx) transition MUST be recorded in edge-ban ring");

            // Forced successor MUST be genuinely distinct from banned plannedToSpan and strictly hull/floor/hurt safe!
            Assert.True(route.TryResolveSpanIndex(forcedPoint, out int forcedSpan));
            Assert.NotEqual(plannedToSpan, forcedSpan);
            Assert.False(detour.IsSpanEdgeBanned(plannedFromSpan, forcedSpan));
            Assert.True(NeuralStagnantDetour.IsHullAndFloorSafe(bot, originAtForced, forcedPoint, bot.Mins, bot.Maxs, field, features));

            // 3. Stall for 32 decisions without 96u net progress -> MUST backtrack to a confirmed safe breadcrumb!
            bool sawBreadcrumbBacktrack = false;
            Vector3 bcTarget = Vector3.Zero;
            for (int s = 0; s < NeuralStagnantDetour.StalledDecisionsBeforeBreadcrumbBacktrack + 2; s++)
            {
                bot.Origin = originAtForced;
                bot.Flags |= EntFlags.OnGround;
                bool active = detour.Update(bot, field, route, realGoal, enabled: true, out Vector3 dp, features);
                if (active && detour.IsBreadcrumbBacktrackActive)
                {
                    sawBreadcrumbBacktrack = true;
                    bcTarget = dp;
                    break;
                }
            }

            Assert.True(sawBreadcrumbBacktrack,
                "after 32 stalled decisions following forced distinct successor without 96u progress, MUST backtrack to a confirmed safe breadcrumb");
            Assert.True(detour.BreadcrumbBacktrackTriggers >= 1);
            Assert.True(NeuralStagnantDetour.IsHullAndFloorSafe(bot, originAtForced, bcTarget, bot.Mins, bot.Maxs, field, features));
            // Previously failed forced successor edge MUST now also be banned so it is never re-selected!
            Assert.True(detour.IsSpanEdgeBanned(plannedFromSpan, forcedSpan));

            // 4. Verify 0 B heap allocations across hot-path Update + forced successor + breadcrumb backtrack + PopulateContext!
            var allocDetour = new NeuralStagnantDetour();
            allocDetour.Reset(new Vector3(-288f, 0f, 24f), initialDist: 50f);
            // Warm up JIT on all paths first.
            for (int k = 0; k <= 4; k++)
            {
                bot.Origin = new Vector3(-288f + k * 64f, 0f, 24f);
                allocDetour.Update(bot, field, route, realGoal, enabled: true, out _, features);
            }
            for (int s = 0; s < 300; s++)
            {
                bot.Origin = loopPts[s % loopPts.Length];
                allocDetour.Update(bot, field, route, realGoal, enabled: true, out _, features);
            }

            allocDetour.Reset(new Vector3(-288f, 0f, 24f), initialDist: 50f);
            var intent = new MoveIntent { Route = route };
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int k = 0; k <= 4; k++)
            {
                bot.Origin = new Vector3(-288f + k * 64f, 0f, 24f);
                allocDetour.Update(bot, field, route, realGoal, enabled: true, out _, features);
                allocDetour.PopulateContext(bot.Origin, realGoal, field, ref intent);
            }
            for (int s = 0; s < 320; s++)
            {
                bot.Origin = loopPts[s % loopPts.Length];
                allocDetour.Update(bot, field, route, realGoal, enabled: true, out _, features);
                allocDetour.PopulateContext(bot.Origin, realGoal, field, ref intent);
            }
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Assert.Equal(0L, allocBytes);
        }
        finally
        {
            gw.Shutdown();
        }
    }

    // =============================================================================================
    // F3 — Training-Only Forward Physics Trajectory Safety Verifier (0 Cost Off, 0 B Alloc, 0 S12)
    // =============================================================================================

    [Fact]
    public void Wave16_F3_SafetyVerifier_DetectsFatalLedgeJump_FindsSafeAlternative_ZeroAlloc_AndStrictGating()
    {
        // Arena: high platform X in [-256, 64], Y in [-192, 192], Z = 0; open abyss past X > 64 with
        // a lethal trigger_hurt pit at Z in [-256, -96].
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(64f, 192f, 0f), SuperContents.Solid));
        col.BuildGrid();

        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-128f, 0f, 24f)),
            new("trigger_hurt", new Vector3(320f, 0f, -176f))
            {
                Fields = { ["mins"] = "-256 -256 -80", ["maxs"] = "256 256 80", ["dmg"] = "10000" },
            },
        });
        gw.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w16_ledge", col.GetGeometryHash(), gw.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(-192f, 0f, 24f));

            Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w16sv").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(24f, 0f, 24f); // grounded 40 qu before cliff edge X = 64
            bot.Velocity = new Vector3(360f, 0f, 0f); // sprinting toward cliff edge!
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);

            var obs = new float[NeuralObservation.Size];
            obs[NeuralObservation.OffContext + 28] = 1f; // projected landing warning active

            var fatalJump = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true };
            var safeBrake = new NeuralAction { MoveForward = -1f, MoveRight = 0f, Jump = false };

            var verifier = new NeuralSafetyVerifier();
            Vector3 savedOrigin = bot.Origin;
            Vector3 savedVel = bot.Velocity;
            EntFlags savedFlags = bot.Flags;

            // 1. Fatal jump off cliff -> detected as unsafe AND safe braking/redirection alternative found!
            SafetyVerificationResult resFatal = verifier.Evaluate(
                bot, in fatalJump, Vector3.UnitX, obs, field, route, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);

            Assert.True(resFatal.Evaluated);
            Assert.True(resFatal.ChosenUnsafe, "fatal jump into void/trigger_hurt MUST be flagged unsafe");
            Assert.True(resFatal.SafeAlternativeFound, "verifier MUST find a safe braking/redirection alternative");
            Assert.NotEqual(SafetyAlternativeKind.None, resFatal.BestAlternative);
            Assert.InRange(resFatal.Penalty, 0.001f, NeuralSafetyVerifier.MaxHazardPenalty);

            // Live bot MUST NOT be mutated by forward physics rollout!
            Assert.Equal(savedOrigin, bot.Origin);
            Assert.Equal(savedVel, bot.Velocity);
            Assert.Equal(savedFlags, bot.Flags);

            // 2. Safe counter-brake -> chosen action itself is SAFE -> 0 penalty!
            SafetyVerificationResult resSafe = verifier.Evaluate(
                bot, in safeBrake, Vector3.UnitX, obs, field, route, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
            Assert.True(resSafe.Evaluated);
            Assert.False(resSafe.ChosenUnsafe);
            Assert.Equal(0f, resSafe.Penalty);

            // 3. Stage 12 MUST strictly suppress penalty to 0.0 (preserving bounded S12 reward contract)!
            SafetyVerificationResult resS12 = verifier.Evaluate(
                bot, in fatalJump, Vector3.UnitX, obs, field, route, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: true);
            Assert.False(resS12.Evaluated);
            Assert.Equal(0f, resS12.Penalty);

            // 4. Zero heap allocations on warmed Evaluate!
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10; i++)
            {
                _ = verifier.Evaluate(
                    bot, in fatalJump, Vector3.UnitX, obs, field, route, features,
                    gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
            }
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Assert.Equal(0L, allocBytes);
        }
        finally
        {
            gw.Shutdown();
        }
    }

    [Fact]
    public void Wave16_F3_SafetyVerifier_SuppressesVerifiedGapJump_AndZeroCostWhenCvarZeroOrBenchMode()
    {
        // Verified gap jump: Platform A X in [-256, 0], 140-qu gap, Platform B X in [140, 512], both Z = 0.
        var gapCol = new CollisionWorld();
        gapCol.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(0f, 192f, 0f), SuperContents.Solid));
        gapCol.AddBrush(Brush.FromBox(new Vector3(140f, -192f, -32f), new Vector3(512f, 192f, 0f), SuperContents.Solid));
        gapCol.BuildGrid();

        var gw = new GameWorld(gapCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-128f, 0f, 24f)),
        });
        gw.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(gapCol, "w16_gap_jump", gapCol.GetGeometryHash(), gw.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(400f, 0f, 24f));

            Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w16gap").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(-24f, 0f, 24f);
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);

            var obs = new float[NeuralObservation.Size];
            var gapJump = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true };

            var verifier = new NeuralSafetyVerifier();
            SafetyVerificationResult res = verifier.Evaluate(
                bot, in gapJump, Vector3.UnitX, obs, field, route, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: gapCol.WorldMins.Z, isStage12: false);
            Assert.True(res.Evaluated);
            Assert.False(res.ChosenUnsafe, "verified gap jump that lands safely for >= 8 supported ticks MUST NOT be penalized");
            Assert.Equal(0f, res.Penalty);
        }
        finally
        {
            gw.Shutdown();
        }

        // Strict gating on TrainingEnv: 0 cost when cvar=0, strictly off in BenchMode even if cvar=1,
        // and strictly off on Stage 12 even if cvar=1!
        ResetWave16Cvars();
        try
        {
            var envOff = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                Stage = CourseGenerator.Stage.Flat,
                Seed = 1601,
                BenchMode = false,
            });
            var obsOff = new float[TrainingEnv.ObservationSize];
            var rewOff = new float[1];
            var doneOff = new byte[1];
            var truncOff = new byte[1];
            var act = new float[ActionEncoding.Size];
            act[0] = 1f;
            envOff.Reset(obsOff);
            Assert.False(envOff.IsSafetyVerifierActive);
            envOff.Step(act, obsOff, rewOff, doneOff, truncOff);
            Assert.Null(envOff.SafetyVerifier);
            envOff.Shutdown();

            TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "1";
            var envBench = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                Stage = CourseGenerator.Stage.Flat,
                Seed = 1601,
                BenchMode = true,
            });
            envBench.Reset(obsOff);
            Assert.False(envBench.IsSafetyVerifierActive, "BenchMode MUST keep safety verifier strictly off");
            envBench.Step(act, obsOff, rewOff, doneOff, truncOff);
            Assert.Null(envBench.SafetyVerifier);
            envBench.Shutdown();

            var envS12 = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 1601,
                BenchMode = false,
            });
            Assert.False(envS12.IsSafetyVerifierActive, "Stage 12 ArrivalHold MUST keep safety verifier strictly off (0 reward perturbation)");
        }
        finally
        {
            ResetWave16Cvars();
        }
    }
}

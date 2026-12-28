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
using VortexArena.Server.Bot;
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
        Assert.Equal(608, NeuralObservation.Size);
        Assert.Equal(576, NeuralObservation.V2Size);
        Assert.Equal(322, NeuralObservation.LegacySize);
        Assert.Equal(0xc3e0b62f77802cc3UL, NeuralLayoutDescriptor.CurrentFingerprint);
        Assert.Equal(0xc3ef4af651a12912UL, NeuralLayoutDescriptor.V2Fingerprint);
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

    // =============================================================================================
    // Wave 16 Pre-Launch Audit Probes — Findings #1, #2, #3
    // =============================================================================================

    [Fact]
    public void Wave16_AuditF1_SafetyVerifier_Tick69LowerDeckLandingZeroPenalty_AndAbstainWhenAirborneAtCap()
    {
        // Probe 1a: Astra synthetic gap from (-24, 0, 24) at +360 onto lower deck starting at x=430, z=-176.
        // PlayerPhysics.Move lands safely at tick ~69 and stays supported >= 32 ticks -> MUST receive 0.0 penalty!
        var lowerDeckCol = new CollisionWorld();
        lowerDeckCol.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(0f, 192f, 0f), SuperContents.Solid));
        lowerDeckCol.AddBrush(Brush.FromBox(new Vector3(430f, -192f, -208f), new Vector3(960f, 192f, -176f), SuperContents.Solid));
        lowerDeckCol.BuildGrid();

        var gw = new GameWorld(lowerDeckCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-128f, 0f, 24f)),
        });
        gw.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(lowerDeckCol, "w16_audit_f1_lowerdeck", lowerDeckCol.GetGeometryHash(), gw.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(800f, 0f, -152f));

            Player bot = gw.Clients.ClientConnect(isBot: true, netName: "f1lower").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(-24f, 0f, 24f);
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);

            var obs = new float[NeuralObservation.Size];
            obs[NeuralObservation.OffContext + 28] = 1f;
            var gapJump = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true };

            var verifier = new NeuralSafetyVerifier();
            SafetyVerificationResult res = verifier.Evaluate(
                bot, in gapJump, Vector3.UnitX, obs, field, route, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: lowerDeckCol.WorldMins.Z, isStage12: false);

            Assert.True(res.Evaluated);
            Assert.False(res.ChosenUnsafe, "lower-deck gap landing safely at tick 69 MUST NOT be flagged unsafe");
            Assert.False(res.Uncertain);
            Assert.Equal(0f, res.Penalty);

            // Verify 0 B heap allocations on warmed extended airborne rollout.
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 8; i++)
            {
                _ = verifier.Evaluate(
                    bot, in gapJump, Vector3.UnitX, obs, field, route, features,
                    gw.Time, maxSpeed: 360f, worldMinsZ: lowerDeckCol.WorldMins.Z, isStage12: false);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        }
        finally
        {
            gw.Shutdown();
        }

        // Probe 1b: Still cleanly airborne at ExtendedForecastTicks cap with no lethal hazard/void hit
        // -> MUST abstain (Uncertain = true, ChosenUnsafe = false, Penalty = 0.0f) rather than assuming lethal!
        var highCol = new CollisionWorld();
        highCol.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(0f, 192f, 0f), SuperContents.Solid));
        highCol.BuildGrid();

        var gwHigh = new GameWorld(highCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-128f, 0f, 24f)),
        });
        gwHigh.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(highCol, "w16_audit_f1_abstain", highCol.GetGeometryHash(), gwHigh.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gwHigh.Services.EntityTable.All, gwHigh.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(-192f, 0f, 24f));

            Player bot = gwHigh.Clients.ClientConnect(isBot: true, netName: "f1abstain").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(-24f, 0f, 24f);
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            gwHigh.ServerServices.ServerEntities.LinkPlayer(bot);

            var obs = new float[NeuralObservation.Size];
            obs[NeuralObservation.OffContext + 28] = 1f;
            var leap = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true };

            var verifier = new NeuralSafetyVerifier();
            // Deep worldMinsZ (-8192) with no hurt box / sky / lava hit inside ExtendedForecastTicks (256 ticks = 4.0s, ~5336 qu drop) -> cleanly airborne at cap.
            SafetyVerificationResult res = verifier.Evaluate(
                bot, in leap, Vector3.UnitX, obs, field, route, features,
                gwHigh.Time, maxSpeed: 360f, worldMinsZ: -8192f, isStage12: false);

            Assert.True(res.Evaluated);
            Assert.True(res.Uncertain, "cleanly airborne trajectory at cap with no confirmed hazard MUST abstain as Uncertain");
            Assert.False(res.ChosenUnsafe);
            Assert.Equal(0f, res.Penalty);
        }
        finally
        {
            gwHigh.Shutdown();
        }
    }

    [Fact]
    public void Wave16_AuditF1_SafetyVerifier_BlockedPadZeroRegisteredLinks_DoesNotSuppressVerification()
    {
        // Arena: platform X in [-256, 64], Y in [-192, 192], Z = 0, lethal trigger_hurt pit past X > 64.
        // Blocked jump pad at (0, 0, 16) has a low solid ceiling at Z in [96, 128] so RegisterWarps registers 0 links!
        // Upper target deck at X in [440, 760], Z = 200 IS standable so old exit-only checks falsely passed!
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(64f, 192f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(440f, -192f, 168f), new Vector3(760f, 192f, 200f), SuperContents.Solid));
        // Blocking ceiling ONLY over the blocked pad at Y in [-96, 96], Z in [96, 128].
        col.AddBrush(Brush.FromBox(new Vector3(-80f, -96f, 96f), new Vector3(80f, 96f, 128f), SuperContents.Solid));
        // A second VALID pad at Y = -320 (separate clean deck, unobstructed) to prove exact per-pad identity!
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -448f, -32f), new Vector3(64f, -224f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(440f, -448f, 168f), new Vector3(760f, -224f, 200f), SuperContents.Solid));
        col.BuildGrid();

        // Case A: ONLY the blocked pad exists -> RegisterWarps returns (0, 0).
        var gwBlockedOnly = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-128f, 0f, 24f)),
            new("trigger_push", new Vector3(0f, 0f, 16f))
            {
                Fields = { ["mins"] = "-48 -48 -16", ["maxs"] = "48 48 32", ["target"] = "blocked_tgt", ["height"] = "128" },
            },
            new("target_position", new Vector3(600f, 0f, 224f))
            {
                Fields = { ["targetname"] = "blocked_tgt" },
            },
            new("trigger_hurt", new Vector3(256f, 0f, -176f))
            {
                Fields = { ["mins"] = "-192 -512 -80", ["maxs"] = "192 512 80", ["dmg"] = "10000" },
            },
        });
        gwBlockedOnly.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w16_audit_f1_blockedpad", col.GetGeometryHash(), gwBlockedOnly.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gwBlockedOnly.Services.EntityTable.All, gwBlockedOnly.Warpzones.Zones);
            (int dests, int sources) = NavDistanceField.RegisterWarps(field, features, col);
            Assert.Equal(0, dests);
            Assert.Equal(0, sources);

            NavDistanceField route = NavDistanceField.Build(field, new Vector3(-192f, 0f, 24f));
            Player bot = gwBlockedOnly.Clients.ClientConnect(isBot: true, netName: "f1blk").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(24f, 0f, 24f); // inside blocked pad trigger [-48..48], near cliff X=64!
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            gwBlockedOnly.ServerServices.ServerEntities.LinkPlayer(bot);

            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, gwBlockedOnly.Time),
                "blocked pad with 0 registered links MUST NOT report IsInSafeJumpPadFlight == true");

            var obs = new float[NeuralObservation.Size];
            obs[NeuralObservation.OffContext + 28] = 1f;
            var fatalJump = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true };

            var verifier = new NeuralSafetyVerifier();
            SafetyVerificationResult res = verifier.Evaluate(
                bot, in fatalJump, Vector3.UnitX, obs, field, route, features,
                gwBlockedOnly.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);

            Assert.False(res.SuppressedBySafeTransit, "blocked pad with 0 registered links MUST NOT suppress safety verification");
            Assert.True(res.Evaluated);
            Assert.True(res.ChosenUnsafe);
            Assert.InRange(res.Penalty, 0.001f, NeuralSafetyVerifier.MaxHazardPenalty);
        }
        finally
        {
            gwBlockedOnly.Shutdown();
        }

        // Case B: BOTH the blocked pad AND a separate valid pad exist on the same map.
        // Blocked pad MUST STILL NOT suppress, while the valid pad MUST suppress!
        var gwMixed = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-128f, 0f, 24f)),
            new("trigger_push", new Vector3(0f, 0f, 16f))
            {
                Fields = { ["mins"] = "-48 -48 -16", ["maxs"] = "48 48 32", ["target"] = "blocked_tgt2", ["height"] = "128" },
            },
            new("target_position", new Vector3(600f, 0f, 224f))
            {
                Fields = { ["targetname"] = "blocked_tgt2" },
            },
            new("trigger_push", new Vector3(0f, -320f, 16f))
            {
                Fields = { ["mins"] = "-48 -48 -16", ["maxs"] = "48 48 32", ["target"] = "valid_tgt2", ["height"] = "128" },
            },
            new("target_position", new Vector3(600f, -320f, 224f))
            {
                Fields = { ["targetname"] = "valid_tgt2" },
            },
            new("trigger_hurt", new Vector3(256f, 0f, -176f))
            {
                Fields = { ["mins"] = "-192 -512 -80", ["maxs"] = "192 512 80", ["dmg"] = "10000" },
            },
        });
        gwMixed.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w16_audit_f1_mixedpad", col.GetGeometryHash(), gwMixed.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gwMixed.Services.EntityTable.All, gwMixed.Warpzones.Zones);
            (int dests, int sources) = NavDistanceField.RegisterWarps(field, features, col);
            Assert.Equal(1, dests);
            Assert.True(sources >= 1);

            NavDistanceField route = NavDistanceField.Build(field, new Vector3(-192f, 0f, 24f));
            Player bot = gwMixed.Clients.ClientConnect(isBot: true, netName: "f1mix").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            gwMixed.ServerServices.ServerEntities.LinkPlayer(bot);

            var obs = new float[NeuralObservation.Size];
            obs[NeuralObservation.OffContext + 28] = 1f;
            var fatalJump = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true };
            var verifier = new NeuralSafetyVerifier();

            // Standing on blocked pad -> NOT suppressed!
            bot.Origin = new Vector3(24f, 0f, 24f);
            SafetyVerificationResult resBlocked = verifier.Evaluate(
                bot, in fatalJump, Vector3.UnitX, obs, field, route, features,
                gwMixed.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
            Assert.False(resBlocked.SuppressedBySafeTransit);
            Assert.True(resBlocked.ChosenUnsafe);

            // Standing on valid registered pad -> suppressed!
            bot.Origin = new Vector3(24f, -320f, 24f);
            SafetyVerificationResult resValid = verifier.Evaluate(
                bot, in fatalJump, Vector3.UnitX, obs, field, route, features,
                gwMixed.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
            Assert.True(resValid.SuppressedBySafeTransit);
            Assert.Equal(0f, resValid.Penalty);
        }
        finally
        {
            gwMixed.Shutdown();
        }
    }

    [Fact]
    public void Wave16_AuditF2_RegisterWarps_ExactJumppadHeight0StaticParity_TeleporterUsability_AndCacheInvalidation()
    {
        // Probe 2a: Static height=0 jump-pad from (0, 0, 24) to (600, 0, 87).
        // With QC solve_quadratic vertex fallback (disc < 0 -> x = -b/(2a)), Jumppads.CalculateVelocity yields
        // a valid horizontal launch (~1511.86, 0, ~317.49) that reaches the upper deck at X=600 -> RegisterWarps
        // must match runtime physics and admit links when unobstructed, while rejecting an inert no-target
        // trigger_push_velocity pad (TryComputeLaunchVelocity == false) with (0, 0).
        Vector3 exactVel = Jumppads.CalculateVelocity(new Vector3(0f, 0f, 24f), new Vector3(600f, 0f, 87f), ht: 0f, entityGravity: 0f, gravityOverride: 800f);
        Assert.InRange(exactVel.X, 1510f, 1514f);
        Assert.Equal(0f, exactVel.Y, 4);
        Assert.InRange(exactVel.Z, 317.4f, 317.6f);

        Vector3 verticalOnlyVel = Jumppads.CalculateVelocity(new Vector3(0f, 0f, 24f), new Vector3(0f, 0f, 87f), ht: 0f, entityGravity: 0f, gravityOverride: 800f);
        Assert.Equal(0f, verticalOnlyVel.X, 4);
        Assert.Equal(0f, verticalOnlyVel.Y, 4);
        Assert.InRange(verticalOnlyVel.Z, 317.4f, 317.6f);

        var padCol = new CollisionWorld();
        padCol.AddBrush(Brush.FromBox(new Vector3(-160f, -160f, -32f), new Vector3(160f, 160f, 0f), SuperContents.Solid));
        // Upper deck starts at X=592, Z=60 (just beneath the X=600, Z_feet=63 apex) with landing runway to X=1120.
        padCol.AddBrush(Brush.FromBox(new Vector3(592f, -160f, 28f), new Vector3(1120f, 160f, 60f), SuperContents.Solid));
        padCol.BuildGrid();

        var gwStaticPad = new GameWorld(padCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_push", new Vector3(0f, 0f, 16f))
            {
                Fields =
                {
                    ["mins"] = "-48 -48 -16",
                    ["maxs"] = "48 48 32",
                    ["target"] = "static_ht0_tgt",
                    ["height"] = "0",
                    ["spawnflags"] = Jumppads.PushStatic.ToString(),
                },
            },
            new("target_position", new Vector3(600f, 0f, 87f))
            {
                Fields = { ["targetname"] = "static_ht0_tgt" },
            },
        });
        gwStaticPad.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(padCol, "w16_audit_f2_ht0_static", padCol.GetGeometryHash(), gwStaticPad.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gwStaticPad.Services.EntityTable.All, gwStaticPad.Warpzones.Zones);

            // Unobstructed QC height=0 static pad genuinely reaches X=600 -> RegisterWarps admits links.
            (int dWithWorld, int sWithWorld) = NavDistanceField.RegisterWarps(field, feats, padCol);
            Assert.True(dWithWorld > 0 && sWithWorld > 0, $"Expected valid height=0 static pad links, got ({dWithWorld}, {sWithWorld})");

            NavField fieldNoWorld = NavFieldBaker.Bake(padCol, "w16_audit_f2_ht0_noworld", padCol.GetGeometryHash(), gwStaticPad.Services.EntityTable.All);
            (int dNoWorld, int sNoWorld) = NavDistanceField.RegisterWarps(fieldNoWorld, feats, world: null);
            Assert.True(dNoWorld > 0 && sNoWorld > 0, $"Expected valid geometry-only height=0 links, got ({dNoWorld}, {sNoWorld})");
        }
        finally
        {
            gwStaticPad.Shutdown();
        }

        // Inert trigger_push_velocity with no target (TryComputeLaunchVelocity == false) MUST register (0, 0) links.
        var gwInertVelPad = new GameWorld(padCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_push_velocity", new Vector3(0f, 0f, 16f))
            {
                Fields =
                {
                    ["mins"] = "-48 -48 -16",
                    ["maxs"] = "48 48 32",
                    ["speed"] = "600",
                    ["count"] = "300",
                },
            },
        });
        gwInertVelPad.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(padCol, "w16_audit_f2_inert_velpad", padCol.GetGeometryHash(), gwInertVelPad.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gwInertVelPad.Services.EntityTable.All, gwInertVelPad.Warpzones.Zones);

            (int dWithWorld, int sWithWorld) = NavDistanceField.RegisterWarps(field, feats, padCol);
            Assert.Equal(0, dWithWorld);
            Assert.Equal(0, sWithWorld);

            NavField fieldNoWorld = NavFieldBaker.Bake(padCol, "w16_audit_f2_inert_velpad_noworld", padCol.GetGeometryHash(), gwInertVelPad.Services.EntityTable.All);
            (int dNoWorld, int sNoWorld) = NavDistanceField.RegisterWarps(fieldNoWorld, feats, world: null);
            Assert.Equal(0, dNoWorld);
            Assert.Equal(0, sNoWorld);
        }
        finally
        {
            gwInertVelPad.Shutdown();
        }

        // Probe 2b: Missing teleporter target, ObserversOnly teleporter, and info_player_observer destination -> ALL 0 links!
        // Separate rooms by a 680-qu chasm so ONLY a registered teleporter can connect them!
        var teleCol = new CollisionWorld();
        teleCol.AddBrush(Brush.FromBox(new Vector3(-160f, -160f, -32f), new Vector3(160f, 160f, 0f), SuperContents.Solid));
        teleCol.AddBrush(Brush.FromBox(new Vector3(840f, -160f, -32f), new Vector3(1160f, 160f, 0f), SuperContents.Solid));
        teleCol.BuildGrid();

        // Missing target -> 0 links (never falls back to Exit = Centre = 1/24!).
        var gwMissing = new GameWorld(teleCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_teleport", new Vector3(0f, 0f, 16f))
            {
                Fields = { ["mins"] = "-64 -64 -16", ["maxs"] = "64 64 48", ["target"] = "does_not_exist" },
            },
        });
        gwMissing.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(teleCol, "w16_audit_f2_tele_missing", teleCol.GetGeometryHash(), gwMissing.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gwMissing.Services.EntityTable.All, gwMissing.Warpzones.Zones);
            (int dests, int sources) = NavDistanceField.RegisterWarps(field, feats, teleCol);
            Assert.Equal(0, dests);
            Assert.Equal(0, sources);
        }
        finally { gwMissing.Shutdown(); }

        // TELEPORT_OBSERVERS_ONLY spawnflag -> 0 links (matches Teleporters.cs:261).
        var gwObsFlag = new GameWorld(teleCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_teleport", new Vector3(0f, 0f, 16f))
            {
                Fields =
                {
                    ["mins"] = "-64 -64 -16",
                    ["maxs"] = "64 64 48",
                    ["target"] = "obs_flag_dest",
                    ["spawnflags"] = Teleporters.ObserversOnly.ToString(),
                },
            },
            new("info_teleport_destination", new Vector3(1000f, 0f, 24f))
            {
                Fields = { ["targetname"] = "obs_flag_dest" },
            },
        });
        gwObsFlag.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(teleCol, "w16_audit_f2_tele_obsflag", teleCol.GetGeometryHash(), gwObsFlag.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gwObsFlag.Services.EntityTable.All, gwObsFlag.Warpzones.Zones);
            (int dests, int sources) = NavDistanceField.RegisterWarps(field, feats, teleCol);
            Assert.Equal(0, dests);
            Assert.Equal(0, sources);
        }
        finally { gwObsFlag.Shutdown(); }

        // Observer destination entity (info_player_observer) -> 0 links!
        var gwObsDest = new GameWorld(teleCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_teleport", new Vector3(0f, 0f, 16f))
            {
                Fields = { ["mins"] = "-64 -64 -16", ["maxs"] = "64 64 48", ["target"] = "obs_dest" },
            },
        });
        gwObsDest.Boot("dm");
        try
        {
            Entity obsEnt = gwObsDest.Services.EntityTable.Spawn();
            obsEnt.ClassName = "info_player_observer";
            obsEnt.TargetName = "obs_dest";
            obsEnt.Origin = new Vector3(1000f, 0f, 24f);
            MapMover.IndexRegister(obsEnt);
            foreach (Entity e in gwObsDest.Services.EntityTable.All)
                if (e.ClassName == "trigger_teleport")
                    e.Enemy = obsEnt;

            NavField field = NavFieldBaker.Bake(teleCol, "w16_audit_f2_tele_obsdest", teleCol.GetGeometryHash(), gwObsDest.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gwObsDest.Services.EntityTable.All, gwObsDest.Warpzones.Zones);
            (int dests, int sources) = NavDistanceField.RegisterWarps(field, feats, teleCol);
            Assert.Equal(0, dests);
            Assert.Equal(0, sources);
        }
        finally { gwObsDest.Shutdown(); }

        // Probe 2c: Register valid teleporter -> (1, >=1), then re-register EMPTY features on the SAME NavField
        // -> MUST clear stale links immediately to (0, 0) and break stale distance-field routing!
        var gwValid = new GameWorld(teleCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            new("trigger_teleport", new Vector3(0f, 0f, 16f))
            {
                Fields = { ["mins"] = "-64 -64 -16", ["maxs"] = "64 64 48", ["target"] = "valid_dest" },
            },
            new("info_teleport_destination", new Vector3(1000f, 0f, 24f))
            {
                Fields = { ["targetname"] = "valid_dest" },
            },
        });
        gwValid.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(teleCol, "w16_audit_f2_cache_clear", teleCol.GetGeometryHash(), gwValid.Services.EntityTable.All);
            var feats = new MapFeatures();
            feats.Build(gwValid.Services.EntityTable.All, gwValid.Warpzones.Zones);

            (int dests1, int sources1) = NavDistanceField.RegisterWarps(field, feats, teleCol);
            Assert.Equal(1, dests1);
            Assert.True(sources1 >= 1);
            NavDistanceField route1 = NavDistanceField.Build(field, new Vector3(1000f, 0f, 24f));
            Assert.True(route1.DistanceAt(new Vector3(0f, 0f, 24f)) < NavDistanceField.Unreachable);

            var emptyFeats = new MapFeatures();
            (int dests2, int sources2) = NavDistanceField.RegisterWarps(field, emptyFeats, teleCol);
            Assert.Equal(0, dests2);
            Assert.Equal(0, sources2);

            NavDistanceField route2 = NavDistanceField.Build(field, new Vector3(1000f, 0f, 24f));
            Assert.Equal(NavDistanceField.Unreachable, route2.DistanceAt(new Vector3(0f, 0f, 24f)));
            Assert.False(route2.HasVerifiedTransitFrom(new Vector3(0f, 0f, 24f)));
        }
        finally { gwValid.Shutdown(); }
    }

    [Fact]
    public void Wave16_AuditF3_ShallowLavaHurtExposureBeforeDrop_UnusedWarpNotExempt_And32x32LoopStationaryStallRearm()
    {
        // Probe 3a: Narrow bridge at Z = 0 over shallow -48 qu lava (drop = 48 < UnrecoverableDrop = 128).
        // MUST return IsRouteExposed == true both with and without CollisionWorld!
        var lavaCol = new CollisionWorld();
        // Solid bridge X in [-16, 656], Y in [-16, 16], Z in [-16, 0].
        lavaCol.AddBrush(Brush.FromBox(new Vector3(-16f, -16f, -16f), new Vector3(656f, 16f, 0f), SuperContents.Solid));
        // Solid basin floor at Z = -48 underneath and beside the bridge.
        lavaCol.AddBrush(Brush.FromBox(new Vector3(-64f, -160f, -80f), new Vector3(704f, 160f, -48f), SuperContents.Solid));
        // Shallow lava layer filling Z in [-48, -24] above the -48 floor.
        lavaCol.AddBrush(Brush.FromBox(new Vector3(-64f, -160f, -48f), new Vector3(704f, 160f, -24f), SuperContents.Lava));
        lavaCol.BuildGrid();

        NavField lavaField = NavFieldBaker.Bake(lavaCol, "w16_audit_f3_shallow_lava", lavaCol.GetGeometryHash());
        Vector3 spawn = new(32f, 0f, 24f);
        Vector3 goal = new(608f, 0f, 24f);
        NavDistanceField lavaDist = NavDistanceField.Build(lavaField, goal);
        Assert.True(lavaDist.DistanceAt(spawn) < NavDistanceField.Unreachable);

        Assert.True(MapCourseSource.IsRouteExposed(lavaField, lavaDist, spawn, world: null),
            "bridge over shallow -48 qu lava MUST be flagged exposed (no CollisionWorld)");
        Assert.True(MapCourseSource.IsRouteExposed(lavaField, lavaDist, spawn, world: lavaCol),
            "bridge over shallow -48 qu lava MUST be flagged exposed (with CollisionWorld)");

        // Control: identical bridge over shallow -48 qu SAFE solid floor (no lava/slime/hurt) -> NOT exposed!
        var safeCol = new CollisionWorld();
        safeCol.AddBrush(Brush.FromBox(new Vector3(-16f, -16f, -16f), new Vector3(656f, 16f, 0f), SuperContents.Solid));
        safeCol.AddBrush(Brush.FromBox(new Vector3(-64f, -160f, -80f), new Vector3(704f, 160f, -48f), SuperContents.Solid));
        safeCol.BuildGrid();
        NavField safeField = NavFieldBaker.Bake(safeCol, "w16_audit_f3_shallow_safe", safeCol.GetGeometryHash());
        NavDistanceField safeDist = NavDistanceField.Build(safeField, goal);
        Assert.False(MapCourseSource.IsRouteExposed(safeField, safeDist, spawn, world: safeCol),
            "bridge over shallow -48 qu safe solid floor must NOT be falsely flagged exposed");

        // Probe 3a-ii: Shallow -48 qu trigger_hurt below bridge (even without lava) MUST be flagged exposed,
        // and an UNUSED verified warp sitting on the bridge must NOT exempt the route!
        var gwHurt = new GameWorld(safeCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", spawn),
            new("trigger_hurt", new Vector3(320f, 0f, -32f))
            {
                Fields = { ["mins"] = "-384 -160 -16", ["maxs"] = "384 160 8", ["dmg"] = "10000" },
            },
            // Valid teleporter sitting at the start of the bridge going BACKWARDS (unused by route to goal!).
            new("trigger_teleport", new Vector3(128f, 0f, 16f))
            {
                Fields = { ["mins"] = "-64 -16 -16", ["maxs"] = "64 16 48", ["target"] = "unused_tele_dest" },
            },
            new("info_teleport_destination", new Vector3(0f, 0f, 24f))
            {
                Fields = { ["targetname"] = "unused_tele_dest" },
            },
        });
        gwHurt.Boot("dm");
        try
        {
            NavField hurtField = NavFieldBaker.Bake(safeCol, "w16_audit_f3_shallow_hurt", safeCol.GetGeometryHash(), gwHurt.Services.EntityTable.All);
            var hurtFeats = new MapFeatures();
            hurtFeats.Build(gwHurt.Services.EntityTable.All, gwHurt.Warpzones.Zones);
            NavDistanceField.RegisterWarps(hurtField, hurtFeats, safeCol);
            NavDistanceField hurtDist = NavDistanceField.Build(hurtField, goal);

            Assert.True(MapCourseSource.IsRouteExposed(hurtField, hurtDist, spawn, world: safeCol, features: hurtFeats),
                "bridge over shallow -48 qu trigger_hurt MUST be flagged exposed even with an unused teleporter on the bridge");
        }
        finally { gwHurt.Shutdown(); }

        // Probe 3b: Astra 32x32 loop followed by 32 stationary steps MUST rearm stall fallback and trigger cleanly!
        var loopCol = new CollisionWorld();
        loopCol.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -32f), new Vector3(512f, 512f, 0f), SuperContents.Solid));
        loopCol.BuildGrid();

        var gwLoop = new GameWorld(loopCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
        });
        gwLoop.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(loopCol, "w16_audit_f3_32x32_rearm", loopCol.GetGeometryHash(), gwLoop.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gwLoop.Services.EntityTable.All, gwLoop.Warpzones.Zones);
            Vector3 realGoal = new(448f, 0f, 24f);
            NavDistanceField route = NavDistanceField.Build(field, realGoal);

            Player bot = gwLoop.Clients.ClientConnect(isBot: true, netName: "f3rearm").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Flags |= EntFlags.OnGround;

            var detour = new NeuralStagnantDetour();
            detour.Reset(new Vector3(0f, 0f, 24f), initialDist: 50f);

            // Tiny 32x32 loop (diagonal 45.25 qu < 48 qu breadcrumb min dist -> forces fallback at lines 1371-1388!).
            Vector3[] tightLoop =
            {
                new(0f, 0f, 24f),
                new(32f, 0f, 24f),
                new(32f, 32f, 24f),
                new(0f, 32f, 24f),
            };

            // Run tight 32x32 loop until forced successor fires AND then its first 32-step stall fallback fires.
            bool hitFirstFallback = false;
            int triggersAfterFallback = 0;
            for (int step = 0; step < 420; step++)
            {
                bot.Origin = tightLoop[step % tightLoop.Length];
                bot.Flags |= EntFlags.OnGround;
                detour.Update(bot, field, route, realGoal, enabled: true, out _, features);
                if (detour.ForcedSuccessorTriggers >= 2)
                {
                    hitFirstFallback = true;
                    triggersAfterFallback = detour.ForcedSuccessorTriggers + detour.BreadcrumbBacktrackTriggers;
                    break;
                }
            }
            Assert.True(hitFirstFallback, "expected 32x32 loop to trigger forced successor AND its first 32-step stall fallback");

            // Now stay completely stationary for 32 steps: stall counter MUST advance (never stay 0) and fire cleanly!
            Vector3 stationaryPos = bot.Origin;
            int maxObservedStallCounter = 0;
            bool retriggeredAfterStationary = false;
            for (int s = 0; s < NeuralStagnantDetour.StalledDecisionsBeforeBreadcrumbBacktrack; s++)
            {
                bot.Origin = stationaryPos;
                bot.Flags |= EntFlags.OnGround;
                detour.Update(bot, field, route, realGoal, enabled: true, out _, features);
                if (detour.StalledAfterForcedSuccessorDecisions > maxObservedStallCounter)
                    maxObservedStallCounter = detour.StalledAfterForcedSuccessorDecisions;
                if (detour.ForcedSuccessorTriggers + detour.BreadcrumbBacktrackTriggers > triggersAfterFallback)
                    retriggeredAfterStationary = true;
            }

            Assert.True(maxObservedStallCounter >= NeuralStagnantDetour.StalledDecisionsBeforeBreadcrumbBacktrack - 1,
                $"expected stationary stall counter to climb after rearm, max observed was {maxObservedStallCounter}");
            Assert.True(retriggeredAfterStationary,
                "after 32 stationary steps following 32x32 stall fallback, rearmed stall recovery MUST fire cleanly");

            // Verify 0 B allocations across the rearmed stationary stall recovery path.
            var allocDetour = new NeuralStagnantDetour();
            allocDetour.Reset(new Vector3(0f, 0f, 24f), initialDist: 50f);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int step = 0; step < 420; step++)
            {
                bot.Origin = tightLoop[step % tightLoop.Length];
                bot.Flags |= EntFlags.OnGround;
                allocDetour.Update(bot, field, route, realGoal, enabled: true, out _, features);
                if (allocDetour.ForcedSuccessorTriggers >= 2)
                    break;
            }
            for (int s = 0; s < NeuralStagnantDetour.StalledDecisionsBeforeBreadcrumbBacktrack; s++)
            {
                bot.Origin = stationaryPos;
                bot.Flags |= EntFlags.OnGround;
                allocDetour.Update(bot, field, route, realGoal, enabled: true, out _, features);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        }
        finally { gwLoop.Shutdown(); }
    }

    [Fact]
    public void Wave16_AuditF2_IsInSafeJumpPadFlight_ReturnsFalseOnBlockedPadBeforeAndAfterRegisterWarps()
    {
        // Arena: lower launch deck X in [-256, 64], Z = 0, upper target deck X in [440, 760], Z = 200.
        // Blocked jump pad at (0, 0, 16) has a low solid ceiling at Z in [96, 128] blocking launch,
        // even though its target deck at (600, 0, 224) is clean standable floor!
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(64f, 192f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(440f, -192f, 168f), new Vector3(760f, 192f, 200f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(-80f, -96f, 96f), new Vector3(80f, 96f, 128f), SuperContents.Solid));
        // Second unobstructed deck at Y = -320 for positive control after RegisterWarps.
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -448f, -32f), new Vector3(64f, -224f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(440f, -448f, 168f), new Vector3(760f, -224f, 200f), SuperContents.Solid));
        col.BuildGrid();

        // Part 1: Blocked pad only -> BEFORE RegisterWarps (default args AND strict) AND AFTER 0/0 registration.
        var gwBlocked = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-128f, 0f, 24f)),
            new("trigger_push", new Vector3(0f, 0f, 16f))
            {
                Fields = { ["mins"] = "-48 -48 -16", ["maxs"] = "48 48 32", ["target"] = "blk_tgt", ["height"] = "128" },
            },
            new("target_position", new Vector3(600f, 0f, 224f))
            {
                Fields = { ["targetname"] = "blk_tgt" },
            },
        });
        gwBlocked.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w16_audit_f2_blocked_pre_post", col.GetGeometryHash(), gwBlocked.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gwBlocked.Services.EntityTable.All, gwBlocked.Warpzones.Zones);

            Entity? blockedPadEnt = null;
            foreach (Entity e in gwBlocked.Services.EntityTable.All)
                if (e.ClassName == "trigger_push") { blockedPadEnt = e; break; }
            Assert.NotNull(blockedPadEnt);

            Player bot = gwBlocked.Clients.ClientConnect(isBot: true, netName: "f2blk").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(24f, 0f, 24f); // inside blocked pad trigger
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;

            // BEFORE RegisterWarps: standing inside blocked pad MUST return false (default args, strict, and null field).
            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, gwBlocked.Time),
                "blocked pad BEFORE RegisterWarps MUST return false under default args");
            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, gwBlocked.Time, requireRegisteredWarp: true),
                "blocked pad BEFORE RegisterWarps MUST return false under strict requireRegisteredWarp=true");
            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, gwBlocked.Time, requireRegisteredWarp: false),
                "blocked pad BEFORE RegisterWarps MUST return false even if requireRegisteredWarp=false is passed");
            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field: null, features, gwBlocked.Time),
                "null NavField MUST return false");

            // BEFORE RegisterWarps: airborne off blocked pad MUST also return false (default args AND strict).
            float launchTime = gwBlocked.Time + 1.0f;
            float flightNow = launchTime + 0.25f;
            bot.Flags &= ~EntFlags.OnGround;
            bot.JumpPadCount = 1;
            bot.JumpPadsUsed = new Entity?[] { blockedPadEnt, null, null, null };
            bot.LastTeleportTime = launchTime;
            bot.LastTeleportOrigin = new Vector3(0f, 0f, 16f);
            bot.LastGroundTime = launchTime - 0.05f;
            bot.Origin = new Vector3(200f, 0f, 140f);
            bot.Velocity = new Vector3(420f, 0f, 80f);

            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, flightNow),
                "airborne from blocked pad BEFORE RegisterWarps MUST return false under default args");
            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, flightNow, requireRegisteredWarp: true),
                "airborne from blocked pad BEFORE RegisterWarps MUST return false under strict args");

            // Now run RegisterWarps -> blocked pad yields 0/0 links.
            (int dests, int sources) = NavDistanceField.RegisterWarps(field, features, col);
            Assert.Equal(0, dests);
            Assert.Equal(0, sources);

            // AFTER 0/0 registration: standing inside blocked pad MUST return false (default args AND strict).
            bot.Origin = new Vector3(24f, 0f, 24f);
            bot.Flags |= EntFlags.OnGround;
            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, gwBlocked.Time),
                "blocked pad AFTER 0/0 RegisterWarps MUST return false under default args");
            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, gwBlocked.Time, requireRegisteredWarp: true),
                "blocked pad AFTER 0/0 RegisterWarps MUST return false under strict args");

            // AFTER 0/0 registration: airborne off blocked pad MUST return false (default args AND strict).
            bot.Flags &= ~EntFlags.OnGround;
            bot.Origin = new Vector3(200f, 0f, 140f);
            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, flightNow),
                "airborne from blocked pad AFTER 0/0 RegisterWarps MUST return false under default args");
            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, flightNow, requireRegisteredWarp: true),
                "airborne from blocked pad AFTER 0/0 RegisterWarps MUST return false under strict args");
        }
        finally { gwBlocked.Shutdown(); }

        // Part 2: Positive control — valid unobstructed pad returns false BEFORE RegisterWarps, true AFTER RegisterWarps.
        var gwValid = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-128f, -320f, 24f)),
            new("trigger_push", new Vector3(0f, -320f, 16f))
            {
                Fields = { ["mins"] = "-48 -48 -16", ["maxs"] = "48 48 32", ["target"] = "ok_tgt", ["height"] = "128" },
            },
            new("target_position", new Vector3(600f, -320f, 224f))
            {
                Fields = { ["targetname"] = "ok_tgt" },
            },
        });
        gwValid.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w16_audit_f2_valid_pre_post", col.GetGeometryHash(), gwValid.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gwValid.Services.EntityTable.All, gwValid.Warpzones.Zones);

            Player bot = gwValid.Clients.ClientConnect(isBot: true, netName: "f2ok").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(24f, -320f, 24f);
            bot.Flags |= EntFlags.OnGround;

            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, gwValid.Time),
                "even a valid pad MUST return false before RegisterWarps has validated it");

            (int dests, int sources) = NavDistanceField.RegisterWarps(field, features, col);
            Assert.Equal(1, dests);
            Assert.True(sources >= 1);

            Assert.True(BotBrain.IsInSafeJumpPadFlight(bot, field, features, gwValid.Time),
                "validated pad MUST return true after RegisterWarps under default args");
            Assert.True(BotBrain.IsInSafeJumpPadFlight(bot, field, features, gwValid.Time, requireRegisteredWarp: true),
                "validated pad MUST return true after RegisterWarps under strict args");
        }
        finally { gwValid.Shutdown(); }
    }
}

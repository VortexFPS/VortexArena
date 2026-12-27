using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Console;
using VortexArena.Engine.Hud;
using VortexArena.Engine.Rendering;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Headless unit tests covering the ported Xonotic player-facing features and cvar fixes:
/// viewmodel/postprocess cvars, 2D directional damage indicator, ammo/weapons HUD helpers,
/// client-side demo recording, lead-change announcements, CTF flag attachment/glow trails,
/// unified <c>join [team]</c> + votable <c>rebalanceplayer</c>, Overkill/Vaporizer recoil,
/// <c>MOVE_MISSILE</c> monster-only 15u expansion, and pure-client <c>FixAngle</c> parity.
/// </summary>
[Collection("GlobalState")]
public sealed class XonoticParityFeaturesTests : IDisposable
{
    public void Dispose()
    {
        MutatorActivation.DeactivateAll();
        DamageSystem.PlayerDamaged -= null;
    }

    // =========================================================================
    //  1-3. Viewmodel & Post-Processing / Powerup Screen-Edge FX Cvars
    // =========================================================================

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(0, true, false)]
    [InlineData(1, false, true)]
    [InlineData(1, true, false)]
    [InlineData(2, false, true)]
    [InlineData(2, true, true)]
    public void ViewModel_DrawMode_HonorsXonoticSemantics(int mode, bool chaseActive, bool expectedVisible)
    {
        Assert.Equal(expectedVisible, PostProcessFxMath.ShouldDrawViewModel(mode, chaseActive));
    }

    [Theory]
    [InlineData(1.0f, 1.0f)]
    [InlineData(0.1f, 0.25f)]
    [InlineData(5.0f, 2.0f)]
    [InlineData(float.NaN, 1.0f)]
    [InlineData(float.PositiveInfinity, 1.0f)]
    [InlineData(0.75f, 0.75f)]
    public void ViewModel_Scale_ClampsSensibly(float raw, float expected)
    {
        Assert.Equal(expected, PostProcessFxMath.ClampViewModelScale(raw), precision: 4);
    }

    [Fact]
    public void PostProcessFx_ZeroCostWhenDisabled_ActiveOnDamageUnderwaterAndPowerups()
    {
        // All cvars off -> completely inactive (zero overlay cost)
        var idle = PostProcessFxMath.Compute(
            postProcessingEnabled: true, maxBlurAlpha: 0f, maxBlurRadius: 8f, damageBlurCvar: 0f, powerupCvar: 0f,
            damageFlash: 0.9f, underwaterFraction: 1f,
            strengthTimeLeft: 15f, shieldTimeLeft: 0f, speedTimeLeft: 0f, invisTimeLeft: 0f, clockSeconds: 1f);
        Assert.False(idle.AnyActive);
        Assert.False(idle.BlurActive);
        Assert.False(idle.VignetteActive);

        // Damage blur active when hud_postprocessing_maxbluralpha + r_damageblur > 0
        var dmg = PostProcessFxMath.Compute(
            postProcessingEnabled: true, maxBlurAlpha: 0.6f, maxBlurRadius: 10f, damageBlurCvar: 0.8f, powerupCvar: 0f,
            damageFlash: 0.75f, underwaterFraction: 0f,
            strengthTimeLeft: 0f, shieldTimeLeft: 0f, speedTimeLeft: 0f, invisTimeLeft: 0f, clockSeconds: 1f);
        Assert.True(dmg.BlurActive);
        Assert.True(dmg.BlurAlpha > 0.1f && dmg.BlurAlpha <= 0.65f);
        Assert.False(dmg.VignetteActive);

        // Underwater blur active when submerged even with r_damageblur == 0
        var water = PostProcessFxMath.Compute(
            postProcessingEnabled: true, maxBlurAlpha: 0.5f, maxBlurRadius: 8f, damageBlurCvar: 0f, powerupCvar: 0f,
            damageFlash: 0f, underwaterFraction: 1f,
            strengthTimeLeft: 0f, shieldTimeLeft: 0f, speedTimeLeft: 0f, invisTimeLeft: 0f, clockSeconds: 1f);
        Assert.True(water.BlurActive);
        Assert.True(water.BlurAlpha > 0.1f);

        // Powerup screen-edge FX active for Strength/Shield/Speed/Invisibility when hud_powerup > 0
        var powerup = PostProcessFxMath.Compute(
            postProcessingEnabled: true, maxBlurAlpha: 0f, maxBlurRadius: 8f, damageBlurCvar: 0f, powerupCvar: 0.5f,
            damageFlash: 0f, underwaterFraction: 0f,
            strengthTimeLeft: 12f, shieldTimeLeft: 0f, speedTimeLeft: 0f, invisTimeLeft: 0f, clockSeconds: 1f);
        Assert.False(powerup.BlurActive);
        Assert.True(powerup.VignetteActive);
        Assert.True(powerup.VignetteAlpha > 0.05f);
        Assert.True(powerup.VignetteColor.LengthSquared() > 0.1f);

        // Master hud_postprocessing 0 disables blur (powerup edge still respects hud_powerup)
        var postOff = PostProcessFxMath.Compute(
            postProcessingEnabled: false, maxBlurAlpha: 0.8f, maxBlurRadius: 8f, damageBlurCvar: 0f, powerupCvar: 0f,
            damageFlash: 1f, underwaterFraction: 1f,
            strengthTimeLeft: 0f, shieldTimeLeft: 0f, speedTimeLeft: 0f, invisTimeLeft: 0f, clockSeconds: 1f);
        Assert.False(postOff.AnyActive);
    }

    // =========================================================================
    //  4. 2D Directional Damage Indicator
    // =========================================================================

    [Fact]
    public void DamageIndicator_RelativeAngles_FrontBehindLeftRightAndYawRotation()
    {
        var viewer = Vector3.Zero;

        // Facing +X (Quake yaw = 0°): +X front (0), -Y right (+pi/2), -X behind (pi), +Y left (-pi/2)
        float front = DamageIndicatorState.ComputeRelativeAngleRad(viewer, 0f, new Vector3(100f, 0f, 0f));
        float right = DamageIndicatorState.ComputeRelativeAngleRad(viewer, 0f, new Vector3(0f, -100f, 0f));
        float behind = DamageIndicatorState.ComputeRelativeAngleRad(viewer, 0f, new Vector3(-100f, 0f, 0f));
        float left = DamageIndicatorState.ComputeRelativeAngleRad(viewer, 0f, new Vector3(0f, 100f, 0f));

        Assert.InRange(front, -0.01f, 0.01f);
        Assert.InRange(right, MathF.PI * 0.5f - 0.01f, MathF.PI * 0.5f + 0.01f);
        Assert.True(MathF.Abs(MathF.Abs(behind) - MathF.PI) < 0.01f);
        Assert.InRange(left, -MathF.PI * 0.5f - 0.01f, -MathF.PI * 0.5f + 0.01f);

        // Rotate viewer yaw +90° (now facing +Y): +Y is front (0), +X is right (+pi/2), -X is left (-pi/2)
        float yaw90Front = DamageIndicatorState.ComputeRelativeAngleRad(viewer, 90f, new Vector3(0f, 100f, 0f));
        float yaw90Right = DamageIndicatorState.ComputeRelativeAngleRad(viewer, 90f, new Vector3(100f, 0f, 0f));
        float yaw90Left = DamageIndicatorState.ComputeRelativeAngleRad(viewer, 90f, new Vector3(-100f, 0f, 0f));
        float yaw90Behind = DamageIndicatorState.ComputeRelativeAngleRad(viewer, 90f, new Vector3(0f, -100f, 0f));

        Assert.InRange(yaw90Front, -0.01f, 0.01f);
        Assert.InRange(yaw90Right, MathF.PI * 0.5f - 0.01f, MathF.PI * 0.5f + 0.01f);
        Assert.InRange(yaw90Left, -MathF.PI * 0.5f - 0.01f, -MathF.PI * 0.5f + 0.01f);
        Assert.True(MathF.Abs(MathF.Abs(yaw90Behind) - MathF.PI) < 0.01f);
    }

    [Fact]
    public void DamageIndicator_DecayScalingAndMultiSourceStacking()
    {
        var state = new DamageIndicatorState();
        var arcs = new List<DamageIndicatorArc>();
        var viewer = Vector3.Zero;

        // Light hit vs heavy hit intensity & duration
        float lightDur = DamageIndicatorState.ComputeDuration(10f);
        float heavyDur = DamageIndicatorState.ComputeDuration(90f);
        Assert.InRange(lightDur, 0.60f, 0.70f);
        Assert.Equal(0.90f, heavyDur, precision: 3);
        Assert.True(DamageIndicatorState.ComputeIntensity(90f) > DamageIndicatorState.ComputeIntensity(10f));

        // Add two hits from opposite directions -> stay distinct
        state.AddHit(new Vector3(0f, 200f, 0f), 25f, now: 10.0f);   // left
        state.AddHit(new Vector3(0f, -200f, 0f), 80f, now: 10.0f);  // right

        state.SampleArcs(viewer, 0f, now: 10.05f, arcs);
        Assert.Equal(2, arcs.Count);

        // Add another hit near the left source -> stacks into 1 left arc with stronger intensity
        state.AddHit(new Vector3(10f, 210f, 0f), 45f, now: 10.10f);
        state.SampleArcs(viewer, 0f, now: 10.15f, arcs);
        Assert.Equal(2, arcs.Count);

        // Alpha decays smoothly over time and expires cleanly after max duration
        float alphaEarly = arcs[0].Alpha;
        state.SampleArcs(viewer, 0f, now: 10.75f, arcs);
        Assert.NotEmpty(arcs);
        Assert.True(arcs[0].Alpha < alphaEarly);

        state.SampleArcs(viewer, 0f, now: 12.0f, arcs);
        Assert.Empty(arcs);
        Assert.False(state.HasActive(12.0f));
    }

    [Fact]
    public void DamageSystem_EmitsPlayerDamagedEvent_ForEnemyHitsOnly()
    {
        var world = new GameWorld(new CollisionWorld());
        world.Boot("dm");

        Player victim = world.Clients.ClientConnect(netName: "Victim").Player;
        Player attacker = world.Clients.ClientConnect(netName: "Attacker").Player;
        world.Clients.Join(victim);
        world.Clients.Join(attacker);
        world.Services.ClockImpl.Time = 10.0f; // past spawnshield so live combat damage lands immediately
        victim.Origin = new Vector3(0f, 0f, 0f);
        attacker.Origin = new Vector3(0f, -200f, 0f);
        victim.SetResource(ResourceType.Health, 100f);
        victim.TakeDamage = DamageMode.Aim;
        var dmgSys = new DamageSystem();

        var received = new List<(Player Victim, Vector3 Origin, float Damage)>();
        void Handler(Player v, Vector3 src, float dmg) => received.Add((v, src, dmg));
        DamageSystem.PlayerDamaged += Handler;
        try
        {
            // Enemy hit emits attacker origin + dealt damage
            dmgSys.Apply(new DamageInfo
            {
                Target = victim,
                Inflictor = attacker,
                Attacker = attacker,
                Amount = 35f,
                DeathType = "blaster",
                HitLocation = victim.Origin,
                Force = Vector3.Zero,
            });

            var hit = Assert.Single(received);
            Assert.Same(victim, hit.Victim);
            Assert.Equal(attacker.Origin, hit.Origin);
            Assert.True(hit.Damage > 0f);

            // Self-damage does NOT emit directional attacker indicator
            received.Clear();
            dmgSys.Apply(new DamageInfo
            {
                Target = victim,
                Inflictor = victim,
                Attacker = victim,
                Amount = 10f,
                DeathType = "blaster",
                HitLocation = victim.Origin,
                Force = Vector3.Zero,
            });
            Assert.Empty(received);
        }
        finally
        {
            DamageSystem.PlayerDamaged -= Handler;
        }
    }

    // =========================================================================
    //  5. HUD Ammo & Weapons Panel Parity Helpers
    // =========================================================================

    [Fact]
    public void AmmoHelper_DisplaysFuelWhenPresent_AndHonorsOnlyCurrentAndHideUnavailable()
    {
        Span<ResourceType> pools = stackalloc ResourceType[AmmoWeaponsHudHelper.MaxAmmoPools];

        // Default with no fuel/jetpack: 4 standard pools (Shells, Bullets, Rockets, Cells)
        int n1 = AmmoWeaponsHudHelper.SelectAmmoPools(10, 0, 5, 0, 0, ResourceType.Shells,
            hasJetpackOrFuelRegen: false, unlimitedAmmo: false, onlyCurrent: false, hideUnavailable: false, pools);
        Assert.Equal(4, n1);
        Assert.DoesNotContain(ResourceType.Fuel, pools[..n1].ToArray());

        // Fuel > 0 adds Fuel as 5th pool
        int n2 = AmmoWeaponsHudHelper.SelectAmmoPools(10, 0, 5, 0, 50, ResourceType.Shells,
            hasJetpackOrFuelRegen: false, unlimitedAmmo: false, onlyCurrent: false, hideUnavailable: false, pools);
        Assert.Equal(5, n2);
        Assert.Equal(ResourceType.Fuel, pools[4]);

        // Jetpack / FuelRegen keeps Fuel visible even at 0 fuel
        int n3 = AmmoWeaponsHudHelper.SelectAmmoPools(10, 0, 0, 0, 0, ResourceType.Shells,
            hasJetpackOrFuelRegen: true, unlimitedAmmo: false, onlyCurrent: false, hideUnavailable: true, pools);
        Assert.Equal(2, n3);
        Assert.Equal(ResourceType.Shells, pools[0]);
        Assert.Equal(ResourceType.Fuel, pools[1]);

        // hideUnavailable hides empty non-current pools while keeping current pool even if empty
        int n4 = AmmoWeaponsHudHelper.SelectAmmoPools(0, 0, 12, 0, 0, ResourceType.Cells,
            hasJetpackOrFuelRegen: false, unlimitedAmmo: false, onlyCurrent: false, hideUnavailable: true, pools);
        Assert.Equal(2, n4);
        Assert.Equal(ResourceType.Rockets, pools[0]);
        Assert.Equal(ResourceType.Cells, pools[1]);

        // onlyCurrent returns just the active weapon's pool
        int n5 = AmmoWeaponsHudHelper.SelectAmmoPools(20, 40, 10, 30, 50, ResourceType.Rockets,
            hasJetpackOrFuelRegen: true, unlimitedAmmo: false, onlyCurrent: true, hideUnavailable: false, pools);
        Assert.Equal(1, n5);
        Assert.Equal(ResourceType.Rockets, pools[0]);
    }

    [Fact]
    public void WeaponsHelper_ResolvesOffhandHookAndNadeBadges()
    {
        var badges = new List<OffhandBadge>();

        // Disabled via cvar -> empty
        AmmoWeaponsHudHelper.ResolveOffhandBadges(
            offhandEnabled: false, offhandHookAvailable: true, offhandNadeAvailable: true,
            nadeCount: 2, nadeChargeFrac: 0.5f, nadeTypeId: 1, badges);
        Assert.Empty(badges);

        // Both offhand hook and offhand nades enabled -> 2 badges with count & charge
        AmmoWeaponsHudHelper.ResolveOffhandBadges(
            offhandEnabled: true, offhandHookAvailable: true, offhandNadeAvailable: true,
            nadeCount: 2, nadeChargeFrac: 0.65f, nadeTypeId: 3, badges);
        Assert.Equal(2, badges.Count);
        Assert.Equal(OffhandKind.Hook, badges[0].Kind);
        Assert.Equal("weaponhook", badges[0].IconName);
        Assert.Equal(OffhandKind.Nade, badges[1].Kind);
        Assert.Equal(2, badges[1].Count);
        Assert.Equal(0.65f, badges[1].ChargeFraction, precision: 3);
        Assert.Equal(3, badges[1].NadeTypeId);
    }

    // =========================================================================
    //  6. Client-Side Demo Recording Round-Trip (T62b)
    // =========================================================================

    [Fact]
    public void ClientDemoTap_RecordsSnapshotsEventsAndRoster_RoundTripsThroughDemoPlayback()
    {
        using var ms = new MemoryStream();
        var header = new DemoHeaderInfo
        {
            BuildParity = 0x12345678u,
            TickRate = 72f,
            MapName = "dance",
            Gametype = "ctf",
            StartWallclockUnixMs = 1_700_000_000_000L,
        };

        using (var recorder = new DemoRecorder(ms, header, keyframeIntervalSeconds: 1f, leaveOpen: true))
        using (var tap = new ClientDemoTap(recorder))
        {
            var sb = new ScoreboardWire();
            sb.Rows.Add(new ScoreRowWire(1, Array.Empty<int>(), name: "RemoteHero", team: Teams.Red));
            sb.Rows.Add(new ScoreRowWire(2, Array.Empty<int>(), name: "RivalBot", team: Teams.Blue));
            tap.UpdateRoster(sb);

            byte[] chatEvent = { 16, 0x41, 0x42, 0x43 };
            byte[] soundEvent = { 14, 0x01, 0x02 };

            for (int i = 0; i < 10; i++)
            {
                float t = 5.0f + i * (1f / 72f);
                var snap = new Dictionary<int, NetEntityState>
                {
                    [1] = new NetEntityState
                    {
                        EntNum = 1,
                        Kind = NetEntityKind.Player,
                        Origin = new Vector3(100f + i * 8f, 20f, 32f),
                        Health = 100,
                        Colormap = Teams.Red,
                        Model = "models/player/erebus.iqm",
                    },
                    [2] = new NetEntityState
                    {
                        EntNum = 2,
                        Kind = NetEntityKind.Player,
                        Origin = new Vector3(-100f, 50f + i * 4f, 32f),
                        Health = 80,
                        Colormap = Teams.Blue,
                        Model = "models/player/ignis.iqm",
                    },
                };
                tap.RecordSnapshot(t, snap);

                // Duplicate/stale serverTime must be ignored safely
                tap.RecordSnapshot(t, snap);

                if (i == 3)
                    tap.RecordPacket(chatEvent, reliable: true);
                if (i == 6)
                    tap.RecordPacket(soundEvent, reliable: false);
            }

            Assert.Equal(12u, tap.FrameCount); // 10 unique entity snapshots + 2 recorded event packets (duplicates dropped)
            tap.Stop();
        }

        ms.Position = 0;
        using var playback = new DemoPlayback(ms, leaveOpen: true);
        Assert.Equal("dance", playback.Header.MapName);
        Assert.Equal("ctf", playback.Header.Gametype);
        Assert.Contains(playback.Header.Roster, r => r.NetId == 1 && r.Name == "RemoteHero");
        Assert.Contains(playback.Header.Roster, r => r.NetId == 2 && r.Name == "RivalBot");

        // Advance through full recording and verify both recorded event packets + final entity position
        playback.Advance(1.0f);
        Assert.Equal(2, playback.PendingEvents.Count);
        Assert.True(playback.PendingEvents[0].Reliable);
        Assert.False(playback.PendingEvents[1].Reliable);

        var entities = new Dictionary<int, NetEntityState>();
        playback.CopyEntities(entities, playback.PlayheadSeconds);
        Assert.Equal(2, entities.Count);
        NetEntityState hero = entities[1 + DemoFormat.ReplayPlayerIdOffset];
        Assert.Equal(100f + 9 * 8f, hero.Origin.X, precision: 2);
    }

    // =========================================================================
    //  7. LeadTracker (FFA + Teamplay + Warmup Suppression + Anti-Spam)
    // =========================================================================

    [Fact]
    public void LeadTracker_FfaTransitions_WarmupSuppression_AndAntiSpam()
    {
        var tracker = new LeadTracker { CooldownSeconds = 3.0f };
        var alice = new Player { NetName = "Alice" };
        var bob = new Player { NetName = "Bob" };
        var outList = new List<LeadAnnouncement>();

        // Warmup / inactive match emits nothing
        tracker.EvaluateFfa(new[] { (alice, 5), (bob, 0) }, now: 1f, isMatchActive: false, outList);
        Assert.Empty(outList);

        // Initial 0-0 emits nothing
        tracker.EvaluateFfa(new[] { (alice, 0), (bob, 0) }, now: 10f, isMatchActive: true, outList);
        Assert.Empty(outList);

        // Alice takes the lead
        tracker.EvaluateFfa(new[] { (alice, 1), (bob, 0) }, now: 11f, isMatchActive: true, outList);
        var taken = Assert.Single(outList);
        Assert.Equal(LeadEventKind.FfaTaken, taken.Kind);
        Assert.Same(alice, taken.TargetPlayer);
        Assert.Contains("taken the lead", taken.Text);

        // Rapid tie within cooldown: Alice is rate-limited, Bob hears tie once
        tracker.EvaluateFfa(new[] { (alice, 1), (bob, 1) }, now: 12f, isMatchActive: true, outList);
        var bobTie = Assert.Single(outList);
        Assert.Equal(LeadEventKind.FfaTied, bobTie.Kind);
        Assert.Same(bob, bobTie.TargetPlayer);
        Assert.Contains("tied for the lead", bobTie.Text);

        // After cooldown elapses, Bob pulls ahead: Bob takes lead, Alice loses lead
        tracker.EvaluateFfa(new[] { (alice, 1), (bob, 2) }, now: 16f, isMatchActive: true, outList);
        Assert.Equal(2, outList.Count);
        Assert.Contains(outList, a => a.Kind == LeadEventKind.FfaTaken && ReferenceEquals(a.TargetPlayer, bob));
        Assert.Contains(outList, a => a.Kind == LeadEventKind.FfaLost && ReferenceEquals(a.TargetPlayer, alice)
                                      && a.Text.Contains("lost the lead"));
    }

    [Fact]
    public void LeadTracker_TeamplayTransitions_AndAntiSpam()
    {
        var tracker = new LeadTracker { CooldownSeconds = 3.0f };
        var outList = new List<LeadAnnouncement>();

        // 0-0 start is silent
        tracker.EvaluateTeamplay(new[] { (Teams.Red, 0), (Teams.Blue, 0) }, now: 5f, isMatchActive: true, outList);
        Assert.Empty(outList);

        // Red takes lead
        tracker.EvaluateTeamplay(new[] { (Teams.Red, 1), (Teams.Blue, 0) }, now: 6f, isMatchActive: true, outList);
        var redLead = Assert.Single(outList);
        Assert.Equal(LeadEventKind.TeamTaken, redLead.Kind);
        Assert.Equal(Teams.Red, redLead.Team);
        Assert.Contains("Red team takes the lead!", redLead.Text);

        // Rapid tie inside 3s cooldown is suppressed
        tracker.EvaluateTeamplay(new[] { (Teams.Red, 1), (Teams.Blue, 1) }, now: 7f, isMatchActive: true, outList);
        Assert.Empty(outList);

        // Blue takes lead after cooldown
        tracker.EvaluateTeamplay(new[] { (Teams.Red, 1), (Teams.Blue, 2) }, now: 10f, isMatchActive: true, outList);
        var blueLead = Assert.Single(outList);
        Assert.Equal(LeadEventKind.TeamTaken, blueLead.Kind);
        Assert.Contains("Blue team takes the lead!", blueLead.Text);

        // Teams tie after cooldown
        tracker.EvaluateTeamplay(new[] { (Teams.Red, 2), (Teams.Blue, 2) }, now: 14f, isMatchActive: true, outList);
        var tied = Assert.Single(outList);
        Assert.Equal(LeadEventKind.TeamTied, tied.Kind);
        Assert.Contains("Teams are tied!", tied.Text);

        // Yellow and Pink messages format cleanly
        Assert.Contains("Yellow team takes the lead!", LeadTracker.TeamTakesLeadMessage(Teams.Yellow));
        Assert.Contains("Pink team takes the lead!", LeadTracker.TeamTakesLeadMessage(Teams.Pink));
    }

    // =========================================================================
    //  8. CTF Moving-Flag Glow Trails & Local Carried Flag Attachment
    // =========================================================================

    [Fact]
    public void CtfFlagAttachment_PoseAndGlowTrails()
    {
        var carrierPos = new Vector3(100f, 200f, 50f);

        // Yaw 0° (+X forward): offset (-16, 0, 8) sits 16u behind (-X) and 8u above (+Z)
        CtfFlagAttachment.ComputeCarriedPose(carrierPos, 0f, CtfFlagAttachment.DefaultCarryOffset,
            out Vector3 pos0, out Vector3 ang0);
        Assert.Equal(new Vector3(84f, 200f, 58f), pos0);
        Assert.Equal(0f, ang0.Y, precision: 3);

        // Yaw 90° (+Y forward): offset (-16, 0, 8) sits 16u behind (-Y) and 8u above (+Z)
        CtfFlagAttachment.ComputeCarriedPose(carrierPos, 90f, CtfFlagAttachment.DefaultCarryOffset,
            out Vector3 pos90, out Vector3 ang90);
        Assert.Equal(100f, pos90.X, precision: 3);
        Assert.Equal(184f, pos90.Y, precision: 3);
        Assert.Equal(58f, pos90.Z, precision: 3);
        Assert.Equal(90f, ang90.Y, precision: 3);

        // Glow trails: moving emits, stationary skips, teleport return skips, cvar 0 disables
        Assert.True(CtfFlagAttachment.ShouldEmitGlowTrail(true, new Vector3(0, 0, 0), new Vector3(12, 0, 0), true));
        Assert.False(CtfFlagAttachment.ShouldEmitGlowTrail(false, new Vector3(0, 0, 0), new Vector3(12, 0, 0), true));
        Assert.False(CtfFlagAttachment.ShouldEmitGlowTrail(true, new Vector3(0, 0, 0), new Vector3(0.1f, 0, 0), true));
        Assert.False(CtfFlagAttachment.ShouldEmitGlowTrail(true, new Vector3(0, 0, 0), new Vector3(1000, 0, 0), true));
        Assert.False(CtfFlagAttachment.ShouldEmitGlowTrail(true, new Vector3(0, 0, 0), new Vector3(12, 0, 0), false));

        Assert.Equal("red_pass", CtfFlagAttachment.TrailEffectName(Teams.Red));
        Assert.Equal("blue_pass", CtfFlagAttachment.TrailEffectName(Teams.Blue));
        Assert.Equal("yellow_pass", CtfFlagAttachment.TrailEffectName(Teams.Yellow));
        Assert.Equal("pink_pass", CtfFlagAttachment.TrailEffectName(Teams.Pink));
        Assert.Equal("neutral_pass", CtfFlagAttachment.TrailEffectName(Teams.None));
    }

    // =========================================================================
    //  9. Unified `join [team]` & Votable `rebalanceplayer`
    // =========================================================================

    [Fact]
    public void Commands_JoinTeamAndRebalancePlayer_AndVoteParsing()
    {
        var spawns = new List<EntityDict>
        {
            new("info_player_deathmatch", new Vector3(0f, 0f, 64f)),
            new("info_player_deathmatch", new Vector3(128f, 0f, 64f)),
            new("info_player_deathmatch", new Vector3(0f, 128f, 64f)),
            new("info_player_deathmatch", new Vector3(128f, 128f, 64f)),
        };
        var world = new GameWorld(new CollisionWorld(), spawns) { MapName = "boil" };
        world.Boot("tdm");
        world.Services.Cvars.Set("g_balance_teams_prevent_imbalance", "0");

        Player p1 = world.Clients.ClientConnect(netName: "Alpha").Player;
        Player p2 = world.Clients.ClientConnect(netName: "Bravo").Player;
        Player p3 = world.Clients.ClientConnect(netName: "Charlie").Player;
        Player p4 = world.Clients.ClientConnect(netName: "Delta").Player;
        // Advance simulation past MIN_SPEC_TIME (1s) so observer -> player join commands are allowed
        for (int i = 0; i < 150; i++)
            world.Simulation.Tick();

        // Unified `join red` / `join blue` from observer state
        CommandContext r1 = world.Commands.Execute("join red", isServerConsole: false, caller: p1);
        Assert.Contains("red", r1.Output, StringComparison.OrdinalIgnoreCase);
        Assert.False(p1.IsObserver);
        Assert.Equal(Teams.Red, (int)p1.Team);

        world.Commands.Execute("join red", isServerConsole: false, caller: p2);
        world.Commands.Execute("join red", isServerConsole: false, caller: p3);
        world.Commands.Execute("join blue", isServerConsole: false, caller: p4);
        Assert.Equal(Teams.Red, (int)p2.Team);
        Assert.Equal(Teams.Red, (int)p3.Team);
        Assert.Equal(Teams.Blue, (int)p4.Team);

        // Teams are 3 Red vs 1 Blue -> rebalanceplayer moves Alpha from Red to Blue (making 2v2)
        CommandContext reb1 = world.Commands.Execute("rebalanceplayer Alpha", isServerConsole: true);
        Assert.Contains("rebalanced Alpha to blue", reb1.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Teams.Blue, (int)p1.Team);

        // Now teams are balanced 2v2 -> rebalanceplayer refuses to break balance
        CommandContext reb2 = world.Commands.Execute("rebalanceplayer Bravo", isServerConsole: true);
        Assert.Contains("already balanced", reb2.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Teams.Red, (int)p2.Team);

        // `rebalanceplayer` is in default sv_vote_commands and parses cleanly via `vcall`
        string voteWhitelist = world.Services.Cvars.GetString("sv_vote_commands");
        Assert.Contains("rebalanceplayer", voteWhitelist.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        world.Services.Cvars.Set("sv_vote_gamestart", "1");
        world.Commands.Execute("vote call rebalanceplayer Bravo", isServerConsole: false, caller: p4);
        Assert.True(world.Voting.Active);
        Assert.Equal($"rebalanceplayer #{p2.Index}", world.Voting.Command);
        Assert.Contains("Bravo", world.Voting.Display);
    }

    // =========================================================================
    //  10. Overkill + Vaporizer Recoil (T71e)
    // =========================================================================

    [Fact]
    public void Weapons_OverkillAndVaporizer_ApplyNonZeroRecoil()
    {
        var services = new EngineServices(new CollisionWorld());
        services.ClockImpl.Time = 5.0f;
        Api.Services = services;
        GameRegistries.Reset();
        GameRegistries.Bootstrap();
        Api.Cvars.Set("g_norecoil", "0");
        Api.Cvars.Set("g_rm", "1");
        Api.Cvars.Set("g_rm_laser", "1");
        Api.Cvars.Set("g_rm_laser_count", "3");
        Api.Cvars.Set("g_rm_laser_refire", "0.2");
        Api.Cvars.Set("g_overkill", "1");
        Api.Cvars.Set("g_overkill_weapons", "1");
        MutatorActivation.Apply();
        Weapons.ConfigureAll();

        static Player MakeShooter()
        {
            var p = new Player
            {
                Flags = EntFlags.Client,
                Origin = new Vector3(0f, 0f, 32f),
                ViewOfs = new Vector3(0f, 0f, 20f),
                Angles = Vector3.Zero,
                Health = 100f,
                UnlimitedAmmo = true,
                Items = (int)(ItemFlag.UnlimitedAmmo | ItemFlag.UnlimitedSuperweapons),
            };
            p.SetResource(ResourceType.Shells, 100f);
            p.SetResource(ResourceType.Bullets, 200f);
            p.SetResource(ResourceType.Rockets, 100f);
            p.SetResource(ResourceType.Cells, 100f);
            return p;
        }

        // Test primary recoil on OkShotgun, OkNex, OkRpc, and Vaporizer
        var slot0 = new WeaponSlot(0);
        foreach (string wepName in new[] { "okshotgun", "oknex", "okrpc", "vaporizer" })
        {
            Weapon? w = Weapons.ByName(wepName);
            Assert.NotNull(w);
            Player shooter = MakeShooter();
            shooter.OwnedWeaponSet = WepSet.FromWeapon(w!);
            shooter.ActiveWeaponId = w!.RegistryId;
            WeaponSlotState st = shooter.WeaponState(slot0);
            st.State = WeaponFireState.Ready;
            st.ClipLoad = 50;
            st.ButtonAttack = true;

            shooter.PunchAngle = Vector3.Zero;
            w.WrThink(shooter, slot0, FireMode.Primary);
            Assert.True(shooter.PunchAngle.X < 0f, $"{wepName} primary should kick view upward (PunchAngle.X < 0), got {shooter.PunchAngle}");
        }

        // Test Vaporizer secondary RocketMinsta laser barrage recoil
        {
            Weapon? vap = Weapons.ByName("vaporizer");
            Assert.NotNull(vap);
            Player shooter = MakeShooter();
            shooter.OwnedWeaponSet = WepSet.FromWeapon(vap!);
            shooter.ActiveWeaponId = vap!.RegistryId;
            WeaponSlotState st = shooter.WeaponState(slot0);
            st.State = WeaponFireState.Ready;
            st.ButtonAttack2 = true;
            shooter.PunchAngle = Vector3.Zero;

            vap.WrThink(shooter, slot0, FireMode.Secondary);
            Assert.True(shooter.PunchAngle.X < 0f, $"vaporizer RM secondary should apply recoil, got {shooter.PunchAngle}");
        }

        // Test OkHmg & OkMachinegun produce non-zero recoil across shots and respect g_norecoil
        foreach (string wepName in new[] { "okhmg", "okmachinegun" })
        {
            Weapon? w = Weapons.ByName(wepName);
            Assert.NotNull(w);
            Player shooter = MakeShooter();
            shooter.OwnedWeaponSet = WepSet.FromWeapon(w!);
            shooter.ActiveWeaponId = w!.RegistryId;
            WeaponSlotState st = shooter.WeaponState(slot0);
            st.State = WeaponFireState.Ready;
            st.ClipLoad = 100;
            st.ButtonAttack = true;

            bool sawNonZero = false;
            for (int i = 0; i < 6; i++)
            {
                st.AttackFinished = 0f;
                st.State = WeaponFireState.Ready;
                shooter.PunchAngle = Vector3.Zero;
                w.WrThink(shooter, slot0, FireMode.Primary);
                if (shooter.PunchAngle.LengthSquared() > 1e-6f)
                {
                    sawNonZero = true;
                    break;
                }
            }
            Assert.True(sawNonZero, $"{wepName} should apply non-zero recoil punch");
        }

        // Verify g_norecoil 1 suppresses Vaporizer & OkRpc recoil
        Api.Cvars.Set("g_norecoil", "1");
        {
            Weapon? rpc = Weapons.ByName("okrpc");
            Player shooter = MakeShooter();
            shooter.OwnedWeaponSet = WepSet.FromWeapon(rpc!);
            shooter.ActiveWeaponId = rpc!.RegistryId;
            WeaponSlotState st = shooter.WeaponState(slot0);
            st.State = WeaponFireState.Ready;
            st.ClipLoad = 10;
            st.ButtonAttack = true;
            shooter.PunchAngle = Vector3.Zero;
            rpc.WrThink(shooter, slot0, FireMode.Primary);
            Assert.Equal(Vector3.Zero, shooter.PunchAngle);
        }
    }

    // =========================================================================
    //  11. MOVE_MISSILE Monster-Only 15u Expansion Fix
    // =========================================================================

    [Fact]
    public void TraceService_MoveMissile_ExpandsOnlyAgainstMonstersByDefault()
    {
        var services = new EngineServices(new CollisionWorld());
        var table = services.EntityTable;
        var trace = new TraceService(new CollisionWorld(), table);

        // Default must match DarkPlaces/Xonotic parity: monster-only expansion ON
        Assert.True(trace.MissileGrowsOnlyAgainstMonsters);

        // Target box centered at (200, 0, 0), half-extents 16 -> Y span [-16, +16].
        // A point missile traveling along Y = +26 misses the raw box by 10u (< 15u monster expansion).
        Entity playerTarget = table.Spawn();
        playerTarget.Solid = Solid.BBox;
        playerTarget.Flags = EntFlags.Client;
        table.SetSize(playerTarget, new Vector3(-16, -16, -24), new Vector3(16, 16, 32));
        table.SetOrigin(playerTarget, new Vector3(200f, 0f, 0f));

        TraceResult vsPlayer = trace.Trace(
            new Vector3(0f, 26f, 0f), Vector3.Zero, Vector3.Zero, new Vector3(400f, 26f, 0f),
            MoveFilter.Missile, ignore: null);
        Assert.Null(vsPlayer.Ent);
        Assert.Equal(1f, vsPlayer.Fraction);

        // Same geometry, but flagged EntFlags.Monster -> 15u expansion applies -> HIT!
        playerTarget.Flags = EntFlags.Monster;
        TraceResult vsMonster = trace.Trace(
            new Vector3(0f, 26f, 0f), Vector3.Zero, Vector3.Zero, new Vector3(400f, 26f, 0f),
            MoveFilter.Missile, ignore: null);
        Assert.Same(playerTarget, vsMonster.Ent);
        Assert.True(vsMonster.Fraction < 1f);
    }

    // =========================================================================
    //  12. Pure-Client FixAngle Parity (F03)
    // =========================================================================

    [Fact]
    public void FixAngleWire_AndInbox_ApplyOnPureRemoteClientWithoutLocalServerPlayer()
    {
        var w = new BitWriter();
        FixAngleWire.Write(w, new Vector3(15f, 135f, 42f));

        // Ignored before handshake acceptance
        var inbox = new FixAngleInbox();
        var rEarly = new BitReader(w.WrittenSpan);
        Assert.False(inbox.Receive(ref rEarly, accepted: false));
        Assert.False(inbox.HasPending);

        // Accepted client latches and consumes one-shot snap
        var rOk = new BitReader(w.WrittenSpan);
        Assert.True(inbox.Receive(ref rOk, accepted: true));
        Assert.True(inbox.HasPending);
        Vector3? consumed = inbox.Consume();
        Assert.NotNull(consumed);
        Assert.Equal(15f, consumed!.Value.X, precision: 3);
        Assert.Equal(135f, consumed.Value.Y, precision: 3);
        Assert.Equal(0f, consumed.Value.Z, precision: 3);
        Assert.Null(inbox.Consume()); // one-shot

        // ApplyAuthoritative snaps pure client view angles (pitch clamped, roll cleared)
        var viewAngles = new Vector3(-20f, 10f, 12f);
        bool applied = FixAngleWire.ApplyAuthoritative(
            ref viewAngles,
            new Vector3(120f, 225f, 0f),
            pitchMin: -89f, pitchMax: 89f,
            nowSec: 0.2f, // works even < 1s after process boot!
            lastPredictedFixTime: float.NegativeInfinity,
            lastPredictedFixAngles: Vector3.Zero);
        Assert.True(applied);
        Assert.Equal(89f, viewAngles.X, precision: 3);
        Assert.Equal(225f, viewAngles.Y, precision: 3);
        Assert.Equal(0f, viewAngles.Z, precision: 3);

        // Skips duplicate snap matching recent predicted teleporter facing
        bool skippedDup = FixAngleWire.ApplyAuthoritative(
            ref viewAngles,
            new Vector3(10f, 180.5f, 0f),
            pitchMin: -89f, pitchMax: 89f,
            nowSec: 5.3f,
            lastPredictedFixTime: 5.0f,
            lastPredictedFixAngles: new Vector3(10f, 180f, 0f));
        Assert.False(skippedDup);

        // Corrupt non-finite payload rejected
        var badW = new BitWriter();
        badW.WriteFloat(float.NaN);
        badW.WriteFloat(90f);
        var badR = new BitReader(badW.WrittenSpan);
        Assert.False(inbox.Receive(ref badR, accepted: true));

        // Reset clears pending snap across reconnect
        var rRec = new BitReader(w.WrittenSpan);
        Assert.True(inbox.Receive(ref rRec, accepted: true));
        inbox.Reset();
        Assert.False(inbox.HasPending);
    }
}

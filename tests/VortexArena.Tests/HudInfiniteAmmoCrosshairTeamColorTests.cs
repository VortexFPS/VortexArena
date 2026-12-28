using System;
using System.IO;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Hud;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for Wave 1 Batch G4 (#10, #20, #22, #25):
/// 3P crosshair obstruction projection without a secondary crosshair, WeaponArena infinite ammo + ∞ HUD
/// formatting, infinite-ammo audit across weapon wheel / selection / physics / mutators, and HUD team coloring.
/// </summary>
[Collection("GlobalState")]
public class HudInfiniteAmmoCrosshairTeamColorTests
{
    // =========================================================================
    //  Item 1 (#10) — Third-person crosshair moves main crosshair, no 2nd crosshair
    // =========================================================================

    [Fact]
    public void ChaseCrosshairWorldPoint_ConvergedBlocked_MovesPrimaryCrosshairToWall()
    {
        var wall = new Vector3(140f, 12f, 35f);
        var classic = new Vector3(500f, 0f, 35f);

        // Converged + blocked -> moves primary crosshair to blocking wall.
        Assert.Equal(wall, ChaseAim.ResolveCrosshairWorldPoint(
            converged: true, projectClassicChase: false, classicImpact: classic, muzzleBlockedWall: wall));

        // Converged + unobstructed -> stays centered (null).
        Assert.Null(ChaseAim.ResolveCrosshairWorldPoint(
            converged: true, projectClassicChase: false, classicImpact: classic, muzzleBlockedWall: null));

        // Classic 3P (non-converged) -> uses classic impact point.
        Assert.Equal(classic, ChaseAim.ResolveCrosshairWorldPoint(
            converged: false, projectClassicChase: true, classicImpact: classic, muzzleBlockedWall: wall));

        // First person -> stays centered (null).
        Assert.Null(ChaseAim.ResolveCrosshairWorldPoint(
            converged: false, projectClassicChase: false, classicImpact: classic, muzzleBlockedWall: wall));
    }

    [Fact]
    public void SmoothCrosshairOffset_GlidesSmoothlyAndSnapsCleanlyToZero()
    {
        var target = new Vector2(120f, -40f);
        Vector2 cur = Vector2.Zero;

        // First frame moves partway toward target (smooth glide, not an abrupt snap).
        cur = ChaseAim.SmoothCrosshairOffset(cur, target, dt: 1f / 60f);
        Assert.True(cur.X > 10f && cur.X < target.X, $"expected intermediate X, got {cur.X}");
        Assert.True(cur.Y < -3f && cur.Y > target.Y, $"expected intermediate Y, got {cur.Y}");

        // Converges tightly to target over ~0.4s.
        for (int i = 0; i < 30; i++)
            cur = ChaseAim.SmoothCrosshairOffset(cur, target, dt: 1f / 60f);
        Assert.Equal(target, cur);

        // Returning to center settles to exact Vector2.Zero (no subpixel drift).
        for (int i = 0; i < 40; i++)
            cur = ChaseAim.SmoothCrosshairOffset(cur, Vector2.Zero, dt: 1f / 60f);
        Assert.Equal(Vector2.Zero, cur);

        // Non-finite target degrades cleanly to center.
        Assert.Equal(Vector2.Zero, ChaseAim.SmoothCrosshairOffset(target, new Vector2(float.NaN, 0f), 1f / 60f));
    }

    [Fact]
    public void CrosshairPanel_HasNoSecondaryMuzzleBlockedCrosshair()
    {
        string crosshairPath = Path.Combine(TestPaths.RepoRoot, "game", "hud", "CrosshairPanel.cs");
        string netGamePath = Path.Combine(TestPaths.RepoRoot, "game", "net", "NetGame.cs");
        string crosshairSrc = File.ReadAllText(crosshairPath);
        string netGameSrc = File.ReadAllText(netGamePath);

        Assert.DoesNotContain("DrawMuzzleBlocked", crosshairSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("SetMuzzleBlockedPoint", crosshairSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("SetMuzzleBlockedPoint", netGameSrc, StringComparison.Ordinal);
        Assert.Contains("ResolveCrosshairWorldPoint", netGameSrc, StringComparison.Ordinal);
    }

    // =========================================================================
    //  Item 2 (#20) — WeaponArena infinite ammo & ∞ HUD formatting
    // =========================================================================

    [Fact]
    public void EntityUnlimitedAmmo_IsSingleSourceOfTruthWithItemFlag()
    {
        var p = new Player();
        Assert.False(p.UnlimitedAmmo);
        Assert.Equal(0, p.Items & (int)ItemFlag.UnlimitedAmmo);

        // Setting ItemFlag.UnlimitedAmmo on Items immediately reflects on UnlimitedAmmo.
        p.Items |= (int)ItemFlag.UnlimitedAmmo;
        Assert.True(p.UnlimitedAmmo);

        // Clearing ItemFlag.UnlimitedAmmo clears UnlimitedAmmo.
        p.Items &= ~(int)ItemFlag.UnlimitedAmmo;
        Assert.False(p.UnlimitedAmmo);

        // Setting UnlimitedAmmo updates Items bit.
        p.UnlimitedAmmo = true;
        Assert.NotEqual(0, p.Items & (int)ItemFlag.UnlimitedAmmo);
        p.UnlimitedAmmo = false;
        Assert.Equal(0, p.Items & (int)ItemFlag.UnlimitedAmmo);
    }

    [Fact]
    public void WeaponArena_SpawnSetsUnlimitedAmmoAndDoesNotDepleteOnFire()
    {
        GameRegistries.Reset();
        GameRegistries.Bootstrap();

        var cvars = new CvarService();
        cvars.Set("g_weaponarena", "most");
        cvars.Set("g_start_ammo_shells", "15");
        cvars.Set("g_start_ammo_nails", "0");
        cvars.Set("g_start_ammo_rockets", "0");
        cvars.Set("g_start_ammo_cells", "0");
        cvars.Set("g_balance_vortex_ammo", "10");
        cvars.Set("g_balance_devastator_ammo", "4");

        var services = new EngineServices(new CollisionWorld(), cvars);
        var prev = Api.Services;
        Api.Services = services;
        try
        {
            Assert.True(SpawnSystem.WeaponArenaActive());
            Assert.True(SpawnSystem.IsWeaponArena("most"));
            Assert.True(SpawnSystem.IsWeaponArena("all"));
            Assert.True(SpawnSystem.IsWeaponArena("vortex"));
            Assert.False(SpawnSystem.IsWeaponArena("0"));
            Assert.False(SpawnSystem.IsWeaponArena("off"));
            Assert.False(SpawnSystem.IsWeaponArena("OFF"));
            Assert.False(SpawnSystem.IsWeaponArena(""));

            var player = new Player();
            SpawnSystem.PutPlayerInServer(player, new SpawnPoint(Vector3.Zero, Vector3.Zero));

            Assert.True(player.UnlimitedAmmo);
            Assert.NotEqual(0, player.Items & (int)ItemFlag.UnlimitedAmmo);

            // Firing non-reloadable ammo weapons with 0 or 15 reserve must not deplete ammo.
            var vortex = Assert.IsType<Vortex>(Weapons.ByName("vortex"));
            vortex.Configure();
            var dev = Assert.IsType<Devastator>(Weapons.ByName("devastator"));
            dev.Configure();

            player.SetResource(ResourceType.Shells, 15f);
            player.SetResource(ResourceType.Cells, 20f);
            player.SetResource(ResourceType.Rockets, 12f);

            var slot = new WeaponSlot(0);
            vortex.DecreaseAmmo(player, slot, 10f);
            dev.DecreaseAmmo(player, slot, 4f);

            Assert.Equal(20f, player.GetResource(ResourceType.Cells));
            Assert.Equal(12f, player.GetResource(ResourceType.Rockets));
            Assert.Equal(15f, player.GetResource(ResourceType.Shells));
        }
        finally
        {
            Api.Services = prev;
        }
    }

    [Fact]
    public void OwnerInventory_WireRoundTrip_PreservesUnlimitedAmmoFromEitherField()
    {
        var inv = new OwnerInventory
        {
            Shells = 0f,
            Bullets = 0f,
            Rockets = 0f,
            Cells = 0f,
            Fuel = 0f,
            WeaponBits = 0xFFUL,
            UnlimitedAmmo = true,
            ItemFlags = (int)ItemFlag.UnlimitedAmmo,
        };
        var w = new BitWriter();
        inv.Write(w);
        var r = new BitReader(w.ToArray());
        OwnerInventory decoded = OwnerInventory.Read(ref r);
        Assert.True(decoded.UnlimitedAmmo);
        Assert.True(decoded.HasUnlimitedAmmo);

        // Even if only ItemFlags carries IT_UNLIMITED_AMMO, HasUnlimitedAmmo is true.
        var flagOnly = new OwnerInventory { UnlimitedAmmo = false, ItemFlags = (int)ItemFlag.UnlimitedAmmo };
        Assert.True(flagOnly.HasUnlimitedAmmo);

        var finite = new OwnerInventory { UnlimitedAmmo = false, ItemFlags = 0 };
        Assert.False(finite.HasUnlimitedAmmo);
    }

    [Fact]
    public void AmmoPanelHelpers_FormatInfinityAndSuppressProgressBarAndShadowing()
    {
        Assert.Equal("∞", AmmoWeaponsHudHelper.FormatAmmoText(0, isInfinite: true));
        Assert.Equal("∞", AmmoWeaponsHudHelper.FormatAmmoText(15, isInfinite: true));
        Assert.Equal("0", AmmoWeaponsHudHelper.FormatAmmoText(0, isInfinite: false));
        Assert.Equal("42", AmmoWeaponsHudHelper.FormatAmmoText(42, isInfinite: false));

        Assert.False(AmmoWeaponsHudHelper.ShouldDrawAmmoProgressBar(15, isInfinite: true, progressbarEnabled: true));
        Assert.True(AmmoWeaponsHudHelper.ShouldDrawAmmoProgressBar(15, isInfinite: false, progressbarEnabled: true));
        Assert.False(AmmoWeaponsHudHelper.ShouldDrawAmmoProgressBar(0, isInfinite: false, progressbarEnabled: true));

        Assert.False(AmmoWeaponsHudHelper.IsAmmoPoolShadowed(0, isCurrent: false, isInfinite: true));
        Assert.True(AmmoWeaponsHudHelper.IsAmmoPoolShadowed(0, isCurrent: false, isInfinite: false));
        Assert.False(AmmoWeaponsHudHelper.IsAmmoPoolShadowed(0, isCurrent: true, isInfinite: false));
    }

    // =========================================================================
    //  Item 3 (#25) — Weapon select wheel & full infinite-ammo audit
    // =========================================================================

    [Fact]
    public void WeaponWheelAmmo_NeverReportsOutOfAmmoWhenUnlimitedOrAmmoless()
    {
        // WeaponArena case: reserve is 0, but UnlimitedAmmo is true.
        WeaponWheelAmmoStatus inf = AmmoWeaponsHudHelper.ResolveWeaponWheelAmmo(
            ResourceType.Cells, reserveAmmo: 0f, fullAmmo: 180f, unlimitedAmmo: true);
        Assert.True(inf.HasAmmo);
        Assert.True(inf.UnlimitedAmmo);
        Assert.True(inf.ShowAmmo);
        Assert.Equal(1f, inf.AmmoFraction);

        string hubIdle = AmmoWeaponsHudHelper.FormatWheelHubStatus(
            editorMode: false, sliceIndex: 0, owned: true, equipped: false,
            hasAmmo: inf.HasAmmo, showAmmo: inf.ShowAmmo, unlimitedAmmo: inf.UnlimitedAmmo,
            ammoCount: inf.AmmoCount, ammoLabel: "CELLS");
        Assert.Equal("UNLIMITED AMMO", hubIdle);
        Assert.NotEqual("OUT OF AMMO", hubIdle);

        string hubEquipped = AmmoWeaponsHudHelper.FormatWheelHubStatus(
            editorMode: false, sliceIndex: 0, owned: true, equipped: true,
            hasAmmo: inf.HasAmmo, showAmmo: inf.ShowAmmo, unlimitedAmmo: inf.UnlimitedAmmo,
            ammoCount: inf.AmmoCount, ammoLabel: "CELLS");
        Assert.Equal("EQUIPPED  •  ∞", hubEquipped);

        // Defensive check: even if a caller passes hasAmmo=false alongside unlimitedAmmo=true, never say OUT OF AMMO.
        string defensive = AmmoWeaponsHudHelper.FormatWheelHubStatus(
            editorMode: false, sliceIndex: 0, owned: true, equipped: false,
            hasAmmo: false, showAmmo: true, unlimitedAmmo: true,
            ammoCount: 0, ammoLabel: "ROCKETS");
        Assert.Equal("UNLIMITED AMMO", defensive);

        // Finite with 0 reserve DOES report OUT OF AMMO.
        WeaponWheelAmmoStatus empty = AmmoWeaponsHudHelper.ResolveWeaponWheelAmmo(
            ResourceType.Rockets, reserveAmmo: 0f, fullAmmo: 160f, unlimitedAmmo: false);
        Assert.False(empty.HasAmmo);
        Assert.Equal(0f, empty.AmmoFraction);
        Assert.Equal("OUT OF AMMO", AmmoWeaponsHudHelper.FormatWheelHubStatus(
            editorMode: false, sliceIndex: 0, owned: true, equipped: false,
            hasAmmo: empty.HasAmmo, showAmmo: empty.ShowAmmo, unlimitedAmmo: empty.UnlimitedAmmo,
            ammoCount: empty.AmmoCount, ammoLabel: "ROCKETS"));

        // Ammoless weapon (Blaster/Fireball/Tuba/Porto) -> READY, never OUT OF AMMO.
        WeaponWheelAmmoStatus blaster = AmmoWeaponsHudHelper.ResolveWeaponWheelAmmo(
            ResourceType.None, reserveAmmo: 0f, fullAmmo: 60f, unlimitedAmmo: false);
        Assert.True(blaster.HasAmmo);
        Assert.False(blaster.ShowAmmo);
        Assert.Equal(1f, blaster.AmmoFraction);
        Assert.Equal("READY", AmmoWeaponsHudHelper.FormatWheelHubStatus(
            editorMode: false, sliceIndex: 0, owned: true, equipped: false,
            hasAmmo: blaster.HasAmmo, showAmmo: blaster.ShowAmmo, unlimitedAmmo: blaster.UnlimitedAmmo,
            ammoCount: blaster.AmmoCount, ammoLabel: "AMMO"));
    }

    [Fact]
    public void InfiniteAmmoAudit_InventoryWeaponCheckAndFirePredictionRespectItemFlag()
    {
        GameRegistries.Reset();
        GameRegistries.Bootstrap();

        var player = new Player();
        Weapon vortex = Weapons.ByName("vortex")!;
        Weapon dev = Weapons.ByName("devastator")!;
        player.OwnedWeaponSet.Add(vortex);
        player.OwnedWeaponSet.Add(dev);
        player.SetResource(ResourceType.Cells, 0f);
        player.SetResource(ResourceType.Rockets, 0f);

        // Without IT_UNLIMITED_AMMO: cannot switch / cannot predict fire with 0 reserve.
        Assert.False(Inventory.ClientHasWeapon(player, vortex, andAmmo: true, complain: false));
        Assert.False(WeaponAmmoCheck.CanPredictFire(vortex, secondary: false, unlimited: false, clipSize: 0f, clipLoad: 0f, reserve: 0f));

        // Grant IT_UNLIMITED_AMMO via Items bit only (like SpawnSystem / BuffsMutator does).
        player.Items |= (int)ItemFlag.UnlimitedAmmo;
        Assert.True(player.UnlimitedAmmo);
        Assert.True(Inventory.ClientHasWeapon(player, vortex, andAmmo: true, complain: false));
        Assert.True(Inventory.ClientHasWeapon(player, dev, andAmmo: true, complain: false));
        Assert.True(WeaponAmmoCheck.CanPredictFire(vortex, secondary: false, unlimited: player.UnlimitedAmmo, clipSize: 0f, clipLoad: 0f, reserve: 0f));
        Assert.True(WeaponAmmoCheck.CanPredictFire(dev, secondary: false, unlimited: player.UnlimitedAmmo, clipSize: 0f, clipLoad: 0f, reserve: 0f));
    }

    // =========================================================================
    //  Item 4 (#22) — HUD team coloring in team games
    // =========================================================================

    [Fact]
    public void HudTeamColor_MapsCanonicalTeamIdsCorrectly()
    {
        Assert.True(HudTeamColor.TryTeamRgb(Teams.Red, out Vector3 red));
        Assert.Equal(new Vector3(1f, 0f, 0f), red); // Red (4) must be Red, NOT Pink!

        Assert.True(HudTeamColor.TryTeamRgb(Teams.Blue, out Vector3 blue));
        Assert.Equal(0f, blue.X, 4);
        Assert.Equal(1f / 3f, blue.Y, 4);
        Assert.Equal(1f, blue.Z, 4); // Blue (13) must be Blue, NOT White!

        Assert.True(HudTeamColor.TryTeamRgb(Teams.Yellow, out Vector3 yellow));
        Assert.Equal(new Vector3(1f, 1f, 0f), yellow);

        Assert.True(HudTeamColor.TryTeamRgb(Teams.Pink, out Vector3 pink));
        Assert.Equal(new Vector3(1f, 0f, 1f), pink);

        // Non-team / spectator / legacy 1..3 numbers must NOT match a real team.
        Assert.False(HudTeamColor.TryTeamRgb(Teams.None, out _));
        Assert.False(HudTeamColor.TryTeamRgb(1, out _));
        Assert.False(HudTeamColor.TryTeamRgb(2, out _));
        Assert.False(HudTeamColor.TryTeamRgb(3, out _));
        Assert.False(HudTeamColor.TryTeamRgb(5, out _));
    }

    [Fact]
    public void HudTeamColor_AppliesInTeamGamesSwitchesLiveAndResetsInFfaOrObserving()
    {
        // Stock luma defaults: global bg_color "0 0.14 0.25", global bg_color_team "1", per-panel "".
        const string globalBg = "0 0.14 0.25";
        const string globalTeam = "1";

        // 1. FFA: even if player carries a pants-derived team ID (Teams.Red), teamplay=false -> null -> default luma color.
        Vector3? ffaTeam = HudTeamColor.ResolveLocalTeamColor(teamplay: false, observing: false, teamId: Teams.Red);
        Assert.Null(ffaTeam);
        Vector3 ffaCol = HudTeamColor.ResolvePanelBgColor(
            panelBgColor: "", globalBgColor: globalBg,
            panelBgColorTeam: "", globalBgColorTeam: globalTeam,
            localTeamColor: ffaTeam, localShirtColor: null, localPantsColor: null,
            configuring: false, configureTeamColorForced: false);
        Assert.Equal(new Vector3(0f, 0.14f, 0.25f), ffaCol);

        // 2. Join Red in a team game -> HUD panel tints Red!
        Vector3? redTeam = HudTeamColor.ResolveLocalTeamColor(teamplay: true, observing: false, teamId: Teams.Red);
        Assert.NotNull(redTeam);
        Vector3 redCol = HudTeamColor.ResolvePanelBgColor(
            panelBgColor: "", globalBgColor: globalBg,
            panelBgColorTeam: "", globalBgColorTeam: globalTeam,
            localTeamColor: redTeam, localShirtColor: null, localPantsColor: null,
            configuring: false, configureTeamColorForced: false);
        Assert.Equal(new Vector3(1f, 0f, 0f), redCol);

        // 3. Switch to Blue -> HUD panel immediately tints Blue!
        Vector3? blueTeam = HudTeamColor.ResolveLocalTeamColor(teamplay: true, observing: false, teamId: Teams.Blue);
        Vector3 blueCol = HudTeamColor.ResolvePanelBgColor(
            panelBgColor: "", globalBgColor: globalBg,
            panelBgColorTeam: "", globalBgColorTeam: globalTeam,
            localTeamColor: blueTeam, localShirtColor: null, localPantsColor: null,
            configuring: false, configureTeamColorForced: false);
        Assert.Equal(0f, blueCol.X, 4);
        Assert.Equal(1f / 3f, blueCol.Y, 4);
        Assert.Equal(1f, blueCol.Z, 4);

        // 4. Scale factor 0.5 ("less saturated" per _hud_descriptions.cfg).
        Vector3 halfRed = HudTeamColor.ResolvePanelBgColor(
            panelBgColor: "", globalBgColor: globalBg,
            panelBgColorTeam: "0.5", globalBgColorTeam: globalTeam,
            localTeamColor: redTeam, localShirtColor: null, localPantsColor: null,
            configuring: false, configureTeamColorForced: false);
        Assert.Equal(new Vector3(0.5f, 0f, 0f), halfRed);

        // 5. Per-panel "0" explicitly disables team coloring for that panel even when global is "1".
        Vector3 panelOptOut = HudTeamColor.ResolvePanelBgColor(
            panelBgColor: "", globalBgColor: globalBg,
            panelBgColorTeam: "0", globalBgColorTeam: globalTeam,
            localTeamColor: redTeam, localShirtColor: null, localPantsColor: null,
            configuring: false, configureTeamColorForced: false);
        Assert.Equal(new Vector3(0f, 0.14f, 0.25f), panelOptOut);

        // 6. Free-fly observer in teamplay -> neutral (resets cleanly to default luma color).
        Vector3? obsTeam = HudTeamColor.ResolveLocalTeamColor(teamplay: true, observing: true, teamId: Teams.Red);
        Assert.Null(obsTeam);
        Vector3 obsCol = HudTeamColor.ResolvePanelBgColor(
            panelBgColor: "", globalBgColor: globalBg,
            panelBgColorTeam: "", globalBgColorTeam: globalTeam,
            localTeamColor: obsTeam, localShirtColor: null, localPantsColor: null,
            configuring: false, configureTeamColorForced: false);
        Assert.Equal(new Vector3(0f, 0.14f, 0.25f), obsCol);

        // 7. Configure mode with teamcolorforced -> red test tint scaled by team factor.
        Vector3 cfgForced = HudTeamColor.ResolvePanelBgColor(
            panelBgColor: "", globalBgColor: globalBg,
            panelBgColorTeam: "", globalBgColorTeam: "0.7",
            localTeamColor: null, localShirtColor: null, localPantsColor: null,
            configuring: true, configureTeamColorForced: true);
        Assert.Equal(new Vector3(0.7f, 0f, 0f), cfgForced);

        // 8. Dock color resolution in teamplay vs FFA.
        Vector3 dockRed = HudTeamColor.ResolveDockColor("0 0 0", dockColorTeam: 1f, localTeamColor: redTeam);
        Assert.Equal(new Vector3(1f, 0f, 0f), dockRed);
        Vector3 dockFfa = HudTeamColor.ResolveDockColor("0 0 0", dockColorTeam: 1f, localTeamColor: null);
        Assert.Equal(Vector3.Zero, dockFfa);
    }
}

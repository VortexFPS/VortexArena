using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Waypoints;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Net;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public class RadarWaypointTests
{
    [Theory]
    [InlineData(0, 0, 1, false, 500, 300)]
    [InlineData(2, 0, 1, false, 940, 300)]
    [InlineData(0.2f, 0, -1, false, 940, 300)]
    [InlineData(-0.2f, 0, -1, false, 60, 300)]
    [InlineData(-0.2f, 0, -1, true, 940, 300)]
    [InlineData(0, -0.2f, -1, false, 500, 564)]
    [InlineData(0, 0.2f, 0, false, 500, 36)]
    [InlineData(0, 0, -1, false, 500, 564)]
    public void BearingRetainsSideBehindCameraAndOnCameraPlane(float x, float y, float w, bool flipped, float px, float py)
    {
        Vector2 size = new(1000, 600);
        var placement = WaypointLayout.Project(new(x, y, 0, w), size, new(60, 36), new(940, 564), flipped);
        Assert.Equal(new Vector2(px, py), placement.Tip);
        Vector2 label = placement.LabelCenter(size, new(108, 32), 1);
        Assert.InRange(label.X, 54, 946);
        Assert.InRange(label.Y, 16, 584);
        Assert.True(Vector2.Dot(label - placement.Tip, placement.Inward) > 0);
    }

    [Fact]
    public void ArrowTipAndLabelRespectAsymmetricInsetsAndBarWidth()
    {
        var layout = WaypointLayout.Project(new(1, 1, 0, -1), new(1000, 600), new(10, 90), new(980, 590), false);
        Assert.Equal(new Vector2(850, 90), layout.Tip);
        var center = layout.LabelCenter(new(1000, 600), new(600, 12), 1f);
        // A diagonal bearing places the whole label inward from the tip.
        Assert.InRange(center.X, 537f, 537.1f);
        var nearRight = WaypointLayout.Project(new(0.9f, 0, 0, 1), new(1000, 600), new(10, 90), new(980, 590), false);
        Assert.Equal(700, nearRight.LabelCenter(new(1000, 600), new(600, 12), 1f).X);
        Assert.True(center.Y > 90);
        Assert.Equal(1f, WaypointLayout.DistanceAlpha(200, 1000, 200, 2));
        Assert.Equal(0.25f, WaypointLayout.DistanceAlpha(600, 1000, 200, 2));
        Assert.Equal(0f, WaypointLayout.DistanceAlpha(1000, 1000, 200, 2));
    }

    [Theory]
    [InlineData(true, true, true, NetEntityKind.Player)]
    [InlineData(true, false, true, NetEntityKind.Player)]
    [InlineData(false, true, true, NetEntityKind.Nameplate)]
    [InlineData(false, false, false, NetEntityKind.Player)]
    public void ModelAndRadarVisibilityAreIndependent(bool visible, bool allowed, bool send, NetEntityKind kind)
    {
        NetEntityState player = new()
        {
            EntNum = 9, Kind = NetEntityKind.Player, ModelIndex = 7, Health = 64, Armor = 12,
            Colormap = Teams.Blue, Origin = new(10, 20, 30), Angles = new(0, 90, 0), HitDamageDealtTotal = 5,
        };
        Assert.Equal(send, player.ApplyPlayerVisibility(visible, allowed));
        Assert.Equal(kind, player.Kind);
        Assert.Equal(allowed, player.IsRadarContact);
        Assert.Equal(allowed ? 64 : 0, player.Health);
        Assert.Equal(allowed ? 12 : 0, player.Armor);
        Assert.Equal(9, player.EntNum);
        Assert.Equal(Teams.Blue, player.Colormap);
        Assert.Equal(new Vector3(10, 20, 30), player.Origin);
        if (kind == NetEntityKind.Nameplate)
        {
            Assert.Equal(0, player.ModelIndex);
            Assert.Equal(0, player.HitDamageDealtTotal);
        }
        Assert.False(new NetEntityState { Kind = NetEntityKind.Item }.IsRadarContact);
    }

    private static GameWorld Boot(string mode)
    {
        var world = new GameWorld(new CollisionWorld());
        world.Boot(mode);
        return world;
    }

    [Fact]
    public void PingCommandsPulseAndReplaceOnlyTheirOwnSlot()
    {
        var world = Boot("ctf");
        var p = new Player { Team = Teams.Red, PlayerId = 1 };
        void Run(string cmd) => world.Commands.Execute(cmd, isServerConsole: false, caller: p);
        Run("waypoint_personal_here");
        var personal = Assert.Single(WaypointSprites.Active);
        Assert.Equal(1u, personal.PingSequence);
        Assert.True(personal.VisibleForPlayer!(p));
        Assert.False(personal.VisibleForPlayer(new Player()));
        Run("waypoint_here_here");
        Run("waypoint_danger_here");
        var danger = Assert.Single(WaypointSprites.Active, w => w.Kind == DeployKind.Fixed);
        Assert.Equal("Danger", danger.SpriteName);
        Assert.Equal(1u, danger.PingSequence);
        Assert.Equal(Teams.Red, danger.Team);
        Run("waypoint_here_follow");
        var help = Assert.Single(WaypointSprites.Active, w => w.Kind == DeployKind.Attached);
        Assert.True(help.MaxDistance > 0);
        Assert.Equal(1u, help.PingSequence);
        Assert.True(help.DisplayFor(p, 0).HasFlag(WaypointDisplay.RadarOnly));
        Assert.False(help.DisplayFor(new Player { Team = Teams.Red }, 0).HasFlag(WaypointDisplay.RadarOnly));
        Run("waypoint_clear_personal");
        Assert.DoesNotContain(personal, WaypointSprites.Active);
        Assert.Equal(2, WaypointSprites.Active.Count);
        Run("waypoint_clear");
        Assert.Empty(WaypointSprites.Active);
    }

    [Fact]
    public void LifetimeFadesContinuouslyAndDisownCanOnlyShortenIt()
    {
        var world = Boot("dm");
        var p = new Player();
        var wp = WaypointSprites.DeployFixed("Here", false, p, Vector3.Zero, 0, Vector3.One);
        wp.Lifetime = 1;
        var hard = WaypointSprites.Spawn("Weapon", 1, 0, null, default, default, 0, Vector3.One);
        hard.NoFade = true;
        for (int i = 0; i < 5; ++i) world.Frame(0.1f);
        var fade = WaypointSprites.FadeAlpha(wp);
        Assert.InRange(fade, 0.4f, 0.65f);
        Assert.Equal(1f, WaypointSprites.FadeAlpha(hard));
        WaypointSprites.Disown(wp, 0.2f);
        Assert.Equal(fade, WaypointSprites.FadeAlpha(wp), 4);
        WaypointSprites.Disown(wp, 2f);
        for (int i = 0; i < 3; ++i) world.Frame(0.1f);
        Assert.DoesNotContain(wp, WaypointSprites.Active);
        Assert.Contains(hard, WaypointSprites.Active);
        for (int i = 0; i < 4; ++i) world.Frame(0.1f);
        Assert.DoesNotContain(hard, WaypointSprites.Active);
    }

    [Fact]
    public void CarrierHelpReusesMarkerAndDoesNotFlashForEnemies()
    {
        Boot("ctf");
        var carrier = new Player { Team = Teams.Red };
        var wp = WaypointSprites.AttachCarrier("FlagCarrier", carrier, Teams.Red, Vector3.One);
        Assert.Null(WaypointSprites.Attach("Helpme", carrier, true, Teams.Red, Vector3.One));
        Assert.Same(wp, Assert.Single(WaypointSprites.Active));
        Assert.Equal(1u, wp.PingSequence);
        Assert.True(wp.DisplayFor(new Player { Team = Teams.Red }, 0).HasFlag(WaypointDisplay.Helpme));
        Assert.False(wp.DisplayFor(new Player { Team = Teams.Blue }, 0).HasFlag(WaypointDisplay.Helpme));
        WaypointSprites.Ping(wp);
        Assert.Equal(1u, wp.PingSequence);
    }

    [Fact]
    public void PickupLabelsAndColorsUseTheNetworkedRegistryId()
    {
        Boot("dm");
        Weapon weapon = Weapons.ByName("vortex")!;
        var marker = WaypointRegistry.Resolve("Weapon", weapon.RegistryId);
        Assert.Equal(weapon.DisplayName, marker.Text);
        Assert.Equal(weapon.Color, marker.Color);
        var item = Items.All.First(i => !string.IsNullOrEmpty(i.Icon));
        var pickup = WaypointRegistry.Resolve("Item", item.RegistryId);
        Assert.Equal(item.Icon, pickup.Icon);
        Assert.Equal(item.ItemDef.Color, pickup.Color);
        Assert.Equal(WaypointRegistry.Get("Weapon"), WaypointRegistry.Resolve("Weapon", -1));
    }

    [Fact]
    public void ItemTimersRespectClientSettingAfterServerGate()
    {
        var wp = new WaypointNet { Display = WaypointDisplay.ItemTimer | WaypointDisplay.Hideable };
        Assert.False(wp.ShowInWorld(0, 0, true));
        Assert.False(wp.ShowInWorld(0, 1, false));
        Assert.True(wp.ShowInWorld(0, 1, true));
        Assert.True(wp.ShowInWorld(0, 2, false));
        Assert.False(wp.ShowInWorld(1, 2, true));
        Assert.False((wp with { Display = WaypointDisplay.RadarOnly }).ShowInWorld(0, 2, true));
        Assert.False((wp with { Display = WaypointDisplay.None }).ShowInWorld(2, 2, true));
    }

    [Fact]
    public void DominationMarkersPulseIndependentlyOnCapture()
    {
        var dom = Assert.IsType<Domination>(Boot("dom").GameType);
        dom.Points.Clear();
        dom.Points.Add(new ControlPoint(Vector3.Zero));
        dom.Points.Add(new ControlPoint(Vector3.UnitX));
        List<WaypointSprite> markers = new();
        dom.CollectWaypoints(markers);
        Assert.NotEqual(markers[0].Id, markers[1].Id);
        Assert.All(markers, w => Assert.True(w.Hideable));
        dom.Points[1].OwnerTeam = Teams.Blue;
        markers[1].PingedUntil = 0;
        markers.Clear();
        dom.CollectWaypoints(markers);
        Assert.Equal(1u, markers[0].PingSequence);
        Assert.Equal(2u, markers[1].PingSequence);
        Assert.Equal("DomBlue", markers[1].SpriteName);
        Assert.Equal(Teams.ColormapPaletteColor(Teams.Blue, 0f), markers[1].Color);
    }

    [Fact]
    public void MultipleKeysOnOnePlayerUseOneCarrierAndTheCarriersTeam()
    {
        Boot("kh");
        var kh = new KeyHunt();
        var red = new Player { Team = Teams.Red };
        var blue = new Player { Team = Teams.Blue };
        kh.SetRoster([red, blue, new Player { Team = Teams.Yellow }, new Player { Team = Teams.Pink }]);
        kh.StartRound();
        kh.AssignKeyNoScore(red, kh.KeyOf(Teams.Blue)!);
        List<WaypointSprite> markers = new();
        kh.CollectWaypoints(markers);
        var carrier = Assert.Single(markers, w => ReferenceEquals(w.Owner, red));
        Assert.Equal(Teams.Red, carrier.Team);
        Assert.Equal("KeyCarrierRed", carrier.SpriteFor(Teams.Blue, false));
        Assert.Equal(Teams.ColormapPaletteColor(Teams.Red, 0f), carrier.Color);
        Assert.DoesNotContain(markers, w => ReferenceEquals(w.Owner, blue));
    }

    [Fact]
    public void KeepawayPickupReplacesLooseBallPulseOnlyOnce()
    {
        Boot("ka");
        var game = new Keepaway();
        game.AdoptBall(new() { Origin = Vector3.UnitX });
        var markers = new List<WaypointSprite>();
        game.CollectWaypoints(markers);
        var ball = Assert.Single(markers);
        Assert.Equal(new Vector3(1, 0, 64), ball.Origin);
        var player = new Player { Origin = Vector3.UnitY };
        game.Ball.Carrier = player;
        markers.Clear();
        game.CollectWaypoints(markers);
        var held = Assert.Single(markers);
        Assert.NotEqual(ball.Id, held.Id);
        Assert.Equal(1u, held.PingSequence);
        Assert.Equal(new Vector3(0, 1, 64), held.Origin);
        markers.Clear();
        game.CollectWaypoints(markers);
        Assert.Same(held, Assert.Single(markers));
    }

    [Fact]
    public void FlagBasePersistsAtHomeWhileDroppedMarkerFollowsFlagAndHealth()
    {
        var world = Boot("ctf");
        var ctf = Assert.IsType<Ctf>(world.GameType);
        ctf.Flags.Clear();
        var f = new FlagState(Teams.Blue)
        {
            HomeOrigin = new(10, 20, 30), Status = FlagStatus.Dropped,
            Entity = new() { Origin = new(100, 200, 300), Health = 25, MaxHealth = 100 },
            Dropper = new Player { Team = Teams.Red },
        };
        ctf.Flags.Add(Teams.Blue, f);
        Api.Cvars.Set("g_ctf_flag_waypoint_maxdistance", "900");
        Api.Cvars.Set("g_ctf_flag_dropped_waypoint", "1");
        var markers = new List<WaypointSprite>();
        ctf.CollectWaypoints(markers);
        var home = Assert.Single(markers, m => m.SpriteName == "FlagBaseBlue");
        var dropped = Assert.Single(markers, m => m.SpriteName == "FlagDroppedBlue");
        Assert.Equal(new Vector3(10, 20, 94), home.Origin);
        Assert.Equal(900, home.MaxDistance);
        Assert.Equal(Teams.ColormapPaletteColor(Teams.Blue, 0f), home.Color);
        Assert.Equal((home.Color + new Vector3(0.25f)) * 0.5f, dropped.Color);
        Assert.Equal(new Vector3(100, 200, 364), dropped.Origin);
        Assert.Equal(Teams.Red, dropped.Team);
        Assert.Equal(0.25f, dropped.Health);
        Api.Cvars.Set("g_ctf_flag_dropped_waypoint", "0");
        markers.Clear();
        ctf.CollectWaypoints(markers);
        Assert.Equal("FlagBaseBlue", Assert.Single(markers).SpriteName);
    }
}

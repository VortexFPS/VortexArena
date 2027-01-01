using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Gameplay.Waypoints;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

public class WaypointInterpolatorTests
{
    private const float Tick = 1f / 72f;

    private static WaypointNet Marker(int id, float x, string sprite = "FlagCarrier", int team = 0, float health = -1f)
        => new(id, new Vector3(x, 0f, 0f), team, sprite, 1, Vector3.One, health, 1f, 0f, default, -1);

    [Theory]
    [InlineData(7)]
    [InlineData(0)]
    public void AMovingMarker_StaysOnItsCarrier(int id)
    {
        // The carrier's body and its marker come from the same server ticks and are drawn at the same time.
        var body = new InterpolationBuffer();
        var markers = new WaypointInterpolator();
        float last = 0f;
        for (int tick = 1; tick <= 40; tick++)
        {
            float time = tick * Tick;
            float x = 900f * time;
            body.Note(new Snapshot { Time = time, Origin = new Vector3(x, 0f, 0f) }, false, last);
            markers.Note(new[] { Marker(id, x) }, time, time);
            last = time;
            if (tick < 3)
                continue;
            for (float behind = 0f; behind <= 1.5f; behind += 0.25f)
            {
                float at = time - behind * Tick;
                Assert.Equal(body.Sample(at).Origin.X, Assert.Single(markers.Sample(at)).Origin.X, 2);
                Assert.InRange(markers.Sample(at)[0].Origin.X, 900f * at - 0.01f, 900f * at + 0.01f);
            }
        }
    }

    [Fact]
    public void MarkersWithoutAnId_KeepTheirOwnPaths_WhenTheListChangesOrder()
    {
        var markers = new WaypointInterpolator();
        markers.Note(new[] { Marker(0, 0f), Marker(0, 500f), Marker(0, 2f, "FlagDropped") }, 1f, 1f);
        markers.Note(new[] { Marker(0, 510f), Marker(0, 12f, "FlagDropped"), Marker(0, 10f) }, 1f + Tick, 1f + Tick);

        IReadOnlyList<WaypointNet> drawn = markers.Sample(1f + Tick / 2f);

        Assert.Equal(505f, drawn[0].Origin.X, 1);
        Assert.Equal(7f, drawn[1].Origin.X, 1);
        Assert.Equal(5f, drawn[2].Origin.X, 1);
    }

    [Fact]
    public void AMarkerThatJumps_DoesNotSlideAcrossTheMap()
    {
        var markers = new WaypointInterpolator();
        markers.Note(new[] { Marker(0, 0f), Marker(3, 0f) }, 1f, 1f);
        markers.Note(new[] { Marker(0, 600f), Marker(3, 600f) }, 1f + Tick, 1f + Tick);

        Assert.All(markers.Sample(1f + Tick / 2f), m => Assert.Equal(600f, m.Origin.X));
    }

    [Fact]
    public void EverythingButThePosition_IsTheNewest_AndARemovedMarkerIsGone()
    {
        var markers = new WaypointInterpolator();
        markers.Note(new[] { Marker(3, 0f, health: 1f), Marker(4, 0f) }, 1f, 1f);
        markers.Note(new[] { Marker(3, 10f, health: 0.5f) }, 1f + Tick, 1f + Tick);

        WaypointNet drawn = Assert.Single(markers.Sample(1f));
        Assert.Equal(0.5f, drawn.Health);

        markers.Note(new List<WaypointNet>(), 1f + 2f * Tick, 1f + 2f * Tick);
        Assert.Empty(markers.Sample(1f + Tick));
    }

    [Fact]
    public void WhileTheClockStandsStill_MarkersStayAndCanBeAdded()
    {
        var markers = new WaypointInterpolator();
        markers.Note(new[] { Marker(3, 0f) }, 1f, 1f);
        markers.Note(new[] { Marker(3, 10f) }, 1f + Tick, 1f + Tick);
        for (int i = 0; i < 5; i++)
            markers.Note(new[] { Marker(3, 10f), Marker(4, 50f) }, 1f + Tick, 1f + Tick);

        IReadOnlyList<WaypointNet> drawn = markers.Sample(1f + Tick / 2f);
        Assert.Equal(5f, drawn[0].Origin.X, 1);
        Assert.Equal(50f, drawn[1].Origin.X);
    }

    [Fact]
    public void WhenTimeGoesBack_MarkersStartAfresh()
    {
        var markers = new WaypointInterpolator();
        markers.Note(new[] { Marker(3, 0f) }, 100f, 100f);
        markers.Note(new[] { Marker(3, 40f) }, 2f, 2f);
        Assert.Equal(40f, Assert.Single(markers.Sample(1.99f)).Origin.X);
    }

    [Fact]
    public void ARecordedList_WithoutATimeOfItsOwn_MovesWithTheSnapshots()
    {
        // A demo writes time zero unless a marker pings (DemoLiveState.WaypointsRecordTime).
        var markers = new WaypointInterpolator();
        for (int tick = 0; tick < 20; tick++)
        {
            float time = 50f + tick * Tick;
            markers.Note(new[] { Marker(3, tick * 10f), Marker(0, tick * 5f) }, tick % 5 == 4 ? time : 0f, time);
        }

        IReadOnlyList<WaypointNet> drawn = markers.Sample(50f + 18.5f * Tick);
        Assert.InRange(drawn[0].Origin.X, 184.9f, 185.1f);
        Assert.InRange(drawn[1].Origin.X, 92.4f, 92.6f);
    }
}

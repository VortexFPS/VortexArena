using System;
using System.IO;
using System.Numerics;
using VortexArena.Net.AntiCheat;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests.FairPlay;

public sealed class VxacTelemetryTests
{
    [Fact]
    public void SchemaDescriptor_MatchesFrozenV1Contract()
    {
        Assert.Equal(
            "vxac.v1|input:80(u32,f32,u16,u16,f32*6,u16,u8,u8,f32*10)"
            + "|shot:48(u32,f32,u16,u16,u8,u8,u16,f32*8)"
            + "|vis:56(u32,f32,u16,u16,u8,u8,u16,f32*10)"
            + "|event:16(u32,f32,u8,u8,u16,u16,u16)",
            VxacFormat.SchemaDescriptor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriterAndReader_RoundTripAllRecordTypes(bool compressGzip)
    {
        var matchId = Guid.NewGuid();
        var header = new VxacHeader(
            BuildParity: 0x12345678u,
            TickRate: 72f,
            StartUnixMs: 1798500000123L,
            MatchId: matchId,
            MapName: "dance",
            Gametype: "ctf",
            MapHash: "deadbeef",
            Flags: VxacHeaderFlags.OfficialServer | VxacHeaderFlags.VettedCleanSession);

        var inputRec = new VxacInputSubstep
        {
            Tick = 100,
            ServerTime = 1.3888f,
            SlotId = 3,
            Flags = VxacInputFlags.OnGround | VxacInputFlags.FixAngleSuppressed,
            ViewPitch = -5.5f,
            ViewYaw = 132.25f,
            ViewRoll = 0f,
            Forward = 1f,
            Side = -0.5f,
            Up = 0f,
            Buttons = 0x0003,
            Impulse = 7,
            WeaponId = 11,
            CmdDt = 1f / 72f,
            OriginX = 128f,
            OriginY = -64f,
            OriginZ = 32f,
            VelX = 420f,
            VelY = -120f,
            VelZ = 15f,
            SmoothedPingMs = 42.5f,
            PacketLossPct = 0.5f,
            JitterMs = 3.2f,
        };

        var shotRec = new VxacShotEngagement
        {
            Tick = 101,
            ServerTime = 1.4027f,
            ShooterSlot = 3,
            TargetSlot = 4,
            WeaponId = 11,
            HitFlags = VxacShotFlags.HitPlayer | VxacShotFlags.LagCompActive | VxacShotFlags.TargetInPvs | VxacShotFlags.TargetHasLos,
            HitboxNormX = 0.51f,
            HitboxNormY = 0.62f,
            Distance = 712.5f,
            ShooterSpeed = 440f,
            TargetSpeed = 360f,
            TargetFirstLosAgeMs = 215.5f,
            TargetLastSoundAgeMs = 85.0f,
            PreAimAngleErrorDeg = 0.85f,
        };

        var visRec = new VxacVisibilityPair
        {
            Tick = 104,
            ServerTime = 1.4444f,
            ViewerSlot = 3,
            EnemySlot = 4,
            VisFlags = VxacVisFlags.InPvs | VxacVisFlags.TargetAudibleRecent,
            Distance = 950f,
            CrosshairAngleDeg = 4.2f,
            LastLosAgeMs = 420f,
            LastSoundAgeMs = 110f,
            EnemyOriginX = 900f,
            EnemyOriginY = 120f,
            EnemyOriginZ = 64f,
            EnemyVelX = -320f,
            EnemyVelY = 40f,
            EnemyVelZ = 0f,
        };

        var evRec = new VxacMatchEvent
        {
            Tick = 105,
            ServerTime = 1.4583f,
            EventKind = VxacEventKind.Kill,
            WeaponId = 11,
            ActorSlot = 3,
            TargetSlot = 4,
        };

        using var ms = new MemoryStream();
        using (var writer = new VxacTelemetryWriter(ms, "mem.vxac", in header, compressGzip, leaveOpen: true, ringCapacity: 256))
        {
            Assert.True(writer.TryRecordInputSubstep(in inputRec));
            Assert.True(writer.TryRecordShotEngagement(in shotRec));
            Assert.True(writer.TryRecordVisibilityPair(in visRec));
            Assert.True(writer.TryRecordMatchEvent(in evRec));
            writer.Stop(finalTick: 106, finalServerTime: 1.4722f);
            Assert.Null(writer.Fault);
            Assert.Equal(0, writer.DroppedRecords);
            Assert.Equal(5, writer.WrittenRecords);
        }

        ms.Position = 0;
        VxacRecording rec = VxacTelemetryReader.ReadStream(ms);

        Assert.Equal(header, rec.Header);
        Assert.Single(rec.Inputs);
        Assert.Equal(inputRec, rec.Inputs[0]);
        Assert.Single(rec.Shots);
        Assert.Equal(shotRec, rec.Shots[0]);
        Assert.Single(rec.VisibilityPairs);
        Assert.Equal(visRec, rec.VisibilityPairs[0]);
        Assert.Equal(2, rec.Events.Count);
        Assert.Equal(evRec, rec.Events[0]);
        Assert.Equal(VxacEventKind.MatchEnd, rec.Events[1].EventKind);
    }

    [Fact]
    public void TryRecordInputSubstep_AllocatesZeroBytesOnHotPath()
    {
        var header = new VxacHeader(1u, 72f, 0L, Guid.NewGuid(), "dance", "dm", "", VxacHeaderFlags.None);
        var rec = new VxacInputSubstep { Tick = 1, ServerTime = 0.014f, SlotId = 1, CmdDt = 0.014f };

        using var ms = new MemoryStream();
        using var writer = new VxacTelemetryWriter(ms, "zeroalloc.vxac", in header, compressGzip: false, leaveOpen: true, ringCapacity: 4096);
        // Warm up JIT / EventSlim before measuring.
        for (int i = 0; i < 16; i++)
            writer.TryRecordInputSubstep(in rec);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            writer.TryRecordInputSubstep(in rec);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0L, after - before);
    }

    [Fact]
    public void ServerCombatContextTracker_TracksLosOnsetSoundAgeAndCleanup()
    {
        var ctx = new ServerCombatContextTracker();
        ctx.RecordAudibleSound(emitterNetId: 4, now: 10.0f);
        ctx.UpdatePairVisibility(viewerNetId: 2, targetNetId: 4, inPvs: true, hasDirectLos: true, now: 10.2f);
        ctx.UpdatePairVisibility(viewerNetId: 2, targetNetId: 4, inPvs: true, hasDirectLos: true, now: 10.3f);

        Assert.Equal(300f, ctx.GetLastSoundAgeMs(4, 10.3f), 1);
        Assert.Equal(100f, ctx.GetFirstLosAgeMs(2, 4, 10.3f), 1);
        Assert.Equal(0f, ctx.GetLastLosAgeMs(2, 4, 10.3f), 1);

        // Brief occlusion gap (> 0.20 s) resets continuous LOS onset on re-peek.
        ctx.UpdatePairVisibility(viewerNetId: 2, targetNetId: 4, inPvs: true, hasDirectLos: false, now: 10.5f);
        ctx.UpdatePairVisibility(viewerNetId: 2, targetNetId: 4, inPvs: true, hasDirectLos: true, now: 10.7f);
        Assert.Equal(0f, ctx.GetFirstLosAgeMs(2, 4, 10.7f), 1);

        // Angle error check.
        float err0 = ServerCombatContextTracker.AngleErrorDegrees(Vector3.Zero, Vector3.UnitX, new Vector3(100, 0, 0));
        float err90 = ServerCombatContextTracker.AngleErrorDegrees(Vector3.Zero, Vector3.UnitX, new Vector3(0, 100, 0));
        Assert.Equal(0f, err0, 3);
        Assert.Equal(90f, err90, 3);

        ctx.RemovePlayer(4);
        Assert.Equal(-1f, ctx.GetLastSoundAgeMs(4, 10.7f));
        Assert.Equal(-1f, ctx.GetFirstLosAgeMs(2, 4, 10.7f));
    }
}

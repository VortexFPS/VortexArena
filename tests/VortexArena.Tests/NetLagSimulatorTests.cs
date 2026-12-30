using System;
using System.Collections.Generic;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

public class NetLagSimulatorTests
{
    [Fact]
    public void RegisterDefaults_AllZeroAndInactive()
    {
        var cvars = new CvarService();
        NetLagCvars.RegisterDefaults(cvars);

        NetSimConfig cfg = NetLagCvars.ReadConfig(cvars);
        Assert.False(cfg.IsActive);
        Assert.Equal(0f, cfg.FakeLagMs);
        Assert.Equal(0f, cfg.JitterMs);
        Assert.Equal(0f, cfg.EffectiveSendLossPercent);
        Assert.Equal(0f, cfg.EffectiveReceiveLossPercent);
        Assert.Equal(0f, cfg.DuplicatePercent);
        Assert.Equal(NetLagCvars.PresetOff, NetLagCvars.DetectPreset(in cfg));
    }

    [Fact]
    public void PredictionDiagnosticsUseTheSameDelayQueueAndConvertFractionalLoss()
    {
        var cvars = new CvarService();
        NetLagCvars.RegisterDefaults(cvars);
        cvars.Set("net_sim_latency", "100");
        cvars.Set("net_sim_jitter", "10");
        cvars.Set("net_sim_loss", "0.02");
        var cfg = NetLagCvars.ReadConfig(cvars);
        Assert.Equal(100f, cfg.FakeLagMs);
        Assert.Equal(10f, cfg.JitterMs);
        Assert.Equal(2f, cfg.SymmetricLossPercent);
        cvars.Set(NetLagCvars.FakeLag, "40");
        Assert.Equal(40f, NetLagCvars.ReadConfig(cvars).FakeLagMs);
    }

    [Theory]
    [InlineData(NetLagCvars.PresetOff, 0f)]
    [InlineData(NetLagCvars.Preset40Ms, 40f)]
    [InlineData(NetLagCvars.Preset80Ms, 80f)]
    [InlineData(NetLagCvars.Preset150Ms, 150f)]
    [InlineData(NetLagCvars.PresetPoorWifi, 120f)]
    public void Presets_ApplyAndDetectRoundTrip(string presetId, float expectedLag)
    {
        var cvars = new CvarService();
        NetLagCvars.RegisterDefaults(cvars);

        NetLagCvars.ApplyPreset(cvars, presetId);
        NetSimConfig cfg = NetLagCvars.ReadConfig(cvars);

        Assert.Equal(expectedLag, cfg.FakeLagMs);
        Assert.Equal(presetId, NetLagCvars.DetectPreset(in cfg));
    }

    [Fact]
    public void ReadConfig_HonorsLocalPingAliasWhenFakeLagUnset()
    {
        var cvars = new CvarService();
        NetLagCvars.RegisterDefaults(cvars);
        cvars.Set(NetLagCvars.LocalPingAlias, "95");

        NetSimConfig cfg = NetLagCvars.ReadConfig(cvars);
        Assert.True(cfg.IsActive);
        Assert.Equal(95f, cfg.FakeLagMs);
    }

    [Fact]
    public void DelayQueue_HoldsPacketUntilHalfRttOneWayDelayElapses()
    {
        using var queue = new NetPacketDelayQueue(seed: 123);
        NetSimConfig cfg = NetSimConfig.Create(fakeLagMs: 80f); // 40ms each way
        var delivered = new List<byte[]>();

        byte[] payload = { 1, 2, 3, 4 };
        Assert.True(queue.Enqueue(peerId: 1, channel: 1, payload, reliable: false, nowMs: 100.0, in cfg, isSend: true));
        Assert.Equal(1, queue.PendingCount);

        // Before 140ms: not due yet.
        Assert.Equal(0, queue.DrainDue(139.9, (_, _, span, _) => delivered.Add(span.ToArray())));
        Assert.Empty(delivered);

        // At 140ms: delivered intact.
        Assert.Equal(1, queue.DrainDue(140.0, (_, _, span, _) => delivered.Add(span.ToArray())));
        Assert.Single(delivered);
        Assert.Equal(payload, delivered[0]);
        Assert.Equal(0, queue.PendingCount);
    }

    [Fact]
    public void DelayQueue_JitterStaysWithinConfiguredWindow()
    {
        using var queue = new NetPacketDelayQueue(seed: 7);
        NetSimConfig cfg = NetSimConfig.Create(fakeLagMs: 100f, jitterMs: 40f); // 50ms +/- 20ms => [30ms, 70ms]
        for (int i = 0; i < 40; i++)
            queue.Enqueue(1, 1, new byte[] { (byte)i }, reliable: false, nowMs: 0.0, in cfg, isSend: true);

        int early = queue.DrainDue(29.99, (_, _, _, _) => { });
        Assert.Equal(0, early);

        int mid = queue.DrainDue(50.0, (_, _, _, _) => { });
        int late = queue.DrainDue(70.01, (_, _, _, _) => { });
        Assert.True(mid > 0 && late > 0);
        Assert.Equal(40, mid + late);
        Assert.Equal(0, queue.PendingCount);
    }

    [Fact]
    public void DelayQueue_DropsUnreliablePacketsAtConfiguredLossPercent()
    {
        using var qAll = new NetPacketDelayQueue(seed: 42);
        NetSimConfig cfgAllLoss = NetSimConfig.Create(fakeLagMs: 20f, symmetricLossPercent: 100f);
        for (int i = 0; i < 20; i++)
            Assert.False(qAll.Enqueue(1, 1, new byte[] { 9 }, reliable: false, nowMs: 0.0, in cfgAllLoss, isSend: true));
        Assert.Equal(20, qAll.DroppedCount);
        Assert.Equal(0, qAll.PendingCount);

        using var qHalf = new NetPacketDelayQueue(seed: 99);
        NetSimConfig cfgHalf = NetSimConfig.Create(fakeLagMs: 0f, sendLossPercent: 50f);
        for (int i = 0; i < 200; i++)
            qHalf.Enqueue(1, 1, new byte[] { 7 }, reliable: false, nowMs: 0.0, in cfgHalf, isSend: true);
        Assert.InRange(qHalf.DroppedCount, 70, 130);
    }

    [Fact]
    public void DelayQueue_NeverDropsReliablePacketsAndPreservesFifoOrder()
    {
        using var queue = new NetPacketDelayQueue(seed: 55);
        NetSimConfig cfg = NetSimConfig.Create(fakeLagMs: 60f, jitterMs: 40f, symmetricLossPercent: 100f);

        for (byte i = 0; i < 10; i++)
            Assert.True(queue.Enqueue(1, 0, new[] { i }, reliable: true, nowMs: i * 2.0, in cfg, isSend: true));

        Assert.Equal(0, queue.DroppedCount);
        var order = new List<byte>();
        queue.DrainDue(1000.0, (_, _, span, rel) =>
        {
            Assert.True(rel);
            order.Add(span[0]);
        });

        Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, order);
    }

    [Fact]
    public void DelayQueue_DuplicatesUnreliablePacketsOnly()
    {
        using var queue = new NetPacketDelayQueue(seed: 11);
        NetSimConfig cfg = NetSimConfig.Create(fakeLagMs: 20f, duplicatePercent: 100f);

        queue.Enqueue(1, 1, new byte[] { 0xAA }, reliable: false, nowMs: 0.0, in cfg, isSend: false);
        queue.Enqueue(1, 0, new byte[] { 0xBB }, reliable: true, nowMs: 0.0, in cfg, isSend: false);

        var unreliableSeen = 0;
        var reliableSeen = 0;
        queue.DrainDue(500.0, (_, _, span, rel) =>
        {
            if (rel) reliableSeen++;
            else unreliableSeen++;
        });

        Assert.Equal(2, unreliableSeen);
        Assert.Equal(1, reliableSeen);
        Assert.Equal(1, queue.DuplicatedCount);
    }

    [Fact]
    public void FlushAll_ReleasesPendingPacketsImmediately()
    {
        using var queue = new NetPacketDelayQueue(seed: 3);
        NetSimConfig cfg = NetSimConfig.Create(fakeLagMs: 400f);
        queue.Enqueue(1, 1, new byte[] { 1 }, reliable: false, nowMs: 0.0, in cfg, isSend: true);
        queue.Enqueue(1, 1, new byte[] { 2 }, reliable: false, nowMs: 5.0, in cfg, isSend: true);

        var got = new List<byte>();
        Assert.Equal(2, queue.FlushAll((_, _, span, _) => got.Add(span[0])));
        Assert.Equal(new byte[] { 1, 2 }, got);
        Assert.Equal(0, queue.PendingCount);
    }
}

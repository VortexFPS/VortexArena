using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using VortexArena.Net.Capture;
using VortexArena.Net.Demo;
using Xunit;

namespace VortexArena.Tests;

public sealed partial class CaptureHardeningTests
{
    // ---------------------------------------------------------------------------------------------
    //  CaptureAssetScan: what the clip needs, read from the demo before frame 0
    // ---------------------------------------------------------------------------------------------

    private const byte SoundBundle = DemoEventIndex.ControlSoundBundle, EventBundle = DemoEventIndex.ControlEventBundle;

    /// <summary>6 s at 72 Hz. A player throughout; a rocket from 2.0 to 3.0 s; a pickup only after 5.0 s. Sounds at
    /// 0.5 s ("early"), 2.5 s ("rocket" plus a stop record and a looping hum), 5.5 s ("late"); effects at 2.5 s (a
    /// registered id, a by-name one, an attached-damage record and a truncated tail).</summary>
    private static byte[] RecordAssetDemo()
    {
        var header = new DemoHeaderInfo { BuildParity = 1, TickRate = 72f, MapName = "scan", Gametype = "dm" };
        header.Roster.Add(new DemoRosterEntry(1, "alice", 0, "erebus", 0));
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, header, 1f, leaveOpen: true);
        for (int t = 0; t < 72 * 6; t++)
        {
            double s = t / 72.0;
            var tick = new Dictionary<int, NetEntityState>
            {
                [1] = new() { EntNum = 1, Kind = NetEntityKind.Player, Model = "models/player/erebus.iqm", Skin = 1,
                              Origin = new Vector3(t, 0, 24) },
            };
            if (s >= 2.0 && s < 3.0)
                tick[200] = new() { EntNum = 200, Kind = NetEntityKind.Projectile, Model = "models/rocket.md3", Origin = new Vector3(0, t, 40) };
            if (s >= 5.0)
                tick[300] = new() { EntNum = 300, Kind = NetEntityKind.Item, Model = "models/items/a_health.md3" };
            rec.RecordTick(10f + (float)s, tick);
            if (t == 36)
                rec.RecordEventPacket(Sounds(("weapons/early.wav", false, false)), reliable: false);
            if (t == 180)
            {
                rec.RecordEventPacket(Sounds(("weapons/rocket_fire.wav", false, false), ("", false, true), ("misc/hum.wav", true, false)), reliable: false);
                rec.RecordEventPacket(Effects(), reliable: false);
            }
            if (t == 396)
                rec.RecordEventPacket(Sounds(("misc/late.wav", false, false)), reliable: false);
        }
        rec.Stop();
        return ms.ToArray();
    }

    private static byte[] Sounds(params (string Sample, bool Loop, bool Stop)[] records)
    {
        var w = new BitWriter();
        w.WriteByte(SoundBundle);
        w.WriteUShort(records.Length);
        foreach (var (sample, loop, stop) in records)
            new SoundWire { Sample = sample, Volume = 1, Attenuation = 1, Channel = 1, SourceNetId = 1, Loop = loop, Stop = stop }.Write(w);
        return w.ToArray();
    }

    private static byte[] Effects()
    {
        var w = new BitWriter();
        w.WriteByte(EventBundle);
        w.WriteUShort(5); // one more than the records that follow in full: the walk must stop at the truncation
        w.WriteUShort(17);
        w.WriteUShort(3);
        w.WriteBytes(new byte[] { 1, 2, 3 });
        var named = new BitWriter();
        named.WriteString("TE_EXPLOSION");
        w.WriteUShort(EffectNetProtocol.ByNameSentinelId);
        w.WriteUShort(named.WrittenSpan.Length);
        w.WriteBytes(named.WrittenSpan);
        w.WriteUShort(AttachedDamageWire.EffectRecordId); // attached damage: not an effect to warm
        w.WriteUShort(0);
        w.WriteUShort(23);
        w.WriteUShort(60000); // claims a body far longer than the packet
        return w.ToArray();
    }

    [Fact]
    public void Asset_Scan_Lists_What_The_Clip_Shows_And_Nothing_Outside_It()
    {
        byte[] demo = RecordAssetDemo();
        using var pb = new DemoPlayback(new MemoryStream(demo));
        CaptureAssetList list = CaptureAssetScan.Scan(pb, 1.5, 4.0);
        Assert.Equal(new[]
        {
            new CaptureModelUse("models/player/erebus.iqm", 1, Player: true),
            new CaptureModelUse("models/rocket.md3", 0, Player: false),
        }, list.Models);
        Assert.Equal(new[] { "misc/hum.wav", "weapons/rocket_fire.wav" }, list.Sounds); // no stop record, no early/late
        Assert.Equal(new[] { 17 }, list.EffectIds);                                       // not attached damage, not the truncated one
        Assert.Equal(new[] { "TE_EXPLOSION" }, list.EffectNames);
        Assert.False(list.Truncated);
        Assert.Contains("2 model(s), 2 sound(s), 2 effect(s)", list.ToString());
    }

    [Fact]
    public void Asset_Scan_Is_The_Same_Whatever_Playback_Did_Before_And_Stops_At_The_Recording_End()
    {
        byte[] demo = RecordAssetDemo();
        CaptureAssetList fresh;
        using (var pb = new DemoPlayback(new MemoryStream(demo)))
            fresh = CaptureAssetScan.Scan(pb, 1.5, 4.0);
        using (var used = new DemoPlayback(new MemoryStream(demo)))
        {
            used.Paused = false;
            used.Advance(5.2);
            used.SetSpeed(-1f);
            CaptureAssetList again = CaptureAssetScan.Scan(used, 1.5, 4.0);
            Assert.Equal(fresh.Models, again.Models);
            Assert.Equal(fresh.Sounds, again.Sounds);
        }
        using (var pb = new DemoPlayback(new MemoryStream(demo)))
        {
            CaptureAssetList tail = CaptureAssetScan.Scan(pb, 4.5, 1e9); // past the end: up to the recording's end
            Assert.Contains(new CaptureModelUse("models/items/a_health.md3", 0, false), tail.Models);
            Assert.Equal(new[] { "misc/late.wav" }, tail.Sounds);
        }
        using (var pb = new DemoPlayback(new MemoryStream(demo)))
        {
            Assert.Empty(CaptureAssetScan.Scan(pb, 3.0, 2.0).Models);           // an empty window scans nothing
            Assert.NotEmpty(CaptureAssetScan.Scan(pb, double.NaN, 0.5).Models); // NaN start: from 0
        }
    }

    [Fact]
    public void Asset_Scan_Rejects_Hostile_Event_Packets_Without_Throwing()
    {
        var header = new DemoHeaderInfo { BuildParity = 1, TickRate = 72f, MapName = "scan", Gametype = "dm" };
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, header, 1f, leaveOpen: true);
        var rng = new Random(65);
        for (int t = 0; t < 72; t++)
        {
            rec.RecordTick(1f + t / 72f, new Dictionary<int, NetEntityState>
            {
                [1] = new() { EntNum = 1, Kind = NetEntityKind.Generic, Model = new string('m', CaptureAssetScan.MaxNameLength + 1) },
            });
            byte[] junk = new byte[rng.Next(1, 40)];
            rng.NextBytes(junk);
            junk[0] = t % 2 == 0 ? SoundBundle : EventBundle;
            rec.RecordEventPacket(junk, reliable: false);
            rec.RecordEventPacket(new[] { SoundBundle }, reliable: false);               // no count at all
            rec.RecordEventPacket(new byte[] { SoundBundle, 0xFF, 0xFF }, reliable: false); // 65535 records claimed
        }
        rec.Stop();
        using var pb = new DemoPlayback(new MemoryStream(ms.ToArray()));
        CaptureAssetList list = CaptureAssetScan.Scan(pb, 0, 1);
        Assert.Empty(list.Models); // an over-long name is not a path anything would load
        Assert.All(list.Sounds, s => Assert.InRange(s.Length, 1, CaptureAssetScan.MaxNameLength));
        Assert.True(list.EffectIds.Count <= CaptureAssetScan.MaxPerKind);
    }

    [Fact]
    public void Asset_Scan_Mirrors_The_Effect_Wire_Constants()
        => Assert.Equal(0xFFFF, EffectNetProtocol.ByNameSentinelId); // mirrored in CaptureAssetScan.ReadEffects
}

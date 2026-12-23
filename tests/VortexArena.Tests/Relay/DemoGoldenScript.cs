using System.Collections.Generic;
using System.Numerics;
using VortexArena.Net;
using VortexArena.Net.Demo;

namespace VortexArena.Tests.Relay;

/// <summary>
/// [T80 F2] A fixed recording script that exercises every v3 frame kind (keyframes, deltas, events, view angles, every
/// state channel with re-emits after a keyframe, markers, a user bookmark, roster catch-up). It compiles against the
/// recorder as it was BEFORE the streaming split (commit 972371b8) as well as today's, which is how the golden digest in
/// <see cref="DemoGoldenBytesTests"/> was produced: this file was built against the old <c>src/</c> in a scratch
/// project and the output's SHA-256 taken. Keep it free of anything newer than that API, and never edit it without
/// regenerating the digest from the old recorder.
/// </summary>
internal static class DemoGoldenScript
{
    public static DemoHeaderInfo Header() => new()
    {
        BuildParity = 0xC0FFEE11,
        TickRate = 72f,
        MapName = "stormkeep",
        Gametype = "duel",
        StartWallclockUnixMs = 1_765_000_000_000,
        Kind = DemoKind.Server,
        RecorderNetId = -1,
        MapHash = "0123456789abcdef",
        Roster = { new DemoRosterEntry(1, "alpha", 1, "erebus", 1), new DemoRosterEntry(2, "bravo", 2, "erebus", 2) },
    };

    /// <summary>Drive <paramref name="rec"/> through 400 ticks (several keyframe groups at a 1 s interval).</summary>
    public static void Run(IDemoSink rec)
    {
        const float dt = 1f / 72f;
        for (int t = 0; t < 400; t++)
        {
            float time = 10f + t * dt;
            var set = new Dictionary<int, NetEntityState>
            {
                [1] = new NetEntityState
                {
                    EntNum = 1, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = new Vector3(t * 4f, 0, 16),
                    Velocity = new Vector3(100, 0, 0), Health = 100 - t % 37, Model = "models/player/erebus.iqm",
                },
            };
            if (t < 250)
                set[2] = new NetEntityState
                {
                    EntNum = 2, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = new Vector3(0, t * 2f, 16),
                    Velocity = new Vector3(0, 50, 0), Health = 100, Model = "models/player/erebus.iqm",
                };
            if (t % 50 > 10)
                set[16384 + t / 50] = new NetEntityState
                {
                    EntNum = 16384 + t / 50, Kind = NetEntityKind.Projectile, Origin = new Vector3(t, t, t),
                };
            rec.RecordTick(time, set);
            rec.RecordViewAngles(new[]
            {
                new DemoViewAngle(1, new Vector3(t % 90, t * 3 % 360, 0)),
                new DemoViewAngle(2, new Vector3(-10, t / 10 * 10, 0)),
            });
            rec.RecordState(DemoStateChannel.ScoreInfo, new byte[] { 1, 2, 3, 4 });
            rec.RecordState(DemoStateChannel.Scoreboard, new byte[] { 9, (byte)(t / 60), 7 });
            rec.RecordState(DemoStateChannel.MatchState, new byte[] { 0x40, (byte)(t / 120), 1, 2 });
            if (t % 9 == 0)
                rec.RecordEventPacket(DemoEventIndex.EncodeChat($"tick {t}"), reliable: true);
            if (t % 13 == 0)
                rec.RecordEventPacket(new byte[] { 0x07, 1, (byte)t, 0x55 }, reliable: false);
            if (t == 100)
                rec.AddMarker(DemoMarkerKind.Kill, "alpha fragged bravo", -1);
            if (t == 120 || t == 121)
                rec.AddMarker(DemoMarkerKind.UserBookmark, "look", 1, minIntervalSeconds: 1.0);
            if (t == 260 && rec is DemoRecorder r)
                r.AddRosterEntry(new DemoRosterEntry(3, "charlie", 1, "gak", 1));
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Net;
using VortexArena.Net.Camera;
using VortexArena.Net.Cinematic;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests.Cinematic;

/// <summary>[T75] Shared fakes and builders for the camera-path tests.</summary>
internal static class CinematicTestKit
{
    public const float Eye = 35f;

    /// <summary>A scripted sampler: each id is a pure function of time (null = absent at that time).</summary>
    public sealed class FnSampler : IEntitySampler
    {
        public readonly Dictionary<int, Func<double, EntityPose?>> Entities = new();
        public bool Addressable = true;
        public readonly List<double> Asked = new();

        public bool IsTimeAddressable => Addressable;

        public void GetEntities(List<CameraEntity> into)
        {
            into.Clear();
            var ids = new List<int>(Entities.Keys);
            ids.Sort();
            foreach (int id in ids)
                into.Add(new CameraEntity(id, CameraEntityKind.Player, 0, false));
        }

        public bool TrySample(int id, double time, out EntityPose pose)
        {
            Asked.Add(time);
            pose = default;
            if (!Entities.TryGetValue(id, out var f) || f(time) is not { } p)
                return false;
            pose = p;
            return true;
        }
    }

    public static PoseKey Key(double t, float x, float y, float z, float pitch = 0, float yaw = 0, float fov = 0,
        KeyEase ease = KeyEase.Linear, int lookAt = 0)
        => new() { Time = t, Position = new Vector3(x, y, z), Angles = new Vector3(pitch, yaw, 0), Fov = fov, Ease = ease, LookAtId = lookAt };

    public static CinematicShot PathShot(double start, double end, params PoseKey[] keys)
        => new() { Start = start, End = end, Source = ShotSourceNames.Cinematic, Keys = new List<PoseKey>(keys) };

    public static CinematicShot Static(double start, double end, PoseKey key)
        => new() { Start = start, End = end, Source = ShotSourceNames.Static, Keys = new List<PoseKey> { key } };

    public static CinematicShot Follow(double start, double end, int subject, FollowView view = FollowView.Chase)
        => new() { Start = start, End = end, Source = ShotSourceNames.Follow, SubjectId = subject, View = view };

    public static void Near(Vector3 expected, Vector3 actual, float tol = 1e-3f)
        => Assert.True(Vector3.Distance(expected, actual) <= tol, $"expected {expected}, got {actual}");

    /// <summary>Angles compared as orientations (so 180 and −180 yaw agree).</summary>
    public static void SameAim(Vector3 expected, Vector3 actual, float tolDeg = 0.05f)
        => Assert.True(CinematicMath.AngleBetween(expected, actual) <= tolDeg, $"expected {expected}, got {actual}");

    // -------------------------------------------------------------------------------------------
    //  A recorded demo: two players, player 1 runs along +X and turns, player 2 along +Y.
    // -------------------------------------------------------------------------------------------

    public const float TickRate = 72f;
    public const float T0 = 10f;

    public static NetEntityState Player(int id, Vector3 origin, float yaw) => new()
    {
        EntNum = id, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = origin, Angles = new Vector3(0, yaw, 0),
        Health = 100, Model = "models/player/erebus.iqm",
    };

    public static Vector3 P1(int tick) => new(tick * 4f, 0, 16);
    public static Vector3 P2(int tick) => new(0, tick * 2f, 16);

    /// <summary>Record <paramref name="ticks"/> ticks; player 1 teleports at <paramref name="teleportAt"/> (if ≥ 0).</summary>
    public static byte[] RecordDemo(int ticks = 400, int teleportAt = -1, bool viewAngles = true, float keyframeSeconds = 1f)
    {
        var ms = new MemoryStream();
        var header = new DemoHeaderInfo { BuildParity = 0xC0FFEE, TickRate = TickRate, MapName = "catharsis", Gametype = "dm" };
        header.Roster.Add(new DemoRosterEntry(1, "^1Pika", 1, "erebus", 1));
        header.Roster.Add(new DemoRosterEntry(2, "Bot", 2, "erebus", 2));
        var rec = new DemoRecorder(ms, header, keyframeSeconds, leaveOpen: true);
        for (int t = 0; t < ticks; t++)
        {
            Vector3 p1 = P1(t);
            if (teleportAt >= 0 && t >= teleportAt)
                p1 += new Vector3(5000, 0, 0);
            NetEntityState s1 = Player(1, p1, t * 0.5f);
            if (teleportAt >= 0 && t == teleportAt)
                s1.Flags |= NetEntityFlags.Teleported;
            var scene = new Dictionary<int, NetEntityState> { [1] = s1, [2] = Player(2, P2(t), 90f) };
            rec.RecordTick(T0 + t / TickRate, scene);
            if (viewAngles)
                rec.RecordViewAngles(new[] { new DemoViewAngle(1, new Vector3(-10f + t * 0.05f, t * 0.5f, 0)), new DemoViewAngle(2, new Vector3(5f, 90f, 0)) });
        }
        rec.Stop();
        return ms.ToArray();
    }

    public static DemoTimeEntitySampler SamplerOver(byte[] demo) => new(new DemoPlayback(new MemoryStream(demo)));

    /// <summary>A minimal <see cref="IReplayTimeline"/> for the command tests.</summary>
    public sealed class FakeTimeline : IReplayTimeline
    {
        public double Time { get; set; }
        public double Duration { get; set; } = 120;
        public float Speed { get; private set; } = 1f;
        public bool Paused { get; set; }
        public bool EndReached => Time >= Duration;
        public double TickSeconds => 1 / 72.0;
        public int DiscontinuityGeneration { get; private set; }
#pragma warning disable CS0067 // the commands never subscribe
        public event Action<ReplayDiscontinuity>? Discontinuity;
#pragma warning restore CS0067
        public readonly List<double> Seeks = new();

        public bool Seek(double seconds)
        {
            Seeks.Add(seconds);
            Time = Math.Clamp(seconds, 0, Duration);
            DiscontinuityGeneration++;
            return true;
        }

        public bool Step(int ticks)
        {
            Paused = true;
            return ticks != 0;
        }

        public void SetSpeed(float speed)
        {
            if (speed == 0) { Paused = true; return; }
            Speed = speed;
            Paused = false;
        }
    }

    /// <summary>A <see cref="ICampathHost"/> with a settable clock and camera.</summary>
    public sealed class FakeHost : ICampathHost
    {
        public FakeTimeline Clock { get; } = new();
        public ViewPose? Pose { get; set; } = new ViewPose(new Vector3(1, 2, 3), new Vector3(10, 20, 0));
        public readonly List<ViewPose> Placed = new();
        public bool Preview;
        public string Dir;
        public readonly List<(int Id, string Name)> Players = new() { (1, "^1Pika"), (2, "Bot"), (3, "Bob") };

        public FakeHost(string dir) => Dir = dir;

        public IReplayTimeline? Timeline => Clock;
        public double ScreenTime => Clock.Time;
        public ViewPose? CameraPose => Pose;

        public bool PlaceCamera(ViewPose pose, out string? error)
        {
            Placed.Add(pose);
            error = null;
            return true;
        }

        public CinematicDemoBinding PlayingDemo => new()
            { File = "duel.xgd", Kind = "xgd", BuildParity = 0xC0FFEE, DurationSeconds = Clock.Duration, DurationTicks = (long)(Clock.Duration * 72) };

        public bool TryResolveSubject(string who, out int recordedId, out string? error)
            => CampathSubjects.TryResolve(who, Players, out recordedId, out error);

        public string DescribeSubject(int recordedId) => CampathSubjects.Describe(recordedId, Players);
        public string ScriptsDirectory => Dir;
        public bool Previewing => Preview;
        public void SetPreview(bool on) => Preview = on;
        public ShotSourceRegistry Sources { get; set; } = ShotSourceRegistry.Default;

        /// <summary>[T75] The followed player (recorded id) and who is in view, for the picker and director defaults.</summary>
        public int Followed;
        public readonly HashSet<int> Absent = new();
        public int FollowedSubject => Followed;

        public IReadOnlyList<CampathPlayer> ListPlayers()
        {
            var list = new List<CampathPlayer>();
            foreach ((int id, string name) in Players)
                list.Add(new CampathPlayer(id, name, id * 17, !Absent.Contains(id)));
            return list;
        }
    }
}

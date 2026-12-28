using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using VortexArena.Net.Camera;
using VortexArena.Net.Cinematic;
using Xunit;
using static VortexArena.Tests.Cinematic.CinematicTestKit;

namespace VortexArena.Tests.Cinematic;

/// <summary>[T75] The .xgcs format (cinematic-playback-scripts.md §3, §8) and the flight-recorder decimation (§6).</summary>
public class CinematicScriptIoTests
{
    private static CinematicScript Sample()
    {
        var s = new CinematicScript { Name = "duel intro", Notes = "first take" };
        s.Demo.File = "duel.xgd";
        s.Demo.BuildParity = 0xC0FFEE;
        s.Demo.DurationSeconds = 120.5;
        s.Demo.DurationTicks = 8676;
        s.Shots.Add(PathShot(1, 5, Key(1, 1.5f, -2.25f, 3, 10, 20, 90, KeyEase.EaseInOut), Key(3.125, 100, 0.1f, 64, -5, 170, lookAt: 2), Key(5, 0, 0, 0)));
        s.Shots.Add(Static(5, 6, Key(5, 7, 8, 9, 1, 2)));
        CinematicShot f = Follow(6, 9, 1, FollowView.FirstPerson);
        f.Transition = ShotTransition.Blend;
        f.BlendSeconds = 0.4;
        f.Fov = 100;
        s.Shots.Add(f);
        CinematicShot d = new() { Start = 9, End = 12, Source = ShotSourceNames.Director, Director = "action", SubjectId = 2 };
        d.Params["style"] = "wide";
        s.Shots.Add(d);
        return s;
    }

    [Fact]
    public void Round_Trip_Preserves_Everything()
    {
        CinematicScript s = Sample();
        string json = CinematicScriptIo.Write(s);
        CinematicLoadResult r = CinematicScriptIo.Read(json);
        Assert.True(r.Ok, string.Join("; ", r.Errors));
        Assert.Empty(r.Warnings);
        Assert.Equal(json, CinematicScriptIo.Write(r.Script!)); // a second write is byte-identical
        CinematicScript b = r.Script!;
        Assert.Equal("duel intro", b.Name);
        Assert.Equal(0xC0FFEEu, b.Demo.BuildParity);
        Assert.Equal(8676, b.Demo.DurationTicks);
        Assert.Equal(4, b.Shots.Count);
        Assert.Equal(KeyEase.EaseInOut, b.Shots[0].Keys[0].Ease);
        Assert.Equal(2, b.Shots[0].Keys[1].LookAtId);
        Assert.Equal(3.125, b.Shots[0].Keys[1].Time);
        Assert.Equal(new Vector3(1.5f, -2.25f, 3), b.Shots[0].Keys[0].Position);
        Assert.Contains("\"pose\"", json);                     // a static shot is written as one pose
        Assert.Equal(FollowView.FirstPerson, b.Shots[2].View);
        Assert.Equal(ShotTransition.Blend, b.Shots[2].Transition);
        Assert.Equal("wide", b.Shots[3].Params["style"]);
        // And the poses it produces are the same.
        var sampler = new FnSampler();
        sampler.Entities[1] = t => new EntityPose(new Vector3((float)t, 0, 0), Vector3.Zero, new Vector3(0, 10, 0));
        sampler.Entities[2] = t => new EntityPose(new Vector3(0, (float)t, 0), Vector3.Zero);
        for (double t = 0; t < 13; t += 0.37)
            Assert.Equal(s.EvaluateAt(t, sampler)?.Pose, b.EvaluateAt(t, sampler)?.Pose);
    }

    [Fact]
    public void File_Round_Trip_Is_Atomic_And_Leaves_No_Temp_File()
    {
        string dir = Path.Combine(Path.GetTempPath(), "va-xgcs-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(dir, "nested", "a.xgcs");
            Assert.Null(CinematicScriptIo.WriteFile(Sample(), path));
            Assert.True(CinematicScriptIo.ReadFile(path).Ok);
            Assert.Equal(new[] { "a.xgcs" }, Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName));
            Assert.False(CinematicScriptIo.ReadFile(Path.Combine(dir, "missing.xgcs")).Ok);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Comments_Trailing_Commas_And_Unknown_Keys_Are_Tolerated_With_Warnings()
    {
        const string json = """
        {
          // hand-written
          "schemaVersion": 1,
          "futureThing": true,
          "shots": [
            { "start": 0, "end": 2, "source": "static", "pose": { "t": 0, "pos": [0,0,0], "ang": [0,0,0], "wobble": 1 }, },
            { "start": 2, "end": 4, "source": "mycustom" },
          ],
        }
        """;
        CinematicLoadResult r = CinematicScriptIo.Read(json);
        Assert.True(r.Ok, string.Join("; ", r.Errors));
        Assert.Contains(r.Warnings, w => w.Contains("futureThing"));
        Assert.Contains(r.Warnings, w => w.Contains("wobble"));
        Assert.Contains(r.Warnings, w => w.Contains("mycustom")); // an unknown source loads (a plug-in may be missing)
    }

    public static IEnumerable<object[]> Hostile()
    {
        yield return new object[] { "not json at all", "not valid JSON" };
        yield return new object[] { "[1,2,3]", "JSON object" };
        yield return new object[] { "{}", "schemaVersion" };
        yield return new object[] { """{ "schemaVersion": 2 }""", "newer build" };
        yield return new object[] { """{ "schemaVersion": 1, "format": "something-else" }""", "format" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 5, "end": 1, "source": "static", "pose": { "t": 5, "pos": [0,0,0], "ang": [0,0,0] } } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 0, "end": 1e400, "source": "static" } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 0, "end": 1, "source": "cinematic", "keys": [ { "t": 0, "pos": [1e30,0,0], "ang": [0,0,0] } ] } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 0, "end": 1, "source": "cinematic", "keys": [ { "t": 0, "pos": [0,0], "ang": [0,0,0] } ] } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 0, "end": 1, "source": "cinematic", "keys": [ { "t": 0.5, "pos": [0,0,0], "ang": [0,0,0] }, { "t": 0.5, "pos": [0,0,0], "ang": [0,0,0] } ] } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 0, "end": 2, "source": "follow", "subject": 1 }, { "start": 1, "end": 3, "source": "follow", "subject": 1 } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 0, "end": 2, "source": "follow" } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 0, "end": 2, "source": "follow", "subject": -4 } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 0, "end": 2, "source": "follow", "subject": 1, "fov": 500 } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 0, "end": 2, "source": "follow", "subject": 1, "transition": "blend", "blendSeconds": 1e9 } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 0, "end": 2, "source": "Bad Source!" } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": [ { "start": 0, "end": 1, "source": "cinematic", "keys": [ { "t": 0, "pos": [0,0,0], "ang": [0,0,0], "ease": "bouncy" } ] } ] }""", "" };
        yield return new object[] { """{ "schemaVersion": 1, "demo": { "kind": "exe" } }""", "kind" };
        yield return new object[] { """{ "schemaVersion": 1, "shots": { "not": "an array" } }""", "" };
    }

    [Theory]
    [MemberData(nameof(Hostile))]
    public void Hostile_And_Broken_Files_Are_Refused_With_A_Reason(string json, string reason)
    {
        CinematicLoadResult r = CinematicScriptIo.Read(json);
        Assert.False(r.Ok);
        Assert.Null(r.Script);
        Assert.NotEmpty(r.Errors);
        if (reason.Length > 0)
            Assert.Contains(r.Errors, e => e.Contains(reason, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Oversized_Deep_And_Huge_Files_Are_Refused_Before_Work_Is_Done()
    {
        byte[] big = new byte[CinematicScriptIo.MaxFileBytes + 1];
        Array.Fill(big, (byte)' ');
        Assert.Contains("at most", CinematicScriptIo.Read(big).Errors[0]);

        string deep = "{\"schemaVersion\":1,\"notes\":" + new string('[', 500) + new string(']', 500) + "}";
        Assert.False(CinematicScriptIo.Read(deep).Ok);

        // More shots than allowed (well under the byte limit).
        var sb = new StringBuilder("{\"schemaVersion\":1,\"shots\":[");
        for (int i = 0; i <= CinematicScriptIo.MaxShots; i++)
            sb.Append(i == 0 ? "" : ",").Append("{\"start\":").Append(i).Append(",\"end\":").Append(i + 1).Append(",\"source\":\"x\"}");
        sb.Append("]}");
        Assert.True(sb.Length < CinematicScriptIo.MaxFileBytes);
        CinematicLoadResult r = CinematicScriptIo.Read(sb.ToString());
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains("shots", StringComparison.OrdinalIgnoreCase));
        Assert.True(r.Errors.Count < 20, "the error list is capped, not one per shot");

        // Strings longer than allowed, control characters in a name are not echoed raw.
        string longName = "{\"schemaVersion\":1,\"name\":\"" + new string('a', CinematicScriptIo.MaxStringLength + 1) + "\"}";
        Assert.False(CinematicScriptIo.Read(longName).Ok);
        Assert.DoesNotContain('\u001b', CinematicScriptIo.Printable("evil\u001b[2Jname"));
    }

    [Fact]
    public void Binding_Mismatches_Are_Warnings_Not_Errors()
    {
        CinematicScript s = Sample();
        var same = new CinematicDemoBinding { File = "DUEL.xgd", Kind = "xgd", BuildParity = 0xC0FFEE, DurationSeconds = 120.5, DurationTicks = 8676 };
        Assert.Empty(CinematicScriptIo.CheckBinding(s, same));
        var other = new CinematicDemoBinding { File = "ctf.xgd", Kind = "dem", BuildParity = 0xBEEF, DurationSeconds = 10, DurationTicks = 720 };
        List<string> w = CinematicScriptIo.CheckBinding(s, other);
        Assert.Contains(w, x => x.Contains("ctf.xgd"));
        Assert.Contains(w, x => x.Contains(".dem"));
        Assert.Contains(w, x => x.Contains("build parity"));
        Assert.Contains(w, x => x.Contains("ticks"));
        Assert.Contains(w, x => x.Contains("past the end"));
        // Unknown on either side: nothing to compare, nothing said.
        Assert.Empty(CinematicScriptIo.CheckBinding(new CinematicScript(), new CinematicDemoBinding()));
    }

    // =====================================================================================
    //  Decimation
    // =====================================================================================

    private static List<PathSample> Fly(int count, double hz)
    {
        var list = new List<PathSample>();
        for (int i = 0; i < count; i++)
        {
            double t = 10 + i / hz;
            float s = (float)(t - 10);
            // A swooping curve with a straight run in the middle and a turn at the end.
            Vector3 p = s < 3 ? new Vector3(s * 200, MathF.Sin(s * 2) * 150, 64 + s * 10)
                : s < 6 ? new Vector3(600 + (s - 3) * 300, MathF.Sin(6) * 150, 94)
                : new Vector3(1500 + MathF.Sin((s - 6) * 1.5f) * 200, MathF.Sin(6) * 150 + (1 - MathF.Cos((s - 6) * 1.5f)) * 200, 94);
            var ang = new Vector3(MathF.Sin(s) * 20, s * 40 % 360, 0);
            list.Add(new PathSample(t, p, ang, 0));
        }
        return list;
    }

    [Fact]
    public void Decimated_Path_Stays_Within_Tolerance_Of_Every_Sample_And_Is_Much_Smaller()
    {
        List<PathSample> samples = Fly(9 * 60, 60);
        const float posTol = 4f, angTol = 1.5f;
        List<int> kept = PathDecimator.Decimate(samples, posTol, angTol);
        Assert.Equal(0, kept[0]);
        Assert.Equal(samples.Count - 1, kept[^1]);
        Assert.True(kept.SequenceEqual(kept.OrderBy(i => i).Distinct()));
        Assert.True(kept.Count < samples.Count / 4, $"kept {kept.Count} of {samples.Count}");

        List<PoseKey> keys = PathDecimator.ToKeys(samples, kept);
        var ctx = new ShotContext(0, EmptyEntitySampler.Instance, CinematicEnvironment.Default, new CinematicScript(), 0);
        foreach (PathSample s in samples)
        {
            ViewPose p = CinematicPathSource.EvaluatePath(keys, s.Time, ctx)!.Value;
            Assert.True(Vector3.Distance(p.Origin, s.Position) <= posTol + 1e-2f, $"t={s.Time}: {Vector3.Distance(p.Origin, s.Position)}u off");
            Assert.True(CinematicMath.AngleBetween(p.Angles, s.Angles) <= angTol + 1e-2f, $"t={s.Time}: {CinematicMath.AngleBetween(p.Angles, s.Angles)}° off");
        }
    }

    [Fact]
    public void Decimation_Edge_Cases()
    {
        Assert.Empty(PathDecimator.Decimate(new List<PathSample>()));
        Assert.Equal(new[] { 0 }, PathDecimator.Decimate(new List<PathSample> { new(0, Vector3.Zero, Vector3.Zero, 0) }));
        // A straight constant-speed line needs only its ends.
        var line = Enumerable.Range(0, 100).Select(i => new PathSample(i / 30.0, new Vector3(i * 3, 0, 0), new Vector3(0, 45, 0), 0)).ToList();
        Assert.Equal(new[] { 0, 99 }, PathDecimator.Decimate(line));
        // A long recording stays bounded in time and size (no quadratic blow-up).
        List<PathSample> longFly = Fly(CampathSession.MaxRecordedSamples / 4, 120);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        List<int> kept = PathDecimator.Decimate(longFly);
        Assert.True(sw.Elapsed.TotalSeconds < 10, $"took {sw.Elapsed}");
        Assert.True(kept.Count <= CinematicScriptIo.MaxKeysPerShot);
    }
}

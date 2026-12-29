using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using VortexArena.Net.Capture;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T65] Video capture, the file and process half (planning/specs/video-capture.md §3, §4): the AVI trim that cuts
/// the clip out of Godot's movie (on synthetic MJPEG-AVI files laid out like the engine's writer), the frame
/// calibration, the ffmpeg command and lookup (no real encode), the relaunch command lines, the job-file schema,
/// and the whole runner flow over a fake process host and real temporary files.
/// </summary>
[Collection("CaptureScriptFactory")] // both classes set CaptureCameraSeam.ScriptDirectorFactory (a static)
public class VideoCaptureFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "va-capture-" + Guid.NewGuid().ToString("N"));

    public VideoCaptureFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    // ---------------------------------------------------------------------------------------------
    //  A synthetic Movie-Maker AVI: hdrl (avih, vids strl, auds strl, odml) + movi (00db, 01wb per frame) + idx1
    // ---------------------------------------------------------------------------------------------

    private const int AudioBlockAlign = 4; // 16-bit stereo

    /// <summary>Frame <paramref name="i"/>'s picture: odd lengths on purpose (RIFF pads them).</summary>
    private static byte[] Picture(int i) => Enumerable.Range(0, 37 + i % 5).Select(b => (byte)(i * 7 + b)).ToArray();

    private static byte[] Sound(int i) => Enumerable.Range(0, 800 * AudioBlockAlign).Select(b => (byte)(i + b * 3)).ToArray();

    private static byte[] Chunk(string id, byte[] data)
    {
        var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes(id));
        ms.Write(BitConverter.GetBytes((uint)data.Length));
        ms.Write(data);
        if ((data.Length & 1) != 0)
            ms.WriteByte(0);
        return ms.ToArray();
    }

    private static byte[] List(string type, params byte[][] children)
    {
        byte[] body = Encoding.ASCII.GetBytes(type).Concat(children.SelectMany(c => c)).ToArray();
        return Encoding.ASCII.GetBytes("LIST").Concat(BitConverter.GetBytes((uint)body.Length)).Concat(body).ToArray();
    }

    private static byte[] Strh(string type, uint length, uint sampleSize)
    {
        var b = new byte[56];
        Encoding.ASCII.GetBytes(type).CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(32), length);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(44), sampleSize);
        return b;
    }

    private static byte[] MakeAvi(int frames, bool finished = true, bool audioFirst = false)
    {
        var avih = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(avih.AsSpan(16), finished ? (uint)frames : 0);
        BinaryPrimitives.WriteInt32LittleEndian(avih.AsSpan(32), 640);
        BinaryPrimitives.WriteInt32LittleEndian(avih.AsSpan(36), 360);
        var wave = new byte[18];
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(12), AudioBlockAlign);
        byte[] hdrl = List("hdrl",
            Chunk("avih", avih),
            List("strl", Chunk("strh", Strh("vids", finished ? (uint)frames : 0, 0)), Chunk("strf", new byte[40])),
            List("strl", Chunk("strh", Strh("auds", finished ? (uint)(frames * 800) : 0, AudioBlockAlign)), Chunk("strf", wave)),
            List("odml", Chunk("dmlh", BitConverter.GetBytes(finished ? (uint)frames : 0))));
        var movi = new List<byte[]>();
        for (int i = 0; i < frames; i++)
        {
            if (audioFirst)
                movi.Add(Chunk("01wb", Sound(i)));
            movi.Add(Chunk("00db", Picture(i)));
            if (!audioFirst)
                movi.Add(Chunk("01wb", Sound(i)));
        }
        byte[] moviList = List("movi", movi.ToArray());
        byte[] idx1 = Chunk("idx1", new byte[16 * movi.Count]); // contents irrelevant to the reader
        byte[] body = Encoding.ASCII.GetBytes("AVI ").Concat(hdrl).Concat(Chunk("JUNK", new byte[10])).Concat(moviList)
            .Concat(finished ? idx1 : Array.Empty<byte>()).ToArray();
        byte[] riff = Encoding.ASCII.GetBytes("RIFF").Concat(BitConverter.GetBytes(finished ? (uint)body.Length : 0)).Concat(body).ToArray();
        if (!finished)
        {
            // An unfinished writer never patched the movi LIST size either.
            int movAt = IndexOf(riff, Encoding.ASCII.GetBytes("movi")) - 8;
            BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(movAt + 4), 0);
        }
        return riff;
    }

    private static int IndexOf(byte[] hay, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= hay.Length; i++)
            if (hay.AsSpan(i, needle.Length).SequenceEqual(needle))
                return i;
        return -1;
    }

    private static uint U32(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));

    private string WriteAvi(string name, byte[] bytes)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // ---------------------------------------------------------------------------------------------
    //  AviClip
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Avi_Counts_Frames_Finished_Or_Not()
    {
        Assert.Equal(12, AviClip.CountFrames(WriteAvi("a.avi", MakeAvi(12))));
        Assert.Equal(9, AviClip.CountFrames(WriteAvi("b.avi", MakeAvi(9, finished: false))));
    }

    [Fact]
    public void Avi_Trim_Keeps_Exactly_The_Frames_Byte_For_Byte_And_Patches_The_Headers()
    {
        string src = WriteAvi("raw.avi", MakeAvi(20));
        string dst = Path.Combine(_dir, "clip.avi");
        AviClip.Result r = AviClip.Trim(src, dst, 5, 7, hashes: true);
        Assert.Equal(20, r.SourceFrames);
        Assert.Equal(7, r.KeptFrames);
        Assert.Equal(7L * 800 * AudioBlockAlign, r.KeptAudioBytes);

        byte[] o = File.ReadAllBytes(dst);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(o, 0, 4));
        Assert.Equal((uint)(o.Length - 8), U32(o, 4));
        Assert.Equal(7, AviClip.CountFrames(dst));

        int avih = IndexOf(o, Encoding.ASCII.GetBytes("avih"));
        Assert.Equal(7u, U32(o, avih + 8 + 16));                       // dwTotalFrames
        int vids = IndexOf(o, Encoding.ASCII.GetBytes("vids"));
        Assert.Equal(7u, U32(o, vids + 32));                           // video strh dwLength
        int auds = IndexOf(o, Encoding.ASCII.GetBytes("auds"));
        Assert.Equal(7u * 800, U32(o, auds + 32));                     // audio strh dwLength in sample frames
        int dmlh = IndexOf(o, Encoding.ASCII.GetBytes("dmlh"));
        Assert.Equal(7u, U32(o, dmlh + 8));

        // idx1: every entry points (relative to the 'movi' fourcc) at a chunk with that id and size.
        int movi = IndexOf(o, Encoding.ASCII.GetBytes("movi"));
        int idx1 = IndexOf(o, Encoding.ASCII.GetBytes("idx1"));
        uint entries = U32(o, idx1 + 4) / 16;
        Assert.Equal(14u, entries);
        var pictures = new List<byte[]>();
        for (int e = 0; e < entries; e++)
        {
            int at = idx1 + 8 + e * 16;
            string id = Encoding.ASCII.GetString(o, at, 4);
            uint offset = U32(o, at + 8), size = U32(o, at + 12);
            Assert.Equal(0x10u, U32(o, at + 4));
            Assert.Equal(id, Encoding.ASCII.GetString(o, movi + (int)offset, 4));
            Assert.Equal(size, U32(o, movi + (int)offset + 4));
            if (id == "00db")
                pictures.Add(o.AsSpan(movi + (int)offset + 8, (int)size).ToArray());
        }
        Assert.Equal(Enumerable.Range(5, 7).Select(Picture), pictures);

        // Hashes are of the exact payloads.
        Assert.Equal(7, r.Hashes.Count);
        for (int i = 0; i < 7; i++)
        {
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Picture(5 + i))), r.Hashes[i].Video);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Sound(5 + i))), r.Hashes[i].Audio);
        }
        string lines = AviClip.FormatHashes(r.Hashes);
        Assert.Equal(7, lines.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.StartsWith($"0 {r.Hashes[0].Video} {r.Hashes[0].Audio}", lines);
    }

    [Fact]
    public void Avi_Two_Identical_Captures_Hash_Identically_And_A_Changed_Frame_Shows()
    {
        byte[] a = MakeAvi(10), b = MakeAvi(10);
        var ha = AviClip.Trim(new MemoryStream(a), new MemoryStream(), 2, 6, true).Hashes;
        var hb = AviClip.Trim(new MemoryStream(b), new MemoryStream(), 2, 6, true).Hashes;
        Assert.Equal(ha, hb);
        int pic = IndexOf(b, Picture(4));
        b[pic + 3] ^= 0xFF;
        var hc = AviClip.Trim(new MemoryStream(b), new MemoryStream(), 2, 6, true).Hashes;
        Assert.NotEqual(ha[2].Video, hc[2].Video);
        Assert.Equal(ha.Where((_, i) => i != 2), hc.Where((_, i) => i != 2));
    }

    [Fact]
    public void Avi_Audio_Belongs_To_The_Picture_It_Follows_And_Leading_Audio_To_Frame_Zero()
    {
        // Written A0 P0 A1 P1 A2 P2 A3 P3: A0 precedes every picture (frame 0), A1 follows P0 (frame 0), A2 follows P1.
        var r = AviClip.Trim(new MemoryStream(MakeAvi(4, audioFirst: true)), new MemoryStream(), 0, 2, true);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Sound(0).Concat(Sound(1)).ToArray())), r.Hashes[0].Audio);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Sound(2))), r.Hashes[1].Audio);
    }

    [Fact]
    public void Avi_Trim_Of_An_Unfinished_File_Works()
    {
        string src = WriteAvi("u.avi", MakeAvi(8, finished: false));
        string dst = Path.Combine(_dir, "u-clip.avi");
        AviClip.Trim(src, dst, 1, 3, false);
        Assert.Equal(3, AviClip.CountFrames(dst));
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(0, 0)]
    [InlineData(8, 3)]
    public void Avi_Trim_Out_Of_Range_Throws(int first, int count)
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
            AviClip.Trim(new MemoryStream(MakeAvi(10)), new MemoryStream(), first, count, false));

    [Fact]
    public void Avi_Refuses_A_Non_Avi() => Assert.Throws<InvalidDataException>(() =>
        AviClip.Trim(new MemoryStream(Encoding.ASCII.GetBytes("RIFF\0\0\0\0WAVEfmt ")), new MemoryStream(), 0, 1, false));

    // ---------------------------------------------------------------------------------------------
    //  Frame calibration
    // ---------------------------------------------------------------------------------------------

    private static CaptureRenderResult Result(long start, int frames, long quit)
        => new() { Ok = true, WindowStartFrame = start, WindowFrames = frames, QuitFrame = quit, Fps = 60 };

    [Fact]
    public void Trim_Locate_Calibrates_From_The_Quit_Frame()
    {
        // The file's last frame is the quit frame: engine frame N is file frame N when nothing is missing.
        Assert.True(CaptureTrim.Locate(304, Result(200, 100, 303), out int first, out long offset, out _));
        Assert.Equal((200, 0L), (first, offset));
        // An engine that wrote no frame for its first iteration: everything shifts by one, the clip still lines up.
        Assert.True(CaptureTrim.Locate(303, Result(200, 100, 303), out first, out offset, out _));
        Assert.Equal((199, -1L), (first, offset));
    }

    [Fact]
    public void Trim_Locate_Refuses_Numbers_That_Do_Not_Fit()
    {
        Assert.False(CaptureTrim.Locate(50, Result(200, 100, 303), out _, out _, out string? e));
        Assert.Contains("do not fit", e);
        Assert.False(CaptureTrim.Locate(500, Result(-1, 100, 303), out _, out _, out _));
        Assert.False(CaptureTrim.Locate(500, Result(10, 0, 303), out _, out _, out _));
    }

    // ---------------------------------------------------------------------------------------------
    //  ffmpeg
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Ffmpeg_Mp4_Command()
    {
        Assert.Equal(new[]
        {
            "-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-i", "in.avi", "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2",
            "-c:v", "libx264", "-preset", "medium", "-crf", "18", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k",
            "-movflags", "+faststart", "out.mp4",
        }, FfmpegCommand.Build(CaptureFormat.Mp4, "in.avi", "out.mp4", 0.75f));
    }

    [Fact]
    public void Ffmpeg_Ogv_Command()
    {
        IReadOnlyList<string> a = FfmpegCommand.Build(CaptureFormat.Ogv, "/c/x y.avi", "/c/x y.ogv", 0.75f);
        Assert.Equal("/c/x y.avi", a[a.ToList().IndexOf("-i") + 1]); // an argument list: spaces need no quoting
        Assert.Contains("libtheora", a);
        Assert.Contains("libvorbis", a);
        Assert.Equal("8", a[a.ToList().IndexOf("-q:v") + 1]);
        Assert.Equal("/c/x y.ogv", a[^1]);
    }

    [Fact]
    public void Ffmpeg_Avi_Needs_No_Transcode()
        => Assert.Throws<ArgumentException>(() => FfmpegCommand.Build(CaptureFormat.Avi, "a", "b", 1f));

    [Theory]
    [InlineData(1f, 12)]
    [InlineData(0.75f, 18)]
    [InlineData(0.5f, 24)]
    [InlineData(0f, 36)]
    [InlineData(5f, 12)]
    [InlineData(float.NaN, 18)]
    public void Ffmpeg_Crf_From_Quality(float q, int crf) => Assert.Equal(crf, FfmpegCommand.Crf(q));

    [Fact]
    public void Ffmpeg_Locate_Searches_Path_Then_Gives_Up()
    {
        var files = new HashSet<string> { "/usr/local/bin/ffmpeg", "/opt/ff/bin/ffmpeg", @"C:\tools\ffmpeg.exe" };
        Func<string, bool> exists = files.Contains;
        Assert.Equal("/usr/local/bin/ffmpeg", FfmpegCommand.Locate("ffmpeg", "/usr/bin:/usr/local/bin", false, exists));
        Assert.Equal("/opt/ff/bin/ffmpeg", FfmpegCommand.Locate("/opt/ff/bin/ffmpeg", "", false, exists));
        Assert.Null(FfmpegCommand.Locate("/nope/ffmpeg", "/usr/local/bin", false, exists));
        Assert.Null(FfmpegCommand.Locate("ffmpeg", "/usr/bin", false, exists));
        Assert.Null(FfmpegCommand.Locate("ffmpeg", null, false, exists));
        Assert.Equal(@"C:\tools\ffmpeg.exe", FfmpegCommand.Locate("ffmpeg", @"C:\Windows;C:\tools", true, exists));
    }

    [Fact]
    public void Ffmpeg_Missing_Note_Is_Honest()
    {
        string note = FfmpegCommand.MissingNote(CaptureFormat.Mp4, "ffmpeg", "/v/frag.avi");
        Assert.Contains("ffmpeg not found", note);
        Assert.Contains("/v/frag.avi", note);
        Assert.Contains(".mp4", note);
    }

    // ---------------------------------------------------------------------------------------------
    //  Launch command lines
    // ---------------------------------------------------------------------------------------------

    private static readonly string[] ParentArgs =
    {
        "--path", "/old", "--headless", "--data", "/d", "--playdemo", "m.xgd", "--capture", "o.mp4", "--capture-hashes",
        "--capture-range", "1-2", "--port", "26001", "--cvar", "r_shadows", "0", "+exec", "movie.cfg", "--host", "map1",
        "--quit-after-seconds", "5", "--rendering-method", "forward_plus", "--screenshot", "s.png", "+set", "cl_gibs", "1",
        "+connect", "10.0.0.4", "+map", "dm_x", "+seta", "vid_width", "640", "+set", "showfps", "1",
    };

    [Fact]
    public void Launch_Passthrough_Is_An_Allow_List()
    {
        // +exec/+connect/+map are dropped (they would run in the child one frame after its replay started), and a
        // +set of a cvar the child pins itself is dropped too; a plain +set travels.
        Assert.Equal(new[] { "--data", "/d", "--cvar", "r_shadows", "0", "--rendering-method", "forward_plus", "+set", "cl_gibs", "1" },
            CaptureLaunch.Passthrough(ParentArgs));
    }

    private static List<(string Name, string Value)> Pins(IReadOnlyList<string> args)
    {
        var pins = new List<(string, string)>();
        for (int i = 0; i + 2 < args.Count; i++)
            if (args[i] == "--cvar")
            {
                pins.Add((args[i + 1], args[i + 2]));
                i += 2;
            }
        return pins;
    }

    [Fact]
    public void Launch_Render_Child_Pins_The_Window_Pacing_And_Overlays_After_The_Parent()
    {
        List<string> a = CaptureLaunch.RenderChildArgs(new[] { "--cvar", "vid_width", "800", "--cvar", "showfps", "1" }, null,
            "d", "r.avi", 60, new CaptureSize(1280, 720), "j");
        List<(string Name, string Value)> pins = Pins(a);
        // Shell.ApplyCvarOverrides is last writer wins: the child's own pins must come after the parent's.
        string Last(string name) => pins.FindLast(p => p.Name == name).Value;
        Assert.Equal("0", Last("vid_fullscreen"));
        Assert.Equal("1280", Last("vid_width"));
        Assert.Equal("720", Last("vid_height"));
        Assert.Equal("0", Last("vid_vsync"));
        Assert.Equal("0", Last("cl_maxfps"));
        Assert.Equal("0", Last("cl_frame_governor"));
        foreach (string overlay in new[] { "showfps", "cl_showfps", "showposition", "cl_showposition", "cl_frameprofiler" })
            Assert.Equal("0", Last(overlay));
        Assert.True(a.IndexOf("--playdemo") > a.LastIndexOf("--cvar"));

        // The window size: not fullscreen, but the size stays the player's.
        List<(string Name, string Value)> window = Pins(CaptureLaunch.RenderChildArgs(Array.Empty<string>(), null, "d", "r.avi", 30, default, "j"));
        Assert.Contains(("vid_fullscreen", "0"), window);
        Assert.DoesNotContain(window, p => p.Name is "vid_width" or "vid_height");
    }

    [Fact]
    public void Launch_Render_Child_Has_Movie_Maker_And_The_Job()
    {
        List<string> a = CaptureLaunch.RenderChildArgs([.. ParentArgs, "--resolution", "800x600", "--", "--capture-size", "640x360"],
            "/proj", "/d/m.xgd", "/v/x.capture-raw.avi", 60, new CaptureSize(1920, 1080), "/v/x.capture-job.json");
        Assert.DoesNotContain("--", a);
        string Value(string name)
        {
            Assert.Single(a, x => x == name);
            return a[a.IndexOf(name) + 1];
        }
        Assert.Equal("/proj", Value("--path"));
        Assert.Equal("/v/x.capture-raw.avi", Value("--write-movie"));
        Assert.Equal("60", Value("--fixed-fps"));
        Assert.Equal("1920x1080", Value("--resolution"));
        Assert.Equal("1920x1080", Value("--capture-size"));
        Assert.Equal("/d/m.xgd", Value("--playdemo"));
        Assert.Equal("/v/x.capture-job.json", Value("--capture-job"));
        Assert.DoesNotContain("--headless", a);
        Assert.DoesNotContain("--capture", a);

        List<string> window = CaptureLaunch.RenderChildArgs(Array.Empty<string>(), null, "d", "r.avi", 30, default, "j");
        Assert.DoesNotContain("--resolution", window);
        Assert.DoesNotContain("--capture-size", window);
        Assert.DoesNotContain("--path", window);
    }

    [Fact]
    public void Launch_Runner_Is_Headless_Over_The_Job_File()
    {
        List<string> a = CaptureLaunch.RunnerArgs(ParentArgs, "/proj", "/u/capture/jobs.json");
        Assert.Equal(new[] { "--path", "/proj", "--headless" }, a.Take(3));
        Assert.Equal(new[] { "--capture-batch", "/u/capture/jobs.json" }, a.Skip(a.Count - 2));
        Assert.Equal(1, a.Count(x => x == "--headless"));
        Assert.DoesNotContain("+connect", a);
        Assert.DoesNotContain("+map", a);
    }

    [Fact]
    public void Launch_Files_Sit_Beside_The_Output()
    {
        CaptureFiles mp4 = CaptureLaunch.FilesFor(Path.Combine(_dir, "frag.mp4"), CaptureFormat.Mp4);
        CaptureFiles avi = CaptureLaunch.FilesFor(Path.Combine(_dir, "frag"), CaptureFormat.Avi);
        Assert.Equal(Path.Combine(_dir, "frag.avi"), avi.Final);
        Assert.NotEqual(avi.Final, mp4.ClipAvi);
        Assert.All(new[] { mp4.ClipAvi, mp4.RawAvi, mp4.Job, mp4.Result }, p => Assert.Equal(_dir, Path.GetDirectoryName(p)));
    }

    // ---------------------------------------------------------------------------------------------
    //  Job files
    // ---------------------------------------------------------------------------------------------

    private static string ResolveDemo(string d) => "/demos/" + d;

    [Fact]
    public void JobFile_Parses_The_Documented_Example()
    {
        const string json = """
            {
              "version": 1,
              "demo": "match.xgd",
              // comments are allowed
              "defaults": { "fps": 60, "size": "1920x1080", "format": "mp4", "view": "auto", "hashes": true },
              "jobs": [
                { "out": "frag1.mp4", "range": "6:52-7:07" },
                { "out": "frag2.mp4", "bookmark": 3, "view": "follow:Pika", "pre": 4 },
                { "out": "whole.avi", "demo": "other.xgd" },
                { "out": "shot.mp4", "range": [10, 25.5], "script": "shots/a.xgcs" },
              ]
            }
            """;
        string batchDir = Path.Combine(_dir, "batch");
        Assert.True(CaptureJobFile.TryParse(json, batchDir, new CaptureSettings(), ResolveDemo, out var jobs, out var errors),
            string.Join("; ", errors));
        Assert.Equal(4, jobs.Count);
        Assert.Equal("/demos/match.xgd", jobs[0].Demo);
        Assert.Equal(Path.Combine(batchDir, "frag1.mp4"), jobs[0].Output);
        Assert.Equal(new CaptureTimeRange(412, 427), jobs[0].Range);
        Assert.Equal(new CaptureSize(1920, 1080), jobs[0].Settings.Size);
        Assert.True(jobs[0].Settings.Hashes);
        Assert.Equal("3", jobs[1].Bookmark);
        Assert.Equal(new CaptureView(CaptureViewKind.Follow, "Pika"), jobs[1].Settings.View);
        Assert.Equal(4, jobs[1].Settings.BookmarkPre);
        Assert.Equal("/demos/other.xgd", jobs[2].Demo);
        Assert.Equal(CaptureFormat.Avi, jobs[2].Format);
        Assert.Equal(new CaptureTimeRange(10, 25.5), jobs[3].Range);
        Assert.Equal(new CaptureView(CaptureViewKind.Script, Path.Combine(batchDir, "shots", "a.xgcs")), jobs[3].Settings.View);
    }

    [Theory]
    [InlineData("""{ "jobs": [ { "out": "a", "demo": "d" } ] }""", "version")]
    [InlineData("""{ "version": 2, "jobs": [ { "out": "a", "demo": "d" } ] }""", "version")]
    [InlineData("""{ "version": 1, "jobs": [] }""", "non-empty")]
    [InlineData("""{ "version": 1, "job": [ ] }""", "unknown top-level key")]
    [InlineData("""{ "version": 1, "jobs": [ { "demo": "d" } ] }""", "needs \"out\"")]
    [InlineData("""{ "version": 1, "jobs": [ { "out": "a", "demo": "d", "fps": "sixty" } ] }""", "whole number")]
    [InlineData("""{ "version": 1, "jobs": [ { "out": "a", "demo": "d", "range": [5, 1] } ] }""", "range")]
    [InlineData("""{ "version": 1, "jobs": [ { "out": "a", "demo": "d", "range": "1-2", "bookmark": "x" } ] }""", "not both")]
    [InlineData("""{ "version": 1, "defaults": { "out": "x" }, "jobs": [ { "out": "a", "demo": "d" } ] }""", "unknown key")]
    [InlineData("""{ "version": 1, "jobs": [ { "out": "a", "demo": "d", "size": "huge" } ] }""", "WxH")]
    [InlineData("""{ "version": 1, "demo": "d", "jobs": [ { "out": "x.avi", "format": "mp4" } ] }""", "contradicts")]
    [InlineData("""{ "version": 1, "demo": "d", "jobs": [ { "out": "x", "format": "avi" }, { "out": "./x.avi" } ] }""", "duplicate")]
    [InlineData("not json", "not valid JSON")]
    public void JobFile_Refuses_With_A_Reason(string json, string fragment)
    {
        Assert.False(CaptureJobFile.TryParse(json, "/b", new CaptureSettings(), ResolveDemo, out var jobs, out var errors));
        Assert.Contains(errors, e => e.Contains(fragment, StringComparison.Ordinal));
        Assert.Empty(jobs);
    }

    [Fact]
    public void JobFile_Write_Round_Trips()
    {
        string demoM = Path.Combine(_dir, "d", "m.xgd");
        string demoN = Path.Combine(_dir, "d", "n.xgd");
        string outA = Path.Combine(_dir, "v", "a.mp4");
        string outB = Path.Combine(_dir, "v", "b.avi");
        string ffmpegPath = Path.Combine(_dir, "x", "ffmpeg");
        string scriptC = Path.Combine(_dir, "s", "c.xgcs");
        var original = new List<CaptureJob>
        {
            new()
            {
                Demo = demoM, Output = outA, Range = new CaptureTimeRange(1.25, 9),
                Settings = new CaptureSettings { Fps = 30, Size = new CaptureSize(800, 600), Quality = 0.5f, Hashes = true, KeepAvi = true,
                    View = new CaptureView(CaptureViewKind.Follow, "3"), Format = CaptureFormat.Mp4, BookmarkPre = 7, BookmarkPost = 2,
                    WarmupFrames = 33, PrerollSeconds = 0.25, Ffmpeg = ffmpegPath },
            },
            new() { Demo = demoN, Output = outB, Bookmark = "#2",
                Settings = new CaptureSettings { View = new CaptureView(CaptureViewKind.Script, scriptC) } },
        };
        Assert.True(CaptureJobFile.TryParse(CaptureJobFile.Write(original), Path.Combine(_dir, "elsewhere"), new CaptureSettings { Fps = 99 }, d => d,
            out var back, out var errors), string.Join("; ", errors));
        Assert.Equal(original, back);
    }

    [Fact]
    public void RenderJob_And_Result_Round_Trip()
    {
        var job = new CaptureRenderJob
        {
            Demo = "/d/m.xgd", Start = 1.5, End = 9.25, Fps = 72, View = new CaptureView(CaptureViewKind.FreeFly, "1 2 3 4 5"),
            WarmupFrames = 7, PrerollSeconds = 0.5, ResultPath = "/v/r.json",
        };
        Assert.True(CaptureRenderJob.TryParse(job.ToJson(), out CaptureRenderJob back, out string? error), error);
        Assert.Equal(job, back);
        Assert.False(CaptureRenderJob.TryParse("""{ "version": 1 }""", out _, out _));
        Assert.False(CaptureRenderJob.TryParse(job with { End = 1 } is var bad ? bad.ToJson() : "", out _, out _));

        var result = new CaptureRenderResult { Ok = false, Error = "boom", WindowStartFrame = 5, WindowFrames = 9, QuitFrame = 20, Start = 1, End = 2, Fps = 60 };
        Assert.True(CaptureRenderResult.TryParse(result.ToJson(), out CaptureRenderResult r2));
        Assert.Equal(result, r2);
        Assert.False(CaptureRenderResult.TryParse("{}", out _));
    }

    // ---------------------------------------------------------------------------------------------
    //  The runner, over a fake process host and real files
    // ---------------------------------------------------------------------------------------------

    private sealed class FakeHost : ICaptureRunnerHost
    {
        public double Duration = 600;
        public string? DemoError;
        public IReadOnlyList<CaptureMarker> Markers = Array.Empty<CaptureMarker>();
        public string? Ffmpeg;
        public int FfmpegExit;
        public int ExtraLeadingFrames = 40;
        public Func<CaptureRenderJob, CaptureRenderResult?>? Child;
        public readonly List<IReadOnlyList<string>> ChildRuns = new();
        public readonly List<IReadOnlyList<string>> FfmpegRuns = new();
        public IReadOnlyDictionary<string, string>? Env;
        public TimeSpan Timeout;
        public bool TimeOut;

        public bool TryReadDemo(string demoPath, out double durationSeconds, out string? error)
        {
            durationSeconds = Duration;
            error = DemoError;
            return DemoError is null;
        }

        public IReadOnlyList<CaptureMarker> LoadMarkers(string demoPath) => Markers;

        public int RunRenderChild(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> environment, TimeSpan timeout, Action<string> log)
        {
            ChildRuns.Add(args);
            Env = environment;
            Timeout = timeout;
            if (TimeOut)
                return CaptureBatchRunner.TimedOutExit;
            string Arg(string flag) => args[args.ToList().IndexOf(flag) + 1];
            Assert.True(CaptureRenderJob.TryParse(File.ReadAllText(Arg("--capture-job")), out CaptureRenderJob job, out _));
            CaptureRenderResult? result = Child?.Invoke(job);
            if (result is null)
            {
                // Behave like the engine: warm-up and pre-roll frames, the clip, a tail, the quit frame last.
                int clip = FixedStepClock.FramesIn(job.End - job.Start, job.Fps);
                int total = ExtraLeadingFrames + clip + 3;
                File.WriteAllBytes(Arg("--write-movie"), MakeAvi(total));
                result = new CaptureRenderResult
                {
                    Ok = true, WindowStartFrame = ExtraLeadingFrames, WindowFrames = clip, QuitFrame = total - 1,
                    Start = job.Start, End = job.End, Fps = job.Fps,
                };
            }
            File.WriteAllText(job.ResultPath, result.ToJson());
            return result.Ok ? 0 : 3;
        }

        public int RunFfmpeg(string executable, IReadOnlyList<string> args, Action<string> log)
        {
            FfmpegRuns.Add(args);
            if (FfmpegExit == 0)
                File.WriteAllText(args[^1], "encoded");
            return FfmpegExit;
        }

        public string? LocateFfmpeg(string configured) => Ffmpeg;
    }

    private (CaptureBatchRunner Runner, List<string> Log) Runner(ICaptureRunnerHost host)
    {
        var log = new List<string>();
        return (new CaptureBatchRunner(host, log.Add) { ParentArgs = new[] { "--data", "/d" }, ProjectPath = "/proj" }, log);
    }

    private CaptureJob Job(string output, CaptureTimeRange? range = null, string? bookmark = null, CaptureSettings? s = null)
    {
        string demo = Path.Combine(_dir, "m.xgd");
        File.WriteAllText(demo, "demo");
        return new CaptureJob { Demo = demo, Output = Path.Combine(_dir, output), Range = range, Bookmark = bookmark,
            Settings = s ?? new CaptureSettings { Fps = 30 } };
    }

    [Fact]
    public void Runner_Avi_Clip_Is_Trimmed_To_The_Window()
    {
        var host = new FakeHost();
        var (runner, _) = Runner(host);
        int code = runner.Run(new[] { Job("a.avi", new CaptureTimeRange(10, 12),
            s: new CaptureSettings { Fps = 30, Hashes = true, Size = new CaptureSize(640, 360) }) });
        Assert.Equal(0, code);
        string clip = Path.Combine(_dir, "a.avi");
        Assert.Equal(60, AviClip.CountFrames(clip));
        // The kept frames are the clip's, not the warm-up: the first kept picture is engine frame 40, the last 99.
        string[] hashes = File.ReadAllLines(clip + ".frames.txt");
        Assert.Equal(60, hashes.Length);
        Assert.Contains(Convert.ToHexString(SHA256.HashData(Picture(40))), hashes[0]);
        Assert.Contains(Convert.ToHexString(SHA256.HashData(Picture(99))), hashes[^1]);
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.capture-*"));
        Assert.Equal("1", host.Env!["VORTEX_AUDIO_NOIDLEMUTE"]);
        IReadOnlyList<string> args = Assert.Single(host.ChildRuns);
        Assert.Contains("--write-movie", args);
        Assert.Contains("/d", args);
    }

    [Fact]
    public void Runner_Accepts_A_Long_Output_Stem_Without_Overflowing_Working_Filenames()
    {
        var (runner, _) = Runner(new FakeHost { Ffmpeg = "ffmpeg" });
        CaptureJob job = Job(new string('x', 220) + ".mp4", new CaptureTimeRange(0, 1));
        Assert.Equal(0, runner.Run(new[] { job }));
        Assert.Equal("encoded", File.ReadAllText(job.Output));
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.capture-*"));
    }

    [Fact]
    public void Runner_Refuses_Wrong_Movie_Dimensions_Before_Replacing_The_Output()
    {
        var (runner, _) = Runner(new FakeHost());
        CaptureJob job = Job("wrong.avi", new CaptureTimeRange(0, 1),
            s: new CaptureSettings { Size = new CaptureSize(1280, 720) });
        File.WriteAllText(job.Output, "previous");
        Assert.Equal(1, runner.Run(new[] { job }));
        string error = Assert.Single(runner.Outcomes).Message;
        Assert.Contains("1280x720", error);
        Assert.Contains("640x360", error);
        Assert.Equal("previous", File.ReadAllText(job.Output));
        Assert.Single(Directory.EnumerateFiles(_dir, "*.capture-raw.avi"));
    }

    [Fact]
    public void Runner_Rejects_Duplicate_Resolved_Outputs_Before_Rendering()
    {
        var host = new FakeHost();
        var (runner, _) = Runner(host);
        Assert.Equal(1, runner.Run(new[] { Job("frag"), Job("./frag.mp4") }));
        Assert.Empty(host.ChildRuns);
        Assert.All(runner.Outcomes, o => Assert.Contains("duplicate", o.Message));
    }

    [Fact]
    public void Runner_Same_Stem_Transcode_Cannot_Destroy_The_First_Job()
    {
        var (runner, _) = Runner(new FakeHost { Ffmpeg = "ffmpeg" });
        CaptureJob avi = Job("frag.avi", new CaptureTimeRange(0, 2));
        CaptureJob mp4 = Job("frag.mp4", new CaptureTimeRange(0, 1));
        Assert.Equal(0, runner.Run(new[] { avi, mp4 }));
        Assert.Equal(60, AviClip.CountFrames(avi.Output));
        Assert.Equal("encoded", File.ReadAllText(mp4.Output));
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.capture-*"));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("ffmpeg", true)]
    public void Runner_Retained_Avi_Skips_Existing_And_Reserved_Paths(string? ffmpeg, bool keepAvi)
    {
        var (runner, _) = Runner(new FakeHost { Ffmpeg = ffmpeg });
        string sibling = Path.Combine(_dir, "frag.avi");
        File.WriteAllText(sibling, "unrelated");
        CaptureJob mp4 = Job("frag.mp4", new CaptureTimeRange(0, 1),
            s: new CaptureSettings { Fps = 30, KeepAvi = keepAvi });
        CaptureJob later = Job("frag_2.avi", new CaptureTimeRange(0, 2));
        Assert.Equal(0, runner.Run(new[] { mp4, later }));
        Assert.Equal("unrelated", File.ReadAllText(sibling));
        Assert.Equal(60, AviClip.CountFrames(later.Output));
        string kept = Path.Combine(_dir, "frag_3.avi");
        Assert.Equal(30, AviClip.CountFrames(kept));
        Assert.Contains(kept, runner.Outcomes[0].Message);
    }

    [Fact]
    public void Runner_Mp4_Without_Ffmpeg_Keeps_The_Avi_And_Says_So()
    {
        var host = new FakeHost { Ffmpeg = null };
        var (runner, log) = Runner(host);
        CaptureJob job = Job("b.mp4", new CaptureTimeRange(0, 1), s: new CaptureSettings { Fps = 30, Hashes = true });
        File.WriteAllText(job.Output + ".frames.txt", "previous");
        Assert.Equal(0, runner.Run(new[] { job }));
        Assert.True(File.Exists(Path.Combine(_dir, "b.avi")));
        Assert.False(File.Exists(job.Output));
        Assert.Equal("previous", File.ReadAllText(job.Output + ".frames.txt"));
        Assert.Equal(30, File.ReadAllLines(Path.Combine(_dir, "b.avi.frames.txt")).Length);
        Assert.Contains(log, l => l.Contains("ffmpeg not found"));
        Assert.Empty(host.FfmpegRuns);
    }

    [Fact]
    public void Runner_Fallback_Skips_An_Orphaned_Avi_Hash_Sidecar()
    {
        var (runner, _) = Runner(new FakeHost());
        CaptureJob job = Job("frag.mp4", new CaptureTimeRange(0, 1), s: new CaptureSettings { Fps = 30, Hashes = true });
        string original = Path.Combine(_dir, "frag.avi");
        File.WriteAllText(original + ".frames.txt", "unrelated");
        Assert.Equal(0, runner.Run(new[] { job }));
        Assert.Equal("unrelated", File.ReadAllText(original + ".frames.txt"));
        Assert.False(File.Exists(original));
        string kept = Path.Combine(_dir, "frag_2.avi");
        Assert.Equal(30, AviClip.CountFrames(kept));
        Assert.Equal(30, File.ReadAllLines(kept + ".frames.txt").Length);
        Assert.Contains(kept, Assert.Single(runner.Outcomes).Message);
    }

    [Fact]
    public void Runner_Mp4_With_Ffmpeg_Transcodes_And_Drops_The_Avi()
    {
        var host = new FakeHost { Ffmpeg = "/usr/bin/ffmpeg" };
        var (runner, _) = Runner(host);
        Assert.Equal(0, runner.Run(new[] { Job("c.mp4", new CaptureTimeRange(0, 1)) }));
        IReadOnlyList<string> ff = Assert.Single(host.FfmpegRuns);
        Assert.Equal("encoded", File.ReadAllText(Path.Combine(_dir, "c.mp4")));
        Assert.False(File.Exists(ff[ff.ToList().IndexOf("-i") + 1]));
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.avi"));
    }

    [Fact]
    public void Runner_Failed_Transcode_Keeps_The_Avi_And_Fails_The_Job()
    {
        var host = new FakeHost { Ffmpeg = "/usr/bin/ffmpeg", FfmpegExit = 1 };
        var (runner, _) = Runner(host);
        CaptureJob job = Job("d.ogv", new CaptureTimeRange(0, 1), s: new CaptureSettings { Fps = 30, Hashes = true });
        File.WriteAllText(job.Output, "previous");
        File.WriteAllText(job.Output + ".frames.txt", "previous hashes");
        Assert.Equal(1, runner.Run(new[] { job }));
        Assert.Equal("previous", File.ReadAllText(job.Output));
        Assert.Equal("previous hashes", File.ReadAllText(job.Output + ".frames.txt"));
        string kept = Path.Combine(_dir, "d.avi");
        Assert.Equal(30, AviClip.CountFrames(kept));
        string[] hashes = File.ReadAllLines(kept + ".frames.txt");
        Assert.Equal(30, hashes.Length);
        Assert.Contains(Convert.ToHexString(SHA256.HashData(Picture(40))), hashes[0]);
        Assert.Contains("ffmpeg exited", runner.Outcomes[0].Message);
        Assert.Contains(kept, runner.Outcomes[0].Message);
    }

    [Fact]
    public void Runner_Resolves_Bookmarks_Before_Opening_A_Window()
    {
        var host = new FakeHost { Markers = new[] { new CaptureMarker(3, 100, "Bookmark 3") } };
        var (runner, _) = Runner(host);
        CaptureRenderJob? seen = null;
        host.Child = j =>
        {
            seen = j;
            return null;
        };
        Assert.Equal(1, runner.Run(new[] { Job("e.avi", bookmark: "3"), Job("f.avi", bookmark: "4") }));
        Assert.Equal(new CaptureTimeRange(90, 105), new CaptureTimeRange(seen!.Start, seen.End));
        Assert.Single(host.ChildRuns); // the unknown bookmark never launched a game
        Assert.True(runner.Outcomes[0].Ok);
        Assert.False(runner.Outcomes[1].Ok);
        Assert.Contains("id 4 not found", runner.Outcomes[1].Message);
    }

    [Fact]
    public void Runner_No_Bookmarks_Explains_What_Is_Missing()
    {
        var (runner, _) = Runner(new FakeHost());
        Assert.Equal(1, runner.Run(new[] { Job("g.avi", bookmark: "1") }));
        Assert.Contains("marker trailer", runner.Outcomes[0].Message);
    }

    [Fact]
    public void Runner_Reports_Child_Failures_And_Missing_Results()
    {
        var host = new FakeHost
        {
            Child = j => new CaptureRenderResult { Ok = false, Error = "camera director 'x' unknown", Start = j.Start, End = j.End, Fps = j.Fps },
        };
        var (runner, _) = Runner(host);
        Assert.Equal(1, runner.Run(new[] { Job("h.avi", new CaptureTimeRange(0, 1)) }));
        Assert.Contains("camera director", runner.Outcomes[0].Message);

        var silent = new SilentHost();
        var (runner2, _) = Runner(silent);
        Assert.Equal(1, runner2.Run(new[] { Job("i.avi", new CaptureTimeRange(0, 1)) }));
        Assert.Contains("left no result", runner2.Outcomes[0].Message);
    }

    private sealed class SilentHost : ICaptureRunnerHost
    {
        public bool TryReadDemo(string demoPath, out double durationSeconds, out string? error)
        {
            durationSeconds = 60;
            error = null;
            return true;
        }

        public IReadOnlyList<CaptureMarker> LoadMarkers(string demoPath) => Array.Empty<CaptureMarker>();
        public int RunRenderChild(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> environment, TimeSpan timeout, Action<string> log) => -1;
        public int RunFfmpeg(string executable, IReadOnlyList<string> args, Action<string> log) => -1;
        public string? LocateFfmpeg(string configured) => null;
    }

    [Fact]
    public void Runner_Refuses_Missing_Demos_Scripts_And_Bad_Demos()
    {
        var host = new FakeHost();
        var (runner, _) = Runner(host);
        CaptureJob noDemo = Job("j.avi", new CaptureTimeRange(0, 1)) with { Demo = Path.Combine(_dir, "nope.xgd") };
        CaptureJob noScript = Job("k.avi", new CaptureTimeRange(0, 1),
            s: new CaptureSettings { View = new CaptureView(CaptureViewKind.Script, Path.Combine(_dir, "none.xgcs")) });
        Assert.Equal(1, runner.Run(new[] { noDemo, noScript }));
        Assert.Contains("not found", runner.Outcomes[0].Message);
        Assert.Contains("script", runner.Outcomes[1].Message);
        Assert.Empty(host.ChildRuns);

        var bad = new FakeHost { DemoError = "incompatible build" };
        var (runner3, _) = Runner(bad);
        Assert.Equal(1, runner3.Run(new[] { Job("l.avi") }));
        Assert.Contains("incompatible", runner3.Outcomes[0].Message);
    }

    [Fact]
    public void Runner_Refuses_A_Script_Job_Before_Launching_A_Child_Until_T75()
    {
        Func<CaptureScriptRequest, CaptureScriptBinding?>? saved = CaptureCameraSeam.ScriptDirectorFactory;
        try
        {
            CaptureCameraSeam.ScriptDirectorFactory = null;
            string script = Path.Combine(_dir, "cam.xgcs");
            File.WriteAllText(script, "path");
            var host = new FakeHost();
            var (runner, _) = Runner(host);
            Assert.Equal(1, runner.Run(new[] { Job("s.avi", new CaptureTimeRange(0, 1),
                s: new CaptureSettings { View = new CaptureView(CaptureViewKind.Script, script) }) }));
            Assert.Equal(CaptureCameraSeam.ScriptsUnavailable, runner.Outcomes[0].Message);
            Assert.Empty(host.ChildRuns); // no game client was started for it
        }
        finally
        {
            CaptureCameraSeam.ScriptDirectorFactory = saved;
        }
    }

    [Fact]
    public void Runner_Renders_A_Scripts_Own_Span_When_No_Range_Is_Given()
    {
        // [T75] `--capture-script cam.xgcs` with no range: the window is the script's first shot start to its last
        // shot end (video-capture.md §11.4), not the whole demo; an explicit range still wins.
        Func<CaptureScriptRequest, CaptureScriptBinding?>? saved = CaptureCameraSeam.ScriptDirectorFactory;
        Func<string, CaptureTimeRange?>? savedSpan = CaptureCameraSeam.ScriptSpanResolver;
        try
        {
            VortexArena.Net.Cinematic.CinematicCapture.Install(_ => { });
            var script = new VortexArena.Net.Cinematic.CinematicScript();
            script.Shots.Add(new VortexArena.Net.Cinematic.CinematicShot { Start = 12, End = 15.5, Source = "follow", SubjectId = 1 });
            string path = Path.Combine(_dir, "cam.xgcs");
            Assert.Null(VortexArena.Net.Cinematic.CinematicScriptIo.WriteFile(script, path));
            var jobs = new List<CaptureRenderJob>();
            var host = new FakeHost { Child = j => { jobs.Add(j); return null; } };
            var (runner, log) = Runner(host);
            var settings = new CaptureSettings { Fps = 30, View = new CaptureView(CaptureViewKind.Script, path) };
            Assert.Equal(0, runner.Run(new[] { Job("s.avi", s: settings) }));
            Assert.Equal((12.0, 15.5), (jobs[0].Start, jobs[0].End));
            Assert.Contains(log, l => l.Contains("the script covers"));
            Assert.Equal(0, runner.Run(new[] { Job("r.avi", new CaptureTimeRange(1, 2), s: settings) }));
            Assert.Equal((1.0, 2.0), (jobs[1].Start, jobs[1].End));
        }
        finally
        {
            CaptureCameraSeam.ScriptDirectorFactory = saved;
            CaptureCameraSeam.ScriptSpanResolver = savedSpan;
        }
    }

    [Fact]
    public void Runner_Bounds_The_Child_And_Reports_A_Timeout()
    {
        var host = new FakeHost();
        var (runner, _) = Runner(host);
        CaptureJob job = Job("t.avi", new CaptureTimeRange(10, 12));
        Assert.Equal(0, runner.Run(new[] { job }));
        double expected = CaptureWatchdog.ChildWallLimitSeconds(new CaptureTimeRange(10, 12), 30, job.Settings.WarmupFrames,
            job.Settings.PrerollSeconds, rehearse: true); // [T65 hardening] every clip is rehearsed
        Assert.Equal(expected, host.Timeout.TotalSeconds, 6);

        var stuck = new FakeHost { TimeOut = true };
        var (runner2, _) = Runner(stuck);
        Assert.Equal(1, runner2.Run(new[] { Job("u.avi", new CaptureTimeRange(10, 12)) }));
        Assert.Contains("limit and was stopped", runner2.Outcomes[0].Message);
    }

    [Fact]
    public void Watchdog_Fails_A_Replay_That_Never_Gets_Ready_Or_Stops_Stepping()
    {
        // Before ready: only the ready limit counts.
        Assert.Null(CaptureWatchdog.Check(10, replayReady: false, lastStepSeconds: null));
        Assert.Null(CaptureWatchdog.Check(CaptureWatchdog.ReadyTimeoutSeconds, false, null));
        Assert.Contains("did not become ready", CaptureWatchdog.Check(CaptureWatchdog.ReadyTimeoutSeconds + 1, false, null));
        // After ready: a slow start is fine; a minute without a step is not, however long the render has run.
        Assert.Null(CaptureWatchdog.Check(CaptureWatchdog.ReadyTimeoutSeconds + 1000, true, CaptureWatchdog.ReadyTimeoutSeconds + 999));
        Assert.Null(CaptureWatchdog.Check(100 + CaptureWatchdog.StallTimeoutSeconds, true, 100));
        Assert.Contains("stopped driving", CaptureWatchdog.Check(101 + CaptureWatchdog.StallTimeoutSeconds, true, 100));
    }

    [Fact]
    public void Watchdog_Child_Limit_Grows_With_The_Clip_And_Covers_The_Child_Limits()
    {
        double shortClip = CaptureWatchdog.ChildWallLimitSeconds(new CaptureTimeRange(10, 11), 60, 30, 1);
        double longClip = CaptureWatchdog.ChildWallLimitSeconds(new CaptureTimeRange(10, 70), 60, 30, 1);
        Assert.True(shortClip > CaptureWatchdog.ReadyTimeoutSeconds + CaptureWatchdog.StallTimeoutSeconds);
        // 59 more seconds at 60 fps = 3540 more frames, each with the per-frame budget.
        Assert.Equal(3540 * CaptureWatchdog.SecondsPerFrameBudget, longClip - shortClip, 6);
    }

    [Fact]
    public void Runner_Cancel_Stops_Between_Jobs()
    {
        var host = new FakeHost();
        var (runner, _) = Runner(host);
        runner.CancelRequested = true;
        Assert.Equal(1, runner.Run(new[] { Job("m.avi", new CaptureTimeRange(0, 1)) }));
        Assert.Equal("cancelled", runner.Outcomes[0].Message);
        Assert.Empty(host.ChildRuns);
    }
}

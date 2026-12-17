using System.Text;
using VortexArena.Common.Presentation;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] Where the visual random streams' seeds come from (video-capture.md §11.7). Every seed is a pure function of
/// recorded data and of what the user asked for — never of time, a process id or a frame count — so two runs that
/// ask for the same thing draw the same numbers.
/// </summary>
public static class VisualSeed
{
    /// <summary>
    /// The demo's identity: header fields that differ between any two recordings (map, gametype, the recording's
    /// wall-clock start, its length and tick rate, the roster). Not a hash of the whole file: a replay opens a
    /// 100 MB demo without reading it all, and these already tell recordings apart.
    /// </summary>
    public static ulong ForDemo(DemoHeaderInfo header)
    {
        ArgumentNullException.ThrowIfNull(header);
        var h = new Fnv();
        h.Add("vortex-visual-seed/1");
        h.Add(header.MapName);
        h.Add(header.Gametype);
        h.Add(header.MapHash);
        h.Add(header.StartWallclockUnixMs);
        h.Add(BitConverter.SingleToInt32Bits(header.DurationSeconds));
        h.Add(BitConverter.SingleToInt32Bits(header.TickRate));
        h.Add(header.FrameCount);
        h.Add((int)header.Kind);
        h.Add(header.RecorderNetId);
        foreach (DemoRosterEntry r in header.Roster)
        {
            h.Add(r.NetId);
            h.Add(r.Name);
        }
        return h.Value;
    }

    /// <summary>
    /// One capture job: the demo plus the clip window, the frame rate and the view. Warm-up frames are left out on
    /// purpose (they are how long the capture waits, not what it shows), and so is the output path.
    /// </summary>
    public static ulong ForCapture(ulong demoSeed, CaptureRenderJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var h = new Fnv();
        h.Add(demoSeed);
        h.Add("capture");
        h.Add(BitConverter.DoubleToInt64Bits(job.Start));
        h.Add(BitConverter.DoubleToInt64Bits(job.End));
        h.Add(job.Fps);
        h.Add(BitConverter.DoubleToInt64Bits(job.PrerollSeconds));
        h.Add(job.View.ToString());
        return h.Value;
    }

    /// <summary>
    /// The seed after a timeline discontinuity: the base seed (demo, or capture) and the instant the playhead
    /// landed on. Neither where it came from nor how many seeks came before enters it, so seeking to the same
    /// instant twice reseeds identically ("same picture after any seek").
    /// </summary>
    public static ulong ForDiscontinuity(ulong baseSeed, double toSeconds)
        => VisualRandomSet.Mix64(baseSeed ^ VisualRandomSet.Mix64((ulong)BitConverter.DoubleToInt64Bits(toSeconds) + 0x5EEDUL));

    /// <summary>FNV-1a 64 over typed values (strings as UTF-8 with a length prefix, so "ab"+"c" ≠ "a"+"bc").</summary>
    private struct Fnv
    {
        private ulong _h;

        public Fnv() => _h = 0xCBF2_9CE4_8422_2325UL;

        public readonly ulong Value => VisualRandomSet.Mix64(_h);

        public void Add(ulong v)
        {
            for (int i = 0; i < 8; i++)
            {
                _h ^= (byte)(v >> (8 * i));
                _h *= 0x0000_0100_0000_01B3UL;
            }
        }

        public void Add(long v) => Add((ulong)v);
        public void Add(int v) => Add((ulong)(uint)v);
        public void Add(uint v) => Add((ulong)v);

        public void Add(string? s)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s ?? "");
            Add(bytes.Length);
            foreach (byte b in bytes)
            {
                _h ^= b;
                _h *= 0x0000_0100_0000_01B3UL;
            }
        }
    }
}

/// <summary>
/// [T65] When the visual streams are reseeded, for a local replay and for a capture. The Godot client calls it from
/// the replay wiring (NetGame.Replay.cs / NetGame.Capture.cs); the determinism harness calls the same object, so the
/// tested policy is the shipped one.
/// <list type="bullet">
///   <item>A replay opening reseeds from the demo (first playback from 0 is repeatable).</item>
///   <item>Every discontinuity the viewer applies (seek, backward step, rewind start/settle) reseeds from the base
///   seed and the instant landed on, right after the transients are cleared: what spawns next is a function of
///   the demo and that instant. <c>demo_visual_seed 0</c> turns this off for an ordinary replay (a replay-host cvar, read live, like the other <c>demo_*</c> cvars).</item>
///   <item>A capture reseeds from the capture job at its seek (always, whatever the cvar), and its discontinuities
///   reseed from the capture seed.</item>
///   <item>Leaving the replay goes back to entropy, so live play never repeats a replay's numbers.</item>
/// </list>
/// </summary>
public sealed class ReplayVisualSeeding
{
    private readonly VisualRandomSet _set;

    public ReplayVisualSeeding(VisualRandomSet set) => _set = set ?? throw new ArgumentNullException(nameof(set));

    /// <summary><c>demo_visual_seed</c>: reseed an ordinary replay at its discontinuities. A capture ignores it.</summary>
    public bool Enabled { get; set; } = true;

    public ulong? DemoSeed { get; private set; }
    public ulong? CaptureSeed { get; private set; }

    /// <summary>The seed the streams were last given by this policy (null before any).</summary>
    public ulong? LastSeed { get; private set; }

    /// <summary>A replay of <paramref name="header"/>'s demo opened.</summary>
    public void BeginReplay(DemoHeaderInfo header)
    {
        DemoSeed = VisualSeed.ForDemo(header);
        CaptureSeed = null;
        if (Enabled)
            Reseed(VisualSeed.ForDiscontinuity(DemoSeed.Value, 0.0));
    }

    /// <summary>This replay is a capture render child rendering <paramref name="job"/>.</summary>
    public void BeginCapture(CaptureRenderJob job)
    {
        if (DemoSeed is not { } demo)
            throw new InvalidOperationException("BeginReplay first");
        CaptureSeed = VisualSeed.ForCapture(demo, job);
    }

    /// <summary>The capture drive performed its seek (<see cref="CaptureDrivePlan.SeekedThisStep"/>).</summary>
    public void CaptureSeeked()
    {
        if (CaptureSeed is { } seed)
            Reseed(seed);
    }

    /// <summary>The viewer applied <paramref name="discontinuity"/> (after its transient clear).</summary>
    public void Discontinuity(in ReplayDiscontinuity discontinuity)
    {
        if (CaptureSeed is { } capture)
            Reseed(VisualSeed.ForDiscontinuity(capture, discontinuity.ToSeconds));
        else if (Enabled && DemoSeed is { } demo)
            Reseed(VisualSeed.ForDiscontinuity(demo, discontinuity.ToSeconds));
    }

    /// <summary>The replay ended: back to entropy.</summary>
    public void EndReplay()
    {
        DemoSeed = null;
        CaptureSeed = null;
        LastSeed = null;
        _set.Unseed();
    }

    private void Reseed(ulong seed)
    {
        LastSeed = seed;
        _set.Reseed(seed);
    }
}

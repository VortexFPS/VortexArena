using System;
using System.IO;
using System.Security.Cryptography;
using VortexArena.Net.Demo;
using Xunit;

namespace VortexArena.Tests.Relay;

/// <summary>
/// [T80 F2] The streaming split (DemoFrameEncoder + the container writer) must not change one byte of a <c>.xgd</c>. The
/// round-trip tests prove the file still READS the same; this proves it is still WRITTEN the same, against bytes the
/// recorder produced before the split, so a slip that changed the encoder and the recorder together (field order, the
/// state re-emit order after a keyframe, the view-angle full set) cannot pass.
/// </summary>
public class DemoGoldenBytesTests
{
    /// <summary><see cref="DemoGoldenScript"/> recorded by DemoRecorder at commit 972371b8 (before the split), with a 1 s
    /// keyframe interval: its length and SHA-256.</summary>
    private const int GoldenLength = 37179;
    private const string GoldenSha256 = "DF28F9372D1B5EFB5C54C7E09171A5BC533C5B5DF44E87E841B767AF66741F93";

    [Fact]
    public void The_Recorder_Writes_The_Same_Bytes_As_Before_The_Streaming_Split()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vx-golden-{Guid.NewGuid():N}.xgd");
        try
        {
            DemoRecorder rec = DemoRecorder.CreateFile(path, DemoGoldenScript.Header(), 1f);
            DemoGoldenScript.Run(rec);
            rec.Stop();
            byte[] bytes = File.ReadAllBytes(path);
            // [match events, 2026-12-21] The one intended change since the golden: the trailer gained a fourth section,
            // the match-event index (empty here: the script raises no match events). So the file must be the golden
            // bytes with the section count 3 -> 4 and exactly that empty section appended, and nothing else moved.
            byte[] emptyEventsSection = { 4, 0, 4, 0, 0, 0, 0, 0, 0, 0 }; // u16 id 4, u32 length 4, u32 count 0
            Assert.Equal(GoldenLength + emptyEventsSection.Length, bytes.Length);
            Assert.Equal(emptyEventsSection, bytes[^emptyEventsSection.Length..]);
            byte[] old = bytes[..GoldenLength];
            int count = LastIndexOf(old, BitConverter.GetBytes(DemoFormat.TrailerMagic)) + 4;
            Assert.Equal(4, old[count]);
            old[count] = 3;
            Assert.Equal(GoldenSha256, Convert.ToHexString(SHA256.HashData(old)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static int LastIndexOf(byte[] hay, byte[] needle)
    {
        for (int i = hay.Length - needle.Length; i >= 0; i--)
            if (hay.AsSpan(i, needle.Length).SequenceEqual(needle))
                return i;
        return -1;
    }
}

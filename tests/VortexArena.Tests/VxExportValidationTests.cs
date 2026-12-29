using System;
using System.IO;
using Vx.Commands;
using Xunit;

namespace VortexArena.Tests;

public sealed class VxExportValidationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vx-export-val-{Guid.NewGuid():N}");

    public VxExportValidationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string WriteCompleteBinary(string name, DateTime utcTime)
    {
        string path = Path.Combine(_dir, name);
        byte[] bytes = new byte[16];
        bytes[12] = (byte)'G';
        bytes[13] = (byte)'D';
        bytes[14] = (byte)'P';
        bytes[15] = (byte)'C';
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, utcTime);
        return path;
    }

    [Fact]
    public void ValidateExportRun_FailsWhenTimedOutOverStaleBinary()
    {
        string exe = WriteCompleteBinary("VortexArena.exe", new DateTime(2026, 12, 28, 20, 53, 0, DateTimeKind.Utc));
        var before = Wrappers.CaptureExportSnapshot(exe);

        var result = Wrappers.ValidateExportRun(
            exe, "dist/windows-client/VortexArena.exe", "windows-client", before,
            sawSavepackStart: true, sawSavepackDone: false, timedOut: true, settleTimedOut: false,
            isComplete: static (_, _) => true);

        Assert.False(result.Ok);
        Assert.Contains("timed out", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateExportRun_FailsWhenSavepackAbortedMidPack()
    {
        string exe = WriteCompleteBinary("VortexArena.exe", new DateTime(2026, 12, 28, 20, 53, 0, DateTimeKind.Utc));
        var before = Wrappers.CaptureExportSnapshot(exe);

        var result = Wrappers.ValidateExportRun(
            exe, "dist/windows-client/VortexArena.exe", "windows-client", before,
            sawSavepackStart: true, sawSavepackDone: false, timedOut: false, settleTimedOut: false,
            isComplete: static (_, _) => true);

        Assert.False(result.Ok);
        Assert.Contains("savepack", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateExportRun_FailsWhenLeftoverTmpRemains()
    {
        DateTime oldTime = new(2026, 12, 28, 20, 53, 0, DateTimeKind.Utc);
        string exe = WriteCompleteBinary("VortexArena.exe", oldTime);
        var before = Wrappers.CaptureExportSnapshot(exe);
        File.SetLastWriteTimeUtc(exe, oldTime.AddMinutes(5));
        File.WriteAllBytes(Path.Combine(_dir, "VortexArena.tmp"), new byte[32]);

        var result = Wrappers.ValidateExportRun(
            exe, "dist/windows-client/VortexArena.exe", "windows-client", before,
            sawSavepackStart: true, sawSavepackDone: true, timedOut: false, settleTimedOut: false,
            isComplete: static (_, _) => true);

        Assert.False(result.Ok);
        Assert.Contains("VortexArena.tmp", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateExportRun_FailsWhenExistingBinaryTimestampUnchanged()
    {
        DateTime oldTime = new(2026, 12, 28, 20, 53, 0, DateTimeKind.Utc);
        string exe = WriteCompleteBinary("VortexArena.exe", oldTime);
        var before = Wrappers.CaptureExportSnapshot(exe);

        var result = Wrappers.ValidateExportRun(
            exe, "dist/windows-client/VortexArena.exe", "windows-client", before,
            sawSavepackStart: true, sawSavepackDone: true, timedOut: false, settleTimedOut: false,
            isComplete: static (_, _) => true);

        Assert.False(result.Ok);
        Assert.Contains("NOT updated", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateExportRun_SucceedsWhenArtifactIsFreshAndComplete()
    {
        DateTime oldTime = new(2026, 12, 28, 20, 53, 0, DateTimeKind.Utc);
        string exe = WriteCompleteBinary("VortexArena.exe", oldTime);
        var before = Wrappers.CaptureExportSnapshot(exe);
        File.SetLastWriteTimeUtc(exe, oldTime.AddSeconds(30));

        var result = Wrappers.ValidateExportRun(
            exe, "dist/windows-client/VortexArena.exe", "windows-client", before,
            sawSavepackStart: true, sawSavepackDone: true, timedOut: false, settleTimedOut: false,
            isComplete: static (_, _) => true);

        Assert.True(result.Ok, result.ErrorMessage);
    }

    [Fact]
    public void CleanLeftoverTempFiles_RemovesOnlyTmpFiles()
    {
        string exe = WriteCompleteBinary("VortexArena.exe", DateTime.UtcNow);
        string tmp = Path.Combine(_dir, "VortexArena.tmp");
        File.WriteAllBytes(tmp, new byte[16]);

        Wrappers.CleanLeftoverTempFiles(_dir);

        Assert.False(File.Exists(tmp));
        Assert.True(File.Exists(exe));
    }
}

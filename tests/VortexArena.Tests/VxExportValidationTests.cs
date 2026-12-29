using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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

    [Fact]
    public void Presets_IncludeAllDedicatedServerPresets()
    {
        var shipping = Wrappers.Presets.ToDictionary(p => p.Preset, p => p.Out, StringComparer.Ordinal);

        Assert.Equal("dist/windows-dedicated/vortexarena-dedicated.exe", shipping["windows-dedicated"]);
        Assert.Equal("dist/linux-dedicated-arm64/vortexarena-dedicated.arm64", shipping["linux-dedicated-arm64"]);
        Assert.Equal("dist/linux-dedicated/vortexarena-dedicated.x86_64", shipping["linux-dedicated"]);
    }

    [Fact]
    public void AllPresets_MatchesExportPresetsCfgAndEngineLock()
    {
        string cfgPath = Path.Combine(TestPaths.RepoRoot, "export_presets.cfg");
        var cfgPresets = new Dictionary<string, string>(StringComparer.Ordinal);
        string? currentName = null;
        string? currentPath = null;
        bool inPresetHeader = false;

        foreach (string rawLine in File.ReadAllLines(cfgPath))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("[preset.", StringComparison.Ordinal))
            {
                if (inPresetHeader && currentName is not null && currentPath is not null)
                    cfgPresets[currentName] = currentPath;
                inPresetHeader = !line.Contains(".options", StringComparison.Ordinal);
                currentName = null;
                currentPath = null;
                continue;
            }
            if (!inPresetHeader) continue;
            if (line.StartsWith("name=\"", StringComparison.Ordinal) && line.EndsWith('"'))
                currentName = line[6..^1];
            else if (line.StartsWith("export_path=\"", StringComparison.Ordinal) && line.EndsWith('"'))
                currentPath = line[13..^1];
        }
        if (inPresetHeader && currentName is not null && currentPath is not null)
            cfgPresets[currentName] = currentPath;

        var vxAll = Wrappers.AllPresets.ToDictionary(p => p.Preset, p => p.Out, StringComparer.Ordinal);
        Assert.Equal(cfgPresets.Count, vxAll.Count);
        foreach ((string preset, string expectedOut) in cfgPresets)
        {
            Assert.True(vxAll.TryGetValue(preset, out string? actualOut),
                $"Preset '{preset}' from export_presets.cfg is missing from Wrappers.AllPresets.");
            Assert.Equal(expectedOut, actualOut);
        }

        string lockPath = Path.Combine(TestPaths.RepoRoot, "tools", "engine-patches", "engine.lock.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(lockPath));
        var pinnedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty plat in doc.RootElement.GetProperty("template").GetProperty("platforms").EnumerateObject())
            foreach (JsonElement p in plat.Value.GetProperty("presets").EnumerateArray())
                pinnedNames.Add(p.GetString()!);

        var vxShipping = Wrappers.Presets.Select(p => p.Preset).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(pinnedNames, vxShipping);

        var localNames = doc.RootElement.GetProperty("local_build_presets").EnumerateObject()
            .Select(p => p.Name)
            .Where(n => !n.StartsWith('$'))
            .ToHashSet(StringComparer.Ordinal);
        var vxLocal = Wrappers.LocalBuildPresets.Select(p => p.Preset).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(localNames, vxLocal);
    }

    [Fact]
    public void AudioPlaybackWrappers_DisposedAtCallAndShutdownSites()
    {
        string dpAudio = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "audio", "DpAudio.cs"));
        int stopDirectAt = dpAudio.IndexOf("private void StopDirect()", StringComparison.Ordinal);
        Assert.True(stopDirectAt >= 0);
        string stopDirectBody = dpAudio[stopDirectAt..Math.Min(dpAudio.Length, stopDirectAt + 900)];
        Assert.Contains("playback.Owner = null;", stopDirectBody, StringComparison.Ordinal);
        Assert.Contains("playback.Dispose();", stopDirectBody, StringComparison.Ordinal);

        string menuSounds = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "menu", "framework", "MenuSounds.cs"));
        Assert.Contains("using var playback = _player.GetStreamPlayback()", menuSounds, StringComparison.Ordinal);

        string wheelOverlay = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "hud", "WeaponWheelOverlay.cs"));
        Assert.Contains("using var playback = _soundPlayer.GetStreamPlayback()", wheelOverlay, StringComparison.Ordinal);
    }
}

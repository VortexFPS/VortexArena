using System;
using System.IO;
using VortexArena.Legacy;
using Xunit;

namespace VortexArena.Tests;

public sealed class LegacyDataResolverTests : IDisposable
{
    private readonly string _root;

    public LegacyDataResolverTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "va-legacy-data-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string MakeDataDir(string name, bool withMenuDat = false, bool withProgsDat = false)
    {
        string dir = Path.Combine(_root, name);
        string core = Path.Combine(dir, "core.pk3dir");
        Directory.CreateDirectory(core);
        File.WriteAllText(Path.Combine(core, "default.cfg"), "exec xonotic-common.cfg\n");
        File.WriteAllText(Path.Combine(core, "xonotic-client.cfg"), "// client\n");
        if (withMenuDat) File.WriteAllBytes(Path.Combine(core, "menu.dat"), new byte[] { 1, 2, 3, 4 });
        if (withProgsDat) File.WriteAllBytes(Path.Combine(core, "progs.dat"), new byte[] { 1, 2, 3, 4 });
        return dir;
    }

    [Fact]
    public void FallsBackToBundledDataByDefaultForServerJoins()
    {
        string bundled = MakeDataDir("bundled", withMenuDat: false, withProgsDat: false);

        bool ok = LegacyDataResolver.TryResolve(
            configured: "",
            installedCandidates: new[] { Path.Combine(_root, "missing-xonotic", "data") },
            bundledDataDir: bundled,
            requiredFile: null,
            setupHint: "hint",
            out string directory,
            out string problem);

        Assert.True(ok, problem);
        Assert.Equal(Path.GetFullPath(bundled), directory);
    }

    [Fact]
    public void PrefersInstalledXonoticDataOverBundledWhenAvailable()
    {
        string installed = MakeDataDir("installed", withMenuDat: true, withProgsDat: true);
        string bundled = MakeDataDir("bundled", withMenuDat: false, withProgsDat: false);

        bool ok = LegacyDataResolver.TryResolve(
            configured: "",
            installedCandidates: new[] { installed },
            bundledDataDir: bundled,
            requiredFile: null,
            setupHint: "hint",
            out string directory,
            out string problem);

        Assert.True(ok, problem);
        Assert.Equal(Path.GetFullPath(installed), directory);
    }

    [Fact]
    public void ExplicitConfigurationAlwaysWins()
    {
        string explicitDir = MakeDataDir("explicit");
        string installed = MakeDataDir("installed", withMenuDat: true);
        string bundled = MakeDataDir("bundled");

        bool ok = LegacyDataResolver.TryResolve(
            configured: explicitDir,
            installedCandidates: new[] { installed },
            bundledDataDir: bundled,
            requiredFile: null,
            setupHint: "hint",
            out string directory,
            out string problem);

        Assert.True(ok, problem);
        Assert.Equal(Path.GetFullPath(explicitDir), directory);
    }

    [Fact]
    public void MissingExplicitPathReportsErrorWithoutFallingBack()
    {
        string bundled = MakeDataDir("bundled");
        string missing = Path.Combine(_root, "does-not-exist");

        bool ok = LegacyDataResolver.TryResolve(
            configured: missing,
            installedCandidates: Array.Empty<string>(),
            bundledDataDir: bundled,
            requiredFile: null,
            setupHint: "hint",
            out _,
            out string problem);

        Assert.False(ok);
        Assert.Contains("does not exist", problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RequiredProgramEnforcesMenuOrProgsDat()
    {
        string bundled = MakeDataDir("bundled", withMenuDat: false, withProgsDat: false);

        bool menuOk = LegacyDataResolver.TryResolve(
            configured: "",
            installedCandidates: Array.Empty<string>(),
            bundledDataDir: bundled,
            requiredFile: "menu.dat",
            setupHint: "hint",
            out _,
            out string menuProblem);

        Assert.False(menuOk);
        Assert.Contains("menu.dat", menuProblem, StringComparison.Ordinal);

        string installedWithProgs = MakeDataDir("installed-progs", withMenuDat: false, withProgsDat: true);
        bool progsOk = LegacyDataResolver.TryResolve(
            configured: "",
            installedCandidates: new[] { installedWithProgs },
            bundledDataDir: bundled,
            requiredFile: "progs.dat",
            setupHint: "hint",
            out string progsDir,
            out string progsProblem);

        Assert.True(progsOk, progsProblem);
        Assert.Equal(Path.GetFullPath(installedWithProgs), progsDir);
    }

    [Fact]
    public void RepoBundledDataResolvesOutOfTheBox()
    {
        string repoData = Path.Combine(TestPaths.RepoRoot, "data");
        if (!Directory.Exists(repoData))
            return;

        bool ok = LegacyDataResolver.TryResolve(
            configured: "",
            installedCandidates: Array.Empty<string>(),
            bundledDataDir: repoData,
            requiredFile: null,
            setupHint: "hint",
            out string directory,
            out string problem);

        Assert.True(ok, problem);
        Assert.Equal(Path.GetFullPath(repoData), directory);
    }
}

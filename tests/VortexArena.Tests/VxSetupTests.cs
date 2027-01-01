using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Vx;
using Vx.Commands;
using Xunit;

namespace VortexArena.Tests;

public sealed class VxSetupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vx-setup-tests-{Guid.NewGuid():N}");

    public VxSetupTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---- macOS ditto vs ZipFile extraction --------------------------------------------------------------

    [Fact]
    public void ExtractGodotArchive_OnMacOs_InvokesDittoWithExactArgsAndNeverCallsZipFile()
    {
        string zipPath = Path.Combine(_dir, "Godot_v4.6.3-stable_mono_macos.universal.zip");
        string stagingDir = Path.Combine(_dir, ".unpack");
        string? invokedExe = null;
        string[]? invokedArgs = null;
        bool zipCalled = false;

        Setup.ArchiveExtractResult result = Setup.ExtractGodotArchive(
            zipPath,
            stagingDir,
            isMacOs: true,
            fileExists: p => p == Setup.MacOsDittoPath,
            runProcess: (exe, args) =>
            {
                invokedExe = exe;
                invokedArgs = args;
                return (0, "", "");
            },
            extractZip: (_, _) =>
            {
                zipCalled = true;
                throw new InvalidOperationException("ZipFile fallback must never run on macOS.");
            });

        Assert.True(result.Ok, result.ErrorMessage);
        Assert.Equal("/usr/bin/ditto", invokedExe);
        Assert.Equal(["-x", "-k", zipPath, stagingDir], invokedArgs);
        Assert.False(zipCalled);
    }

    [Fact]
    public void ExtractGodotArchive_OnMacOs_FailsLoudlyWhenDittoMissing_WithoutZipFallback()
    {
        string zipPath = Path.Combine(_dir, "Godot_v4.6.3-stable_mono_macos.universal.zip");
        string stagingDir = Path.Combine(_dir, ".unpack");
        bool processCalled = false;
        bool zipCalled = false;

        Setup.ArchiveExtractResult result = Setup.ExtractGodotArchive(
            zipPath,
            stagingDir,
            isMacOs: true,
            fileExists: _ => false,
            runProcess: (_, _) =>
            {
                processCalled = true;
                return (0, "", "");
            },
            extractZip: (_, _) =>
            {
                zipCalled = true;
            });

        Assert.False(result.Ok);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("ditto", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/usr/bin/ditto", result.ErrorMessage, StringComparison.Ordinal);
        Assert.False(processCalled);
        Assert.False(zipCalled);
    }

    [Fact]
    public void ExtractGodotArchive_OnMacOs_FailsLoudlyWhenDittoExitsNonZero_WithoutZipFallback()
    {
        string zipPath = Path.Combine(_dir, "Godot_v4.6.3-stable_mono_macos.universal.zip");
        string stagingDir = Path.Combine(_dir, ".unpack");
        bool zipCalled = false;

        Setup.ArchiveExtractResult result = Setup.ExtractGodotArchive(
            zipPath,
            stagingDir,
            isMacOs: true,
            fileExists: p => p == Setup.MacOsDittoPath,
            runProcess: (_, _) => (1, "", "ditto: Couldn't read PKZip signature"),
            extractZip: (_, _) =>
            {
                zipCalled = true;
            });

        Assert.False(result.Ok);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("ditto", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Couldn't read PKZip signature", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("exit 1", result.ErrorMessage, StringComparison.Ordinal);
        Assert.False(zipCalled);
    }

    [Fact]
    public void ExtractGodotArchive_OnNonMacOs_UsesZipFileAndDoesNotInvokeDitto()
    {
        string zipPath = Path.Combine(_dir, "Godot_v4.6.3-stable_mono_linux_x86_64.zip");
        string stagingDir = Path.Combine(_dir, ".unpack");
        (string Src, string Dst)? extracted = null;

        Setup.ArchiveExtractResult result = Setup.ExtractGodotArchive(
            zipPath,
            stagingDir,
            isMacOs: false,
            fileExists: _ => throw new InvalidOperationException("Should not probe /usr/bin/ditto on non-macOS."),
            runProcess: (_, _) => throw new InvalidOperationException("Should not invoke ditto on non-macOS."),
            extractZip: (src, dst) => extracted = (src, dst));

        Assert.True(result.Ok, result.ErrorMessage);
        Assert.Equal((zipPath, stagingDir), extracted);
    }

    [Fact]
    public void ExtractGodotArchive_OnNonMacOs_UnpacksRealZipArchive()
    {
        string srcDir = Path.Combine(_dir, "src");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "marker.txt"), "godot-mono");
        string zipPath = Path.Combine(_dir, "archive.zip");
        ZipFile.CreateFromDirectory(srcDir, zipPath);
        string stagingDir = Path.Combine(_dir, "out");

        Setup.ArchiveExtractResult result = Setup.ExtractGodotArchive(zipPath, stagingDir, isMacOs: false);

        Assert.True(result.Ok, result.ErrorMessage);
        Assert.Equal("godot-mono", File.ReadAllText(Path.Combine(stagingDir, "marker.txt")));
    }

    // ---- launcher profile & --editor-only plan selection ------------------------------------------------

    [Fact]
    public void LauncherProfile_IsEditorOnlyAndUnattended()
    {
        Setup.Profile? launcher = Setup.FindProfile("launcher");

        Assert.NotNull(launcher);
        Assert.True(launcher.Godot);
        Assert.False(launcher.Maps);
        Assert.False(launcher.Templates);
        Assert.False(launcher.CheckSystemDeps);
        Assert.False(launcher.MayPrompt);
        Assert.False(launcher.MaySystemInstall);
    }

    [Fact]
    public void BuildPlan_LauncherProfile_WhenGodotMissing_OnlyInstallsPinnedGodotEditor()
    {
        Setup.Profile launcher = Setup.FindProfile("launcher")!;

        Setup.SetupPlan plan = Setup.BuildPlan(
            launcher,
            editorOnly: false,
            installDeps: false,
            dotnetPresent: false,
            missingSystemDeps: ["python3", "git", "curl", "unzip"],
            godotPresent: false,
            mapsIncomplete: true,
            templatesPresent: false,
            godotVersion: "4.6.3");

        Assert.Single(plan.Steps);
        Assert.Equal(Setup.PlanStepKind.InstallGodot, plan.Steps[0].Kind);
        Assert.Empty(plan.ManualItems);
    }

    [Fact]
    public void BuildPlan_LauncherProfile_WhenGodotAlreadyOnPath_SucceedsEvenIfOptionalToolsMissing()
    {
        Setup.Profile launcher = Setup.FindProfile("launcher")!;

        Setup.SetupPlan plan = Setup.BuildPlan(
            launcher,
            editorOnly: false,
            installDeps: false,
            dotnetPresent: false,
            missingSystemDeps: ["python3", "git", "curl", "unzip"],
            godotPresent: true,
            mapsIncomplete: true,
            templatesPresent: false,
            godotVersion: "4.6.3");

        Assert.Empty(plan.Steps);
        Assert.Empty(plan.ManualItems);
        Assert.Equal(0, plan.EmptyPlanExitCode);
    }

    [Theory]
    [InlineData("play")]
    [InlineData("dev")]
    [InlineData("server")]
    [InlineData("ci")]
    [InlineData("launcher")]
    public void BuildPlan_EditorOnlyFlag_OverridesAnyProfileToEditorOnly(string profileName)
    {
        Setup.Profile profile = Setup.FindProfile(profileName)!;

        Setup.SetupPlan missingGodot = Setup.BuildPlan(
            profile,
            editorOnly: true,
            installDeps: true,
            dotnetPresent: false,
            missingSystemDeps: ["python3", "curl", "unzip"],
            godotPresent: false,
            mapsIncomplete: true,
            templatesPresent: false,
            godotVersion: "4.6.3");

        Assert.Single(missingGodot.Steps);
        Assert.Equal(Setup.PlanStepKind.InstallGodot, missingGodot.Steps[0].Kind);
        Assert.Empty(missingGodot.ManualItems);

        Setup.SetupPlan alreadyInstalled = Setup.BuildPlan(
            profile,
            editorOnly: true,
            installDeps: false,
            dotnetPresent: false,
            missingSystemDeps: ["python3", "curl", "unzip"],
            godotPresent: true,
            mapsIncomplete: true,
            templatesPresent: false,
            godotVersion: "4.6.3");

        Assert.Empty(alreadyInstalled.Steps);
        Assert.Empty(alreadyInstalled.ManualItems);
        Assert.Equal(0, alreadyInstalled.EmptyPlanExitCode);
    }

    [Fact]
    public void BuildPlan_DevProfileWithoutEditorOnly_RetainsFullScopeAndManualDepChecks()
    {
        Setup.Profile dev = Setup.FindProfile("dev")!;

        Setup.SetupPlan plan = Setup.BuildPlan(
            dev,
            editorOnly: false,
            installDeps: false,
            dotnetPresent: true,
            missingSystemDeps: ["curl", "unzip"],
            godotPresent: false,
            mapsIncomplete: true,
            templatesPresent: false,
            godotVersion: "4.6.3",
            detectedPackageManager: null,
            depAdvice: d => $"install {d}");

        Assert.Equal(
            [Setup.PlanStepKind.InstallGodot, Setup.PlanStepKind.FetchMaps, Setup.PlanStepKind.FetchTemplates],
            plan.Steps.Select(s => s.Kind).ToArray());
        Assert.Equal(["install curl", "install unzip"], plan.ManualItems);

        Setup.SetupPlan onlyManualLeft = Setup.BuildPlan(
            dev,
            editorOnly: false,
            installDeps: false,
            dotnetPresent: true,
            missingSystemDeps: ["curl"],
            godotPresent: true,
            mapsIncomplete: false,
            templatesPresent: true,
            godotVersion: "4.6.3",
            detectedPackageManager: null,
            depAdvice: d => $"install {d}");

        Assert.Empty(onlyManualLeft.Steps);
        Assert.Single(onlyManualLeft.ManualItems);
        Assert.Equal(1, onlyManualLeft.EmptyPlanExitCode);
    }

    [Fact]
    public void SetupHelp_DocumentsLauncherEditorOnlyAndEditorOnlyFlag()
    {
        using var sw = new StringWriter();
        Setup.PrintUsage(sw);
        string text = sw.ToString();

        Assert.Contains("--editor-only", text, StringComparison.Ordinal);
        Assert.Contains("launcher", text, StringComparison.Ordinal);
        Assert.Contains("pinned Godot editor only", text, StringComparison.Ordinal);
        Assert.Equal(0, Setup.Run(["--help"], json: false));
    }

    [Fact]
    public void ValueOf_SupportsBothSpaceSeparatedAndEqualsForms()
    {
        Assert.Equal("launcher", Setup.ValueOf(["--profile", "launcher", "--yes"], "--profile"));
        Assert.Equal("launcher", Setup.ValueOf(["--profile=launcher", "--yes"], "--profile"));
        Assert.Null(Setup.ValueOf(["--yes"], "--profile"));
    }
}

using System;
using System.IO;
using System.Linq;
using VortexArena.Legacy;
using Xunit;

namespace VortexArena.Tests.Legacy;

public class LegacyDataDiscoveryTests
{
    private sealed class TempInstall : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "vortex-xonotic-discovery-" + Guid.NewGuid().ToString("N"));
        public TempInstall() => Directory.CreateDirectory(Root);
        public string Data(string name)
        {
            string path = Path.Combine(Root, name, "data");
            Directory.CreateDirectory(path);
            return path;
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    [Fact]
    public void FindsTheFirstValidPackInsteadOfAnUnrelatedDataDirectory()
    {
        using var temp = new TempInstall();
        string unrelated = temp.Data("unrelated");
        File.WriteAllText(Path.Combine(unrelated, "stuff.pk3"), "other game");
        string xonotic = temp.Data("Xonotic");
        File.WriteAllText(Path.Combine(xonotic, "xonotic-data-2026.pk3"), "pack");

        Assert.Equal(xonotic, LegacyDataDiscovery.FindFirstValid(new[] { unrelated, xonotic }));
    }

    [Fact]
    public void AcceptsACheckedOutXonoticDataPk3dir()
    {
        using var temp = new TempInstall();
        string xonotic = temp.Data("xonotic-checkout");
        Directory.CreateDirectory(Path.Combine(xonotic, "xonotic-data.pk3dir"));

        Assert.Equal(xonotic, LegacyDataDiscovery.FindFirstValid(new[] { xonotic }));
    }

    [Fact]
    public void AcceptsALooseDataTreeOnlyWithBothConfigurationFiles()
    {
        using var temp = new TempInstall();
        string xonotic = temp.Data("loose-data");
        File.WriteAllText(Path.Combine(xonotic, "default.cfg"), "");
        Assert.Null(LegacyDataDiscovery.FindFirstValid(new[] { xonotic }));

        File.WriteAllText(Path.Combine(xonotic, "xonotic-client.cfg"), "");
        Assert.Equal(xonotic, LegacyDataDiscovery.FindFirstValid(new[] { xonotic }));
    }

    [Fact]
    public void CandidatesPutEnvironmentOverrideBeforeCommonDirectories()
    {
        string[] candidates = LegacyDataDiscovery.StandardLocations(
            "/home/test", "/work", "/app", "", "", "/custom/xonotic/data").ToArray();

        Assert.Equal("/custom/xonotic/data", candidates[0]);
        Assert.Contains(Path.Combine("/home/test", "Xonotic/data"), candidates);
        Assert.Contains(Path.Combine("/home/test", "Games/Xonotic/data"), candidates);
        Assert.Contains(Path.Combine("/work", "Xonotic", "data"), candidates);
    }

    [Fact]
    public void IgnoresMissingAndInvalidCandidates()
    {
        using var temp = new TempInstall();
        string xonotic = temp.Data("Xonotic");
        File.WriteAllText(Path.Combine(xonotic, "xonotic-a.pk3"), "pack");

        Assert.Equal(xonotic, LegacyDataDiscovery.FindFirstValid(
            new[] { "", "\0invalid", Path.Combine(temp.Root, "absent"), xonotic }));
    }
}

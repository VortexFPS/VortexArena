using System;
using System.IO;
using System.Linq;
using Xunit;
using Xunit.Sdk;

namespace VortexArena.Tests;

/// <summary>
/// A test that reads the named maps. It is skipped, by name, in a checkout that holds other maps but not these. With
/// no maps at all it runs, and checks what it can without them.
/// </summary>
[XunitTestCaseDiscoverer("Xunit.Sdk.FactDiscoverer", "xunit.execution.{Platform}")]
public sealed class NeedsMapsFactAttribute(params string[] maps) : FactAttribute
{
    public override string? Skip { get => base.Skip ?? NeedsMaps.Missing(maps); set => base.Skip = value; }
}

/// <inheritdoc cref="NeedsMapsFactAttribute"/>
[XunitTestCaseDiscoverer("Xunit.Sdk.TheoryDiscoverer", "xunit.execution.{Platform}")]
public sealed class NeedsMapsTheoryAttribute(params string[] maps) : TheoryAttribute
{
    public override string? Skip { get => base.Skip ?? NeedsMaps.Missing(maps); set => base.Skip = value; }
}

internal static class NeedsMaps
{
    public static string? Missing(string[] maps) => Missing(maps, TestPaths.Maps, Path.Combine(TestPaths.Data, "maps"));

    /// <summary>Why a test that needs <paramref name="maps"/> cannot run on this content, or null when it can.</summary>
    public static string? Missing(string[] maps, TestPaths.MapContent content, string folder)
    {
        if (content != TestPaths.MapContent.Partial)
            return null;
        string[] missing = maps.Where(map => !File.Exists(Path.Combine(folder, map + ".pk3"))).ToArray();
        return missing.Length == 0 ? null
            : $"needs the map {string.Join(", ", missing)}: run tools/data/fetch-maps.py";
    }
}

public class NeedsMapsTests
{
    [Fact]
    public void OnlyAPartialSetWithoutTheMapSkips()
    {
        string folder = Directory.CreateTempSubdirectory("va-needs-maps-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "stormkeep.pk3"), "");
            string[] both = ["stormkeep", "dance"];
            string? reason = NeedsMaps.Missing(both, TestPaths.MapContent.Partial, folder);
            Assert.Contains("dance", reason);
            Assert.DoesNotContain("stormkeep", reason);
            Assert.Null(NeedsMaps.Missing(["stormkeep"], TestPaths.MapContent.Partial, folder));
            Assert.Null(NeedsMaps.Missing(both, TestPaths.MapContent.None, folder));
            Assert.Null(NeedsMaps.Missing(both, TestPaths.MapContent.Full, folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

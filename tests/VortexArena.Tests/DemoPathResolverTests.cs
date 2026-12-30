using System;
using System.IO;
using VortexArena.Net.Demo;
using Xunit;

namespace VortexArena.Tests;

public class DemoPathResolverTests
{
    [Fact]
    public void ResolveUserRoot_UsesVortexUserDirWhenSet()
    {
        string overrideDir = Path.Combine(Path.GetTempPath(), "va-userdir-test");
        string fallbackDir = Path.Combine(Path.GetTempPath(), "godot-userdata-fallback");

        string root = DemoPathResolver.ResolveUserRoot($"  {overrideDir}  ", fallbackDir);

        Assert.Equal(Path.GetFullPath(overrideDir), root);
        Assert.Equal(Path.Combine(Path.GetFullPath(overrideDir), "demos"),
            DemoPathResolver.ResolveDemosDir(overrideDir, fallbackDir));
    }

    [Fact]
    public void ResolveUserRoot_FallsBackToGodotUserDataDirWhenUnsetOrBlank()
    {
        string fallbackDir = Path.Combine(Path.GetTempPath(), "godot-userdata-fallback");

        Assert.Equal(fallbackDir, DemoPathResolver.ResolveUserRoot(null, fallbackDir));
        Assert.Equal(fallbackDir, DemoPathResolver.ResolveUserRoot("   ", fallbackDir));
        Assert.Equal(Path.Combine(fallbackDir, "demos"),
            DemoPathResolver.ResolveDemosDir(null, fallbackDir));
    }

    [Fact]
    public void ResolveDemoPath_HonorsVortexUserDirStripsDemosPrefixAndAppendsExtension()
    {
        string overrideDir = Path.Combine(Path.GetTempPath(), "va-userdir-test");
        string fallbackDir = Path.Combine(Path.GetTempPath(), "godot-userdata-fallback");

        string autoPath = DemoPathResolver.ResolveDemoPath("demos/auto/2026-12-29_stormkeep", overrideDir, fallbackDir);
        string plainPath = DemoPathResolver.ResolveDemoPath("match1.xgd", overrideDir, fallbackDir);
        string rooted = Path.Combine(Path.GetTempPath(), "custom-match.xgd").Replace('\\', '/');

        Assert.Equal(Path.Combine(Path.GetFullPath(overrideDir), "demos", "auto/2026-12-29_stormkeep.xgd"), autoPath);
        Assert.Equal(Path.Combine(Path.GetFullPath(overrideDir), "demos", "match1.xgd"), plainPath);
        Assert.Equal(rooted, DemoPathResolver.ResolveDemoPath(rooted, overrideDir, fallbackDir));
    }
}

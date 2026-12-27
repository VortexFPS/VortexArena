using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VortexArena.Common;
using VortexArena.Common.Gameplay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Regression tests for Issue #45 (first-time Vortex zoom stutter): ensures every weapon scope reticle
/// (specifically Vortex's 2048x2048 <c>gfx/reticle_nex</c>), the generic <c>gfx/reticle_normal</c>, and
/// <c>gfx/blood</c> are enumerated for load-time prewarming and resolve to real shipped assets.
/// </summary>
public sealed class ReticlePrewarmTests
{
    public ReticlePrewarmTests()
    {
        GameRegistries.Bootstrap();
        GameInit.PrewarmCatalogs();
    }

    [Fact]
    public void CollectReticleTexturePaths_IncludesGenericAndVortexReticleWithoutDuplicates()
    {
        IReadOnlyList<string> paths = ReticleCatalog.CollectReticleTexturePaths();

        Assert.Contains(ReticleCatalog.GenericReticlePath, paths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("gfx/reticle_nex", paths, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(paths.Count, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Vortex itself must declare gfx/reticle_nex and default to ZoomOnSecondary=true.
        var vortex = Weapons.All.OfType<Vortex>().Single();
        Assert.Equal("gfx/reticle_nex", vortex.Reticle);
        Assert.True(vortex.ZoomOnSecondary);
    }

    [Fact]
    public void CollectOverlayPrewarmPaths_IncludesReticlesAndBloodOverlay()
    {
        IReadOnlyList<string> paths = ReticleCatalog.CollectOverlayPrewarmPaths();

        Assert.Contains("gfx/reticle_normal", paths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("gfx/reticle_nex", paths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("gfx/blood", paths, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(paths.Count, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void OverlayPrewarmAssets_ExistInShippedCoreDataWhenPresent()
    {
        // Locate repo root data/core.pk3dir relative to test binary output.
        string? dir = AppContext.BaseDirectory;
        string? coreDir = null;
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            string candidate = Path.Combine(dir, "data", "core.pk3dir");
            if (Directory.Exists(candidate))
            {
                coreDir = candidate;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        if (coreDir is null)
            return;

        string[] exts = { ".png", ".tga", ".jpg", ".dds" };
        foreach (string rel in ReticleCatalog.CollectOverlayPrewarmPaths())
        {
            string stem = Path.Combine(coreDir, rel.Replace('/', Path.DirectorySeparatorChar));
            bool exists = exts.Any(ext => File.Exists(stem + ext));
            Assert.True(exists, $"Prewarm overlay asset '{rel}' not found under {coreDir}");
        }
    }
}

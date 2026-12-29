using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Services;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

public class DeveloperSettingsCatalogTests
{
    [Fact]
    public void Catalog_HasAllFourSectionsAndValidUniqueCvarBindings()
    {
        IReadOnlyList<DevSettingBinding> bindings = DeveloperSettingsCatalog.Bindings;
        Assert.NotEmpty(bindings);

        var sections = new HashSet<string>(bindings.Select(b => b.Section), StringComparer.Ordinal);
        Assert.Contains(DeveloperSettingsCatalog.SectionFrameProfiler, sections);
        Assert.Contains(DeveloperSettingsCatalog.SectionHitchDetection, sections);
        Assert.Contains(DeveloperSettingsCatalog.SectionNetworkSim, sections);
        Assert.Contains(DeveloperSettingsCatalog.SectionConsole, sections);
        Assert.Contains(DeveloperSettingsCatalog.SectionScreenshotsAndDev, sections);

        var seenCvars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DevSettingBinding b in bindings)
        {
            Assert.False(string.IsNullOrWhiteSpace(b.Section));
            Assert.False(string.IsNullOrWhiteSpace(b.Label));
            Assert.False(string.IsNullOrWhiteSpace(b.CvarName));
            Assert.True(seenCvars.Add(b.CvarName), $"Duplicate Developer Settings binding for cvar '{b.CvarName}'.");

            if (b.Kind == DevSettingControlKind.Slide)
            {
                Assert.True(b.Max > b.Min, $"Slider '{b.CvarName}' must have Max > Min.");
                Assert.True(b.Step > 0f, $"Slider '{b.CvarName}' must have Step > 0.");
            }
        }
    }

    [Fact]
    public void Catalog_AllOwnedDeveloperCvarsRegisterCleanly()
    {
        var cvars = new CvarService();
        HitchProfilerCvars.RegisterDefaults(cvars);
        NetLagCvars.RegisterDefaults(cvars);
        ScreenshotComments.RegisterDefaults(cvars);

        // Engine/client cvars registered by ClientSettings at boot.
        cvars.Register("showfps", "0", CvarFlags.Save);
        cvars.Register("showping", "0", CvarFlags.Save);
        cvars.Register("showposition", "0", CvarFlags.Save);
        cvars.Register("shownetgraph", "0", CvarFlags.Save);
        cvars.Register("cl_movement_hitch_hold", "1");
        cvars.Register("net_input_trace", "0");
        cvars.Register("cl_netfps", "64", CvarFlags.Save);
        cvars.Register("cl_motion_trace", "0");
        cvars.Register("developer", "0");
        cvars.Register("r_debug_frustum_probe", "0");
        cvars.Register("con_autocomplete_drawer", "1", CvarFlags.Save);
        cvars.Register("con_timestamps", "0", CvarFlags.Save);
        cvars.Register("con_inspector", "0", CvarFlags.Save);
        cvars.Register("con_watchbar", "1", CvarFlags.Save);
        cvars.Register("scr_conlogo_alpha", "0.12", CvarFlags.Save);

        foreach (DevSettingBinding b in DeveloperSettingsCatalog.Bindings)
        {
            Assert.True(cvars.Has(b.CvarName), $"Developer Settings cvar '{b.CvarName}' is not registered.");
            if (b.Kind == DevSettingControlKind.Slide)
            {
                float val = cvars.GetFloat(b.CvarName);
                Assert.InRange(val, b.Min, b.Max);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Net.Camera;
using VortexArena.Net.Capture;
using Xunit;

namespace VortexArena.Tests;

public sealed partial class CaptureHardeningTests
{
    // ---------------------------------------------------------------------------------------------
    //  Camera tunables pinned onto the render child's command line
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Camera_Tunables_Cover_Every_Action_Cam_Cvar_And_The_Follow_And_View_Settings()
    {
        foreach (ActionCamSettings.CvarInfo cvar in ActionCamSettings.Cvars)
            Assert.Contains(cvar.Name, CaptureLaunch.CameraTunables);
        Assert.Contains("cl_camera_follow_grace", CaptureLaunch.CameraTunables); // never saved: only a pin carries it
        Assert.Contains("fov", CaptureLaunch.CameraTunables);
        Assert.DoesNotContain("cl_camera_director", CaptureLaunch.CameraTunables); // the capture pins its own director
        // The view settings that frame a followed player's view (review 2026-12-17): first/third person, smoothing, bob.
        foreach (string view in new[] { "chase_active", "cl_spectate_smoothangles", "cl_smoothviewheight", "cl_bob", "v_kicktime",
                                        "cl_followmodel", "cl_zoomfactor", "r_drawviewmodel" })
            Assert.Contains(view, CaptureLaunch.CameraTunables);
        Assert.Equal(CaptureLaunch.CameraTunables.Count, CaptureLaunch.CameraTunables.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(CaptureLaunch.CameraTunables.OrderBy(n => n, StringComparer.Ordinal), CaptureLaunch.CameraTunables);
    }

    [Fact]
    public void Camera_Pins_Carry_Only_Finite_Numbers_The_Session_Has()
    {
        var session = new Dictionary<string, string>
        {
            ["cl_actioncam_distance"] = " 180 ",
            ["cl_actioncam_fov"] = "nan",                 // not finite: left to the child's config
            ["cl_actioncam_height"] = "",                 // unset
            ["cl_actioncam_look_rate"] = "1; quit",       // not a number: never reaches a command line
            ["cl_camera_follow_grace"] = "0.75",
            ["fov"] = new string('9', CaptureLaunch.MaxPinValueLength + 1), // absurdly long
            ["cl_camera_director"] = "action",            // not a tunable
        };
        List<(string Name, string Value)> pins = CaptureLaunch.CameraTunablePins(n => session.TryGetValue(n, out string? v) ? v : null);
        Assert.Equal(new[] { ("cl_actioncam_distance", "180"), ("cl_camera_follow_grace", "0.75") }, pins);
    }

    [Fact]
    public void Camera_Pins_Replace_The_Parents_Own_Settings_Of_Them_And_Reach_The_Render_Child()
    {
        var pins = new List<(string, string)> { ("cl_actioncam_distance", "180"), ("fov", "110") };
        string[] parent =
        {
            "--cvar", "cl_actioncam_distance", "90", "--cvar", "r_glow", "1",
            "+set", "fov", "90", "+seta", "cl_actioncam_min_shot", "2", "+exec", "x.cfg",
        };
        List<string> runner = CaptureLaunch.RunnerArgs(parent, null, "/jobs.json", pins);
        string line = string.Join(' ', runner);
        Assert.DoesNotContain("cl_actioncam_distance 90", line);
        Assert.DoesNotContain("+set fov 90", line);           // a +set runs after boot and would undo the pin
        Assert.Contains("--cvar r_glow 1", line);
        Assert.Contains("+seta cl_actioncam_min_shot 2", line); // not pinned by the session: the parent's own stands
        Assert.Contains("--cvar cl_actioncam_distance 180", line);
        Assert.Contains("--cvar fov 110", line);
        Assert.DoesNotContain("+exec", line);

        // The runner hands its own command line to every render child: the pins survive that second hop, once each.
        List<string> child = CaptureLaunch.RenderChildArgs(runner, null, "/d.xgd", "/raw.avi", 60, default, "/job.json");
        string childLine = string.Join(' ', child);
        Assert.Contains("--cvar cl_actioncam_distance 180", childLine);
        Assert.Contains("--cvar fov 110", childLine);
        Assert.Single(AllIndexes(childLine, "cl_actioncam_distance"));
        Assert.DoesNotContain("--headless", childLine);
    }

    [Fact]
    public void Every_View_Tunable_Is_A_Cvar_The_Game_Reads()
    {
        // A name that nothing reads would only lengthen the command line; catch a typo or a rename.
        string src = string.Join("\n", new[] { "src", "game" }.SelectMany(d =>
            System.IO.Directory.EnumerateFiles(System.IO.Path.Combine(TestPaths.RepoRoot, d), "*.cs", System.IO.SearchOption.AllDirectories))
            .Where(f => !f.Replace('\\', '/').Contains("/obj/", StringComparison.Ordinal)
                        && !f.EndsWith("CaptureLaunch.cs", StringComparison.Ordinal))
            .Select(System.IO.File.ReadAllText));
        foreach (string name in CaptureLaunch.ViewTunables)
            Assert.True(src.Contains("\"" + name + "\"", StringComparison.Ordinal), $"{name} is pinned but nothing in src/ or game/ reads it");
    }

    [Fact]
    public void A_Third_Person_Preview_Pins_Chase_Active_On_The_Render_Child()
    {
        // The reviewer's case: `set chase_active 1` unsaved, then `capture run`. The child must render third person.
        var session = new Dictionary<string, string> { ["chase_active"] = "1", ["cl_spectate_smoothangles"] = "0" };
        List<(string Name, string Value)> pins = CaptureLaunch.CameraTunablePins(n => session.TryGetValue(n, out string? v) ? v : null);
        string child = string.Join(' ', CaptureLaunch.RenderChildArgs(CaptureLaunch.RunnerArgs(Array.Empty<string>(), null, "/j.json", pins),
            null, "/d.xgd", "/raw.avi", 60, default, "/job.json"));
        Assert.Contains("--cvar chase_active 1", child);
        Assert.Contains("--cvar cl_spectate_smoothangles 0", child);
    }

    [Fact]
    public void Without_Camera_Pins_The_Passthrough_Is_Unchanged()
    {
        string[] parent = { "--cvar", "fov", "90", "+set", "cl_actioncam_fov", "70", "--data", "/x" };
        Assert.Equal(CaptureLaunch.Passthrough(parent), CaptureLaunch.Passthrough(parent, Array.Empty<(string, string)>()));
        Assert.Equal(new[] { "--cvar", "fov", "90", "+set", "cl_actioncam_fov", "70", "--data", "/x" }, CaptureLaunch.Passthrough(parent));
    }
}

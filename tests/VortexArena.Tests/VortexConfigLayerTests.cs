using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VortexArena.Common.Config;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Proves the Vortex config layer (restructure D8, §11) actually takes effect.
///
/// These exist because the divergence they cover was already lost once, silently. The port shipped one
/// config difference — a physics preset — applied by hand-editing a copy of <c>physicsX.cfg</c> and
/// hand-editing <c>xonotic-server.cfg</c> to exec it. Re-pointing the content tree at a clean upstream
/// checkout reverted both. Nothing failed: the game ran stock physics while <c>ConfigLoader</c>'s own doc
/// comment and <c>planning/parity/cvar-diff-known.yaml</c> both went on describing it as running ours.
///
/// The layer makes that class of loss structurally harder — upstream does not own <c>vortex-*.cfg</c>, so
/// an upstream refresh cannot revert it. But "harder" is not "impossible", and the failure mode is still
/// a quiet one: a layer file that stops being exec'd, or a value that stops landing, looks exactly like
/// nothing. So assert the values, not the wiring.
/// </summary>
public class VortexConfigLayerTests
{
    private readonly ITestOutputHelper _out;
    public VortexConfigLayerTests(ITestOutputHelper o) => _out = o;

    private static readonly string Pk3Dir = TestPaths.CorePk3Dir;

    private static Func<string, string?> DiskReader => path =>
    {
        string full = Path.Combine(Pk3Dir, path);
        return File.Exists(full) ? File.ReadAllText(full) : null;
    };

    /// <summary>
    /// The layer's files are committed to the repo, not fetched, so unlike the map-dependent tests these
    /// have no legitimate reason to skip. Assert rather than return.
    /// </summary>
    private static void RequireCoreContent()
        => Assert.True(File.Exists(Path.Combine(Pk3Dir, "xonotic-server.cfg")),
            $"core content is missing from {Pk3Dir}. Unlike compiled maps, core .cfg files are COMMITTED — "
            + "if they are absent the checkout is broken, and skipping would hide that.");

    [Fact]
    public void Layer_Recovers_The_Lost_Physics_Divergence()
    {
        RequireCoreContent();
        var cvars = new CvarService();
        var interp = ConfigLoader.LoadServerConfig(cvars, DiskReader);

        // sv_step_upspeed_max was this layer's canary until playtest 2026-07-31 #71 set it back to -1: at 1
        // it capped the upward velocity carried through a step-up to 1 qu/s, which Xonotic never does (and it
        // was the port's only shipped physics value that differed from Xonotic). It now matches the
        // compiled-in default, so it can no longer prove the layer LOADED: -1 is what you get either way.
        Assert.Equal(730f, cvars.GetFloat("sv_gravity"));
        Assert.Equal(248f, cvars.GetFloat("sv_jumpvelocity"));
        Assert.Equal("0", cvars.GetString("sv_uphill_recovery"));
        Assert.Equal("500", cvars.GetString("sv_ramp_boost_max"));
        Assert.Equal(31f, cvars.GetFloat("sv_stepheight"));
        Assert.Equal(40f, cvars.GetFloat("sv_jump_stepheight"));
        Assert.Equal(56f, cvars.GetFloat("sv_ledge_climb_height"));
        Assert.Equal(-1f, cvars.GetFloat("sv_step_upspeed_max"));
        Assert.Equal(-1f, cvars.GetFloat("g_physics_bryan_step_upspeed_max"));

        // So the canary moves to the one value only this layer can produce: it restates
        // g_physics_clientselect_options with "warsow bryan" appended (a cvar assignment cannot append,
        // see vortex-physics.cfg). Upstream's list ends at "xdf". If the layer silently stopped loading,
        // this reverts to the upstream string — the exact class of failure that went unnoticed last time.
        string sets = cvars.GetString("g_physics_clientselect_options");
        Assert.Contains("bryan", sets);
        Assert.Contains("warsow", sets);

        _out.WriteLine($"chain: {interp.CvarsAssigned} cvars, {interp.FilesExecuted} files, "
                       + $"{interp.FilesMissing} missing");
    }

    /// <summary>
    /// The highest-value test here, because it guards a cost the layer approach genuinely has.
    ///
    /// A cvar assignment cannot append to a list, so <c>vortex-physics.cfg</c> restates
    /// <c>g_physics_clientselect_options</c> in full to add <c>warsow bryan</c>. That means if upstream
    /// ever adds a preset to its list, our restated string silently drops it — the new preset just never
    /// appears in the menu, with nothing to indicate why. So compare against upstream's own list rather
    /// than against a hardcoded expectation, and require ours to be a strict superset.
    /// </summary>
    [Fact]
    public void Restated_Physics_Preset_List_Keeps_Every_Upstream_Option()
    {
        RequireCoreContent();

        string[] upstream = PresetOptionsIn("physics.cfg");
        Assert.NotEmpty(upstream);

        var cvars = new CvarService();
        ConfigLoader.LoadServerConfig(cvars, DiskReader);
        string[] effective = cvars.GetString("g_physics_clientselect_options").Split(' ', StringSplitOptions.RemoveEmptyEntries);

        string[] dropped = upstream.Except(effective).ToArray();
        Assert.True(dropped.Length == 0,
            $"vortex-physics.cfg restates g_physics_clientselect_options and has DROPPED upstream "
            + $"preset(s): {string.Join(", ", dropped)}. Upstream's physics.cfg now lists "
            + $"[{string.Join(" ", upstream)}]. A cvar cannot append to a list, so the restated string in "
            + "vortex-physics.cfg has to be re-synced whenever upstream's changes — otherwise the preset "
            + "exists in the shipped data but is unreachable from the menu.");

        // And the additions are actually present, or the restatement achieved nothing.
        Assert.Contains("bryan", effective);
        Assert.Contains("warsow", effective);
        _out.WriteLine($"upstream {upstream.Length} options, effective {effective.Length}: "
                       + $"+[{string.Join(" ", effective.Except(upstream))}]");
    }

    private static string[] PresetOptionsIn(string cfg)
    {
        string path = Path.Combine(Pk3Dir, cfg);
        Assert.True(File.Exists(path), $"{cfg} is missing from {Pk3Dir}");
        foreach (string line in File.ReadAllLines(path))
        {
            string t = line.Trim();
            if (!t.StartsWith("set g_physics_clientselect_options", StringComparison.Ordinal))
                continue;
            int a = t.IndexOf('"'), b = t.LastIndexOf('"');
            if (a >= 0 && b > a)
                return t[(a + 1)..b].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }
        return Array.Empty<string>();
    }

    /// <summary>
    /// The video defaults moved out of C# (<c>MenuState</c> used to <c>_cvars.Set</c> them) into
    /// <c>vortex-client.cfg</c>. Nothing in the C# path sets them any more — deliberately, so there is one
    /// source of truth — which means if the layer stops loading, these silently revert to whatever
    /// <c>xonotic-client.cfg</c> ships and the "smoothest play" defaults are gone.
    /// </summary>
    [Fact]
    public void Layer_Supplies_The_Port_Video_Defaults()
    {
        RequireCoreContent();
        var cvars = new CvarService();
        // The client entry is what ships the values these override, so load it too rather than only the
        // server chain — this is the ordering the real boot uses.
        ConfigLoader.Load(cvars, DiskReader, "xonotic-client.cfg", ConfigLoader.VortexCommonEntry);

        Assert.Equal(2f, cvars.GetFloat("vid_fullscreen"));  // EXCLUSIVE fullscreen, not desktop-fullscreen
        Assert.Equal(0f, cvars.GetFloat("vid_vsync"));       // off; measured -0.5 ms/frame and better lows
    }

    /// <summary>
    /// Nades leave down the crosshair. Upstream biases them sideways twice — <c>g_nades_throw_offset</c>
    /// "0 -25 0" spawns 25qu to the thrower's left (mutators.cfg:198) while the throw velocity carries a
    /// rightward term — so this loads the REAL server chain, not the layer alone: mutators.cfg ships the
    /// upstream value and the point is that the layer's later <c>set</c> beats it. A layer that stopped
    /// loading would leave nades throwing crooked and nothing else would fail.
    /// </summary>
    /// <summary>
    /// The server runs 64 Hz -- Xonotic's SHIPPED default (xonotic-common.cfg sys_ticrate 0.015625, paired
    /// with cl_netfps 64), which is what Vortex matches (Bryan 2026-08-03). The DP ENGINE default (1/72 s)
    /// is what the port used to hardcode. Loads the REAL server chain like the nade test, so a layer that
    /// stopped loading fails here loudly. 1/64 is exactly representable in float, hence the exact Equal.
    /// </summary>
    [Fact]
    public void Layer_Sets_The_64Hz_Tick()
    {
        RequireCoreContent();
        var cvars = new CvarService();
        ConfigLoader.LoadServerConfig(cvars, DiskReader);
        Assert.Equal(0.015625f, cvars.GetFloat("sys_ticrate"));
    }

    /// <summary>
    /// 32 server slots, not upstream's 16 — the number that decides how many bots a solo host can field
    /// (slots minus your own). Loads the REAL server chain so the layer's <c>maxplayers 32</c> has to beat
    /// xonotic-server.cfg:31's <c>maxplayers 16</c>, which is the whole point.
    ///
    /// <para>Asserts through <c>ServerSlots</c> rather than the cvar store precisely because there IS no cvar:
    /// <c>maxplayers</c> is a command. A regression to <c>set maxplayers 32</c> in the layer would leave a
    /// plausible-looking cvar behind and the real slot count at 16 — the exact failure this port already had
    /// once — so the cvar must stay absent for this to be right.</para>
    /// </summary>
    [Fact]
    public void Layer_Sets_32_Server_Slots()
    {
        RequireCoreContent();
        ServerSlots.Reset();
        try
        {
            var cvars = new CvarService();
            ConfigLoader.LoadServerConfig(cvars, DiskReader);

            Assert.Equal(32, ServerSlots.MaxClientsNext);
            Assert.False(cvars.Has("maxplayers"), "maxplayers is a command — the layer must not `set` it.");
        }
        finally
        {
            ServerSlots.Reset(); // process-global (DP svs), so don't leak it into the next test
        }
    }

    /// <summary>
    /// The menu's half of the same default. Create Game feeds <c>menu_maxplayers</c> into <c>maxplayers</c>
    /// (QC menu_loadmap_prepare, commands.cfg:114), so leaving this at upstream's 16 would mean every
    /// menu-started match quietly re-imposed the old cap over the server default above.
    /// </summary>
    [Fact]
    public void Layer_Sets_The_Menu_Slot_Default_To_Match()
    {
        RequireCoreContent();
        var cvars = new CvarService();
        // The client entry ships the seta this overrides, so load it too — the real boot ordering.
        ConfigLoader.Load(cvars, DiskReader, "xonotic-client.cfg", ConfigLoader.VortexCommonEntry);
        Assert.Equal(32f, cvars.GetFloat("menu_maxplayers"));
    }

    [Fact]
    public void Layer_Centers_The_Nade_Throw()
    {
        RequireCoreContent();
        var cvars = new CvarService();
        ConfigLoader.LoadServerConfig(cvars, DiskReader);

        // Overrides mutators.cfg:198's "0 -25 0".
        Assert.Equal("0 0 0", cvars.GetString("g_nades_throw_offset"));

        // Port-added: upstream hardcodes these weights in sv_nades.qc with a right component (0.05 on the
        // weapon_drop path, 0.1 on offhand). "forward right up" — the middle term is the one that matters.
        Assert.Equal("0.75 0 0.2", cvars.GetString("g_nades_throw_dir"));
        Assert.Equal("0.7 0 0.2", cvars.GetString("g_nades_throw_dir_offhand"));
    }

    /// <summary>
    /// Shots leave the barrel <c>cl_gunalign</c> picks, not the eye line: the layer's <c>g_shootfromeye 0</c>
    /// has to beat xonotic-server.cfg:201's <c>1</c>, so this loads the REAL server chain (playtest-bugs #62).
    /// </summary>
    [Fact]
    public void Layer_Fires_From_The_Barrel_Not_The_Eye()
    {
        RequireCoreContent();
        var cvars = new CvarService();
        ConfigLoader.LoadServerConfig(cvars, DiskReader);

        Assert.Equal(0f, cvars.GetFloat("g_shootfromeye"));
        Assert.Equal(0f, cvars.GetFloat("g_shootfromcenter"));
        Assert.Equal("", cvars.GetString("g_shootfromfixedorigin"));
        Assert.Equal(120f, cvars.GetFloat("sv_maxidle_playertospectator"));
    }

    /// <summary>
    /// Every file <c>vortex-common.cfg</c> execs must exist. A missing one is a no-op by design, which is
    /// what lets the layer ship incrementally — but it also means a typo in an <c>exec</c> line is
    /// invisible. Pinning <c>FilesMissing</c> to zero is what keeps that counter usable as a signal.
    /// </summary>
    [Fact]
    public void Every_Layer_File_The_Entry_Point_Execs_Exists()
    {
        RequireCoreContent();
        var interp = ConfigLoader.Load(new CvarService(), DiskReader, ConfigLoader.VortexCommonEntry);

        Assert.Equal(0, interp.FilesMissing);
        // The entry point plus the files it execs.
        Assert.True(interp.FilesExecuted >= 6,
            $"vortex-common.cfg executed only {interp.FilesExecuted} file(s) — it should pull in the layer.");

        // vortex-binds.cfg is exec'd from MenuState, not from vortex-common.cfg, so it is not counted
        // above; assert it exists so the two MenuState call sites have something to find.
        Assert.True(File.Exists(Path.Combine(Pk3Dir, "vortex-binds.cfg")),
            "vortex-binds.cfg is missing, so both MenuState bind call sites are no-ops.");
    }

    /// <summary>
    /// G15. The layer must use plain <c>set</c>, never <c>seta</c>. Per <c>ConfigLoader</c>'s archive-hook
    /// contract the shipped cfgs are the authority on which cvars are archiveable, and a <c>seta</c> here
    /// would widen the player's <c>config.cfg</c> beyond upstream's set — every player's saved config would
    /// start carrying cvars upstream never intended to persist.
    /// </summary>
    [Fact]
    public void Layer_Marks_Nothing_Archiveable()
    {
        RequireCoreContent();
        var archived = new List<string>();
        ConfigLoader.Load(new CvarService(), DiskReader, archived.Add, ConfigLoader.VortexCommonEntry);

        Assert.True(archived.Count == 0,
            $"the Vortex layer marked {archived.Count} cvar(s) archiveable via `seta`: "
            + $"{string.Join(", ", archived)}. Use plain `set` — these would be written into every "
            + "player's config.cfg, beyond the set upstream ships as archiveable. If a new archiveable "
            + "cvar is genuinely intended, say so here and allow it by name.");
    }

    /// <summary>
    /// The other half of the policy: the upstream chain stays untouched. This is what makes an upstream
    /// content refresh a file replacement rather than a merge, and it is the invariant §11.5 replaces the
    /// old <c>cvar-diff-known.yaml</c> entries with.
    /// </summary>
    [Fact]
    public void Upstream_Chain_Is_Not_Edited_To_Reach_The_Layer()
    {
        RequireCoreContent();

        string server = File.ReadAllText(Path.Combine(Pk3Dir, "xonotic-server.cfg"));
        Assert.Contains("exec physicsX.cfg", server);
        Assert.DoesNotContain("vortex-", server);

        // The file the old hand-edit mechanism created. Its absence is the point: the divergence now
        // lives in a file upstream does not own, and physicsX.cfg is exec'd exactly as shipped.
        Assert.False(File.Exists(Path.Combine(Pk3Dir, "physicsBryan.cfg")),
            "physicsBryan.cfg is back. The divergence belongs in vortex-physics.cfg — a hand-edited copy "
            + "of an upstream preset is what got lost last time.");

        // Nor should any upstream file reach into the layer; the C# boot chain is the only caller.
        foreach (string cfg in Directory.EnumerateFiles(Pk3Dir, "xonotic-*.cfg"))
            Assert.DoesNotContain("vortex-", File.ReadAllText(cfg));
    }
}

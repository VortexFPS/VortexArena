using System;
using System.IO;
using System.Linq;
using VortexArena.Common.Loading;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests.Loading;

/// <summary>
/// What the loading screen decides before it draws anything: the style, the row of steps, what a downloaded file is called
/// and how far it is, and which picture of the map goes behind it all.
/// </summary>
public class LoadingScreenModelTests
{
    // ---- the setting ---------------------------------------------------------------------------------------

    [Fact]
    public void The_Match_Card_Is_The_Default_And_The_Setting_Is_Saved()
    {
        CvarService cvars = new();
        LoadingStyles.Register(cvars);
        Assert.Equal("cl_loading_style", LoadingStyles.Cvar);
        Assert.Equal("0", cvars.GetString("cl_loading_style"));
        Assert.Equal(LoadingStyle.TacticalMatchCard, LoadingStyles.Current(cvars));
        Assert.True((cvars.GetFlags("cl_loading_style") & CvarFlags.Save) != 0);
    }

    [Theory]
    [InlineData("0", LoadingStyle.TacticalMatchCard)]
    [InlineData("1", LoadingStyle.MinimalEsportsFrame)]
    [InlineData("2", LoadingStyle.TacticalMatchCard)]
    [InlineData("-1", LoadingStyle.TacticalMatchCard)]
    [InlineData("0.5", LoadingStyle.TacticalMatchCard)]
    [InlineData("frame", LoadingStyle.TacticalMatchCard)]
    [InlineData("", LoadingStyle.TacticalMatchCard)]
    public void A_Saved_Value_Picks_The_Style_And_An_Unknown_One_The_Default(string value, LoadingStyle expected)
    {
        CvarService cvars = new();
        LoadingStyles.Register(cvars);
        cvars.Set(LoadingStyles.Cvar, value);
        Assert.Equal(expected, LoadingStyles.Current(cvars));
    }

    [Fact]
    public void Every_Style_Can_Be_Chosen_And_Every_Choice_Is_A_Style()
    {
        CvarService cvars = new();
        LoadingStyles.Register(cvars);
        LoadingStyle[] chosen = LoadingStyles.Options.Select(o => { cvars.Set(LoadingStyles.Cvar, o.Value); return LoadingStyles.Current(cvars); }).ToArray();
        Assert.Equal(Enum.GetValues<LoadingStyle>(), chosen);
        Assert.Equal(LoadingStyles.Options.Count, LoadingStyles.Options.Select(o => o.Label).Distinct().Count());
        // The first choice is the default, as in the other settings.
        Assert.Equal(((int)LoadingStyles.Default).ToString(), LoadingStyles.Options[0].Value);
    }

    [Fact]
    public void The_Settings_Page_And_The_Game_Use_The_Same_Setting()
    {
        // game/ cannot be referenced from here: its sources are read instead.
        string Source(string path) => File.ReadAllText(Path.Combine(TestPaths.RepoRoot, path));
        Assert.Contains("S.Choice(LoadingStyles.SettingLabel, LoadingStyles.Cvar, LoadingStyles.SettingHelp, LoadingStyles.Options", Source("game/menu/vortex/SettingsData.cs"));
        Assert.Contains("LoadingStyles.Register(c)", Source("game/menu/vortex/Vx.cs"));
        Assert.Contains("LoadingStyles.Current(", Source("game/LoadingScreen.Draw.cs"));
        Assert.Contains("\"loadscreen\"", Source("game/client/FrameProfiler.cs"));
    }

    [Fact]
    public void Both_Client_Stacks_Report_Downloads_And_Their_End()
    {
        foreach (string path in new[] { "game/net/NetGame.cs", "game/legacy/LegacyGame.cs" })
        {
            string source = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, path));
            Assert.Contains(".SetDownloadProgress(", source);
            Assert.Contains(".ClearDownloadProgress()", source);
        }
    }

    // ---- the steps -----------------------------------------------------------------------------------------

    [Fact]
    public void A_Load_Goes_Through_Its_Steps_In_Order()
    {
        LoadingStageTracker t = new();
        Assert.Equal(new[] { LoadingStage.Connect, LoadingStage.Map, LoadingStage.Assets, LoadingStage.Shaders, LoadingStage.Ready }, t.Shown);
        foreach (LoadingStage stage in t.Shown.ToArray())
        {
            Assert.Equal(stage != LoadingStage.Connect, t.Enter(stage));
            Assert.Equal(stage, t.Current);
            foreach (LoadingStage other in t.Shown)
                Assert.Equal(other < stage ? LoadingStageState.Done : other == stage ? LoadingStageState.Current : LoadingStageState.Pending, t.StateOf(other));
        }
    }

    [Fact]
    public void The_Steps_Never_Run_Backwards()
    {
        LoadingStageTracker t = new();
        t.Enter(LoadingStage.Assets);
        Assert.False(t.Enter(LoadingStage.Connect));
        Assert.False(t.Enter(LoadingStage.Assets));
        Assert.Equal(LoadingStage.Assets, t.Current);
        t.Restart(LoadingStage.Map, LoadingStage.Ready);
        Assert.Equal(LoadingStage.Map, t.Current);
        Assert.Equal(new[] { LoadingStage.Map, LoadingStage.Ready }, t.Shown);
    }

    [Fact]
    public void A_Step_That_Was_Not_Planned_Appears_When_It_Comes_And_Ready_Is_Always_There()
    {
        LoadingStageTracker t = new();
        t.Restart(LoadingStage.Map);
        Assert.Equal(new[] { LoadingStage.Map, LoadingStage.Ready }, t.Shown);
        Assert.True(t.Enter(LoadingStage.Shaders));
        Assert.Equal(new[] { LoadingStage.Map, LoadingStage.Shaders, LoadingStage.Ready }, t.Shown);
    }

    [Fact]
    public void The_Download_Step_Is_There_Only_Once_Something_Was_Downloaded()
    {
        LoadingStageTracker t = new();
        Assert.DoesNotContain(LoadingStage.Download, t.Shown);
        Assert.False(t.EndDownload());
        Assert.False(t.Enter(LoadingStage.Download));   // it has calls of its own

        Assert.True(t.BeginDownload());
        Assert.False(t.BeginDownload());
        Assert.Equal(LoadingStage.Download, t.Current);
        Assert.Equal(LoadingStage.Download, t.Shown[1]);
        Assert.Equal(LoadingStageState.Done, t.StateOf(LoadingStage.Connect));
        Assert.Equal(LoadingStageState.Current, t.StateOf(LoadingStage.Download));
        Assert.Equal(LoadingStageState.Pending, t.StateOf(LoadingStage.Map));

        Assert.True(t.EndDownload());
        t.Enter(LoadingStage.Map);
        Assert.Equal(LoadingStageState.Done, t.StateOf(LoadingStage.Download));
        Assert.Equal(LoadingStageState.Current, t.StateOf(LoadingStage.Map));
    }

    [Fact]
    public void A_Late_Download_Holds_Up_The_Step_It_Interrupts_And_Keeps_What_Is_Done()
    {
        // The native game loads its own files first and is offered a mod when it connects.
        LoadingStageTracker t = new();
        t.Enter(LoadingStage.Ready);
        t.BeginDownload();
        Assert.Equal(LoadingStage.Download, t.Current);
        Assert.Equal(LoadingStageState.Done, t.StateOf(LoadingStage.Assets));
        Assert.Equal(LoadingStageState.Pending, t.StateOf(LoadingStage.Ready));
        t.EndDownload();
        Assert.Equal(LoadingStage.Ready, t.Current);
        Assert.Equal(LoadingStageState.Current, t.StateOf(LoadingStage.Ready));
    }

    // ---- what a file is ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("client.wasm", LoadingDownloadKind.WasmMod)]
    [InlineData("Overkill.WASM", LoadingDownloadKind.WasmMod)]
    [InlineData("csprogs.dat", LoadingDownloadKind.Csprogs)]
    [InlineData("dlcache/csprogs-server_v0.8.6.dat", LoadingDownloadKind.Csprogs)]
    [InlineData("csprogs.dat.1234.5678.pk3", LoadingDownloadKind.Csprogs)]
    [InlineData("csprogs-xonotic-v0.8.6.pk3", LoadingDownloadKind.Csprogs)]
    [InlineData("maps/boil.bsp", LoadingDownloadKind.MapPack)]
    [InlineData("map-boil-abcdef.pk3", LoadingDownloadKind.MapPack)]
    [InlineData("dance.pk3", LoadingDownloadKind.MapPack)]
    [InlineData("soundscape_ctf.pk3", LoadingDownloadKind.MapPack)]
    [InlineData("zz-server-sounds.pk3", LoadingDownloadKind.AssetPack)]
    [InlineData("dlcache/player_models_v2.pk3", LoadingDownloadKind.AssetPack)]
    [InlineData("motd.txt", LoadingDownloadKind.Other)]
    [InlineData("progs.dat", LoadingDownloadKind.Other)]
    [InlineData("noextension", LoadingDownloadKind.Other)]
    [InlineData("", LoadingDownloadKind.Other)]
    [InlineData(null, LoadingDownloadKind.Other)]
    public void A_File_Is_Told_By_Its_Name(string? name, LoadingDownloadKind expected) =>
        Assert.Equal(expected, LoadingDownloadKinds.Classify(name));

    [Fact]
    public void What_The_Server_Says_A_Package_Is_For_Counts_More_Than_Its_Name()
    {
        Assert.Equal(LoadingDownloadKind.MapPack, LoadingDownloadKinds.Classify("textures-pack.pk3", new[] { "maps/boil.bsp" }));
        Assert.Equal(LoadingDownloadKind.Csprogs, LoadingDownloadKinds.Classify("zz-server.pk3", new[] { "csprogs-custom-1.dat", "zz.txt" }));
        Assert.Equal(LoadingDownloadKind.AssetPack, LoadingDownloadKinds.Classify("boil.pk3", new[] { "sound/a.wav" }));
        Assert.Equal(LoadingDownloadKind.MapPack, LoadingDownloadKinds.Classify("boil-textures.pk3", null, "boil"));
        Assert.Equal(LoadingDownloadKind.AssetPack, LoadingDownloadKinds.Classify("boil-textures.pk3", null, "dance"));
    }

    [Fact]
    public void Every_Kind_Has_Its_Badge()
    {
        Assert.Equal("WASM MOD", LoadingDownloadKinds.Badge(LoadingDownloadKind.WasmMod));
        Assert.Equal("MAP PK3", LoadingDownloadKinds.Badge(LoadingDownloadKind.MapPack));
        Assert.Equal("LEGACY CSPROGS", LoadingDownloadKinds.Badge(LoadingDownloadKind.Csprogs));
        Assert.Equal("ASSET PACK", LoadingDownloadKinds.Badge(LoadingDownloadKind.AssetPack));
        LoadingDownloadKind[] kinds = Enum.GetValues<LoadingDownloadKind>();
        Assert.Equal(kinds.Length, kinds.Select(LoadingDownloadKinds.Badge).Distinct().Count());
    }

    // ---- sizes, speeds, times ------------------------------------------------------------------------------

    private const long KB = 1024, MB = 1024 * 1024;

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(-5, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(340 * KB, "340 KB")]
    [InlineData(MB - 1, "1.0 MB")]
    [InlineData(1887437, "1.8 MB")]
    [InlineData(1024 * MB - 1, "1.00 GB")]
    [InlineData(1280 * MB, "1.25 GB")]
    public void Sizes_Read_In_The_Unit_That_Suits_Them(long bytes, string expected) => Assert.Equal(expected, LoadingDownloadFormat.Bytes(bytes));

    [Fact]
    public void A_Download_Reads_As_On_The_Card()
    {
        LoadingDownloadState s = new()
        {
            FileName = "map-boil.pk3", BytesReceived = 1887437, TotalBytes = 4404019, BytesPerSecond = 3.4 * MB, CurrentFileIndex = 2, TotalFiles = 4,
        };
        Assert.Equal("1.8 MB / 4.2 MB", LoadingDownloadFormat.Progress(s));
        Assert.Equal("3.4 MB/s", LoadingDownloadFormat.Speed(s.BytesPerSecond));
        Assert.Equal("1 s left", LoadingDownloadFormat.TimeLeft(s));
        Assert.Equal("File 2 of 4", LoadingDownloadFormat.Counter(s));
        Assert.Equal("Datei 2 von 4", LoadingDownloadFormat.Counter(s, "Datei {0} von {1}"));
        Assert.Equal(0.4286f, s.Fraction, 3);
    }

    [Fact]
    public void What_Is_Not_Known_Is_Left_Out()
    {
        LoadingDownloadState s = new() { BytesReceived = 2 * MB, TotalBytes = -1, BytesPerSecond = MB, CurrentFileIndex = 1, TotalFiles = 1 };
        Assert.False(s.HasTotal);
        Assert.Equal(0f, s.Fraction);
        Assert.Null(s.SecondsLeft);
        Assert.Equal("2.0 MB", LoadingDownloadFormat.Progress(s));
        Assert.Equal("", LoadingDownloadFormat.TimeLeft(s));
        Assert.Equal("", LoadingDownloadFormat.Counter(s));                                          // one file: nothing to count
        Assert.Equal("", LoadingDownloadFormat.TimeLeft(s with { TotalBytes = 4 * MB, BytesPerSecond = 0 }));   // stalled
        Assert.Equal("", LoadingDownloadFormat.Speed(0));
        Assert.Equal("", LoadingDownloadFormat.Speed(double.NaN));
    }

    [Fact]
    public void More_Bytes_Than_Announced_Still_Read_As_A_Full_File()
    {
        LoadingDownloadState s = new() { BytesReceived = 5 * MB, TotalBytes = 4 * MB, BytesPerSecond = MB };
        Assert.Equal(1f, s.Fraction);
        Assert.Equal("4.0 MB / 4.0 MB", LoadingDownloadFormat.Progress(s));
        Assert.Equal(0.0, s.SecondsLeft);
    }

    [Theory]
    [InlineData(0.2, "1 s")]
    [InlineData(59.0, "59 s")]
    [InlineData(59.5, "1:00")]
    [InlineData(125.0, "2:05")]
    [InlineData(3725.0, "1:02:05")]
    [InlineData(1e9, "")]
    [InlineData(double.PositiveInfinity, "")]
    [InlineData(-1.0, "")]
    public void Times_Read_As_A_Clock(double seconds, string expected) => Assert.Equal(expected, LoadingDownloadFormat.Duration(seconds));

    [Fact]
    public void The_Speed_Follows_The_Transfer_And_Starts_Over_With_The_Next_One()
    {
        DownloadSpeedMeter meter = new();
        Assert.Equal(0.0, meter.Update(0, 10));
        double now = 10;
        // 1 MB/s in lumps of a quarter of a second.
        for (int i = 1; i <= 20; i++) meter.Update((long)(i * 0.25 * MB), now = 10 + i * 0.25);
        Assert.Equal(MB, meter.BytesPerSecond, 0);
        // It stops: the speed goes down to nothing within the window.
        for (int i = 1; i <= 30; i++) meter.Update(5 * MB, now += 0.1);
        Assert.Equal(0.0, meter.BytesPerSecond, 3);
        meter.Update(100, now += 0.1);
        Assert.Equal(0.0, meter.BytesPerSecond);
        meter.Update(100 + MB, now + 1);
        Assert.Equal(MB, meter.BytesPerSecond, 0);
    }

    // ---- tips ----------------------------------------------------------------------------------------------

    [Fact]
    public void Tips_Change_Every_Few_Seconds_And_Go_Round()
    {
        Assert.Equal(11, LoadingTipClock.IndexAt(11, 0, 13));
        Assert.Equal(12, LoadingTipClock.IndexAt(11, LoadingTipClock.SecondsEach + 0.1, 13));
        Assert.Equal(0, LoadingTipClock.IndexAt(11, 2 * LoadingTipClock.SecondsEach + 0.1, 13));
        Assert.Equal(0, LoadingTipClock.IndexAt(5, 100, 0));
        Assert.Equal(1f, LoadingTipClock.AlphaAt(0));
        Assert.Equal(0f, LoadingTipClock.AlphaAt(LoadingTipClock.SecondsEach), 3);
        Assert.Equal(1f, LoadingTipClock.AlphaAt(LoadingTipClock.SecondsEach + 1));
    }

    // ---- the picture ---------------------------------------------------------------------------------------

    [Fact]
    public void A_Large_Picture_Is_Taken_Before_The_Small_One()
    {
        string[] order = { "maps/previews/boil", "maps/previews/boil_preview", "maps/boil_preview", "maps/boil", "levelshots/boil" };
        Assert.Equal(order, MapPreview.Candidates("boil"));
        for (int i = 0; i < order.Length; i++)
        {
            string[] there = order[i..];
            Assert.Equal(order[i], MapPreview.Find("maps/boil.bsp", n => there.Contains(n) ? n + ".jpg" : null));
        }
        Assert.Null(MapPreview.Find("boil", _ => null));
    }

    [Theory]
    [InlineData("stormkeep", "stormkeep")]
    [InlineData(" maps/stormkeep.bsp ", "stormkeep")]
    [InlineData("maps/stormkeep", "stormkeep")]
    [InlineData("arena.vmap", "arena")]
    [InlineData("../../secret", "")]
    [InlineData("/etc/passwd", "")]
    [InlineData("c:\\windows", "")]
    [InlineData("a\nb", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void A_Map_Name_From_A_Server_Cannot_Leave_The_Maps_Folder(string? map, string expected)
    {
        Assert.Equal(expected, MapPreview.CleanName(map));
        Assert.Equal(expected.Length == 0, MapPreview.Candidates(map).Count == 0);
    }

    [Theory]
    [InlineData(512, 512, 16f / 9f)]      // Xonotic's: a wide picture squeezed into a square
    [InlineData(1920, 1080, 16f / 9f)]
    [InlineData(1024, 768, 4f / 3f)]
    [InlineData(0, 0, 16f / 9f)]
    public void Square_Pictures_Are_Wide_Ones(int width, int height, float aspect) =>
        Assert.Equal(aspect, MapPreview.DisplayAspect(width, height), 3);

    [Theory]
    [InlineData(512, 512, 1920, 1080)]
    [InlineData(1920, 1080, 1920, 1080)]
    [InlineData(1920, 1080, 3440, 1440)]
    [InlineData(1920, 1080, 1280, 1024)]
    [InlineData(1024, 768, 1920, 1080)]
    public void The_Picture_Fills_The_Window_Undistorted(int width, int height, int viewWidth, int viewHeight)
    {
        (float x, float y, float w, float h) = MapPreview.Cover(width, height, viewWidth, viewHeight);
        Assert.True(x >= 0 && y >= 0 && x + w <= width + 0.01f && y + h <= height + 0.01f);
        Assert.True(MathF.Abs(w - width) < 0.01f || MathF.Abs(h - height) < 0.01f);        // no more is cut than has to be
        Assert.Equal(width, x * 2 + w, 1);                                                 // evenly from both sides
        Assert.Equal(height, y * 2 + h, 1);
        // One unit of the picture as it is meant to look is as wide as it is high on screen.
        float pixel = MapPreview.DisplayAspect(width, height) * height / width;
        Assert.Equal((float)viewWidth / viewHeight, w * pixel / h, 2);
    }
}

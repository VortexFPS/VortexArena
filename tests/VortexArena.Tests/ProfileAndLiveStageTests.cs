using System.Text.Json;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using VortexArena.Formats.Forge;
using VortexArena.Formats.Vfs;
using Xunit;

namespace VortexArena.Tests;

/// <summary>What the profile page and the scene behind the menu decide without drawing anything.</summary>
public class ProfileAndLiveStageTests
{
    private const float Frame = 1f / 60f;

    // ------------------------------------------------------------------------------------------------- turning

    [Fact]
    public void ADragTurnsAtOnceAndWrapsAround()
    {
        var t = new HeroTurntable();
        t.Hold(true);
        t.Drag(3f);
        Assert.Equal(3f, t.Yaw, 4);
        t.Drag(1f);
        Assert.Equal(4f - MathF.Tau, t.Yaw, 4);
        for (int i = 0; i < 500; i++)
        {
            t.Drag(-0.37f);
            t.Advance(Frame);
            Assert.InRange(t.Yaw, -MathF.PI, MathF.PI);
        }
        t.Drag(float.NaN);
        Assert.True(float.IsFinite(t.Yaw));
    }

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(MathF.PI, MathF.PI)]
    [InlineData(-MathF.PI, MathF.PI)]
    [InlineData(3f * MathF.PI, MathF.PI)]
    [InlineData(-7f, -7f + MathF.Tau)]
    [InlineData(100f, 100f - 16f * MathF.Tau)]
    public void WrapKeepsTheAngleInOneTurn(float yaw, float expected) => Assert.Equal(expected, HeroTurntable.Wrap(yaw), 3);

    [Fact]
    public void AThrowRunsOutAndHoldingStopsIt()
    {
        static HeroTurntable Thrown()
        {
            var t = new HeroTurntable();
            t.Hold(true);
            for (int i = 0; i < 10; i++) { t.Drag(0.05f); t.Advance(Frame); }
            return t;
        }

        HeroTurntable free = Thrown();
        free.Hold(false);
        float speed = free.Speed, yaw = free.Yaw;
        Assert.InRange(speed, 1f, 3.1f);        // 0.05 a frame is 3 a second
        for (int i = 0; i < 30; i++)
        {
            free.Advance(Frame);
            Assert.True(free.Speed < speed || free.Speed == 0f);
            speed = free.Speed;
        }
        Assert.True(free.Yaw > yaw);
        for (int i = 0; i < 600 && free.Moving; i++) free.Advance(Frame);
        Assert.False(free.Moving);

        HeroTurntable held = Thrown();
        yaw = held.Yaw;
        for (int i = 0; i < 60; i++) held.Advance(Frame);
        Assert.Equal(yaw, held.Yaw);            // under the hand they stand still
        held.Hold(false);
        held.Advance(Frame);
        Assert.Equal(yaw, held.Yaw, 2);
    }

    [Fact]
    public void ButtonsAddUpAndResetGoesBackTheShortWay()
    {
        var t = new HeroTurntable();
        t.Glide(HeroTurntable.Step);
        t.Glide(HeroTurntable.Step);
        Settle(t);
        Assert.Equal(MathF.PI / 2f, t.Yaw, 3);
        t.Glide(MathF.PI);                      // to 270 degrees, which is -90
        Settle(t);
        Assert.Equal(-MathF.PI / 2f, t.Yaw, 3);
        t.Reset();
        float most = MathF.Abs(t.Yaw);
        while (t.Moving)
        {
            t.Advance(Frame);
            Assert.True(MathF.Abs(t.Yaw) <= most + 0.0001f);
            most = MathF.Abs(t.Yaw);
        }
        Assert.Equal(0f, t.Yaw, 3);

        static void Settle(HeroTurntable t) { for (int i = 0; i < 600 && t.Moving; i++) t.Advance(Frame); }
    }

    // ------------------------------------------------------------------------------------------------- stances

    [Theory]
    [InlineData(HeroStance.Jump)]
    [InlineData(HeroStance.Taunt)]
    [InlineData(HeroStance.Victory)]
    public void OneTimeStancesEndInIdle(HeroStance stance)
    {
        var m = new HeroStanceMachine { TauntSeconds = 1.8f };
        m.Trigger(stance);
        float length = m.Length(stance), end = 0f;
        Assert.False(HeroStanceMachine.Loops(stance));
        while (m.Stance == stance && end < 20f) { m.Advance(Frame); end += Frame; }
        Assert.Equal(HeroStance.Idle, m.Stance);
        Assert.Equal(length, end, 1);
        HeroMotion rest = m.Advance(Frame);
        Assert.Equal((true, 0f, AnimDecide.AnimUpperAction.None), (rest.OnGround, rest.Height, rest.Action));
        Assert.Equal(System.Numerics.Vector3.Zero, rest.Velocity);
    }

    [Theory]
    [InlineData(HeroStance.Idle)]
    [InlineData(HeroStance.Aim)]
    [InlineData(HeroStance.Run)]
    public void TheOthersGoOnUntilAnotherIsChosen(HeroStance stance)
    {
        var m = new HeroStanceMachine();
        m.Trigger(stance);
        for (int i = 0; i < 60 * 30; i++) m.Advance(Frame);
        Assert.Equal(stance, m.Stance);
        m.Trigger(HeroStance.Idle);
        Assert.Equal(HeroStance.Idle, m.Stance);
    }

    [Fact]
    public void AJumpLeavesTheGroundAndLands()
    {
        var m = new HeroStanceMachine();
        m.Trigger(HeroStance.Jump);
        float top = 0f;
        bool flew = false, landed = false;
        while (m.Stance == HeroStance.Jump)
        {
            HeroMotion now = m.Advance(Frame);
            top = MathF.Max(top, now.Height);
            flew |= !now.OnGround;
            landed |= flew && now.OnGround;
            Assert.True(now.Height >= 0f);
        }
        Assert.True(flew && landed);
        Assert.InRange(top, 20f, 26f);
    }

    [Fact]
    public void AimShootsAgainAndRunMoves()
    {
        var m = new HeroStanceMachine();
        m.Trigger(HeroStance.Aim);
        var starts = new HashSet<float>();
        for (int i = 0; i < 60 * 5; i++) starts.Add(m.Advance(Frame).ActionStart);
        Assert.InRange(starts.Count, 4, 6);

        m.Trigger(HeroStance.Run);
        for (int i = 0; i < 60 * 8; i++) Assert.Equal(HeroStanceMachine.RunSpeed, m.Advance(Frame).Velocity.Length(), 2);
    }

    // -------------------------------------------------------------------------------------------------- models

    private static VirtualFileSystem Files()
    {
        var vfs = new VirtualFileSystem();
        Assert.True(vfs.Mount(TestPaths.CorePk3Dir));
        ForgeBuiltins.Attach(vfs);
        return vfs;
    }

    [Fact]
    public void TheGroupsHoldEveryForgeCharacterOnce()
    {
        using VirtualFileSystem files = Files();
        List<PlayerModelFile> all = PlayerModelFiles.Forge(files);
        Assert.True(all.Count >= 31);
        Assert.Equal(all, ForgeModelFilter.Filter(all, ForgeModelGroup.All));
        ForgeModelGroup[] groups = Enum.GetValues<ForgeModelGroup>();
        Assert.Equal(groups.Length, ForgeModelFilter.Labels.Count);
        var sorted = groups.Skip(1).SelectMany(g => ForgeModelFilter.Filter(all, g)).ToList();
        Assert.Equal(all.Count, sorted.Count);
        Assert.Equal(all.Count, sorted.Distinct().Count());
        foreach (ForgeModelGroup g in new[] { ForgeModelGroup.Outfits, ForgeModelGroup.NoHelmet, ForgeModelGroup.Specialists })
            Assert.NotEmpty(ForgeModelFilter.Filter(all, g));
        Assert.Contains(ForgeModelFilter.Filter(all, ForgeModelGroup.Outfits), m => m.Builtin?.IsHighVis == true);
        Assert.All(ForgeModelFilter.Filter(all, ForgeModelGroup.Custom), m => Assert.True(m.IsCustom));
    }

    [Fact]
    public void ASearchNeedsEveryWordAndIgnoresCase()
    {
        using VirtualFileSystem files = Files();
        List<PlayerModelFile> all = PlayerModelFiles.Forge(files);
        PlayerModelFile meridian = Assert.Single(all, m => m.Model == ForgeModels.Default);
        Assert.Contains(meridian, ForgeModelFilter.Filter(all, ForgeModelGroup.All, "  MERID "));
        Assert.Empty(ForgeModelFilter.Filter(all, ForgeModelGroup.All, "meridian nosuchword"));
        ForgeModelGroup home = ForgeModelFilter.GroupOf(meridian.Builtin!.Category);
        ForgeModelGroup other = home == ForgeModelGroup.Specialists ? ForgeModelGroup.Outfits : ForgeModelGroup.Specialists;
        Assert.DoesNotContain(meridian, ForgeModelFilter.Filter(all, other, "meridian"));
    }

    [Fact]
    public void CustomCharactersHaveTheirGroupAndLegacyModelsAreApart()
    {
        string root = Path.Combine(Path.GetTempPath(), "vx-profile-" + Guid.NewGuid().ToString("N"));
        string players = Path.Combine(root, "models", "player");
        Directory.CreateDirectory(players);
        try
        {
            File.WriteAllText(Path.Combine(players, "forge_0123456789abcd.iqm_0.txt"), "name My Own\nspecies human\n");
            File.WriteAllText(Path.Combine(players, "teststock.iqm_0.txt"), "name Stock\nspecies human\n");
            File.WriteAllText(Path.Combine(players, "teststock.iqm_1.txt"), "name Stock Two\nspecies human\n");
            using VirtualFileSystem files = Files();
            Assert.True(files.Mount(root));
            List<PlayerModelFile> forge = PlayerModelFiles.Forge(files), legacy = PlayerModelFiles.Legacy(files);
            Assert.Contains(ForgeModelFilter.Filter(forge, ForgeModelGroup.Custom), m => m.Name == "My Own");
            Assert.DoesNotContain(ForgeModelFilter.Filter(forge, ForgeModelGroup.Outfits), m => m.Name == "My Own");
            Assert.Equal(new[] { 0, 1 }, legacy.Where(m => m.Model == "models/player/teststock.iqm").Select(m => m.Skin).Order());
            Assert.Contains(legacy, m => m.Model == "models/player/erebus.iqm");
            Assert.DoesNotContain(legacy, m => m.IsForge);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // -------------------------------------------------------------------------------------------- name & colors

    [Fact]
    public void ColorsPackLikeTheGameDoes()
    {
        Assert.Equal(16 * 4 + 1, new PlayerColors(Glow: 1, Details: 4).Packed);
        for (int packed = 0; packed < 256; packed++) Assert.Equal(packed, PlayerColors.Unpack(packed).Packed);
        Assert.Equal(new PlayerColors(0, 7), PlayerColors.Unpack(112));     // the shipped default
        Assert.Equal(15, PlayerColors.Palette.Count);
        Assert.Equal(Enumerable.Range(0, 15), PlayerColors.Palette.Order());
    }

    [Fact]
    public void PresetsAndShuffledColorsCanAllBePicked()
    {
        Assert.Equal(new[] { "Slipstream Cyan", "Ember", "Phantom Violet", "Toxic Lime", "Gold", "Stealth" }, PlayerColors.Presets.Select(p => p.Name));
        Assert.All(PlayerColors.Presets, p => Assert.True(PlayerColors.Palette.Contains(p.Colors.Glow) && PlayerColors.Palette.Contains(p.Colors.Details)));
        Assert.Equal(PlayerColors.Presets.Count, PlayerColors.Presets.Select(p => p.Colors).Distinct().Count());
        var random = new Random(7);
        PlayerColors now = PlayerColors.Presets[0].Colors;
        for (int i = 0; i < 500; i++)
        {
            PlayerColors next = PlayerColors.Shuffle(random, now);
            Assert.NotEqual(now, next);
            Assert.NotEqual(next.Glow, next.Details);
            Assert.DoesNotContain(15, new[] { next.Glow, next.Details });
            now = next;
        }
    }

    [Theory]
    [InlineData(1f, 0f, 0.5f, "^xF08")]
    [InlineData(0f, 0f, 0f, "^x000")]
    [InlineData(2f, -1f, float.NaN, "^xF00")]
    public void AnAccentIsTheNearestCode(float r, float g, float b, string code) => Assert.Equal(code, NameColorCodes.Accent(r, g, b));

    [Theory]
    [InlineData("^1Red^7Fox", "RedFox")]
    [InlineData("^x3dfAce", "Ace")]
    [InlineData("^xZZZAce", "^xZZZAce")]
    [InlineData("a^^1b", "a^^1b")]              // a written caret, then a 1
    [InlineData("end^", "end^")]
    public void ColorsComeOffAName(string name, string plain) => Assert.Equal(plain, NameColorCodes.WithoutColors(name));

    [Fact]
    public void PaintingANameReplacesItsColors()
    {
        Assert.Equal("^4RedFox", NameColorCodes.Paint("^1Red^x3DFFox", "^4"));
        Assert.Equal("RedFox", NameColorCodes.Paint("^1Red^2Fox", "^7"));
        Assert.Equal("", NameColorCodes.Paint("", "^4"));
        Assert.Equal("^1abc", NameColorCodes.Paint("^1abc", "^x3DF", max: 7));     // no room: left alone
        Assert.Equal(5, NameColorCodes.LengthAt("^xF80", 0));
        Assert.Equal(0, NameColorCodes.LengthAt("^xF8", 0));
    }

    // ---------------------------------------------------------------------------------------- keeping the scene

    [Fact]
    public void AKeptSceneIsMadeOnceAndOnlyPausedForMatches()
    {
        var p = new StageCachePolicy();
        Assert.Equal(StageAction.Create, p.On(StageEvent.Shown, true));
        Assert.Equal(StageAction.None, p.On(StageEvent.Shown, true));
        for (int match = 0; match < 3; match++)
        {
            Assert.Equal(StageAction.Pause, p.On(StageEvent.Away, true));
            Assert.Equal(StageAction.None, p.On(StageEvent.Away, true));
            Assert.Equal(StageAction.Resume, p.On(StageEvent.Shown, true));
        }
        Assert.Equal(StageAction.Release, p.On(StageEvent.Shutdown, true));
        Assert.Equal(StageAction.None, p.On(StageEvent.Shutdown, true));
        Assert.Equal(StagePhase.Released, p.Phase);
    }

    [Fact]
    public void WithoutKeepWarmAMatchFreesIt()
    {
        var p = new StageCachePolicy();
        p.On(StageEvent.Shown, false);
        Assert.Equal(StageAction.Release, p.On(StageEvent.Away, false));
        Assert.Equal(StageAction.Create, p.On(StageEvent.Shown, false));
        // Turned off in the middle of a match: the paused scene goes too.
        p.On(StageEvent.Away, true);
        Assert.Equal(StageAction.Release, p.On(StageEvent.Away, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePlayerForgeOnlyPausesIt(bool keepWarm)
    {
        var p = new StageCachePolicy();
        p.On(StageEvent.Shown, keepWarm);
        Assert.Equal(StageAction.Pause, p.On(StageEvent.Covered, keepWarm));
        Assert.Equal(StageAction.Resume, p.On(StageEvent.Shown, keepWarm));
    }

    [Theory]
    [InlineData(StagePhase.Live, StageAction.Release)]
    [InlineData(StagePhase.Paused, StageAction.Release)]
    [InlineData(StagePhase.Absent, StageAction.None)]
    [InlineData(StagePhase.Released, StageAction.None)]
    public void QuittingAlwaysFreesWhatIsThere(StagePhase phase, StageAction expected)
    {
        Assert.Equal(expected, StageCachePolicy.Decide(phase, StageEvent.Shutdown, true));
        Assert.Equal(expected, StageCachePolicy.Decide(phase, StageEvent.Shutdown, false));
    }

    [Fact]
    public void OnlyThePictureQualityStartsWithAPicture()
    {
        Assert.True(StageCachePolicy.StartsWithPicture(0));
        foreach (int live in new[] { 1, 2, 3 })
        {
            Assert.False(StageCachePolicy.StartsWithPicture(live));
            Assert.True(StageCachePolicy.PreparesAtBoot(live, menuIsFirst: true, canDraw: true));
            Assert.False(StageCachePolicy.PreparesAtBoot(live, menuIsFirst: false, canDraw: true));
            Assert.False(StageCachePolicy.PreparesAtBoot(live, menuIsFirst: true, canDraw: false));
        }
        Assert.False(StageCachePolicy.PreparesAtBoot(0, true, true));
    }

    // ----------------------------------------------------------------------------------------- keeping the models

    [Fact]
    public void TheModelUsedLongestAgoIsLetGoFirst()
    {
        var gone = new List<string>();
        var cache = new LruCache<string, int>(3, (key, _) => gone.Add(key));
        cache.Put("a", 1);
        cache.Put("b", 2);
        cache.Put("c", 3);
        Assert.True(cache.TryGet("a", out int a) && a == 1);
        cache.Put("d", 4);
        Assert.Equal(new[] { "b" }, gone);
        Assert.True(cache.Contains("a") && !cache.Contains("b"));
        Assert.Equal(new[] { 4, 1, 3 }, cache.Values);
        cache.Put("c", 3);                      // the same one again frees nothing
        Assert.Single(gone);
        cache.Put("c", 30);                     // another in its place frees the old one
        Assert.Equal(new[] { "b", "c" }, gone);
        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(5, gone.Count);
    }

    [Fact]
    public void LruTrimToEvictsLeastRecentlyUsedEntriesFirst()
    {
        var gone = new List<string>();
        var cache = new LruCache<string, int>(6, (key, _) => gone.Add(key));
        cache.Put("h1", 1);
        cache.Put("h2", 2);
        cache.Put("h3", 3);
        cache.Put("h4", 4);
        Assert.True(cache.TryGet("h2", out _)); // order MRU->LRU: h2, h4, h3, h1

        Assert.Equal(0, cache.TrimTo(4));
        Assert.Empty(gone);

        Assert.Equal(3, cache.TrimTo(1));
        Assert.Equal(new[] { "h1", "h3", "h4" }, gone);
        Assert.Equal(1, cache.Count);
        Assert.True(cache.Contains("h2"));

        Assert.Equal(1, cache.TrimTo(-5)); // negative clamps to 0
        Assert.Equal(0, cache.Count);
        Assert.Equal(new[] { "h1", "h3", "h4", "h2" }, gone);
    }

    [Fact]
    public void LruTrimKeepingRetainsOnlyTheActiveHeroAndEvictsOthersInLruOrder()
    {
        var gone = new List<string>();
        var cache = new LruCache<string, int>(6, (key, _) => gone.Add(key));
        Assert.Equal(0, cache.TrimKeeping("missing"));

        cache.Put("a", 1);
        cache.Put("b", 2);
        cache.Put("c", 3);
        cache.Put("d", 4); // MRU->LRU: d, c, b, a

        // Keep a non-MRU active entry ("b"): all other preview heroes evict in LRU-first order (a, c, d).
        Assert.Equal(3, cache.TrimKeeping("b"));
        Assert.Equal(new[] { "a", "c", "d" }, gone);
        Assert.Equal(1, cache.Count);
        Assert.True(cache.Contains("b"));

        // Keeping an absent key clears the cache cleanly.
        Assert.Equal(1, cache.TrimKeeping("not-cached"));
        Assert.Equal(0, cache.Count);
        Assert.Equal(new[] { "a", "c", "d", "b" }, gone);
    }

    [Fact]
    public void HeroLoaderPoolEnforcesUpperBound()
    {
        Assert.True(StageCachePolicy.MaxPooledHeroLoaders >= 1);
        for (int i = 0; i < StageCachePolicy.MaxPooledHeroLoaders; i++)
            Assert.True(StageCachePolicy.ShouldKeepPooledLoader(i));
        Assert.False(StageCachePolicy.ShouldKeepPooledLoader(StageCachePolicy.MaxPooledHeroLoaders));
        Assert.False(StageCachePolicy.ShouldKeepPooledLoader(StageCachePolicy.MaxPooledHeroLoaders + 5));
    }

    [Fact]
    public async Task OnlyTheLastOfManyQuickClicksIsShown()
    {
        var latest = new LatestRequest();
        var gate = new TaskCompletionSource();
        var shown = new List<int>();
        var work = new List<Task>();
        for (int click = 0; click < 50; click++)
        {
            int model = click, ticket = latest.Begin();
            work.Add(Task.Run(async () =>
            {
                await gate.Task;
                if (latest.IsCurrent(ticket)) lock (shown) shown.Add(model);
            }));
        }
        gate.SetResult();
        await Task.WhenAll(work);
        Assert.Equal(new[] { 49 }, shown);
        int last = latest.Begin();
        latest.Cancel();
        Assert.False(latest.IsCurrent(last));
    }

    // -------------------------------------------------------------------------------------------------- the shot

    [Fact]
    public void TheProfileHasAShotOfItsOwnAndTheTitleIsStillFirst()
    {
        using JsonDocument stage = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestPaths.CorePk3Dir, "menu", "stage.json")));
        JsonElement shots = stage.RootElement.GetProperty("shots");
        Assert.Equal("title", shots.EnumerateObject().First().Name);
        JsonElement profile = shots.GetProperty("profile");
        float[] pos = profile.GetProperty("pos").EnumerateArray().Select(v => v.GetSingle()).ToArray();
        float[] look = profile.GetProperty("look").EnumerateArray().Select(v => v.GetSingle()).ToArray();
        float away = MathF.Sqrt((pos[0] - look[0]) * (pos[0] - look[0]) + (pos[2] - look[2]) * (pos[2] - look[2]));
        float half = away * MathF.Tan(profile.GetProperty("fov").GetSingle() * MathF.PI / 360f);
        // From the feet to above the head of a player of 1.85, with room.
        Assert.True(look[1] - half < -0.1f && look[1] + half > 2.1f, $"{look[1] - half} to {look[1] + half}");
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.RegularExpressions;
using VortexArena.Engine.Audio;
using VortexArena.Engine.Simulation;
using VortexArena.Legacy;
using Xunit;

namespace VortexArena.Tests;

public sealed class AudioVolumeRoutingTests
{
    private const int Rate = 48000;

    private static CvarService FullVolumeCvars()
    {
        var c = new CvarService();
        c.Register("mastervolume", "1");
        c.Register("volume", "1");
        c.Register("bgmvolume", "1");
        c.Register("snd_menuvolume", "1");
        c.Register("snd_staticvolume", "1");
        for (int i = 0; i <= 9; i++)
            c.Register($"snd_channel{i}volume", "1");
        c.Register("r_weather_sound", "1");
        return c;
    }

    private static DpSfx Tone(string name, int frames, int loopStart = -1)
    {
        short[] data = new short[frames];
        Array.Fill(data, (short)16384);
        return new DpSfx(name, data, 1, Rate, loopStart);
    }

    // ---- AudioBusVolumes.Compute -------------------------------------------------------------------------

    [Fact]
    public void MasterVolumeZero_DpActive_KeepsMasterUnityAndMutesEveryChildBus()
    {
        CvarService c = FullVolumeCvars();
        c.Set("mastervolume", "0");

        AudioBusVolumes.BusGains g = AudioBusVolumes.Compute(c, dpActive: true);

        Assert.Equal(1f, g.Master); // DpMixer applies mastervolume internally; Master stays unity
        Assert.True(AudioBusVolumes.IsMuted(g.Music));
        Assert.True(AudioBusVolumes.IsMuted(g.Menu));
        Assert.True(AudioBusVolumes.IsMuted(g.Sfx));
        Assert.True(AudioBusVolumes.IsMuted(g.Weapon));
        Assert.True(AudioBusVolumes.IsMuted(g.Voice));
        Assert.True(AudioBusVolumes.IsMuted(g.Player));
        Assert.True(AudioBusVolumes.IsMuted(g.Ambient));
    }

    [Fact]
    public void MasterVolumeZero_EngineNodes_MutesMasterBus()
    {
        CvarService c = FullVolumeCvars();
        c.Set("mastervolume", "0");

        AudioBusVolumes.BusGains g = AudioBusVolumes.Compute(c, dpActive: false);

        Assert.True(AudioBusVolumes.IsMuted(g.Master));
        // Child buses do not double-multiply mastervolume when Master itself scales them.
        Assert.Equal(1f, g.Music);
        Assert.Equal(1f, g.Menu);
        Assert.Equal(1f, g.Sfx);
    }

    [Fact]
    public void MenuVolumeZero_MutesOnlyMenuBus_AndAnnouncerMuteDoesNotMuteMenuOrAmbient()
    {
        CvarService c = FullVolumeCvars();
        c.Set("snd_menuvolume", "0");

        AudioBusVolumes.BusGains menuOff = AudioBusVolumes.Compute(c, dpActive: true);
        Assert.True(AudioBusVolumes.IsMuted(menuOff.Menu));
        Assert.False(AudioBusVolumes.IsMuted(menuOff.Sfx));
        Assert.False(AudioBusVolumes.IsMuted(menuOff.Music));
        Assert.False(AudioBusVolumes.IsMuted(menuOff.Ambient));

        // Now restore Menu and mute Announcer (snd_channel0volume = 0): Menu and Ambient must stay audible.
        c.Set("snd_menuvolume", "0.8");
        c.Set("snd_channel0volume", "0");
        AudioBusVolumes.BusGains announcerOff = AudioBusVolumes.Compute(c, dpActive: true);
        Assert.True(AudioBusVolumes.IsMuted(announcerOff.Sfx));
        Assert.Equal(0.8f, announcerOff.Menu, 5);
        Assert.Equal(1f, announcerOff.Ambient, 5);
        Assert.Equal(1f, announcerOff.Music, 5);
        Assert.Equal(1f, announcerOff.Weapon, 5);
    }

    [Theory]
    [InlineData("snd_staticvolume")]
    [InlineData("snd_channel9volume")]
    public void SurroundingsZero_MutesAmbientBusOnly(string cvar)
    {
        CvarService c = FullVolumeCvars();
        c.Set(cvar, "0");

        AudioBusVolumes.BusGains g = AudioBusVolumes.Compute(c, dpActive: true);

        Assert.True(AudioBusVolumes.IsMuted(g.Ambient));
        Assert.False(AudioBusVolumes.IsMuted(g.Sfx));
        Assert.False(AudioBusVolumes.IsMuted(g.Menu));
        Assert.False(AudioBusVolumes.IsMuted(g.Music));
    }

    [Fact]
    public void VolumeZero_MutesAllGameplaySfxBuses_LeavesMusicAndMenuUnaffected()
    {
        CvarService c = FullVolumeCvars();
        c.Set("mastervolume", "0.5");
        c.Set("bgmvolume", "0.8");
        c.Set("snd_menuvolume", "0.6");
        c.Set("volume", "0");

        AudioBusVolumes.BusGains g = AudioBusVolumes.Compute(c, dpActive: true);

        Assert.True(AudioBusVolumes.IsMuted(g.Sfx));
        Assert.True(AudioBusVolumes.IsMuted(g.Weapon));
        Assert.True(AudioBusVolumes.IsMuted(g.Voice));
        Assert.True(AudioBusVolumes.IsMuted(g.Player));
        Assert.True(AudioBusVolumes.IsMuted(g.Ambient));

        // Music and Menu follow mastervolume * bgmvolume / snd_menuvolume, matching DarkPlaces convention.
        Assert.Equal(0.4f, g.Music, 5);
        Assert.Equal(0.3f, g.Menu, 5);
    }

    [Fact]
    public void UnsetCvarsDefaultToUnity_ExplicitZeroMutes()
    {
        var empty = new CvarService();
        AudioBusVolumes.BusGains g = AudioBusVolumes.Compute(empty, dpActive: true);
        Assert.Equal(1f, g.Master);
        Assert.Equal(1f, g.Music);
        Assert.Equal(1f, g.Menu);
        Assert.Equal(1f, g.Sfx);
        Assert.Equal(1f, g.Weapon);
        Assert.Equal(1f, g.Voice);
        Assert.Equal(1f, g.Player);
        Assert.Equal(1f, g.Ambient);

        empty.Set("snd_menuvolume", "0");
        Assert.True(AudioBusVolumes.IsMuted(AudioBusVolumes.Compute(empty, dpActive: true).Menu));
    }

    [Theory]
    [InlineData("mastervolume", true)]
    [InlineData("volume", true)]
    [InlineData("bgmvolume", true)]
    [InlineData("snd_menuvolume", true)]
    [InlineData("snd_staticvolume", true)]
    [InlineData("snd_channel0volume", true)]
    [InlineData("snd_channel9volume", true)]
    [InlineData("r_weather_sound", true)]
    [InlineData("snd_speed", false)]
    [InlineData("cl_hitsound", false)]
    [InlineData("menu_sounds", false)]
    public void IsVolumeCvar_MatchesExpectedCvars(string name, bool expected)
    {
        Assert.Equal(expected, AudioBusVolumes.IsVolumeCvar(name));
    }

    [Fact]
    public void BusForChannel_NeverReturnsMaster_AndRoutesExpectedChannels()
    {
        for (int ch = -16; ch <= 16; ch++)
            Assert.NotEqual(AudioBusVolumes.MasterBus, AudioBusVolumes.BusForChannel(ch));

        Assert.Equal(AudioBusVolumes.WeaponBus, AudioBusVolumes.BusForChannel(1));
        Assert.Equal(AudioBusVolumes.WeaponBus, AudioBusVolumes.BusForChannel(-1));
        Assert.Equal(AudioBusVolumes.VoiceBus, AudioBusVolumes.BusForChannel(2));
        Assert.Equal(AudioBusVolumes.PlayerBus, AudioBusVolumes.BusForChannel(7));
        Assert.Equal(AudioBusVolumes.AmbientBus, AudioBusVolumes.BusForChannel(9));
        Assert.Equal(AudioBusVolumes.AmbientBus, AudioBusVolumes.BusForChannel(-9));
        Assert.Equal(AudioBusVolumes.MusicBus, AudioBusVolumes.BusForChannel(8));
        Assert.Equal(AudioBusVolumes.SfxBus, AudioBusVolumes.BusForChannel(0));
    }

    // ---- DpSoundSystem.RefreshVolumes --------------------------------------------------------------------

    [Fact]
    public void DpSoundSystem_RefreshVolumes_MutesAlreadyPlayingChannelsImmediatelyAndPreservesListener()
    {
        DpSoundSettings settings = DpSoundSettings.Xonotic();
        settings.MasterVolume = 0.7f;
        settings.Volume = 1f;
        settings.SoftClip = 0;

        var sound = new DpSoundSystem { Settings = settings, Random = () => 0.5 };
        // Place listener off-origin facing +X, with +Y to the left.
        var listener = new DpListener
        {
            Origin = new Vector3(100f, 200f, 0f),
            Forward = Vector3.UnitX,
            Left = Vector3.UnitY,
            Up = Vector3.UnitZ,
        };
        sound.Update(listener);

        DpSfx tone = Tone("loop", 4800, loopStart: 0);
        // Source 300 units directly to the listener's left (hard-left pan).
        Vector3 leftOfListener = new(100f, 500f, 0f);
        int dynCh = sound.StartSound(10, 1, tone, leftOfListener, 1f, 1f, flags: DpSoundSystem.ChannelFlagForceLoop);
        int staticCh = sound.StaticSound(Tone("amb", 4800, loopStart: 0), leftOfListener, 1f, 64f);
        int musicCh = sound.StartSound(-1, 0, Tone("bgm", 4800, loopStart: 0), Vector3.Zero, 0.8f, 0f,
            flags: DpSoundSystem.ChannelFlagForceLoop | DpSoundSystem.ChannelFlagFullVolume);

        // Confirm audible before muting.
        Assert.True(sound.TryGetChannelVolumes(dynCh, out float lBefore, out float rBefore));
        Assert.True(lBefore > 0.1f);
        Assert.Equal(0f, rBefore, 6);

        // Mute mastervolume and call RefreshVolumes() (no game frame / Update(listener) call).
        settings.MasterVolume = 0f;
        sound.RefreshVolumes();

        Assert.Equal(0, sound.MixedSounds);
        Assert.True(sound.TryGetChannelVolumes(dynCh, out float lMuted, out float rMuted));
        Assert.Equal(0f, lMuted);
        Assert.Equal(0f, rMuted);
        Assert.True(sound.TryGetChannelVolumes(staticCh, out float slMuted, out float srMuted));
        Assert.Equal(0f, slMuted);
        Assert.Equal(0f, srMuted);
        Assert.True(sound.TryGetChannelVolumes(musicCh, out float mlMuted, out float mrMuted));
        Assert.Equal(0f, mlMuted);
        Assert.Equal(0f, mrMuted);

        float[] buffer = new float[2 * 512];
        sound.Mix(buffer, 512, Rate);
        Assert.All(buffer, sample => Assert.Equal(0f, sample));

        // Unmute mastervolume and RefreshVolumes(): listener pose must still be preserved (hard-left pan!).
        settings.MasterVolume = 0.7f;
        sound.RefreshVolumes();
        Assert.True(sound.TryGetChannelVolumes(dynCh, out float lAfter, out float rAfter));
        Assert.Equal(lBefore, lAfter, 5);
        Assert.Equal(0f, rAfter, 6);

        // Setting volume = 0 (global SFX) mutes dynamic + static SFX but keeps full-volume music audible.
        settings.Volume = 0f;
        sound.RefreshVolumes();
        Assert.True(sound.TryGetChannelVolumes(dynCh, out float lVol0, out _));
        Assert.Equal(0f, lVol0);
        Assert.True(sound.TryGetChannelVolumes(staticCh, out float slVol0, out _));
        Assert.Equal(0f, slVol0);
        Assert.True(sound.TryGetChannelVolumes(musicCh, out float mlVol0, out _));
        Assert.True(mlVol0 > 0.5f);
    }

    // ---- LegacySoundGain mute threshold ------------------------------------------------------------------

    [Theory]
    [InlineData(0f, true)]
    [InlineData(-0.5f, true)]
    [InlineData(0.0001f, true)]
    [InlineData(float.NaN, true)]
    [InlineData(0.0002f, false)]
    [InlineData(1f, false)]
    public void LegacySoundGain_IsSilent_GuardsMuteFloor(float gain, bool expectedSilent)
    {
        Assert.Equal(expectedSilent, LegacySoundGain.IsSilent(gain));
    }

    // ---- Source-level audio bus hygiene regression audit -------------------------------------------------

    [Fact]
    public void GameAudioPlayers_NeverLeakOntoMasterBus_AndSettingsWireMenuVolume()
    {
        string gameRoot = Path.Combine(TestPaths.RepoRoot, "game");
        var allowedMasterFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine("audio", "DpAudio.cs"),
        };
        // Legacy engine-node fallback files only instantiate AudioStreamPlayers when DpAudio.ForceEngineNodes
        // is true (DpNative.Active == false, so Master scales by mastervolume) and gate gain <= 0.0001f directly.
        var allowedLegacyFallbackFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine("legacy", "LegacyMenuSound.cs"),
            Path.Combine("legacy", "GodotLegacyPresentation.Sound.cs"),
        };

        var newPlayerRegex = new Regex(@"new\s+AudioStreamPlayer(?:3D)?\s*(?:\(\s*\))?\s*\{(?<body>[^{}]*)\}", RegexOptions.Singleline);
        var busMasterRegex = new Regex(@"Bus\s*=\s*""Master""");

        foreach (string file in Directory.EnumerateFiles(gameRoot, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(gameRoot, file);
            string src = File.ReadAllText(file);

            if (!allowedMasterFiles.Contains(rel))
                Assert.DoesNotMatch(busMasterRegex, src);

            if (allowedMasterFiles.Contains(rel) || allowedLegacyFallbackFiles.Contains(rel))
                continue;

            foreach (Match m in newPlayerRegex.Matches(src))
            {
                string body = m.Groups["body"].Value;
                Assert.True(body.Contains("Bus =", StringComparison.Ordinal),
                    $"AudioStreamPlayer in game/{rel} does not explicitly assign a non-Master Bus: {m.Value}");
            }
        }

        // Verify explicit bus & settings wiring for S18-A.
        string clientSettings = File.ReadAllText(Path.Combine(gameRoot, "menu", "framework", "ClientSettings.cs"));
        string menuSounds = File.ReadAllText(Path.Combine(gameRoot, "menu", "framework", "MenuSounds.cs"));
        string weatherSound = File.ReadAllText(Path.Combine(gameRoot, "atmosphere", "WeatherSound.cs"));
        string hudNotifications = File.ReadAllText(Path.Combine(gameRoot, "hud", "HudNotifications.cs"));
        string settingsData = File.ReadAllText(Path.Combine(gameRoot, "menu", "vortex", "SettingsData.cs"));
        string classicAudio = File.ReadAllText(Path.Combine(gameRoot, "menu", "dialogs", "DialogSettingsAudio.cs"));

        Assert.Contains("c.Register(\"snd_menuvolume\", \"1\", save", clientSettings);
        Assert.Contains("RefreshVolumes()", clientSettings);
        Assert.Contains("AudioBusVolumes.MenuBus", menuSounds);
        Assert.Contains("Bus = \"Ambient\"", weatherSound);
        Assert.DoesNotContain("Bus = \"SFX\"", weatherSound);
        Assert.Contains("Bus = \"SFX\"", hudNotifications);
        Assert.Contains("\"snd_menuvolume\"", settingsData);
        Assert.Contains("\"snd_menuvolume\"", classicAudio);
    }
}

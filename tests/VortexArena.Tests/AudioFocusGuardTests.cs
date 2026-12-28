using System;
using System.Numerics;
using VortexArena.Engine.Audio;
using Xunit;

namespace VortexArena.Tests;

public sealed class AudioFocusGuardTests
{
    private const int Rate = 48000;

    private static DpSfx Tone(string name, int frames, int loopStart = -1)
    {
        short[] data = new short[frames];
        Array.Fill(data, (short)16384);
        return new DpSfx(name, data, 1, Rate, loopStart);
    }

    // ---- AudioFocusGuard ---------------------------------------------------------------------------------

    [Fact]
    public void FocusLossAndRestore_SuppressesMinimizedOneShotsAndPostRefocusBurst()
    {
        var guard = new AudioFocusGuard();

        // Focused: sounds play normally.
        Assert.False(guard.UpdateFocus(focused: true, minimized: false, muteWhenIdle: 1, nowSeconds: 10.0));
        Assert.False(guard.IsBlocked);
        Assert.False(guard.ShouldSuppress("announcer/default/3", nowSeconds: 10.0, isLooping: false));

        // Minimize / lose focus: mixer becomes blocked; one-shots/announcers drop, loops stay allowed.
        Assert.False(guard.UpdateFocus(focused: false, minimized: true, muteWhenIdle: 1, nowSeconds: 12.0));
        Assert.True(guard.IsBlocked);
        Assert.True(guard.ShouldSuppress("announcer/default/2", nowSeconds: 13.0, isLooping: false));
        Assert.True(guard.ShouldSuppress("weapons/rocket_fire.wav", nowSeconds: 13.0, isLooping: false));
        Assert.False(guard.ShouldSuppress("ambient/wind.ogg", nowSeconds: 13.0, isLooping: true));

        // Restore focus: requests flush and activates post-refocus drain suppression window.
        Assert.True(guard.UpdateFocus(focused: true, minimized: false, muteWhenIdle: 1, nowSeconds: 20.0));
        Assert.False(guard.IsBlocked);
        Assert.True(guard.IsSuppressingOneShots(20.05));
        Assert.True(guard.ShouldSuppress("announcer/default/1", nowSeconds: 20.05, isLooping: false));
        Assert.True(guard.ShouldSuppress("announcer/default/begin", nowSeconds: 20.10, isLooping: false));
        // Loops are still never suppressed during the refocus drain window.
        Assert.False(guard.ShouldSuppress("ambient/wind.ogg", nowSeconds: 20.05, isLooping: true));

        // Once the drain window elapses, normal playback resumes cleanly.
        Assert.False(guard.IsSuppressingOneShots(20.5));
        Assert.False(guard.ShouldSuppress("announcer/default/firstblood", nowSeconds: 20.5, isLooping: false));
    }

    [Fact]
    public void MuteWhenIdleMode2_BlocksOnlyWhenMinimized()
    {
        var guard = new AudioFocusGuard();

        // Unfocused but not minimized: NOT blocked under snd_mutewhenidle 2.
        Assert.False(guard.UpdateFocus(focused: false, minimized: false, muteWhenIdle: 2, nowSeconds: 1.0));
        Assert.False(guard.IsBlocked);
        Assert.False(guard.ShouldSuppress("announcer/default/prepareforbattle", nowSeconds: 1.0, isLooping: false));

        // Minimized: blocked and suppresses one-shots.
        Assert.False(guard.UpdateFocus(focused: false, minimized: true, muteWhenIdle: 2, nowSeconds: 2.0));
        Assert.True(guard.IsBlocked);
        Assert.True(guard.ShouldSuppress("announcer/default/3", nowSeconds: 2.5, isLooping: false));

        // Unminimized: triggers flush + refocus drain suppression.
        Assert.True(guard.UpdateFocus(focused: false, minimized: false, muteWhenIdle: 2, nowSeconds: 5.0));
        Assert.False(guard.IsBlocked);
        Assert.True(guard.ShouldSuppress("announcer/default/2", nowSeconds: 5.05, isLooping: false));
    }

    [Fact]
    public void LargeCatchUpFrameGap_TriggersFlushAndSuppressesBurstEvenWhenIdleMuteDisabled()
    {
        var guard = new AudioFocusGuard();
        Assert.False(guard.UpdateFocus(focused: true, minimized: false, muteWhenIdle: 0, nowSeconds: 1.0));

        // OS suspended frames for 3 seconds while minimized; now one giant catch-up frame runs.
        Assert.True(guard.BeginFrame(nowSeconds: 4.0, frameDeltaSeconds: 3.0));
        Assert.True(guard.ShouldSuppress("announcer/default/3", nowSeconds: 4.0, isLooping: false));
        Assert.True(guard.ShouldSuppress("announcer/default/2", nowSeconds: 4.0, isLooping: false));
        Assert.True(guard.ShouldSuppress("announcer/default/1", nowSeconds: 4.0, isLooping: false));
        Assert.True(guard.ShouldSuppress("announcer/default/begin", nowSeconds: 4.0, isLooping: false));

        // Normal frames afterwards resume playing announcers.
        Assert.False(guard.BeginFrame(nowSeconds: 4.5, frameDeltaSeconds: 0.016));
        Assert.False(guard.ShouldSuppress("announcer/default/1minuteremaining", nowSeconds: 4.5, isLooping: false));
    }

    [Fact]
    public void AnnouncerBurstPacingAndDuplicateDedup_PreventSimultaneousStacking()
    {
        var guard = new AudioFocusGuard();

        // Five distinct announcer lines arrive in the same frame: only the first plays.
        Assert.False(guard.ShouldSuppress("announcer/default/3", nowSeconds: 10.00, isLooping: false));
        Assert.True(guard.ShouldSuppress("announcer/default/2", nowSeconds: 10.00, isLooping: false));
        Assert.True(guard.ShouldSuppress("announcer/default/1", nowSeconds: 10.02, isLooping: false));
        Assert.True(guard.ShouldSuppress("announcer/default/begin", nowSeconds: 10.05, isLooping: false));

        // Same announcer sample repeated within the 2s duplicate window is dropped even after burst spacing passes.
        Assert.True(guard.ShouldSuppress("sound/announcer/default/3.ogg", nowSeconds: 10.80, isLooping: false));

        // Distinct announcer sample after burst spacing plays cleanly.
        Assert.False(guard.ShouldSuppress("announcer/default/firstblood", nowSeconds: 10.50, isLooping: false));

        // Same announcer sample after duplicate window expires plays again.
        Assert.False(guard.ShouldSuppress("announcer/default/3", nowSeconds: 12.50, isLooping: false));
    }

    // ---- DpSoundSystem blocked / advance / flush ---------------------------------------------------------

    [Fact]
    public void DpSoundSystem_BlockedDropsNonLoopingOneShots_ButKeepsLoopingAndStaticSounds()
    {
        var sound = new DpSoundSystem { Settings = DpSoundSettings.Xonotic(), Random = () => 0.5 };
        sound.Update(DpListener.Identity);

        DpSfx oneShot = Tone("announcer/default/begin.ogg", frames: 4800);
        DpSfx looping = Tone("ambient/wind.ogg", frames: 4800, loopStart: 0);
        DpSfx staticLoop = Tone("ambient/hum.ogg", frames: 4800, loopStart: 0);

        sound.StaticSound(staticLoop, Vector3.Zero, 1f, 1f);
        sound.Blocked = true;

        // While blocked, non-looping one-shots are dropped instead of piling up at position 0.
        Assert.Equal(-1, sound.StartSound(0, 0, oneShot, Vector3.Zero, 1f, 0f));

        // Looping sounds still start so ambient/music stays alive when focus returns.
        int loopCh = sound.StartSound(1, 1, looping, Vector3.Zero, 1f, 0f, flags: DpSoundSystem.ChannelFlagForceLoop);
        Assert.True(loopCh >= 0);

        sound.Blocked = false;
        Assert.True(sound.IsChannelPlaying(loopCh, looping, 1, 1));
    }

    [Fact]
    public void DpSoundSystem_AdvanceSilentRetiresOneShots_AndStopNonLoopingPreservesLoops()
    {
        var sound = new DpSoundSystem { Settings = DpSoundSettings.Xonotic(), Random = () => 0.5 };
        sound.Update(DpListener.Identity);

        DpSfx shortAnnounce = Tone("announcer/default/3.ogg", frames: 2400);  // 50ms at 48kHz
        DpSfx longAnnounce = Tone("announcer/default/begin.ogg", frames: 48000); // 1s at 48kHz
        DpSfx loopSfx = Tone("ambient/wind.ogg", frames: 4800, loopStart: 0);

        int shortCh = sound.StartSound(0, 0, shortAnnounce, Vector3.Zero, 1f, 0f);
        int longCh = sound.StartSound(0, 0, longAnnounce, Vector3.Zero, 1f, 0f);
        int loopCh = sound.StartSound(2, 1, loopSfx, Vector3.Zero, 1f, 0f, flags: DpSoundSystem.ChannelFlagForceLoop);
        sound.StaticSound(loopSfx, Vector3.Zero, 1f, 1f);

        // Silent advance for 100ms retires the 50ms one-shot while wrapping the loop.
        sound.AdvanceSilent(frames: 4800, outputRate: Rate);
        Assert.False(sound.IsChannelPlaying(shortCh, shortAnnounce, 0, 0));
        Assert.True(sound.IsChannelPlaying(longCh, longAnnounce, 0, 0));
        Assert.True(sound.IsChannelPlaying(loopCh, loopSfx, 2, 1));

        // Refocus flush stops any remaining non-looping dynamic one-shots while keeping loops & static channels.
        sound.StopNonLoopingDynamicSounds();
        sound.Update(DpListener.Identity);
        Assert.False(sound.IsChannelPlaying(longCh, longAnnounce, 0, 0));
        Assert.True(sound.IsChannelPlaying(loopCh, loopSfx, 2, 1));
        Assert.Equal(1, sound.StaticChannels);
        Assert.Equal(2, sound.TotalSounds); // 1 dynamic loop + 1 static loop
    }
}

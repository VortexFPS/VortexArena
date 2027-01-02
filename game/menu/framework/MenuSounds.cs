using Godot;

namespace VortexArena.Game.Menu;

/// <summary>
/// The menu's own sounds (QC m_play_click_sound / m_play_focus_sound, menu/menu.qc:1102), for both menus.
/// <c>menu_sounds</c>: 0 none, 1 clicks, 2 also a tick when the pointer or the keyboard reaches a control.
/// </summary>
public static class MenuSounds
{
    private const ulong HoverGapMsec = 250;

    private static AudioStreamPlayer? _player;
    private static ulong _lastHover;

    /// <summary>Something was pressed.</summary>
    public static void Click(string sound = "execute")
    {
        if (MenuState.Cvars.GetFloat("menu_sounds") >= 1f) Play(sound);
    }

    /// <summary>The pointer or the keyboard reached a control. At most four a second.</summary>
    public static void Hover()
    {
        if (MenuState.Cvars.GetFloat("menu_sounds") < 2f || Time.GetTicksMsec() - _lastHover <= HoverGapMsec) return;
        _lastHover = Time.GetTicksMsec();
        Play("focus");
    }

    private static void Play(string sound)
    {
        int busIdx = AudioServer.GetBusIndex(VortexArena.Engine.Audio.AudioBusVolumes.MenuBus);
        if (busIdx >= 0 && AudioServer.IsBusMute(busIdx)) return;
        if (MenuState.SharedAssets?.LoadSound("menu/" + sound) is not { } stream) return;
        if (_player is null || !GodotObject.IsInstanceValid(_player))
        {
            if (Godot.Engine.GetMainLoop() is not SceneTree tree) return;
            _player = new AudioStreamPlayer
            {
                Name = "MenuSounds", Bus = VortexArena.Engine.Audio.AudioBusVolumes.MenuBus, ProcessMode = Node.ProcessModeEnum.Always,
                Stream = new AudioStreamPolyphonic { Polyphony = 4 },
            };
            tree.Root.AddChild(_player);
        }
        if (!_player.Playing) _player.Play();
        using var playback = _player.GetStreamPlayback() as AudioStreamPlaybackPolyphonic;
        playback?.PlayStream(stream);
        VortexArena.Common.Diagnostics.Log.Debug($"[menu] sound {sound}");
    }
}

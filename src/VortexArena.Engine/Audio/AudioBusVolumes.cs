using System;
using VortexArena.Common.Services;

namespace VortexArena.Engine.Audio;

/// <summary>
/// Pure linear volume and bus-routing rules shared between <c>ClientSettings</c> (Godot <c>AudioServer</c>
/// buses) and <c>ClientWorld</c>. Kept Godot-free so volume-0 muting invariants and bus-to-cvar wiring are
/// directly unit-testable.
/// </summary>
public static class AudioBusVolumes
{
    public const string MasterBus = "Master";
    public const string MusicBus = "Music";
    public const string MenuBus = "Menu";
    public const string SfxBus = "SFX";
    public const string WeaponBus = "Weapon";
    public const string VoiceBus = "Voice";
    public const string PlayerBus = "Player";
    public const string AmbientBus = "Ambient";

    /// <summary>Linear gain at or below which a bus or voice is muted rather than played at a residual dB floor.</summary>
    public const float MuteThreshold = 0.0001f;

    /// <summary>Every child bus created directly under <see cref="MasterBus"/>.</summary>
    public static readonly string[] ChildBuses =
    {
        MusicBus,
        MenuBus,
        SfxBus,
        WeaponBus,
        VoiceBus,
        PlayerBus,
        AmbientBus,
    };

    /// <summary>Computed linear gains (0..∞; &lt;= <see cref="MuteThreshold"/> means mute) for every Godot bus.</summary>
    public readonly record struct BusGains(
        float Master,
        float Music,
        float Menu,
        float Sfx,
        float Weapon,
        float Voice,
        float Player,
        float Ambient);

    /// <summary>True when a linear gain should silence/mute playback completely rather than emit at a dB floor.</summary>
    public static bool IsMuted(float linear) => !(linear > MuteThreshold);

    /// <summary>True for a cvar that affects audio bus or mixer volume.</summary>
    public static bool IsVolumeCvar(string name) =>
        string.Equals(name, "mastervolume", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "volume", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "bgmvolume", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "r_weather_sound", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("snd_", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith("volume", StringComparison.OrdinalIgnoreCase));

    /// <summary>Read a volume cvar, defaulting to 1.0 (full) when unset or empty; finite negatives clamp to 0.</summary>
    public static float ChannelVol(ICvarService cvars, string cvarName)
    {
        string raw = cvars.GetString(cvarName);
        if (string.IsNullOrEmpty(raw))
            return 1f;
        float v = cvars.GetFloat(cvarName);
        if (!float.IsFinite(v))
            return 1f;
        return MathF.Max(0f, v);
    }

    /// <summary>
    /// Compute the linear gain for every Godot audio bus from the cvar store.
    /// <para>When <paramref name="dpActive"/> is true, <see cref="MasterBus"/> stays at unity (1.0) so
    /// DarkPlaces' software mixer (which applies <c>mastervolume</c> internally before its limiter) is not
    /// double-scaled, and <c>mastervolume</c> is folded into every child bus instead. Gameplay SFX buses
    /// (<see cref="SfxBus"/>, <see cref="WeaponBus"/>, <see cref="VoiceBus"/>, <see cref="PlayerBus"/>,
    /// <see cref="AmbientBus"/>) also multiply DarkPlaces' global SFX gain (<c>volume</c>); <see cref="MusicBus"/>
    /// and <see cref="MenuBus"/> are governed only by <c>bgmvolume</c>/<c>snd_menuvolume</c> and
    /// <c>mastervolume</c>, matching Xonotic/DarkPlaces convention.</para>
    /// </summary>
    public static BusGains Compute(ICvarService cvars, bool dpActive)
    {
        float master = ChannelVol(cvars, "mastervolume");
        float fold = dpActive ? master : 1f;
        float sfxScale = ChannelVol(cvars, "volume") * fold;

        return new BusGains(
            Master: dpActive ? 1f : master,
            Music: ChannelVol(cvars, "bgmvolume") * fold,
            Menu: ChannelVol(cvars, "snd_menuvolume") * fold,
            Sfx: ChannelVol(cvars, "snd_channel0volume") * sfxScale,
            Weapon: ChannelVol(cvars, "snd_channel1volume") * sfxScale,
            Voice: ChannelVol(cvars, "snd_channel2volume") * sfxScale,
            Player: ChannelVol(cvars, "snd_channel7volume") * sfxScale,
            Ambient: ChannelVol(cvars, "snd_staticvolume") * ChannelVol(cvars, "snd_channel9volume") * sfxScale);
    }

    /// <summary>
    /// Map a <see cref="SoundChannel"/> integer to its child audio bus name. Never returns <see cref="MasterBus"/>.
    /// </summary>
    public static string BusForChannel(int channel) => channel switch
    {
        1 or -1 => WeaponBus,               // WeaponSingle, WeaponAuto
        2 or -2 => VoiceBus,                // Voice, VoiceAuto
        4 or 6 or 7 or -6 or -7 => PlayerBus, // Body, Pain, Player (+ PainAuto, PlayerAuto)
        3 or -3 or 9 or -9 => AmbientBus,   // Item, TriggerAuto, AmbientSingle, MapEmitterAmbientChannel
        8 or -8 => MusicBus,                // Bgm
        _ => SfxBus,                        // Auto (0), ShotsAuto (-4), Tuba (5), etc.
    };
}

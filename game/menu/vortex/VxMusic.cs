using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Menu;
using VortexArena.Formats.Sound;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The music in the menu: the player's playlist, or the menu's own track (<c>menu_cdtrack</c>) on repeat. It fades out
/// when a match starts and carries on from the same place afterwards.
///
/// <para>The playlist lives in the cvars Xonotic keeps it in, so the classic menu's player page works it too:
/// <c>music_playlist_list0</c> (names, separated by spaces), <c>_current0</c>, <c>_random0</c>, and
/// <c>music_playlist_index</c>, which is 0 while it plays, 999 while it is paused and -1 when it is stopped.</para>
/// </summary>
public sealed partial class VxMusic : Node
{
    public const string ListCvar = "music_playlist_list0", CurrentCvar = "music_playlist_current0", RandomCvar = "music_playlist_random0",
        IndexCvar = "music_playlist_index", MenuTrackCvar = "menu_cdtrack";
    private const float FadeIn = 0.8f, FadeOut = 0.5f;

    public static VxMusic? Instance { get; private set; }

    private readonly Func<bool> _wanted;
    private readonly AudioStreamPlayer _player = new() { Name = "Player", Bus = "Music" };
    private string _track = "", _loading = "", _once = "";
    private float _level;
    private double _since = 1.0;
    private bool _on;
    private static readonly Random Dice = new();

    /// <param name="wanted">True while the menu should be heard: it is open, with no match behind it.</param>
    public VxMusic(Func<bool> wanted)
    {
        Name = "MenuMusic";
        ProcessMode = ProcessModeEnum.Always;
        _wanted = wanted;
        AddChild(_player);
        _player.Finished += Finished;
    }

    public override void _EnterTree() => Instance = this;
    public override void _ExitTree() { if (Instance == this) Instance = null; }

    // ------------------------------------------------------------------------------------------ what is playing

    /// <summary>The track that is loaded, playing or paused; empty when there is none.</summary>
    public string Track => _track;
    public bool Paused => Index == 999;
    /// <summary>A track from the list is up, and not the menu's own.</summary>
    public bool FromList => _once.Length == 0 && _track.Length > 0 && Current is { } c && c == _track && Index is 0 or 999 && _fromList;
    public double Position => _player.Stream is null ? 0.0 : _player.GetPlaybackPosition();
    public double Length => _player.Stream?.GetLength() ?? 0.0;

    private bool _fromList;

    public static List<string> List() => MenuState.Cvars.GetString(ListCvar).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    public static int At => (int)MenuState.Cvars.GetFloat(CurrentCvar);
    private static int Index => (int)MenuState.Cvars.GetFloat(IndexCvar);
    private static bool Random => MenuState.Cvars.GetFloat(RandomCvar) != 0f;
    public static string MenuTrack => MenuState.Cvars.GetString(MenuTrackCvar);

    private static string? Current => List() is { Count: > 0 } l ? l[Mathf.Clamp(At, 0, l.Count - 1)] : null;

    public static void Set(string cvar, string value) => MenuState.Cvars.Set(cvar, value);

    // ------------------------------------------------------------------------------------------------ controls

    public void PlayAt(int i)
    {
        _once = "";
        Set(CurrentCvar, i.ToString());
        Set(IndexCvar, "0");
        _track = "";                                   // from its beginning, even when it is the one playing
        _since = 1.0;
    }

    /// <summary>Hear one track that is not on the list; what was playing comes back after it.</summary>
    public void PlayOnce(string track)
    {
        _once = track;
        if (Index == 999) Set(IndexCvar, _fromList ? "0" : "-1");
        _track = "";
        _since = 1.0;
    }

    public void TogglePause()
    {
        Set(IndexCvar, Index != 999 ? "999" : _fromList && List().Count > 0 ? "0" : "-1");
        _since = 1.0;
    }

    public void Skip(int by)
    {
        int n = List().Count;
        if (n == 0) return;
        PlayAt(_fromList && _once.Length == 0 ? by > 0 && Random && n > 1 ? Other(n) : Mathf.PosMod(At + by, n) : Mathf.Clamp(At, 0, n - 1));
    }

    private static int Other(int n) => (At + 1 + Dice.Next(n - 1)) % n;

    private void Finished()
    {
        if (_once.Length > 0) { _once = ""; _track = ""; _since = 1.0; }
        else if (_fromList) Skip(1);
        else _player.Play();
    }

    // --------------------------------------------------------------------------------------------- every frame

    public override void _Process(double delta)
    {
        using var _ = Prof.Sample("menumusic");
        if ((_since += delta) >= 0.2) { _since = 0.0; Follow(); }

        float to = _on && _loading.Length == 0 ? 1f : 0f;
        if (_level != to)
        {
            _level = Mathf.MoveToward(_level, to, (float)delta / (to > _level ? FadeIn : FadeOut));
            _player.VolumeDb = Mathf.LinearToDb(Mathf.Max(_level, 0.0001f));
        }
        if (_player.Stream is null) return;
        bool hold = !_on && _level <= 0f;
        if (_player.StreamPaused != hold) _player.StreamPaused = hold;
    }

    /// <summary>Compare what should be heard with what is.</summary>
    private void Follow()
    {
        _on = _wanted() && Index != 999;
        if (!_on || MenuState.Vfs is null) return;
        string? listed = _once.Length == 0 && Index == 0 ? Current : null;
        string want = _once.Length > 0 ? _once : listed ?? MenuTrack;
        if (want == _track && _fromList == listed is not null || want == _loading) return;
        _fromList = listed is not null;
        if (want == _track) return;
        Load(want);
    }

    private async void Load(string track)
    {
        _track = track;
        _player.Stop();
        _player.Stream = null;
        if (track.Length == 0) return;
        _loading = track;
        AudioStream? made = await Task.Run(() =>
        {
            byte[]? b = VxTracks.Bytes(track);
            return b is null ? null : AudioStreamOggVorbis.LoadFromBuffer(b);
        });
        if (!IsInstanceValid(this) || _loading != track) return;
        _loading = "";
        if (_track != track) return;                   // something else was asked for meanwhile
        if (made is null) { if (_once == track) _once = ""; else if (_fromList) Set(IndexCvar, "-1"); return; }
        _level = 0f;
        _player.VolumeDb = -80f;
        _player.Stream = made;
        _player.Play();
    }
}

/// <summary>The music files of the game with their titles, artists and lengths, read once in the background.</summary>
public static class VxTracks
{
    public sealed record Entry(string Name, string Title, string Artist, double Seconds);

    private static readonly List<Entry> Tracks = new();
    private static bool _started;

    /// <summary>Grows by one each time a file's tags have been read.</summary>
    public static int Revision { get; private set; }
    public static IReadOnlyList<Entry> All { get { Start(); return Tracks; } }

    public static Entry? Find(string name) => All.FirstOrDefault(t => t.Name == name);

    public static byte[]? Bytes(string track)
    {
        try { return MenuState.Vfs is { } vfs && vfs.Exists($"sound/cdtracks/{track}.ogg") ? vfs.ReadBytes($"sound/cdtracks/{track}.ogg") : null; }
        catch (Exception e) { Log.Warn($"Menu music: {track} could not be read: {e.Message}"); return null; }
    }

    private static void Start()
    {
        if (_started || MenuState.Vfs is null) return;
        _started = true;
        var files = new SoundSource(MenuDataBridge.Files);
        files.Reload("");
        foreach (string n in files.Names) Tracks.Add(new Entry(n, FromName(n), "", 0.0));
        Sort();
        string[] names = Tracks.Select(t => t.Name).ToArray();
        Task.Run(() =>
        {
            foreach (string name in names)
            {
                if (Bytes(name) is not { } b) continue;
                OggInfo i = OggInfo.Read(b);
                string title = i.Title.Length > 0 ? i.Title : FromName(name);
                Callable.From(() =>
                {
                    int at = Tracks.FindIndex(t => t.Name == name);
                    if (at >= 0) Tracks[at] = new Entry(name, title, i.Artist, i.Seconds);
                    if (name == names[^1]) Sort();
                    Revision++;
                }).CallDeferred();
            }
        });
    }

    private static void Sort() => Tracks.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase));

    private static string FromName(string name)
    {
        string[] words = name.Split(new[] { '-', '_', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words.Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }

    public static string Clock(double seconds) => $"{(int)seconds / 60}:{(int)seconds % 60:00}";
}

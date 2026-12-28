// Camera paths (T75 follow-up, owner decision 2026-12-17 "Camera-path editor UX") — the editor's player picker and
// look-at toggles, Godot-free.
//
// Design note. The picker lists the demo's players (the host's ICampathHost.ListPlayers: the native roster or a .dem's
// scoreboard, each marked present when the sampler has them at the screen time) with their names and colours, and a
// pick turns into ONE campath_* console line, chosen here by what the picker was opened for: a new Follow/Action/
// Director shot, a shot's subject, or a keyframe's or a whole shot's look-at. The overlay runs that line, so a pick is
// the same undoable, macroable edit as a line typed in the console, and it behaves the same over a .xgd and a .dem
// (both hosts answer ListPlayers; ids are the recorded ids the script stores).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Net.Camera;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] One player of the playing demo, as the picker lists it.</summary>
/// <param name="Id">The RECORDED id (roster net id; a .dem's entity number) — what a script stores.</param>
/// <param name="Name">The recorded name (Quake colour codes kept; <see cref="CampathPicker.Label"/> strips them).</param>
/// <param name="Colors">DarkPlaces <c>clientcolors</c>: shirt &lt;&lt; 4 | pants (the picker shows the pants colour).</param>
/// <param name="Present">The sampler has the player at the screen time (a player who left or has not joined yet is
/// still listed, dimmed: a script may point at them for a later instant).</param>
public readonly record struct CampathPlayer(int Id, string Name, int Colors, bool Present = true);

/// <summary>[T75] What a pick in the player picker does.</summary>
public enum CampathPickTarget : byte
{
    /// <summary>Add a Follow shot on the player at the playhead (chase, or first person).</summary>
    FollowShot,
    /// <summary>Add an action-camera shot on the player at the playhead.</summary>
    ActionShot,
    /// <summary>Set the subject of a Follow, Action or Director shot.</summary>
    ShotSubject,
    /// <summary>Aim the selected keyframe at the player.</summary>
    KeyLookAt,
    /// <summary>Aim every keyframe of a cinematic or static shot at the player.</summary>
    ShotLookAt,
}

/// <summary>[T75] One row of the picker.</summary>
public readonly record struct CampathPickerRow(int Id, string Label, Vector3 Color, bool Present, bool Current);

/// <summary>[T75] The picker's and the look-at toggles' decisions (see the file note).</summary>
public static class CampathPicker
{
    /// <summary>The most rows shown (a 64-player .dem stays usable; ids are still typed in the console beyond it).</summary>
    public const int MaxRows = 64;

    /// <summary>"3  Pika" (colour codes stripped, non-printables escaped).</summary>
    public static string Label(CampathPlayer p)
        => string.Create(CultureInfo.InvariantCulture, $"{p.Id}  {CinematicScriptIo.Printable(CampathSubjects.StripColors(p.Name))}");

    /// <summary>The pants colour of <paramref name="colors"/> (the 0..15 colormap palette; 15, the animated rainbow,
    /// shown at its phase 0).</summary>
    public static Vector3 Color(int colors) => Teams.ColormapPaletteColor(colors & 15, 0f);

    /// <summary>
    /// [T75] The picker's list from a roster (recorded id, name, colours) and the sampler that draws the demo:
    /// <paramref name="toSamplerId"/> maps a recorded id onto the sampler's (identity for a .dem; the native replay
    /// offsets recorded players), and a player is <see cref="CampathPlayer.Present"/> when the sampler lists them.
    /// </summary>
    public static List<CampathPlayer> FromRoster(IEnumerable<(int Id, string Name, int Colors)> roster, IEntitySampler? sampler,
        Func<int, int> toSamplerId)
    {
        var present = new HashSet<int>();
        if (sampler is not null)
        {
            var entities = new List<CameraEntity>();
            sampler.GetEntities(entities);
            foreach (CameraEntity e in entities)
                if (e.Kind == CameraEntityKind.Player)
                    present.Add(e.Id);
        }
        var list = new List<CampathPlayer>();
        foreach ((int id, string name, int colors) in roster)
            if (id > 0)
                list.Add(new CampathPlayer(id, name ?? "", colors, sampler is null || present.Contains(toSamplerId(id))));
        return list;
    }

    /// <summary>The rows, in id order, the player <paramref name="current"/> marked (the shot's subject or the key's
    /// look-at, so the picker opens on what is set now). At most <see cref="MaxRows"/>.</summary>
    public static List<CampathPickerRow> Rows(IReadOnlyList<CampathPlayer> players, int current)
    {
        var sorted = new List<CampathPlayer>(players);
        sorted.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        var rows = new List<CampathPickerRow>(Math.Min(sorted.Count, MaxRows));
        foreach (CampathPlayer p in sorted)
        {
            if (rows.Count >= MaxRows)
                break;
            if (p.Id <= 0)
                continue;
            rows.Add(new CampathPickerRow(p.Id, Label(p), Color(p.Colors), p.Present, p.Id == current));
        }
        return rows;
    }

    /// <summary>
    /// The console line a pick of player <paramref name="playerId"/> runs, or null when the target needs a shot and
    /// <paramref name="shot"/> is not one of the script's. <paramref name="firstPerson"/> picks the Follow view.
    /// </summary>
    public static string? Command(CampathPickTarget target, int playerId, int shot = -1, bool firstPerson = false)
    {
        if (playerId <= 0)
            return null;
        string id = playerId.ToString(CultureInfo.InvariantCulture);
        string n = shot.ToString(CultureInfo.InvariantCulture);
        return target switch
        {
            CampathPickTarget.FollowShot => $"campath_shot add follow {id} {(firstPerson ? "firstperson" : "chase")}",
            CampathPickTarget.ActionShot => $"campath_shot add action {id}",
            CampathPickTarget.ShotSubject => shot >= 0 ? $"campath_shot set {n} subject {id}" : null,
            CampathPickTarget.KeyLookAt => "campath_key set sel lookat " + id,
            CampathPickTarget.ShotLookAt => shot >= 0 ? $"campath_shot set {n} lookat {id}" : null,
            _ => null,
        };
    }

    /// <summary>The line that clears the look-at of the selected key, or of every key of shot <paramref name="shot"/>.</summary>
    public static string ClearLookAtCommand(CampathPickTarget target, int shot = -1)
        => target == CampathPickTarget.ShotLookAt
            ? string.Create(CultureInfo.InvariantCulture, $"campath_shot set {shot} lookat none")
            : "campath_key set sel lookat none";

    /// <summary>The look-at of the selected keyframe (0 = none or no key selected).</summary>
    public static int SelectedKeyLookAt(CinematicScript? script, (int Shot, int Key) selected)
        => script is not null && selected.Shot >= 0 && selected.Shot < script.Shots.Count
           && selected.Key >= 0 && selected.Key < script.Shots[selected.Shot].Keys.Count
            ? script.Shots[selected.Shot].Keys[selected.Key].LookAtId
            : 0;

    /// <summary>A shot's look-at as one id: the id every key shares, 0 when no key has one, −1 when the keys differ.</summary>
    public static int ShotLookAt(CinematicShot shot)
    {
        if (shot.Keys.Count == 0)
            return 0;
        int first = shot.Keys[0].LookAtId;
        foreach (PoseKey k in shot.Keys)
            if (k.LookAtId != first)
                return -1;
        return first;
    }

    /// <summary>
    /// The shot the picker's shot targets (subject, shot look-at) act on: the pinned shot (<c>campath_shot select</c>),
    /// else the selected keyframe's, else the one under the screen time; −1 when none.
    /// </summary>
    public static int TargetShot(CinematicScript? script, int pinnedShot, (int Shot, int Key) selectedKey, double screenTime)
    {
        if (script is null || script.Shots.Count == 0)
            return -1;
        if (pinnedShot >= 0 && pinnedShot < script.Shots.Count)
            return pinnedShot;
        if (selectedKey.Shot >= 0 && selectedKey.Shot < script.Shots.Count && selectedKey.Key >= 0
            && selectedKey.Key < script.Shots[selectedKey.Shot].Keys.Count)
            return selectedKey.Shot;
        int at = script.ShotIndexAt(screenTime);
        return at >= 0 && script.Shots[at].Contains(screenTime) ? at : -1;
    }

    /// <summary>Whether a shot's keys can be aimed (cinematic and static shots have keys; the others have a subject).</summary>
    public static bool HasKeys(CinematicShot shot) => shot.Source is ShotSourceNames.Cinematic or ShotSourceNames.Static;

    /// <summary>Whether a shot takes a subject (Follow, Action, Director).</summary>
    public static bool TakesSubject(CinematicShot shot)
        => shot.Source is ShotSourceNames.Follow or ShotSourceNames.Action or ShotSourceNames.Director;

    /// <summary>
    /// The look-at toggle: when the target already looks at someone, the line that clears it; otherwise null — the
    /// overlay then opens the picker to choose who (a toggle that guessed a player would aim at the wrong one).
    /// </summary>
    public static string? ToggleLookAt(CinematicScript? script, CampathPickTarget target, (int Shot, int Key) selectedKey, int shot)
    {
        if (target == CampathPickTarget.KeyLookAt)
            return SelectedKeyLookAt(script, selectedKey) != 0 ? ClearLookAtCommand(target) : null;
        if (target == CampathPickTarget.ShotLookAt && script is not null && shot >= 0 && shot < script.Shots.Count)
            return ShotLookAt(script.Shots[shot]) != 0 ? ClearLookAtCommand(target, shot) : null;
        return null;
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace VortexArena.Common.MapCameras;

/// <summary>
/// The cameras of one map, kept in <c>maps/cameras/&lt;map&gt;.json</c>. The file in the player's own data folder
/// replaces the shipped one as a whole, so what an author removes there stays removed.
/// </summary>
public sealed class MapCameraCatalog
{
    public const int Version = 1;

    /// <summary>The folder of the camera files, in the game's data and in the player's data folder alike.</summary>
    public const string Folder = "maps/cameras";

    private readonly List<MapCameraPoint> _cameras = new();

    public MapCameraCatalog(string map, IEnumerable<MapCameraPoint>? cameras = null, bool generated = false)
    {
        Map = map;
        Generated = generated;
        if (cameras is null) return;
        foreach (MapCameraPoint camera in cameras)
            if (camera.IsValid) Put(camera);
    }

    public string Map { get; }

    /// <summary>True while nobody has touched what the solver found, so a better solver may overwrite it.</summary>
    public bool Generated { get; private set; }

    public IReadOnlyList<MapCameraPoint> Cameras => _cameras;

    /// <summary>The camera of the preview picture: the marked one, else the one with the most action.</summary>
    public MapCameraPoint? Hero => _cameras.FirstOrDefault(c => c.IsHeroPreview) ?? _cameras.MaxBy(c => c.ActionWeight);

    /// <summary>The file of <paramref name="map"/> below a data folder, or null when the name, which a server may have
    /// sent, is not a plain file name.</summary>
    public static string? FileFor(string map) => IsPlainName(map) ? $"{Folder}/{map}.json" : null;

    public static bool IsPlainName(string map)
    {
        if (map.Length is 0 or > 128 || map[0] == '.') return false;
        foreach (char c in map)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or '+')) return false;
        return true;
    }

    /// <summary>Add a camera, or replace the one with the same id. A new hero takes the mark from the old one.</summary>
    public void Put(MapCameraPoint camera)
    {
        if (camera.IsHeroPreview)
            for (int i = 0; i < _cameras.Count; i++)
                if (_cameras[i].IsHeroPreview) _cameras[i] = _cameras[i] with { IsHeroPreview = false };
        int at = _cameras.FindIndex(c => c.Id == camera.Id);
        if (at >= 0) _cameras[at] = camera;
        else _cameras.Add(camera);
    }

    /// <summary>
    /// Save the view an author stands in. A label used before moves that camera; no label makes the next
    /// <c>camera-N</c>. The catalog counts as made by hand from here on.
    /// </summary>
    public MapCameraPoint Save(string label, Vector3 eye, Vector3 angles, float? fov = null, bool hero = false)
    {
        label = label.Trim();
        string id = Slug(label);
        if (id.Length == 0)
        {
            int n = 1;
            while (_cameras.Any(c => c.Id == $"camera-{n}")) n++;
            id = $"camera-{n}";
            label = $"Camera {n}";
        }
        MapCameraPoint? old = _cameras.FirstOrDefault(c => c.Id == id);
        var camera = (old ?? new MapCameraPoint { Id = id, Tags = new[] { "authored" } }) with
        {
            Label = label,
            Origin = Round(eye, 1),
            Angles = Round(new Vector3(System.Math.Clamp(Wrap(angles.X), -89f, 89f), Wrap(angles.Y), 0f), 1),
            Fov = fov ?? old?.Fov,
            IsHeroPreview = hero || old is { IsHeroPreview: true } || _cameras.Count == 0,
        };
        Put(camera);
        Generated = false;
        return camera;
    }

    /// <summary>An id made from a label: "Mega armor!" becomes "mega-armor".</summary>
    public static string Slug(string label)
    {
        var sb = new StringBuilder(label.Length);
        foreach (char c in label.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().TrimEnd('-');
    }

    private static float Wrap(float degrees) => MathF.IEEERemainder(degrees, 360f);

    public static Vector3 Round(Vector3 v, int digits) =>
        new(MathF.Round(v.X, digits), MathF.Round(v.Y, digits), MathF.Round(v.Z, digits));

    // ---- text ----

    /// <summary>Read a camera file. Cameras that make no sense are left out; a file that is not JSON gives null.</summary>
    public static MapCameraCatalog? Parse(string map, string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json,
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("cameras", out JsonElement list)
                || list.ValueKind != JsonValueKind.Array)
                return null;
            var catalog = new MapCameraCatalog(map, generated: root.TryGetProperty("generated", out JsonElement g) && g.ValueKind == JsonValueKind.True);
            foreach (JsonElement e in list.EnumerateArray())
                if (ReadCamera(e) is { IsValid: true } camera) catalog.Put(camera);
            return catalog;
        }
        catch (JsonException) { return null; }
    }

    private static MapCameraPoint? ReadCamera(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || MapCameraJson.Text(e, "id") is not { Length: > 0 } id
            || MapCameraJson.Vector(e, "origin") is not { } origin)
            return null;
        var tags = new List<string>();
        if (e.TryGetProperty("tags", out JsonElement t) && t.ValueKind == JsonValueKind.Array)
            foreach (JsonElement tag in t.EnumerateArray())
                if (tag.ValueKind == JsonValueKind.String) tags.Add(tag.GetString()!);
        return new MapCameraPoint
        {
            Id = id,
            Label = MapCameraJson.Text(e, "label") ?? id,
            Origin = origin,
            Angles = MapCameraJson.Vector(e, "angles") ?? Vector3.Zero,
            Fov = MapCameraJson.Number(e, "fov"),
            ActionWeight = MapCameraJson.Number(e, "action_weight") ?? 1f,
            IsHeroPreview = e.TryGetProperty("hero_preview", out JsonElement h) && h.ValueKind == JsonValueKind.True,
            Tags = tags,
        };
    }

    /// <summary>The file's text, one value per line, so it can be edited and compared by hand.</summary>
    public string ToJson()
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"version\": ").Append(Version).Append(",\n  \"map\": ").Append(MapCameraJson.Quote(Map));
        sb.Append(",\n  \"generated\": ").Append(Generated ? "true" : "false").Append(",\n  \"cameras\": [");
        for (int i = 0; i < _cameras.Count; i++)
        {
            MapCameraPoint c = _cameras[i];
            sb.Append(i == 0 ? "\n" : ",\n").Append("    {\n");
            sb.Append("      \"id\": ").Append(MapCameraJson.Quote(c.Id)).Append(",\n");
            sb.Append("      \"label\": ").Append(MapCameraJson.Quote(c.Label)).Append(",\n");
            sb.Append("      \"origin\": ").Append(MapCameraJson.Write(c.Origin)).Append(",\n");
            sb.Append("      \"angles\": ").Append(MapCameraJson.Write(c.Angles)).Append(",\n");
            if (c.Fov is { } fov) sb.Append("      \"fov\": ").Append(MapCameraJson.Write(fov)).Append(",\n");
            sb.Append("      \"action_weight\": ").Append(MapCameraJson.Write(c.ActionWeight)).Append(",\n");
            sb.Append("      \"hero_preview\": ").Append(c.IsHeroPreview ? "true" : "false").Append(",\n");
            sb.Append("      \"tags\": [").AppendJoin(", ", c.Tags.Select(MapCameraJson.Quote)).Append("]\n    }");
        }
        return sb.Append(_cameras.Count == 0 ? "]\n}\n" : "\n  ]\n}\n").ToString();
    }

    // ---- files ----

    /// <summary>
    /// The cameras of a map: the player's file, else the shipped one. A file without a usable camera counts as
    /// missing. Null when there is neither, and the caller asks the solver.
    /// </summary>
    /// <param name="userRoot">The player's data folder, or null for none.</param>
    /// <param name="readShipped">Reads a file of the game's data by its path there; null when it does not exist.</param>
    public static MapCameraCatalog? Load(string map, string? userRoot, Func<string, string?> readShipped)
    {
        if (FileFor(map) is not { } file) return null;
        if (userRoot is not null)
        {
            string path = Path.Combine(userRoot, file.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (File.Exists(path) && Parse(map, File.ReadAllText(path)) is { Cameras.Count: > 0 } own) return own;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* use the shipped file */ }
        }
        return Parse(map, readShipped(file)) is { Cameras.Count: > 0 } shipped ? shipped : null;
    }

    /// <summary>Write the file below <paramref name="root"/> and return its path. Goes through a second file, so a
    /// crash never leaves half a file behind.</summary>
    public string WriteTo(string root)
    {
        string file = FileFor(Map) ?? throw new ArgumentException($"'{Map}' cannot be a file name");
        string path = Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar));
        MapCameraJson.WriteFile(path, ToJson());
        return path;
    }
}

/// <summary>The few JSON helpers the camera and minimap files share.</summary>
internal static class MapCameraJson
{
    public static string Quote(string s) => $"\"{JsonEncodedText.Encode(s, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\"";

    /// <summary>Text that reads back as exactly the same number.</summary>
    public static string Write(float f) => f == 0f ? "0" : f.ToString("R", CultureInfo.InvariantCulture);

    public static string Write(Vector3 v) => $"[{Write(v.X)}, {Write(v.Y)}, {Write(v.Z)}]";

    public static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static float? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetSingle(out float f)
        && float.IsFinite(f) ? f : null;

    public static Vector3? Vector(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out JsonElement v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 3) return null;
        Span<float> p = stackalloc float[3];
        for (int i = 0; i < 3; i++)
            if (v[i].ValueKind != JsonValueKind.Number || !v[i].TryGetSingle(out p[i])) return null;
        return new Vector3(p[0], p[1], p[2]);
    }

    public static void WriteFile(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }
}

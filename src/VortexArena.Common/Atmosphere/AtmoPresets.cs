// The shipped sky and weather presets, read from the embedded text tables in Presets/, and the text form in
// which a map stores its choice: a preset id plus the values that differ from it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace VortexArena.Common.Atmosphere;

/// <summary>One named look.</summary>
public sealed record AtmoPreset(string Id, string Title, string Category, string Help, AtmoValues Values);

/// <summary>A list of presets for one schema.</summary>
public sealed class AtmoCatalog
{
    private readonly Dictionary<string, AtmoPreset> _byId = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<AtmoPreset> Presets { get; }
    public IReadOnlyList<string> Categories { get; }
    public AtmoSchema Schema { get; }

    private AtmoCatalog(AtmoSchema schema, List<AtmoPreset> presets)
    {
        Schema = schema;
        Presets = presets;
        foreach (AtmoPreset p in presets)
            _byId.Add(p.Id, p);
        Categories = presets.Select(p => p.Category).Distinct().ToArray();
    }

    public AtmoPreset? Find(string? id) => id is null ? null : _byId.GetValueOrDefault(id.Trim());

    public static AtmoCatalog Skies { get; } = Load("skies.txt", SkySchema.Schema);
    public static AtmoCatalog Weathers { get; } = Load("weather.txt", WeatherSchema.Schema);

    private static AtmoCatalog Load(string file, AtmoSchema schema)
    {
        using Stream stream = typeof(AtmoCatalog).Assembly.GetManifestResourceStream("Atmosphere/" + file)
            ?? throw new InvalidDataException($"Missing preset table {file}");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd(), schema);
    }

    /// <summary>
    /// Read a preset table. A preset starts with "[id] Title | Category | Description"; the lines under it hold
    /// "key=value" pairs. "from=id" as the first pair starts from an earlier preset. A mistake throws, because
    /// the tables ship with the game and a test reads them.
    /// </summary>
    public static AtmoCatalog Parse(string text, AtmoSchema schema)
    {
        var presets = new List<AtmoPreset>();
        AtmoValues? values = null;
        int number = 0;
        foreach (string raw in text.Split('\n'))
        {
            number++;
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;
            if (line[0] == '[')
            {
                int close = line.IndexOf(']');
                string[] parts = line[(close + 1)..].Split('|', StringSplitOptions.TrimEntries);
                if (close < 2 || parts.Length != 3)
                    throw new InvalidDataException($"Line {number}: expected [id] Title | Category | Description");
                values = new AtmoValues(schema);
                presets.Add(new AtmoPreset(line[1..close], parts[0], parts[1], parts[2], values));
                continue;
            }
            foreach (string token in line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = token.IndexOf('=');
                string key = eq > 0 ? token[..eq] : "", value = token[(eq + 1)..];
                if (values is null)
                    throw new InvalidDataException($"Line {number}: a value before the first preset");
                if (key == "from")
                {
                    AtmoPreset basis = presets.Find(p => p.Id == value)
                        ?? throw new InvalidDataException($"Line {number}: no earlier preset {value}");
                    values.Apply(basis.Values.Diff(values));
                }
                else if (!values.TrySet(key, value))
                    throw new InvalidDataException($"Line {number}: cannot read {token}");
            }
        }
        return new AtmoCatalog(schema, presets);
    }
}

/// <summary>A chosen preset and the values changed from it. The text form is "id key=value key=value".</summary>
public readonly record struct AtmoChoice(string PresetId, string Changes)
{
    /// <summary>Longest text accepted from a map or a server.</summary>
    public const int MaxLength = 4096;

    public override string ToString() => Changes.Length == 0 ? PresetId : $"{PresetId} {Changes}";

    public static bool TryParse(string? text, AtmoCatalog catalog, out AtmoChoice choice)
    {
        choice = default;
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
            return false;
        int space = text.IndexOfAny([' ', '\t']);
        string id = space < 0 ? text : text[..space];
        if (catalog.Find(id) is not { } preset)
            return false;
        choice = new AtmoChoice(preset.Id, space < 0 ? "" : text[(space + 1)..].Trim());
        return true;
    }

    public AtmoValues Resolve(AtmoCatalog catalog)
    {
        AtmoValues values = catalog.Find(PresetId)?.Values.Clone() ?? new AtmoValues(catalog.Schema);
        values.Apply(Changes);
        return values;
    }

    public static AtmoChoice From(AtmoPreset preset, AtmoValues values) => new(preset.Id, values.Diff(preset.Values));
}

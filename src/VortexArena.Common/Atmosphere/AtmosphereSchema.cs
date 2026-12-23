// The one definition of every tunable value of a procedural sky and of the weather. The editor's sliders, the
// map keys, the console, the network text and the shader's constants are all generated from these tables, so a
// value added here appears everywhere at once.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace VortexArena.Common.Atmosphere;

public enum AtmoParamKind { Number, Color, Choice }

/// <summary>One tunable value: its key, its range, and the plain words the editor shows.</summary>
public sealed record AtmoParam(
    string Key, string Label, string Group, AtmoParamKind Kind,
    float Min, float Max, float Default, Vector3 DefaultColor, string[] Choices, string Unit, string Help)
{
    /// <summary>Offset of the first value in <see cref="AtmoValues"/>.</summary>
    public int Offset { get; internal set; }

    public int Width => Kind == AtmoParamKind.Color ? 3 : 1;
}

/// <summary>An ordered set of parameters with a name lookup.</summary>
public sealed class AtmoSchema
{
    private readonly Dictionary<string, AtmoParam> _byKey = new(StringComparer.OrdinalIgnoreCase);

    public AtmoSchema(IReadOnlyList<AtmoParam> parameters)
    {
        Params = parameters;
        int at = 0;
        foreach (AtmoParam p in parameters)
        {
            p.Offset = at;
            at += p.Width;
            _byKey.Add(p.Key, p);
        }
        Size = at;
    }

    public IReadOnlyList<AtmoParam> Params { get; }

    /// <summary>Floats in one value set.</summary>
    public int Size { get; }

    public AtmoParam? Find(string key) => _byKey.GetValueOrDefault(key);

    public AtmoParam this[string key] => _byKey[key];
}

/// <summary>A complete set of values for one schema.</summary>
public sealed class AtmoValues : IEquatable<AtmoValues>
{
    private readonly float[] _data;

    public AtmoValues(AtmoSchema schema)
    {
        Schema = schema;
        _data = new float[schema.Size];
        foreach (AtmoParam p in schema.Params)
        {
            if (p.Kind == AtmoParamKind.Color)
                SetColor(p, p.DefaultColor);
            else
                _data[p.Offset] = p.Default;
        }
    }

    private AtmoValues(AtmoSchema schema, float[] data)
    {
        Schema = schema;
        _data = data;
    }

    public AtmoSchema Schema { get; }

    public ReadOnlySpan<float> Data => _data;

    public AtmoValues Clone() => new(Schema, (float[])_data.Clone());

    public float Get(string key) => _data[Schema[key].Offset];
    public float Get(AtmoParam p) => _data[p.Offset];
    public int GetChoice(AtmoParam p) => (int)Get(p);

    public int GetChoice(string key) => (int)MathF.Round(Get(key));
    public Vector3 GetColor(string key) => GetColor(Schema[key]);
    public Vector3 GetColor(AtmoParam p) => new(_data[p.Offset], _data[p.Offset + 1], _data[p.Offset + 2]);

    /// <summary>Set a number or a choice. Values outside the range are clamped, and a non-finite one is refused.</summary>
    public bool Set(AtmoParam p, float value)
    {
        if (p.Kind == AtmoParamKind.Color || !float.IsFinite(value))
            return false;
        value = System.Math.Clamp(value, p.Min, p.Max);
        _data[p.Offset] = p.Kind == AtmoParamKind.Choice ? MathF.Round(value) : value;
        return true;
    }

    public bool Set(string key, float value) => Schema.Find(key) is { } p && Set(p, value);

    public bool SetColor(AtmoParam p, Vector3 rgb)
    {
        if (p.Kind != AtmoParamKind.Color || !float.IsFinite(rgb.X + rgb.Y + rgb.Z))
            return false;
        rgb = Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
        _data[p.Offset] = rgb.X;
        _data[p.Offset + 1] = rgb.Y;
        _data[p.Offset + 2] = rgb.Z;
        return true;
    }

    /// <summary>Set one value from text: a number, a choice's name, or a colour as RRGGBB.</summary>
    public bool TrySet(string key, string text)
    {
        if (Schema.Find(key) is not { } p)
            return false;
        text = text.Trim();
        switch (p.Kind)
        {
            case AtmoParamKind.Color:
                return TryParseColor(text, out Vector3 rgb) && SetColor(p, rgb);
            case AtmoParamKind.Choice:
                int index = Array.FindIndex(p.Choices, c => c.Equals(text, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                    return Set(p, index);
                break;
        }
        return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && Set(p, v);
    }

    public string Format(AtmoParam p) => p.Kind switch
    {
        AtmoParamKind.Color => FormatColor(GetColor(p)),
        AtmoParamKind.Choice => p.Choices[System.Math.Clamp((int)Get(p), 0, p.Choices.Length - 1)],
        _ => Get(p).ToString("0.####", CultureInfo.InvariantCulture),
    };

    /// <summary>Apply "key=value key=value" text. Unknown keys and bad values are skipped and counted.</summary>
    public int Apply(string? text)
    {
        int skipped = 0;
        if (string.IsNullOrWhiteSpace(text))
            return 0;
        foreach (string token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = token.IndexOf('=');
            if (eq <= 0 || !TrySet(token[..eq], token[(eq + 1)..]))
                skipped++;
        }
        return skipped;
    }

    /// <summary>The values that differ from <paramref name="basis"/>, in the form <see cref="Apply"/> reads.</summary>
    public string Diff(AtmoValues basis)
    {
        var text = new StringBuilder();
        foreach (AtmoParam p in Schema.Params)
        {
            string mine = Format(p);
            if (mine == basis.Format(p))
                continue;
            if (text.Length > 0)
                text.Append(' ');
            text.Append(p.Key).Append('=').Append(mine);
        }
        return text.ToString();
    }

    /// <summary>Blend two weather states. Choices switch half way.</summary>
    public static AtmoValues Lerp(AtmoValues a, AtmoValues b, float t)
    {
        AtmoValues result = a.Clone();
        result.LerpFrom(a, b, t);
        return result;
    }

    /// <summary>As <see cref="Lerp"/>, writing into this set without allocating.</summary>
    public void LerpFrom(AtmoValues a, AtmoValues b, float t)
    {
        t = System.Math.Clamp(t, 0f, 1f);
        foreach (AtmoParam p in Schema.Params)
            for (int i = p.Offset; i < p.Offset + p.Width; i++)
                _data[i] = p.Kind == AtmoParamKind.Choice
                    ? (t < 0.5f ? a._data[i] : b._data[i])
                    : a._data[i] + (b._data[i] - a._data[i]) * t;
    }

    public bool Equals(AtmoValues? other)
        => other is not null && ReferenceEquals(Schema, other.Schema) && _data.AsSpan().SequenceEqual(other._data);

    public override bool Equals(object? obj) => Equals(obj as AtmoValues);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (float v in _data)
            hash.Add(v);
        return hash.ToHashCode();
    }

    public static bool TryParseColor(string text, out Vector3 rgb)
    {
        rgb = default;
        text = text.TrimStart('#');
        if (text.Length != 6 || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v))
            return false;
        rgb = new Vector3((v >> 16) & 255, (v >> 8) & 255, v & 255) / 255f;
        return true;
    }

    public static string FormatColor(Vector3 c)
    {
        static int B(float v) => (int)MathF.Round(System.Math.Clamp(v, 0f, 1f) * 255f);
        return $"{B(c.X):x2}{B(c.Y):x2}{B(c.Z):x2}";
    }
}

/// <summary>Short constructors for the tables.</summary>
internal static class AtmoDef
{
    public static AtmoParam N(string key, string label, string group, float min, float max, float def, string unit, string help)
        => new(key, label, group, AtmoParamKind.Number, min, max, def, default, [], unit, help);

    public static AtmoParam C(string key, string label, string group, string hex, string help)
        => AtmoValues.TryParseColor(hex, out Vector3 rgb)
            ? new(key, label, group, AtmoParamKind.Color, 0f, 1f, 0f, rgb, [], "", help)
            : throw new ArgumentException($"Bad colour {hex} for {key}");

    public static AtmoParam E(string key, string label, string group, int def, string help, params string[] choices)
        => new(key, label, group, AtmoParamKind.Choice, 0f, choices.Length - 1, def, default, choices, "", help);
}

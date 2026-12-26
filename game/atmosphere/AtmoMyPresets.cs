// Looks the mapper saved under a name of their own. They live in the user's folder. A map that uses one stores its
// full values, so the map never depends on this file.
using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using VortexArena.Common.Atmosphere;

namespace VortexArena.Game.Atmosphere;

/// <summary>One saved look: a name and the text a map would store for it.</summary>
public readonly record struct AtmoSaved(string Name, string Text);

/// <summary>The saved looks of one kind, kept in <c>atmosphere/&lt;kind&gt;.txt</c> as "name|text" lines.</summary>
public sealed class AtmoMyPresets
{
    private const int MaxSaved = 200, MaxName = 40;

    private readonly string _path;
    private readonly AtmoCatalog _catalog;
    private readonly List<AtmoSaved> _saved = new();

    public AtmoMyPresets(string kind, AtmoCatalog catalog)
    {
        _path = Path.Combine(UserPaths.Resolve("atmosphere"), kind + ".txt");
        _catalog = catalog;
        try
        {
            if (File.Exists(_path))
                foreach (string line in File.ReadAllLines(_path))
                    if (Read(line) is { } one && _saved.Count < MaxSaved)
                        _saved.Add(one);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            GD.PushWarning($"[Atmosphere] Could not read your saved looks: {e.Message}");
        }
    }

    public IReadOnlyList<AtmoSaved> All => _saved;

    /// <summary>Add a look, or replace the one with the same name.</summary>
    public bool Save(string name, string text)
    {
        name = name.Replace('|', ' ').Replace('\n', ' ').Trim();
        if (name.Length > MaxName)
            name = name[..MaxName];
        if (name.Length == 0 || !AtmoChoice.TryParse(text, _catalog, out _))
            return false;
        int at = _saved.FindIndex(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (at >= 0)
            _saved[at] = new AtmoSaved(name, text);
        else if (_saved.Count < MaxSaved)
            _saved.Add(new AtmoSaved(name, text));
        else
            return false;
        return Write();
    }

    public bool Remove(string name) => _saved.RemoveAll(s => s.Name == name) > 0 && Write();

    private AtmoSaved? Read(string line)
    {
        int bar = line.IndexOf('|');
        if (bar <= 0)
            return null;
        string text = line[(bar + 1)..].Trim();
        return AtmoChoice.TryParse(text, _catalog, out _) ? new AtmoSaved(line[..bar].Trim(), text) : null;
    }

    private bool Write()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string part = _path + ".part";
            File.WriteAllLines(part, _saved.ConvertAll(s => $"{s.Name}|{s.Text}"));
            File.Move(part, _path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            GD.PushWarning($"[Atmosphere] Could not keep your saved looks: {e.Message}");
            return false;
        }
    }
}

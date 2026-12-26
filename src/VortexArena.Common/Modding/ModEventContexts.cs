using System.Globalization;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;

namespace VortexArena.Common.Modding;

/// <summary>One map entity on its way into the world, as a mod's spawner sees it.</summary>
public sealed class MapEntitySpawnContext
{
    public MapEntitySpawnContext(string className, Vector3 origin, Vector3 angles,
        IReadOnlyDictionary<string, string> fields, Entity? entity)
    {
        ClassName = className;
        Origin = origin;
        Angles = angles;
        Fields = fields;
        Entity = entity;
    }

    public string ClassName { get; }
    public Vector3 Origin { get; }
    public Vector3 Angles { get; }

    /// <summary>The key/value pairs from the map file, including keys the game does not know.</summary>
    public IReadOnlyDictionary<string, string> Fields { get; }

    /// <summary>
    /// The entity, created with its map fields applied. Set it up in place, or assign another entity, or null
    /// when nothing should stand here; the original is then removed.
    /// </summary>
    public Entity? Entity { get; set; }

    public string GetString(string key, string fallback = "") =>
        Fields.TryGetValue(key, out string? value) ? value : fallback;

    public float GetFloat(string key, float fallback = 0f) =>
        Fields.TryGetValue(key, out string? value) && TryFloat(value, out float parsed) ? parsed : fallback;

    public int GetInt(string key, int fallback = 0)
    {
        // Through float, like the game: map files hold numbers such as "3.0" for whole ones.
        float value = GetFloat(key, float.NaN);
        return float.IsNaN(value) ? fallback : (int)value;
    }

    /// <summary>A field of three numbers, such as <c>"0 90 0"</c>.</summary>
    public Vector3 GetVector(string key, Vector3 fallback = default)
    {
        if (!Fields.TryGetValue(key, out string? value)) return fallback;
        string[] parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 3 && TryFloat(parts[0], out float x) && TryFloat(parts[1], out float y)
               && TryFloat(parts[2], out float z)
            ? new Vector3(x, y, z)
            : fallback;
    }

    private static bool TryFloat(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
}

/// <summary>A command from a client's console. The client chose the text, so check it before using it.</summary>
public sealed class ClientCommandContext
{
    private readonly Action<string> _reply;

    public ClientCommandContext(int peerId, Player player, string command, IReadOnlyList<string> args,
        string rawArgs, Action<string> reply)
    {
        PeerId = peerId;
        Player = player;
        Command = command;
        Args = args;
        RawArgs = rawArgs;
        _reply = reply;
    }

    public int PeerId { get; }
    public Player Player { get; }

    /// <summary>The command word, in lower case.</summary>
    public string Command { get; }

    /// <summary>The words after the command; a quoted part counts as one word.</summary>
    public IReadOnlyList<string> Args { get; }

    /// <summary>Everything after the command, as typed.</summary>
    public string RawArgs { get; }

    /// <summary>Prints a line to this client's console.</summary>
    public void Reply(string line) => _reply(line);
}

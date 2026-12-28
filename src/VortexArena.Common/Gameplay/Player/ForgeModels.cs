using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// The names of Player Forge models, as they travel in entities, commands and cvars. There are two kinds:
/// the characters every copy of the game can make itself (<c>models/player/forge/&lt;slug&gt;.iqm</c>, see
/// ForgeBuiltins in VortexArena.Formats) and packs players export (<c>models/player/forge_&lt;14 hex digits&gt;.iqm</c>).
/// </summary>
public static class ForgeModels
{
    /// <summary>Start of the path of a built-in character.</summary>
    public const string BuiltinPrefix = "models/player/forge/";

    /// <summary>Start of the path of an exported pack.</summary>
    public const string PackPrefix = "models/player/forge_";

    /// <summary>The slug of the preset made to be seen, and what the settings call it.</summary>
    public const string HighVis = "highvis";

    /// <summary>What everybody looks like who has not chosen otherwise.</summary>
    public const string Default = BuiltinPrefix + "meridian.iqm";

    /// <summary>
    /// Every built-in character. The list is here and not only in the catalog so that a server without the
    /// Forge data still knows which names are valid.
    /// </summary>
    public static readonly IReadOnlyList<string> Slugs =
    [
        "meridian", "solstice", "relay", "ranger", "pathfinder", "wisp", "zenith", "vesper", "regent", "cipher",
        "drifter", "nomad",
        "trooper", "veteran", "raider", "scout", "pilot", "engineer", "commander", "gunner", "smuggler",
        "bulwark", "specter", "lynx", "seraph", "harrier", "medic", "mechanic", "marshal", "outrider",
        HighVis,
    ];

    /// <summary>What the bots of bots.txt wear, one each. Bots that no file dresses take theirs from here.</summary>
    public static readonly IReadOnlyList<string> BotSlugs =
    [
        "meridian", "vesper", "cipher", "wisp", "ranger", "zenith", "drifter", "bulwark", "specter",
        "lynx", "seraph", "harrier", "outrider", "marshal", "solstice", "nomad", "regent", "pathfinder",
    ];

    // Keyed by the whole path: this is asked for every entity and every missing file.
    private static readonly FrozenDictionary<string, string> SlugByPath =
        Slugs.ToFrozenDictionary(PathOf, StringComparer.Ordinal);

    /// <summary>The model path of a built-in character.</summary>
    public static string PathOf(string slug) => BuiltinPrefix + slug + ".iqm";

    /// <summary>The slug in the path of a built-in character, or null when the path is anything else.</summary>
    public static string? SlugOf(string? path) => path is null ? null : SlugByPath.GetValueOrDefault(path);

    public static bool IsBuiltin(string? path) => SlugOf(path) is not null;

    public static bool IsPack(string? path) =>
        path is not null && path.Length == PackPrefix.Length + 18
        && path.StartsWith(PackPrefix, StringComparison.Ordinal)
        && path.EndsWith(".iqm", StringComparison.Ordinal)
        && !path.AsSpan(PackPrefix.Length, 14).ContainsAnyExcept("0123456789abcdef");

    /// <summary>What <c>forge_model</c> calls this model: a slug or the id of a pack. Null when it is neither.</summary>
    public static string? IdOf(string? path) =>
        SlugOf(path) ?? (IsPack(path) ? path![PackPrefix.Length..^4] : null);

    /// <summary>The model that an argument of <c>forge_model</c> names, or null when there is none.</summary>
    public static string? FromId(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        string builtin = PathOf(id), pack = PackPrefix + id + ".iqm";
        return IsBuiltin(builtin) ? builtin : IsPack(pack) ? pack : null;
    }

    /// <summary>The console commands that tell a server which character a player chose: a generated one, a stock one
    /// with its skin, or none. A path that is not one plain word cannot be sent and counts as none.</summary>
    public static string[] ChoiceCommands(string? model, int skin)
    {
        if (IdOf(model) is { } id) return ["forge_model " + id];
        if (string.IsNullOrEmpty(model) || model.AsSpan().ContainsAny(" \t\r\n\";$\\")) return ["forge_model off"];
        return ["playerskin " + System.Math.Clamp(skin, 0, 32), "playermodel " + model];
    }
}

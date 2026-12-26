using System;
using System.Collections.Generic;
using VortexArena.Common.Services;

namespace VortexArena.Common.Input;

/// <summary>
/// Built-in keyboard/mouse keybind presets layered cleanly on top of stock <c>binds-xonotic.cfg</c>.
/// Presets stay Godot-free so both menu UIs, console commands, and unit tests share one source of truth.
/// </summary>
public static class KeybindPresets
{
    public const string PresetCvar = "cl_keybind_preset";
    public const string DefaultId = "vortex";
    public const string ClassicId = "classic";
    public const string CustomId = "custom";

    /// <summary>
    /// One preset's metadata and the keyboard overrides it applies over stock <c>binds-xonotic.cfg</c>.
    /// A null or empty command unbinds that key (clears any stock bind on it).
    /// </summary>
    public sealed record Preset(
        string Id,
        string Label,
        string Description,
        IReadOnlyDictionary<string, string?> Overrides);

    /// <summary>
    /// The canonical keys compared when deciding whether the player's live bind table still matches a preset
    /// or has drifted into <see cref="CustomId"/>.
    /// </summary>
    private static readonly string[] SignatureKeys = { "E", "Q", "Ctrl", "X", "Z", "Y", "T", "F", "G", "Shift" };

    /// <summary>Stock <c>binds-xonotic.cfg</c> values for <see cref="SignatureKeys"/> (the Classic Xonotic baseline).</summary>
    private static readonly Dictionary<string, string> ClassicSignature = new(StringComparer.OrdinalIgnoreCase)
    {
        ["E"] = "+hook",
        ["Q"] = "weapon_last",
        ["Ctrl"] = "",
        ["X"] = "",
        ["Z"] = "messagemode2",
        ["Y"] = "messagemode2",
        ["T"] = "messagemode",
        ["F"] = "+use",
        ["G"] = "weapon_drop",
        ["Shift"] = "+crouch",
    };

    public static IReadOnlyList<Preset> All { get; } = new[]
    {
        new Preset(
            DefaultId,
            "Vortex Default",
            "Q opens the radial weapon wheel, E swaps to last weapon (or fires offhand grapple hook when enabled), Ctrl also crouches, X selects best weapon, and Z is left free.",
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["E"] = "+weapon_last_or_hook",
                ["Q"] = "+weapon_wheel",
                ["Ctrl"] = "+crouch",
                ["X"] = "weapon_best",
                ["Z"] = null, // unbind duplicate team chat (Y stays messagemode2)
            }),
        new Preset(
            ClassicId,
            "Classic Xonotic",
            "Stock Xonotic bindings: Q swaps to last weapon, E fires the offhand grapple hook, Z and Y open team chat, and Shift crouches.",
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)),
        // Future preset note: once Shockwave (group 2) and Needler (WIP) land in main, add a "Competitive B"
        // preset here using weapon_group_* binds (F=Devastator, E=Mortar, Q=Vortex, R=Blaster, Z=Shockwave,
        // X=Electro, 1=Arc, 2=Crylink, 3=Hagar, 4=Needler). Until then, players can save custom profiles via
        // KeybindProfiles (`keybind_profile save <name>` or Settings → Keys → Saved keybind profiles).
    };

    /// <summary>Look up a preset by id (case-insensitive), or null if unknown.</summary>
    public static Preset? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string trimmed = id.Trim();
        for (int i = 0; i < All.Count; i++)
            if (string.Equals(All[i].Id, trimmed, StringComparison.OrdinalIgnoreCase))
                return All[i];
        return null;
    }

    /// <summary>Normalize an unknown/custom preset id back to <see cref="DefaultId"/> for resets.</summary>
    public static Preset ResolveOrDefault(string? id) => Find(id) ?? All[0];

    /// <summary>
    /// Apply a preset's overrides onto a bind table already seeded with stock <c>binds-xonotic.cfg</c>
    /// (plus gamepad binds). Uses caller callbacks so this library stays decoupled from <c>BindTable</c>.
    /// </summary>
    public static void ApplyOverrides(Preset preset, Action<string, string> bind, Action<string> unbind)
    {
        foreach (KeyValuePair<string, string?> kv in preset.Overrides)
        {
            if (string.IsNullOrEmpty(kv.Value))
                unbind(kv.Key);
            else
                bind(kv.Key, kv.Value);
        }
    }

    /// <summary>
    /// Inspect the live bind table and return the id of the preset whose signature binds match, or
    /// <see cref="CustomId"/> if the player has edited any signature key.
    /// </summary>
    public static string Detect(Func<string, string> getBind)
    {
        foreach (Preset preset in All)
        {
            if (Matches(preset, getBind))
                return preset.Id;
        }
        return CustomId;
    }

    private static bool Matches(Preset preset, Func<string, string> getBind)
    {
        foreach (string key in SignatureKeys)
        {
            string expected = ClassicSignature[key];
            if (preset.Overrides.TryGetValue(key, out string? ov))
                expected = ov ?? "";
            string actual = NormalizeBoundCommand(getBind(key));
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static string NormalizeBoundCommand(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return "";
        string trimmed = cmd.Trim();
        // QcKeyBinder marks cleared keys as "// not bound" so config reloads override stock defaults.
        return trimmed.Equals("// not bound", StringComparison.OrdinalIgnoreCase) ? "" : trimmed;
    }

    /// <summary>Register the archived preset cvar (idempotent — preserves saved user preference).</summary>
    public static void RegisterDefaults(ICvarService cvars)
    {
        cvars.Register(PresetCvar, DefaultId, CvarFlags.Save);
    }
}

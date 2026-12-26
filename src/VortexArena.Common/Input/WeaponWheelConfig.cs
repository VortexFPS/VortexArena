using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using VortexArena.Common.Services;

namespace VortexArena.Common.Input;

/// <summary>What a single radial wheel wedge triggers when activated.</summary>
public enum WheelSlotKind
{
    Empty = 0,
    Weapon = 1,
    Layer = 2,
    SpecialLast = 3,
    SpecialBest = 4,
}

/// <summary>One fixed position on a radial wheel layer.</summary>
public readonly record struct WheelSlot(WheelSlotKind Kind, string Value)
{
    public static WheelSlot Empty => new(WheelSlotKind.Empty, "");
    public static WheelSlot Weapon(string netName) =>
        string.IsNullOrWhiteSpace(netName) ? Empty : new(WheelSlotKind.Weapon, netName.Trim().ToLowerInvariant());
    public static WheelSlot Layer(int layerIndex) =>
        new(WheelSlotKind.Layer, System.Math.Max(0, layerIndex).ToString(CultureInfo.InvariantCulture));
    public static WheelSlot SpecialLast => new(WheelSlotKind.SpecialLast, "last");
    public static WheelSlot SpecialBest => new(WheelSlotKind.SpecialBest, "best");

    public bool IsEmpty => Kind == WheelSlotKind.Empty;

    public int TargetLayerIndex =>
        Kind == WheelSlotKind.Layer && int.TryParse(Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
            ? idx
            : -1;

    public string ToToken() => Kind switch
    {
        WheelSlotKind.Empty => "",
        WheelSlotKind.Weapon => Value,
        WheelSlotKind.Layer => "@" + Value,
        WheelSlotKind.SpecialLast => "*last",
        WheelSlotKind.SpecialBest => "*best",
        _ => "",
    };

    public static WheelSlot ParseToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Empty;
        string tok = raw.Trim();
        if (tok.StartsWith('@'))
        {
            if (int.TryParse(tok.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) && idx >= 0)
                return Layer(idx);
            return Empty;
        }
        if (tok.Equals("*last", StringComparison.OrdinalIgnoreCase))
            return SpecialLast;
        if (tok.Equals("*best", StringComparison.OrdinalIgnoreCase))
            return SpecialBest;
        // Strip legacy/explicit "weapon:" prefix if someone typed it manually.
        if (tok.StartsWith("weapon:", StringComparison.OrdinalIgnoreCase))
            tok = tok["weapon:".Length..].Trim();
        return tok.Length == 0 ? Empty : Weapon(tok);
    }
}

/// <summary>One ring of fixed-position radial options.</summary>
public sealed class WheelLayer
{
    public string Name { get; set; }
    public List<WheelSlot> Slots { get; }

    public WheelLayer(string name, IEnumerable<WheelSlot> slots)
    {
        Name = SanitizeName(name);
        Slots = new List<WheelSlot>(slots);
    }

    public WheelLayer Clone() => new(Name, Slots);

    public void Resize(int count)
    {
        int clamped = System.Math.Clamp(count, WeaponWheelConfig.MinSlots, WeaponWheelConfig.MaxSlots);
        while (Slots.Count < clamped)
            Slots.Add(WheelSlot.Empty);
        if (Slots.Count > clamped)
            Slots.RemoveRange(clamped, Slots.Count - clamped);
    }

    public static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Layer";
        // Strip serialization delimiters so names always round-trip cleanly.
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            if (c is '|' or ':' or ',' or ';' or '"' or '\r' or '\n')
                continue;
            sb.Append(c);
            if (sb.Length >= 24)
                break;
        }
        string cleaned = sb.ToString().Trim();
        return cleaned.Length > 0 ? cleaned : "Layer";
    }
}

/// <summary>How the radial weapon wheel opens and commits a selection.</summary>
public enum WeaponWheelMode
{
    /// <summary>Hold the wheel key to open; release commits the highlighted option (clicking also confirms / switches layers).</summary>
    Hold = 0,
    /// <summary>Press to open; stays open until you click a weapon, press the key again, right-click, or press Escape.</summary>
    Toggle = 1,
    /// <summary>Quick tap toggles open; holding or flicking past the deadzone commits on key release.</summary>
    Smart = 2,
}

/// <summary>What each radial wedge displays.</summary>
public enum WeaponWheelDisplay
{
    IconOnly = 0,
    IconAndName = 1,
    NameOnly = 2,
    IconNameAmmo = 3,
}

/// <summary>How unowned weapons appear on their fixed wedges.</summary>
public enum WeaponWheelUnownedStyle
{
    /// <summary>Keep the fixed wedge empty so muscle memory never shifts.</summary>
    Hide = 0,
    /// <summary>Show a dim ghost icon/label so fixed positions remain visible.</summary>
    Dim = 1,
    /// <summary>Draw at full brightness.</summary>
    Full = 2,
}

/// <summary>
/// Multi-layer radial weapon wheel configuration, built-in layout presets (10-slot Core Ring and 8-slot Wide Ring,
/// both keeping Blaster immediately accessible on Layer 1), and compact cvar serialization.
/// </summary>
public sealed class WeaponWheelConfig
{
    public const int MinSlots = 4;
    public const int MaxSlots = 12;
    public const int MinLayers = 1;
    public const int MaxLayers = 4;

    public const string PresetCore10 = "core10";
    public const string PresetWide8 = "wide8";
    public const string PresetCustom = "custom";

    public List<WheelLayer> Layers { get; }

    public WeaponWheelConfig(IEnumerable<WheelLayer> layers)
    {
        Layers = new List<WheelLayer>(layers);
        Normalize();
    }

    public WeaponWheelConfig Clone()
    {
        var copy = new List<WheelLayer>(Layers.Count);
        for (int i = 0; i < Layers.Count; i++)
            copy.Add(Layers[i].Clone());
        return new WeaponWheelConfig(copy);
    }

    /// <summary>
    /// Preset A — Core Ring (10 slots on Layer 1): all 9 core weapons in fixed clock positions (Blaster on Layer 1)
    /// plus a fixed 6:00 wedge switching to Layer 2 (Extra &amp; Special / Superweapons) and Layer 3 (Overkill &amp; Fun).
    /// </summary>
    public static WeaponWheelConfig CreateCore10() => new(new[]
    {
        new WheelLayer("Core", new[]
        {
            WheelSlot.Weapon("vortex"),      // 0  — 12:00
            WheelSlot.Weapon("devastator"),  // 1
            WheelSlot.Weapon("mortar"),      // 2
            WheelSlot.Weapon("electro"),     // 3
            WheelSlot.Weapon("crylink"),     // 4
            WheelSlot.Layer(1),              // 5  — 6:00  → Extra & Special
            WheelSlot.Weapon("blaster"),     // 6  — always easily reachable on Layer 1
            WheelSlot.Weapon("shotgun"),     // 7
            WheelSlot.Weapon("machinegun"),  // 8
            WheelSlot.Weapon("hagar"),       // 9
        }),
        new WheelLayer("Specials", new[]
        {
            WheelSlot.Weapon("arc"),         // 0  — 12:00
            WheelSlot.Weapon("minelayer"),   // 1
            WheelSlot.Weapon("hlac"),        // 2
            WheelSlot.Weapon("rifle"),       // 3
            WheelSlot.Weapon("seeker"),      // 4
            WheelSlot.Layer(0),              // 5  — 6:00  → back to Core
            WheelSlot.Weapon("fireball"),    // 6
            WheelSlot.Weapon("porto"),       // 7
            WheelSlot.Weapon("vaporizer"),   // 8
            WheelSlot.Layer(2),              // 9  → Overkill & Utility
        }),
        new WheelLayer("Overkill", new[]
        {
            WheelSlot.Weapon("hook"),        // 0  — 12:00
            WheelSlot.Weapon("tuba"),        // 1
            WheelSlot.Weapon("oknex"),       // 2
            WheelSlot.Weapon("okrpc"),       // 3
            WheelSlot.Layer(0),              // 4  — 6:00  → back to Core
            WheelSlot.Weapon("okhmg"),       // 5
            WheelSlot.Weapon("okmachinegun"),// 6
            WheelSlot.Weapon("okshotgun"),   // 7
        }),
    });

    /// <summary>
    /// Preset B — Wide 8-Slot (45° wedges): wider slices for fast flicks, keeping Blaster directly on Layer 1
    /// alongside the main combat guns, with Tactical (Shotgun, Hagar, Arc, HLAC, Mine Layer, Rifle) on Layer 2
    /// and Superweapons &amp; Utility on Layer 3.
    /// </summary>
    public static WeaponWheelConfig CreateWide8() => new(new[]
    {
        new WheelLayer("Combat", new[]
        {
            WheelSlot.Weapon("vortex"),      // 0  — 12:00
            WheelSlot.Weapon("devastator"),  // 1  — 1:30
            WheelSlot.Weapon("mortar"),      // 2  — 3:00
            WheelSlot.Weapon("electro"),     // 3  — 4:30
            WheelSlot.Layer(1),              // 4  — 6:00  → Tactical
            WheelSlot.Weapon("blaster"),     // 5  — 7:30  (always easily reachable on Layer 1)
            WheelSlot.Weapon("crylink"),     // 6  — 9:00
            WheelSlot.Weapon("machinegun"),  // 7  — 10:30
        }),
        new WheelLayer("Tactical", new[]
        {
            WheelSlot.Weapon("hagar"),       // 0  — 12:00
            WheelSlot.Weapon("shotgun"),     // 1  — 1:30
            WheelSlot.Weapon("arc"),         // 2  — 3:00
            WheelSlot.Weapon("hlac"),        // 3  — 4:30
            WheelSlot.Layer(0),              // 4  — 6:00  → Combat
            WheelSlot.Weapon("minelayer"),   // 5  — 7:30
            WheelSlot.Weapon("rifle"),       // 6  — 9:00
            WheelSlot.Layer(2),              // 7  — 10:30 → Super & Utility
        }),
        new WheelLayer("Super & Utility", new[]
        {
            WheelSlot.Weapon("fireball"),    // 0  — 12:00
            WheelSlot.Weapon("vaporizer"),   // 1  — 1:30
            WheelSlot.Weapon("seeker"),      // 2  — 3:00
            WheelSlot.Weapon("porto"),       // 3  — 4:30
            WheelSlot.Layer(0),              // 4  — 6:00  → Combat
            WheelSlot.Weapon("hook"),        // 5  — 7:30
            WheelSlot.Weapon("tuba"),        // 6  — 9:00
            WheelSlot.Layer(1),              // 7  — 10:30 → Tactical
        }),
    });

    public static WeaponWheelConfig CreatePreset(string? presetId) =>
        string.Equals(presetId, PresetWide8, StringComparison.OrdinalIgnoreCase)
            ? CreateWide8()
            : CreateCore10();

    public string DetectPreset()
    {
        string serialized = Serialize();
        if (string.Equals(serialized, CreateCore10().Serialize(), StringComparison.OrdinalIgnoreCase))
            return PresetCore10;
        if (string.Equals(serialized, CreateWide8().Serialize(), StringComparison.OrdinalIgnoreCase))
            return PresetWide8;
        return PresetCustom;
    }

    public void AddLayer(string name, int slotCount = 8)
    {
        if (Layers.Count >= MaxLayers)
            return;
        int clamped = System.Math.Clamp(slotCount, MinSlots, MaxSlots);
        var slots = new WheelSlot[clamped];
        for (int i = 0; i < clamped; i++)
            slots[i] = WheelSlot.Empty;
        // Put a handy return-to-Layer-1 switch at the bottom slot (halfway around).
        slots[clamped / 2] = WheelSlot.Layer(0);
        Layers.Add(new WheelLayer(name, slots));
    }

    public bool RemoveLayer(int index)
    {
        if (Layers.Count <= MinLayers || index < 0 || index >= Layers.Count)
            return false;
        Layers.RemoveAt(index);
        // Remap or clear layer-jump wedges pointing at or above the removed layer.
        for (int l = 0; l < Layers.Count; l++)
        {
            List<WheelSlot> slots = Layers[l].Slots;
            for (int s = 0; s < slots.Count; s++)
            {
                if (slots[s].Kind != WheelSlotKind.Layer) continue;
                int target = slots[s].TargetLayerIndex;
                if (target == index)
                    slots[s] = WheelSlot.Empty;
                else if (target > index)
                    slots[s] = WheelSlot.Layer(target - 1);
            }
        }
        Normalize();
        return true;
    }

    public void SwapSlots(int layerIndex, int a, int b)
    {
        if (layerIndex < 0 || layerIndex >= Layers.Count) return;
        List<WheelSlot> slots = Layers[layerIndex].Slots;
        if (a < 0 || a >= slots.Count || b < 0 || b >= slots.Count || a == b) return;
        (slots[a], slots[b]) = (slots[b], slots[a]);
    }

    /// <summary>Ensure layer/slot counts stay within bounds and no layer-jump points out of range.</summary>
    public void Normalize()
    {
        if (Layers.Count == 0)
            Layers.AddRange(CreateCore10().Layers);
        if (Layers.Count > MaxLayers)
            Layers.RemoveRange(MaxLayers, Layers.Count - MaxLayers);

        for (int l = 0; l < Layers.Count; l++)
        {
            WheelLayer layer = Layers[l];
            layer.Name = WheelLayer.SanitizeName(layer.Name);
            layer.Resize(layer.Slots.Count == 0 ? 8 : layer.Slots.Count);
            for (int s = 0; s < layer.Slots.Count; s++)
            {
                if (layer.Slots[s].Kind == WheelSlotKind.Layer)
                {
                    int target = layer.Slots[s].TargetLayerIndex;
                    if (target < 0 || target >= Layers.Count || target == l)
                        layer.Slots[s] = WheelSlot.Empty;
                }
            }
        }
    }

    /// <summary>Compact pipe/colon/comma string safe for <c>seta cl_weaponwheel_layout "..."</c>.</summary>
    public string Serialize()
    {
        var sb = new StringBuilder(160);
        for (int l = 0; l < Layers.Count; l++)
        {
            if (l > 0) sb.Append('|');
            WheelLayer layer = Layers[l];
            sb.Append(WheelLayer.SanitizeName(layer.Name));
            sb.Append(':');
            for (int s = 0; s < layer.Slots.Count; s++)
            {
                if (s > 0) sb.Append(',');
                sb.Append(layer.Slots[s].ToToken());
            }
        }
        return sb.ToString();
    }

    /// <summary>Parse a serialized layout string, falling back cleanly to <paramref name="fallbackPreset"/> if empty or invalid.</summary>
    public static WeaponWheelConfig Parse(string? serialized, string? fallbackPreset = PresetCore10)
    {
        if (string.IsNullOrWhiteSpace(serialized))
            return CreatePreset(fallbackPreset);

        var layers = new List<WheelLayer>();
        foreach (string rawLayer in serialized.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            if (layers.Count >= MaxLayers)
                break;
            int colon = rawLayer.IndexOf(':');
            string name = colon >= 0 ? rawLayer[..colon] : $"Layer {layers.Count + 1}";
            string slotPart = colon >= 0 ? rawLayer[(colon + 1)..] : rawLayer;
            string[] tokens = slotPart.Split(',');
            var slots = new List<WheelSlot>(System.Math.Clamp(tokens.Length, MinSlots, MaxSlots));
            for (int i = 0; i < tokens.Length && slots.Count < MaxSlots; i++)
                slots.Add(WheelSlot.ParseToken(tokens[i]));
            while (slots.Count < MinSlots)
                slots.Add(WheelSlot.Empty);
            layers.Add(new WheelLayer(name, slots));
        }

        if (layers.Count == 0)
            return CreatePreset(fallbackPreset);

        return new WeaponWheelConfig(layers);
    }

    /// <summary>Load the active wheel config from the cvar store (custom layout if set, else preset).</summary>
    public static WeaponWheelConfig Load(ICvarService cvars)
    {
        string preset = cvars.GetString(WeaponWheelCvars.Preset);
        string layout = cvars.GetString(WeaponWheelCvars.Layout);
        return Parse(layout, string.IsNullOrWhiteSpace(preset) ? PresetCore10 : preset);
    }
}

/// <summary>Client cvar names and defaults for the multi-layer radial weapon wheel.</summary>
public static class WeaponWheelCvars
{
    public const string Mode = "cl_weaponwheel_mode";
    public const string Preset = "cl_weaponwheel_preset";
    public const string Layout = "cl_weaponwheel_layout";
    public const string Display = "cl_weaponwheel_display";
    public const string Unowned = "cl_weaponwheel_unowned";
    public const string AmmoBar = "cl_weaponwheel_ammo_bar";
    public const string Scale = "cl_weaponwheel_scale";
    public const string Alpha = "cl_weaponwheel_alpha";
    public const string Deadzone = "cl_weaponwheel_deadzone";
    public const string Sensitivity = "cl_weaponwheel_sensitivity";
    public const string RememberLayer = "cl_weaponwheel_remember_layer";
    public const string Sound = "cl_weaponwheel_sound";

    public static void RegisterDefaults(ICvarService cvars)
    {
        const CvarFlags save = CvarFlags.Save;
        cvars.Register(Mode, "0", save);
        cvars.Register(Preset, WeaponWheelConfig.PresetCore10, save);
        cvars.Register(Layout, "", save);
        cvars.Register(Display, "1", save);
        cvars.Register(Unowned, "1", save);
        cvars.Register(AmmoBar, "1", save);
        cvars.Register(Scale, "1", save);
        cvars.Register(Alpha, "0.92", save);
        cvars.Register(Deadzone, "0.24", save);
        cvars.Register(Sensitivity, "1", save);
        cvars.Register(RememberLayer, "0", save);
        cvars.Register(Sound, "1", save);
    }
}

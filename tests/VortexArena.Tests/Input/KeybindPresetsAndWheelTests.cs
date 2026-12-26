using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Input;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests.Input;

[Collection("GlobalState")]
public sealed class KeybindPresetsAndWheelTests
{
    // -------------------------------------------------------------------------------------- keybind presets

    [Fact]
    public void VortexDefault_AppliesExpectedOverridesAndDetectsPreset()
    {
        static Dictionary<string, string> StockClassicBinds() => new(StringComparer.OrdinalIgnoreCase)
        {
            ["E"] = "+hook",
            ["Q"] = "weapon_last",
            ["Z"] = "messagemode2",
            ["Y"] = "messagemode2",
            ["T"] = "messagemode",
            ["F"] = "+use",
            ["G"] = "weapon_drop",
            ["SHIFT"] = "+crouch",
        };

        var binds = StockClassicBinds();
        Assert.Equal(KeybindPresets.ClassicId, KeybindPresets.Detect(k => binds.GetValueOrDefault(k) ?? ""));

        KeybindPresets.ApplyOverrides(KeybindPresets.ResolveOrDefault(KeybindPresets.DefaultId),
            (k, cmd) => binds[k] = cmd,
            k => binds.Remove(k));

        Assert.Equal("+weapon_last_or_hook", binds["E"]);
        Assert.Equal("+weapon_wheel", binds["Q"]);
        Assert.Equal("+crouch", binds["CTRL"]);
        Assert.Equal("+crouch", binds["SHIFT"]);
        Assert.Equal("weapon_best", binds["X"]);
        Assert.False(binds.ContainsKey("Z"));
        Assert.Equal("messagemode2", binds["Y"]);
        Assert.Equal("messagemode", binds["T"]);
        Assert.Equal("+use", binds["F"]);
        Assert.Equal("weapon_drop", binds["G"]);
        Assert.Equal(KeybindPresets.DefaultId, KeybindPresets.Detect(k => binds.GetValueOrDefault(k) ?? ""));

        // Customizing one key switches detection to custom.
        binds["Q"] = "weapon_vortex";
        Assert.Equal(KeybindPresets.CustomId, KeybindPresets.Detect(k => binds.GetValueOrDefault(k) ?? ""));

        // Applying Classic Xonotic over a fresh stock load leaves stock binds untouched.
        binds = StockClassicBinds();
        KeybindPresets.ApplyOverrides(KeybindPresets.ResolveOrDefault(KeybindPresets.ClassicId),
            (k, cmd) => binds[k] = cmd,
            k => binds.Remove(k));
        Assert.Equal("+hook", binds["E"]);
        Assert.Equal("weapon_last", binds["Q"]);
        Assert.Equal("messagemode2", binds["Z"]);
        Assert.False(binds.ContainsKey("CTRL"));
        Assert.False(binds.ContainsKey("X"));
        Assert.Equal(KeybindPresets.ClassicId, KeybindPresets.Detect(k => binds.GetValueOrDefault(k) ?? ""));
    }

    // ------------------------------------------------------------------------------- context-aware +weapon_last_or_hook

    [Fact]
    public void WeaponLastOrHook_SwitchesBehaviorByOffhandHookEnabled()
    {
        BindTable.Reset();
        bool hookEnabled = false;
        var fired = new List<string>();
        try
        {
            BindTable.OffhandHookEnabled = () => hookEnabled;
            BindTable.Bind("e", "+weapon_last_or_hook");

            // Offhand hook OFF -> E triggers weapon_last, never holds Hook button.
            BindTable.HandleBind("e", true, cmd => fired.Add(cmd));
            Assert.Single(fired, "weapon_last");
            Assert.False(BindTable.HookHeld);
            BindTable.HandleBind("e", false, cmd => fired.Add(cmd));
            Assert.Single(fired);

            // Offhand hook ON -> E acts as held +hook, never triggers weapon_last.
            fired.Clear();
            hookEnabled = true;
            BindTable.HandleBind("e", true, cmd => fired.Add(cmd));
            Assert.Empty(fired);
            Assert.True(BindTable.HookHeld);

            // Even if offhand hook is toggled off mid-hold, releasing E still cleanly releases Hook.
            hookEnabled = false;
            BindTable.HandleBind("e", false, cmd => fired.Add(cmd));
            Assert.False(BindTable.HookHeld);
            Assert.Empty(fired);
        }
        finally
        {
            BindTable.Reset();
        }
    }

    // -------------------------------------------------------------------------------------- radial wheel config

    [Theory]
    [InlineData(WeaponWheelConfig.PresetCore10, 10)]
    [InlineData(WeaponWheelConfig.PresetWide8, 8)]
    public void BuiltInWheelPresets_KeepBlasterOnLayer1AndHaveExtraLayers(string presetId, int expectedLayer1Slots)
    {
        WeaponWheelConfig cfg = WeaponWheelConfig.CreatePreset(presetId);

        Assert.Equal(presetId, cfg.DetectPreset());
        Assert.True(cfg.Layers.Count >= 2);
        Assert.Equal(expectedLayer1Slots, cfg.Layers[0].Slots.Count);
        Assert.Contains(cfg.Layers[0].Slots, s => s.Kind == WheelSlotKind.Weapon && s.Value == "blaster");
        Assert.Contains(cfg.Layers[0].Slots, s => s.Kind == WheelSlotKind.Layer && s.TargetLayerIndex == 1);

        // Secondary layers include superweapons / non-core weapons and a return wedge to Layer 1.
        Assert.Contains(cfg.Layers[1].Slots, s => s.Kind == WheelSlotKind.Layer && s.TargetLayerIndex == 0);
        var allWeapons = cfg.Layers.SelectMany(l => l.Slots)
            .Where(s => s.Kind == WheelSlotKind.Weapon)
            .Select(s => s.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("fireball", allWeapons);
        Assert.Contains("vaporizer", allWeapons);
        Assert.Contains("arc", allWeapons);
    }

    [Fact]
    public void WheelConfig_SerializeParseRoundTrip_AndLayerEdits()
    {
        WeaponWheelConfig cfg = WeaponWheelConfig.CreateWide8();
        cfg.Layers[0].Name = "Primary";
        cfg.Layers[0].Slots[0] = WheelSlot.SpecialLast;
        cfg.Layers[0].Slots[1] = WheelSlot.SpecialBest;
        cfg.AddLayer("Custom Extra", 6);
        Assert.Equal(4, cfg.Layers.Count);
        Assert.Equal(WeaponWheelConfig.PresetCustom, cfg.DetectPreset());

        string raw = cfg.Serialize();
        WeaponWheelConfig parsed = WeaponWheelConfig.Parse(raw);

        Assert.Equal(4, parsed.Layers.Count);
        Assert.Equal("Primary", parsed.Layers[0].Name);
        Assert.Equal(WheelSlot.SpecialLast, parsed.Layers[0].Slots[0]);
        Assert.Equal(WheelSlot.SpecialBest, parsed.Layers[0].Slots[1]);
        Assert.Equal("Custom Extra", parsed.Layers[3].Name);
        Assert.Equal(6, parsed.Layers[3].Slots.Count);
        Assert.Equal(WheelSlot.Layer(0), parsed.Layers[3].Slots[3]);

        // Removing Layer 1 clears Layer 0's jump to 1 and shifts Layer 2's target down.
        Assert.True(parsed.RemoveLayer(1));
        Assert.Equal(3, parsed.Layers.Count);
        Assert.DoesNotContain(parsed.Layers[0].Slots, s => s.Kind == WheelSlotKind.Layer && s.TargetLayerIndex >= parsed.Layers.Count);

        // Swapping slots works in-place.
        WheelSlot before0 = parsed.Layers[0].Slots[0];
        WheelSlot before2 = parsed.Layers[0].Slots[2];
        parsed.SwapSlots(0, 0, 2);
        Assert.Equal(before2, parsed.Layers[0].Slots[0]);
        Assert.Equal(before0, parsed.Layers[0].Slots[2]);

        // Cvar load falls back cleanly to requested preset when layout is empty, and registers wheel audio default.
        var cvars = new CvarService();
        WeaponWheelCvars.RegisterDefaults(cvars);
        Assert.Equal("1", cvars.GetString(WeaponWheelCvars.Sound));
        cvars.Set(WeaponWheelCvars.Preset, WeaponWheelConfig.PresetWide8);
        WeaponWheelConfig loaded = WeaponWheelConfig.Load(cvars);
        Assert.Equal(WeaponWheelConfig.PresetWide8, loaded.DetectPreset());
    }

    // -------------------------------------------------------------------------------------- user-saved keybind profiles

    [Fact]
    public void KeybindProfiles_ValidatesNamesAndRoundTripsSaveListLoadDelete()
    {
        // Reject invalid/unsafe or reserved names.
        Assert.False(KeybindProfiles.TryValidateName("", out _, out _, out _));
        Assert.False(KeybindProfiles.TryValidateName("../evil", out _, out _, out _));
        Assert.False(KeybindProfiles.TryValidateName("foo/bar", out _, out _, out _));
        Assert.False(KeybindProfiles.TryValidateName("vortex", out _, out _, out _));
        Assert.False(KeybindProfiles.TryValidateName("Classic", out _, out _, out _));
        Assert.False(KeybindProfiles.TryValidateName("custom", out _, out _, out _));

        // Accept valid player names and derive a clean slug.
        Assert.True(KeybindProfiles.TryValidateName("  Competitive  CTF ", out string disp, out string slug, out string err));
        Assert.Equal("Competitive CTF", disp);
        Assert.Equal("competitive-ctf", slug);
        Assert.Equal("", err);
        Assert.True(KeybindProfiles.TryExtractSlug(KeybindProfiles.ProfileOptionId(slug), out string extracted));
        Assert.Equal(slug, extracted);

        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vx-keybind-profiles-" + Guid.NewGuid().ToString("N"));
        try
        {
            var binds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Q"] = "+weapon_wheel",
                ["E"] = "+weapon_last_or_hook",
                ["F"] = "+use",
                ["T"] = "messagemode",
                ["Y"] = "messagemode2",
                ["K"] = "say \"gl hf\"",
            };

            Assert.True(KeybindProfiles.Save(tempDir, "Competitive CTF", binds, out var saved, out string saveErr));
            Assert.NotNull(saved);
            Assert.Equal("", saveErr);
            Assert.Equal("competitive-ctf", saved!.Slug);
            Assert.Equal("Competitive CTF", saved.DisplayName);
            Assert.Equal(6, saved.BindCount);

            var listed = KeybindProfiles.List(tempDir);
            Assert.Single(listed);
            Assert.Equal("Competitive CTF", listed[0].DisplayName);

            Assert.True(KeybindProfiles.TryLoad(tempDir, "profile:competitive-ctf", out string loadedSlug, out string loadedName, out var loadedBinds));
            Assert.Equal("competitive-ctf", loadedSlug);
            Assert.Equal("Competitive CTF", loadedName);
            Assert.Equal(6, loadedBinds.Count);
            Assert.Contains(loadedBinds, b => b.Key == "K" && b.Command == "say \"gl hf\"");
            Assert.True(KeybindProfiles.Matches(loadedBinds, binds));

            // Changing a live bind detects drift out of the saved profile.
            binds["Q"] = "weapon_vortex";
            Assert.False(KeybindProfiles.Matches(loadedBinds, binds));

            // Delete removes the file cleanly.
            Assert.True(KeybindProfiles.Delete(tempDir, "Competitive CTF", out string deletedSlug));
            Assert.Equal("competitive-ctf", deletedSlug);
            Assert.Empty(KeybindProfiles.List(tempDir));
            Assert.False(KeybindProfiles.TryLoad(tempDir, "competitive-ctf", out _, out _, out _));
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
                System.IO.Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------------------- radial wheel math

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(10)]
    [InlineData(12)]
    public void WheelMath_HitTestMapsEverySlotCenterToExactIndex(int slotCount)
    {
        const float deadzone = 40f;
        const float probeR = 140f;

        // Deadzone returns -1 (cancel).
        Assert.Equal(-1, WeaponWheelMath.HitTest(0f, 0f, slotCount, deadzone));
        Assert.Equal(-1, WeaponWheelMath.HitTest(20f, -20f, slotCount, deadzone));
        // Outside finite outer cap returns -1 (menu click outside ring).
        Assert.Equal(-1, WeaponWheelMath.HitTest(0f, -250f, slotCount, deadzone, maxRadius: 200f));

        // Slot 0 is straight up (12 o'clock: dx = 0, dy = -probeR).
        Assert.Equal(0, WeaponWheelMath.HitTest(0f, -probeR, slotCount, deadzone));

        for (int i = 0; i < slotCount; i++)
        {
            float a = WeaponWheelMath.SlotCenterAngle(i, slotCount);
            float dx = MathF.Cos(a) * probeR;
            float dy = MathF.Sin(a) * probeR;
            Assert.Equal(i, WeaponWheelMath.HitTest(dx, dy, slotCount, deadzone));
        }
    }

    [Fact]
    public void WheelMath_ClampPointerCapsLengthWhilePreservingDirection()
    {
        var (ix, iy) = WeaponWheelMath.ClampPointer(30f, 40f, 100f);
        Assert.Equal(30f, ix, 3);
        Assert.Equal(40f, iy, 3);

        var (cx, cy) = WeaponWheelMath.ClampPointer(300f, 400f, 100f);
        Assert.Equal(60f, cx, 3);
        Assert.Equal(80f, cy, 3);
    }
}

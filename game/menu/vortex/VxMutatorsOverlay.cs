using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using VortexArena.Common.Gameplay;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Native Vortex overlay for match mutators and weapon arenas — replaces the classic <see cref="DialogMutators"/>
/// when <see cref="Vx.Enabled"/> is true while preserving every cvar, compatibility gate, and arena radio rule.
/// </summary>
public static partial class VxMutatorsOverlay
{
    private const string StartWeaponMulti =
        "g_balance_blaster_weaponstartoverride g_balance_shotgun_weaponstartoverride " +
        "g_balance_machinegun_weaponstartoverride g_balance_devastator_weaponstartoverride " +
        "g_balance_minelayer_weaponstartoverride g_balance_electro_weaponstartoverride " +
        "g_balance_crylink_weaponstartoverride g_balance_hagar_weaponstartoverride " +
        "g_balance_porto_weaponstartoverride g_balance_vaporizer_weaponstartoverride " +
        "g_balance_hook_weaponstartoverride g_balance_rifle_weaponstartoverride " +
        "g_balance_fireball_weaponstartoverride g_balance_seeker_weaponstartoverride " +
        "g_balance_tuba_weaponstartoverride g_balance_arc_weaponstartoverride " +
        "g_balance_vortex_weaponstartoverride g_balance_mortar_weaponstartoverride";

    private static readonly (string Net, string Name)[] ArenaWeapons =
    {
        ("blaster", "Blaster"),
        ("shotgun", "Shotgun"),
        ("machinegun", "MachineGun"),
        ("mortar", "Mortar"),
        ("minelayer", "Mine Layer"),
        ("electro", "Electro"),
        ("crylink", "Crylink"),
        ("vortex", "Vortex"),
        ("hagar", "Hagar"),
        ("devastator", "Devastator"),
        ("porto", "Port-O-Launch"),
        ("vaporizer", "Vaporizer"),
        ("hook", "Grappling Hook"),
        ("hlac", "Heavy Laser Assault Cannon"),
        ("rifle", "Rifle"),
        ("fireball", "Fireball"),
        ("seeker", "T.A.G. Seeker"),
        ("arc", "Arc"),
        ("ballstealer", "Ball Stealer"),
    };

    private const string ArenaTooltip =
        "Players will be given a set of weapons at spawn as well as unlimited ammo, without weapon pickups.";

    /// <summary>Open the native Vortex mutators and weapon arenas overlay.</summary>
    public static void Open(VortexMenu host, Action? onClose = null)
    {
        float availW = Mathf.Max(820f, host.Window.X / Vx.S - 96f);
        float availH = Mathf.Max(560f, host.Window.Y / Vx.S - 80f);
        float panelW = Mathf.Min(1640f, availW);
        float bodyH = Mathf.Clamp(availH - 190f, 360f, 840f);

        var panel = new VxPanel("Mutators & weapon arenas", "", gap: 12f, fill: Vx.Solid);
        panel.CustomMinimumSize = new Vector2(Vx.F(panelW), 0f);

        var refreshers = new List<Action>();
        Label helpLabel = Vx.Data(Localization.Tr("Hover or select any rule to read what it changes."), Vx.Face.Body, 17f, Vx.Muted, wrap: true);
        helpLabel.CustomMinimumSize = new Vector2(0f, Vx.F(42));

        void ShowHelp(string text)
        {
            if (text.Length > 0) helpLabel.Text = Localization.Tr(text);
        }

        float savedBloodloss = Mathf.Clamp(Cvar("g_bloodloss") >= 10f ? Cvar("g_bloodloss") : 25f, 10f, 50f);
        float savedGravity = Mathf.Clamp(Cvar("sv_gravity") is >= 80f and <= 400f ? Cvar("sv_gravity") : 200f, 80f, 400f);

        void SyncAll()
        {
            foreach (Action r in refreshers) r();
            panel.Note = SummaryText();
        }

        // ---- Left column: Gameplay + Weapon & item mutators ----
        VBoxContainer leftCol = Vx.Col(2f);
        leftCol.AddChild(SubHead("Gameplay mutators"));

        MutatorCheck AddCheck(VBoxContainer parent, string label, string cvar, string help, string on = "1", string off = "0", Func<bool>? enabled = null)
        {
            var chk = new MutatorCheck(label, help, ShowHelp, pressed =>
            {
                VxServers.Save(cvar, pressed ? on : off);
                SyncAll();
            });
            refreshers.Add(() =>
            {
                bool active = off == "-1" ? Cvar(cvar) > 0f : !Mathf.IsEqualApprox(Cvar(cvar), float.Parse(off, CultureInfo.InvariantCulture));
                chk.SetState(active, enabled?.Invoke() ?? true);
            });
            parent.AddChild(chk);
            return chk;
        }

        AddCheck(leftCol, "Dodging", "g_dodging",
            "Enable dodging (quick acceleration in a given direction). Double-tap a directional key to dodge.");
        AddCheck(leftCol, "Touch explode", "g_touchexplode",
            "Causes an explosion when two players collide.");
        AddCheck(leftCol, "Cloaked", "g_cloaked",
            "Makes all players nearly invisible, similar to the Invisibility powerup.");
        AddCheck(leftCol, "Buffs", "g_buffs",
            "Enable buff pickups (random bonuses like Medic, Invisible, etc.) on maps that support them.", on: "1", off: "-1");
        AddCheck(leftCol, "Midair", "g_midair",
            "Only possible to inflict damage on an enemy while they are airborne.");
        AddCheck(leftCol, "Vampire", "g_vampire",
            "Gain health equal to the damage you deal, allowing health well above the usual limit.",
            enabled: () => Cvar("g_instagib") == 0f);

        // Blood loss checkbox + slider
        const string bloodlossHelp =
            "Players below this health threshold suffer blood loss: impaired movement and steady health drain until healed or defeated.";
        var bloodSlider = new MutatorSlider("Health threshold", 10f, 50f, 1f, v => $"{v:0} hp", bloodlossHelp, ShowHelp, v =>
        {
            savedBloodloss = v;
            VxServers.Save("g_bloodloss", v.ToString("0", CultureInfo.InvariantCulture));
            SyncAll();
        });
        var bloodCheck = new MutatorCheck("Blood loss", bloodlossHelp, ShowHelp, pressed =>
        {
            VxServers.Save("g_bloodloss", pressed ? savedBloodloss.ToString("0", CultureInfo.InvariantCulture) : "0");
            SyncAll();
        });
        refreshers.Add(() =>
        {
            bool compat = Cvar("g_instagib") == 0f;
            float cur = Cvar("g_bloodloss");
            bool on = cur > 0f;
            if (on) savedBloodloss = Mathf.Clamp(cur, 10f, 50f);
            bloodCheck.SetState(on, compat);
            bloodSlider.SetState(savedBloodloss, compat && on);
        });
        leftCol.AddChild(bloodCheck);
        leftCol.AddChild(Vx.Pad(bloodSlider, 28f, 0f, 8f, 4f));

        // Low gravity checkbox + slider (80..400 step 8, shown as % of normal gravity)
        const string gravityHelp = "Make players and projectiles fall slower (percentage of normal gravity).";
        float normalGravity = DefaultGravity();
        var gravSlider = new MutatorSlider("Gravity", 80f, 400f, 8f, v => $"{Mathf.RoundToInt(v / normalGravity * 100f)}%", gravityHelp, ShowHelp, v =>
        {
            savedGravity = v;
            VxServers.Save("sv_gravity", v.ToString("0", CultureInfo.InvariantCulture));
            SyncAll();
        });
        var gravCheck = new MutatorCheck("Low gravity", gravityHelp, ShowHelp, pressed =>
        {
            VxServers.Save("sv_gravity", pressed ? savedGravity.ToString("0", CultureInfo.InvariantCulture) : DefaultGravityString());
            SyncAll();
        });
        refreshers.Add(() =>
        {
            float cur = Cvar("sv_gravity");
            bool on = cur > 0f && cur < DefaultGravity();
            if (on) savedGravity = Mathf.Clamp(cur, 80f, 400f);
            gravCheck.SetState(on, true);
            gravSlider.SetState(savedGravity, on);
        });
        leftCol.AddChild(gravCheck);
        leftCol.AddChild(Vx.Pad(gravSlider, 28f, 0f, 8f, 6f));

        leftCol.AddChild(Vx.Gap(h: 10f));
        leftCol.AddChild(SubHead("Weapon & item mutators"));

        AddCheck(leftCol, "Grappling Hook", "g_grappling_hook",
            "Gives all players an offhand Grappling Hook with unlimited ammo on the hook key.");
        AddCheck(leftCol, "Jetpack", "g_jetpack",
            "Players spawn with a jetpack. Double-tap jump or press the jetpack key to fly.");
        AddCheck(leftCol, "Overkill", "g_overkill",
            "Everyone spawns with a fast, high-power Overkill weapon set.");
        AddCheck(leftCol, "Invincible Projectiles", "g_invincible_projectiles",
            "Projectiles cannot be destroyed (Electro orbs can still be detonated with primary fire).",
            enabled: () => Cvar("g_instagib") == 0f);

        string newToysHelp = "Allows newer gimmicky weapons to spawn, sometimes replacing a core weapon. Weapons: " + BuildNewToysWeaponList() + ".";
        AddCheck(leftCol, "New Toys", "g_new_toys", newToysHelp, enabled: CheckCompatibilityNewToys);

        const string ntaHelp = "Automatically replace some normal map weapons with their New Toys counterparts.";
        var replaceSeg = new MutatorSegment(new[] { "Never", "Always", "Randomly" }, ntaHelp, ShowHelp, idx =>
        {
            VxServers.Save("g_new_toys_autoreplace", idx.ToString(CultureInfo.InvariantCulture));
            SyncAll();
        });
        refreshers.Add(() =>
        {
            int cur = Mathf.Clamp((int)Cvar("g_new_toys_autoreplace"), 0, 2);
            replaceSeg.SetState(cur, CheckCompatibilityNewToysAutoreplace());
        });
        leftCol.AddChild(Vx.Pad(Vx.Row(12f, Vx.T("Replacement", Vx.Face.Semi, 18f, Vx.Muted), replaceSeg), 28f, 2f, 8f, 4f));

        AddCheck(leftCol, "Rocket Flying", "g_rocket_flying",
            "Devastator rockets can be detonated immediately for mid-air boosts.",
            enabled: () => Cvar("g_instagib") == 0f);
        AddCheck(leftCol, "Piñata", "g_pinata",
            "Players drop all of their weapons when defeated instead of only the active one.",
            enabled: CheckCompatibilityPinata);
        AddCheck(leftCol, "Weapons stay", "g_weapon_stay",
            "Weapon pickups remain on the map after being collected.",
            enabled: CheckCompatibilityPinata);

        // ---- Right column: Mutually-exclusive Arena & special modes ----
        VBoxContainer rightCol = Vx.Col(4f);
        rightCol.AddChild(SubHead("Weapon arenas & special modes"));

        MutatorRadio AddRadio(string label, string help, Func<bool> isSelected, Action onPick)
        {
            var radio = new MutatorRadio(label, help, ShowHelp, () =>
            {
                onPick();
                SyncAll();
            });
            refreshers.Add(() => radio.SetSelected(isSelected()));
            rightCol.AddChild(radio);
            return radio;
        }

        MutatorRadio regularRadio = AddRadio("Regular (no arena)",
            "Standard weapon pickups and spawn loadout.",
            IsRegularArena,
            () => DialogMutatorsArenaRadio.ResetArenaCvars());

        AddRadio("Custom weapons",
            ArenaTooltip + " Pick the exact starting weapons below.",
            IsCustomWeaponArena,
            () =>
            {
                string list = MenuState.Cvars.GetString("menu_weaponarena").Trim();
                if (list.Length == 0 || list is "0" or "1" or "most" or "all")
                {
                    list = "blaster";
                    VxServers.Save("menu_weaponarena", list);
                }
                DialogMutatorsArenaRadio.ResetArenaCvars();
                VxServers.Save("g_weaponarena", list);
            });

        var weaponGrid = new GridContainer { Columns = 3, MouseFilter = Control.MouseFilterEnum.Ignore };
        weaponGrid.AddThemeConstantOverride("h_separation", Vx.P(8));
        weaponGrid.AddThemeConstantOverride("v_separation", Vx.P(4));
        foreach ((string net, string display) in ArenaWeapons)
        {
            string weaponNet = net;
            var wChk = new MutatorCheck(display, $"Include {display} in the custom weapon arena loadout.", ShowHelp, pressed =>
            {
                ToggleCustomWeapon(weaponNet, pressed);
                SyncAll();
            }, compact: true);
            wChk.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            refreshers.Add(() =>
            {
                bool has = ReadWeaponList().Contains(weaponNet, StringComparer.OrdinalIgnoreCase);
                wChk.SetState(has, CheckCompatibilityWeaponArenaWeapon());
            });
            weaponGrid.AddChild(wChk);
        }
        rightCol.AddChild(Vx.Pad(weaponGrid, 26f, 2f, 4f, 6f));

        AddRadio("Most weapons", ArenaTooltip,
            () => string.Equals(CvarString("g_weaponarena"), "most", StringComparison.OrdinalIgnoreCase),
            () => { DialogMutatorsArenaRadio.ResetArenaCvars(); VxServers.Save("g_weaponarena", "most"); });

        AddRadio("All weapons", ArenaTooltip,
            () => string.Equals(CvarString("g_weaponarena"), "all", StringComparison.OrdinalIgnoreCase),
            () => { DialogMutatorsArenaRadio.ResetArenaCvars(); VxServers.Save("g_weaponarena", "all"); });

        rightCol.AddChild(Vx.Gap(h: 8f));
        rightCol.AddChild(SubHead("Special arenas"));

        AddRadio("InstaGib",
            "Players carry only the Vaporizer — every hit kills instantly. Secondary fire is great for trickjumps.",
            () => Cvar("g_instagib") != 0f,
            () => { DialogMutatorsArenaRadio.ResetArenaCvars(); VxServers.Save("g_instagib", "1"); });

        AddRadio("NIX",
            "No Items Xonotic — no pickups; everyone fights with the same weapon, rotating periodically.",
            () => Cvar("g_nix") != 0f,
            () => { DialogMutatorsArenaRadio.ResetArenaCvars(); VxServers.Save("g_nix", "1"); });

        var nixBlaster = AddCheck(rightCol, "With blaster", "g_nix_with_blaster",
            "Always carry the Blaster as an additional weapon during NIX.",
            enabled: () => Cvar("g_nix") != 0f);
        rightCol.RemoveChild(nixBlaster);
        rightCol.AddChild(Vx.Pad(nixBlaster, 28f, 0f, 0f, 2f));

        AddRadio("No start weapons",
            "Players spawn unarmed and must collect weapons from the map.",
            () => CvarString("g_balance_blaster_weaponstartoverride") == "0",
            () =>
            {
                DialogMutatorsArenaRadio.ResetArenaCvars();
                foreach (string cv in StartWeaponMulti.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    VxServers.Save(cv, "0");
            });

        // ---- Two-column split ----
        Control leftPane = MakeColumnPane(leftCol, bodyH);
        Control rightPane = MakeColumnPane(rightCol, bodyH);
        leftPane.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        rightPane.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        leftPane.SizeFlagsStretchRatio = 0.92f;
        rightPane.SizeFlagsStretchRatio = 1.08f;

        panel.Body.AddChild(Vx.Row(16f, leftPane, rightPane));

        // ---- Description strip + footer ----
        var helpBox = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        helpBox.AddThemeStyleboxOverride("panel", new CutBox
        {
            Fill = Vx.Side,
            Bar = Vx.Blue,
            Pad = new Vector2(Vx.F(16), Vx.F(8)),
        });
        helpBox.AddChild(helpLabel);
        panel.Body.AddChild(helpBox);

        var doneBtn = new VxButton("Done", VxButton.Kind.Primary, 2, () =>
        {
            MenuState.SaveUserConfig();
            host.CloseOverlay();
        }, 160f);

        panel.Body.AddChild(Vx.Row(12f,
            new VxButton("Reset to usual", VxButton.Kind.Plain, 2, () =>
            {
                ResetAllMutators();
                SyncAll();
            }),
            Vx.Spring(),
            doneBtn));

        SyncAll();
        host.Overlay(panel, regularRadio, onClose: () =>
        {
            MenuState.SaveUserConfig();
            onClose?.Invoke();
        });
    }

    // --------------------------------------------------------------------------------------- mutator cvar rules

    private static float Cvar(string name) => MenuState.Cvars.GetFloat(name);
    private static string CvarString(string name) => MenuState.Cvars.GetString(name);

    private static bool IsRegularArena()
    {
        if (Cvar("g_instagib") != 0f || Cvar("g_nix") != 0f) return false;
        string arena = CvarString("g_weaponarena");
        if (arena.Length > 0 && arena != "0") return false;
        return CvarString("g_balance_blaster_weaponstartoverride") != "0";
    }

    private static bool IsCustomWeaponArena()
    {
        if (Cvar("g_instagib") != 0f || Cvar("g_nix") != 0f) return false;
        if (CvarString("g_balance_blaster_weaponstartoverride") == "0") return false;
        string arena = CvarString("g_weaponarena");
        return arena.Length > 0 && arena is not ("0" or "1" or "most" or "all");
    }

    private static bool CheckCompatibilityPinata()
        => Cvar("g_instagib") == 0f && Cvar("g_nix") == 0f && Cvar("g_overkill") == 0f && Cvar("g_melee_only") == 0f
           && CvarString("g_weaponarena") == "0";

    private static bool CheckCompatibilityNewToys()
    {
        if (Cvar("g_instagib") != 0f || Cvar("g_overkill") != 0f) return false;
        string arena = CvarString("g_weaponarena");
        return arena is "most" or "all" or "1" or "0" or "";
    }

    private static bool CheckCompatibilityNewToysAutoreplace()
        => Cvar("g_new_toys") != 0f && CheckCompatibilityNewToys();

    private static bool CheckCompatibilityWeaponArenaWeapon()
        => IsCustomWeaponArena();

    private static List<string> ReadWeaponList()
        => MenuState.Cvars.GetString("menu_weaponarena")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .ToList();

    private static void ToggleCustomWeapon(string net, bool include)
    {
        List<string> list = ReadWeaponList();
        list.RemoveAll(w => w.Equals(net, StringComparison.OrdinalIgnoreCase));
        if (include) list.Add(net);
        string joined = string.Join(' ', list);
        VxServers.Save("menu_weaponarena", joined);
        if (IsCustomWeaponArena())
            VxServers.Save("g_weaponarena", joined.Length > 0 ? joined : "0");
    }

    private static void ResetAllMutators()
    {
        DialogMutatorsArenaRadio.ResetArenaCvars();
        void Def(string name, string fallback)
        {
            string val = MenuState.Cvars.GetDefault(name);
            VxServers.Save(name, val.Length > 0 ? val : fallback);
        }
        Def("g_dodging", "0");
        Def("g_touchexplode", "0");
        Def("g_cloaked", "0");
        Def("g_buffs", "-1");
        Def("g_midair", "0");
        Def("g_vampire", "0");
        Def("g_bloodloss", "0");
        Def("sv_gravity", "730");
        Def("g_grappling_hook", "0");
        Def("g_jetpack", "0");
        Def("g_overkill", "0");
        Def("g_invincible_projectiles", "0");
        Def("g_new_toys", "1");
        Def("g_new_toys_autoreplace", "2");
        Def("g_rocket_flying", "0");
        Def("g_pinata", "0");
        Def("g_weapon_stay", "0");
        Def("g_nix_with_blaster", "0");
    }

    private static string SummaryText()
    {
        var active = new List<string>();
        if (Cvar("g_instagib") != 0f) active.Add("InstaGib");
        else if (Cvar("g_nix") != 0f) active.Add("NIX");
        else if (CvarString("g_balance_blaster_weaponstartoverride") == "0") active.Add("No start weapons");
        else if (CvarString("g_weaponarena") is { Length: > 0 } arena && arena != "0")
            active.Add(arena is "most" ? "Most weapons" : arena is "all" ? "All weapons" : "Custom arena");

        if (Cvar("g_overkill") != 0f) active.Add("Overkill");
        if (Cvar("g_dodging") != 0f) active.Add("Dodging");
        if (Cvar("g_grappling_hook") != 0f) active.Add("Hook");
        if (Cvar("g_jetpack") != 0f) active.Add("Jetpack");
        if (Cvar("g_buffs") > 0f) active.Add("Buffs");
        if (Cvar("g_vampire") != 0f && Cvar("g_instagib") == 0f) active.Add("Vampire");
        if (Cvar("g_bloodloss") > 0f && Cvar("g_instagib") == 0f) active.Add("Blood loss");
        if (Cvar("sv_gravity") is float grav && grav > 0f && grav < DefaultGravity()) active.Add("Low gravity");
        if (Cvar("g_midair") != 0f) active.Add("Midair");
        if (Cvar("g_touchexplode") != 0f) active.Add("Touch explode");
        if (Cvar("g_cloaked") != 0f) active.Add("Cloaked");
        if (Cvar("g_rocket_flying") != 0f && Cvar("g_instagib") == 0f) active.Add("Rocket flying");
        if (Cvar("g_pinata") != 0f && CheckCompatibilityPinata()) active.Add("Piñata");
        if (Cvar("g_weapon_stay") != 0f && CheckCompatibilityPinata()) active.Add("Weapons stay");
        if (Cvar("g_invincible_projectiles") != 0f && Cvar("g_instagib") == 0f) active.Add("Invincible projectiles");

        return active.Count == 0
            ? Localization.Tr("Usual rules")
            : string.Join(" · ", active.Take(4)) + (active.Count > 4 ? $" +{active.Count - 4}" : "");
    }

    private static float DefaultGravity()
        => float.TryParse(MenuState.Cvars.GetDefault("sv_gravity"), NumberStyles.Float,
               CultureInfo.InvariantCulture, out float g) && g > 0f ? g : 730f;

    private static string DefaultGravityString()
        => MenuState.Cvars.GetDefault("sv_gravity") is { Length: > 0 } def ? def : "730";

    private static string BuildNewToysWeaponList()
    {
        var names = new List<string>();
        foreach (Weapon w in Weapons.All)
        {
            if (NewToysMutator.IsNewToy(w.NetName))
                names.Add(string.IsNullOrEmpty(w.DisplayName) ? w.NetName : w.DisplayName);
        }
        return names.Count > 0
            ? string.Join(", ", names)
            : "T.A.G. Seeker, Mine Layer, Heavy Laser Assault Cannon, Rifle, Arc";
    }

    private static Control SubHead(string title) => Vx.Pad(VxPanel.Heading(title, null, out _, 18f), 0f, 4f, 0f, 0f);

    private static PanelContainer MakeColumnPane(Control inner, float h)
    {
        var pane = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Stop };
        pane.AddThemeStyleboxOverride("panel", new CutBox
        {
            Fill = Vx.Side,
            Edge = Vx.Light(0.10f),
            Corner = 10f,
            Pad = new Vector2(Vx.F(18), Vx.F(14)),
        });
        ScrollContainer scroll = Vx.Scroll(inner);
        scroll.CustomMinimumSize = new Vector2(0f, Vx.F(h));
        pane.AddChild(scroll);
        return pane;
    }

    // --------------------------------------------------------------------------------------- compact controls

    private sealed partial class MutatorCheck : VxItem
    {
        private readonly string _label;
        private readonly float _font;
        private bool _on;

        public MutatorCheck(string label, string help, Action<string> showHelp, Action<bool> changed, bool compact = false)
        {
            _label = Localization.Tr(label);
            _font = compact ? 17f : 18f;
            TooltipText = Localization.Tr(help);
            CustomMinimumSize = new Vector2(Vx.F(compact ? 140f : 220f), Vx.F(compact ? 29f : 30f));
            SizeFlagsHorizontal = SizeFlags.ExpandFill;
            OnFocus = () => showHelp(help);
            MouseEntered += () => showHelp(help);
            OnPress = () => changed(!_on);
        }

        public void SetState(bool on, bool enabled)
        {
            _on = on;
            Disabled = !enabled;
            QueueRedraw();
        }

        protected override void Paint()
        {
            if (Hot) DrawRect(Box, Vx.Light(0.09f));
            float cy = Size.Y * 0.5f;
            float box = _font <= 17f ? 16f : 18f;
            float padX = Vx.F(6);
            if (Disabled)
            {
                float s = Vx.F(box);
                var r = new Rect2(padX, Mathf.Round(cy - s * 0.5f), s, s);
                if (_on) DrawRect(r, Vx.A(Vx.Blue, 0.3f));
                Vx.Outline(this, r, Vx.A(Vx.Muted, 0.35f), Vx.L(1.5f));
            }
            else
            {
                Tick(padX, cy, _on, box);
            }
            Color ink = Disabled ? Vx.A(Vx.Muted, 0.45f) : _on || Hot ? Vx.Frost : Vx.ChipText;
            float tx = padX + Vx.F(box + 11f);
            Put(tx, cy, _label, Vx.Face.Semi, _font, ink, Mathf.Max(0f, Size.X - tx - Vx.F(6)));
        }
    }

    private sealed partial class MutatorRadio : VxItem
    {
        private readonly string _label;

        public MutatorRadio(string label, string help, Action<string> showHelp, Action pick)
        {
            _label = Localization.Tr(label);
            TooltipText = Localization.Tr(help);
            CustomMinimumSize = new Vector2(0f, Vx.F(36));
            SizeFlagsHorizontal = SizeFlags.ExpandFill;
            OnFocus = () => showHelp(help);
            MouseEntered += () => showHelp(help);
            OnPress = pick;
        }

        public void SetSelected(bool selected)
        {
            Selected = selected;
            QueueRedraw();
        }

        protected override void Paint()
        {
            if (Selected)
            {
                DrawRect(Box, Vx.A(Vx.Blue, 0.16f));
                DrawRect(new Rect2(0f, 0f, Vx.L(4), Size.Y), Vx.Blue);
            }
            else if (Hot)
            {
                DrawRect(Box, Vx.Light(0.09f));
            }
            float cy = Size.Y * 0.5f;
            Vector2 c = new(Vx.F(18), cy);
            float r = Vx.F(8.5f);
            DrawArc(c, r, 0f, Mathf.Tau, 24, Selected ? Vx.Blue : Vx.A(Vx.Muted, Hot ? 1f : 0.7f), Vx.L(1.75f), true);
            if (Selected) DrawCircle(c, r * 0.52f, Vx.Blue);
            Put(Vx.F(38), cy, _label, Vx.Face.Semi, 19f, Selected || Hot ? Vx.Frost : Vx.ChipText, Size.X - Vx.F(46));
        }
    }

    private sealed partial class MutatorSlider : VxItem
    {
        private readonly string _label;
        private readonly float _min, _max, _step;
        private readonly Func<float, string> _format;
        private readonly Action<float> _changed;
        private float _value;
        private bool _drag;

        public MutatorSlider(string label, float min, float max, float step, Func<float, string> format, string help, Action<string> showHelp, Action<float> changed)
        {
            (_label, _min, _max, _step, _format, _changed) = (Localization.Tr(label), min, max, step, format, changed);
            _value = min;
            TooltipText = Localization.Tr(help);
            CustomMinimumSize = new Vector2(0f, Vx.F(42));
            SizeFlagsHorizontal = SizeFlags.ExpandFill;
            OnFocus = () => showHelp(help);
            MouseEntered += () => showHelp(help);
        }

        public void SetState(float value, bool enabled)
        {
            _value = Mathf.Clamp(value, _min, _max);
            Disabled = !enabled;
            QueueRedraw();
        }

        protected override void Paint()
        {
            Color ink = Disabled ? Vx.A(Vx.Muted, 0.45f) : Hot ? Vx.Frost : Vx.ChipText;
            Put(0f, Vx.F(12), _label, Vx.Face.Medium, 17f, ink);
            Put(0f, Vx.F(12), _format(_value), Vx.Face.Semi, 18f, Disabled ? ink : Vx.Frost, Size.X, 1);
            float gap = Vx.F(3);
            Color bar = Disabled ? Vx.A(Vx.Muted, 0.35f) : Vx.Blue;
            VxBlocks.Paint(this, 0f, Vx.F(30), (Size.X - 19f * gap) / 20f, gap, (_value - _min) / (_max - _min), bar);
        }

        public override void _GuiInput(InputEvent e)
        {
            if (Disabled) return;
            if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left } b)
            {
                AcceptEvent();
                _drag = b.Pressed;
                if (b.Pressed) MoveTo(b.Position.X / Mathf.Max(1f, Size.X) * (_max - _min) + _min);
            }
            else if (e is InputEventMouseMotion m && _drag) MoveTo(m.Position.X / Mathf.Max(1f, Size.X) * (_max - _min) + _min);
            else if (VxKey.Is(e, VxKey.Left, true)) { AcceptEvent(); MoveTo(_value - _step); }
            else if (VxKey.Is(e, VxKey.Right, true)) { AcceptEvent(); MoveTo(_value + _step); }
        }

        private void MoveTo(float v)
        {
            v = Mathf.Clamp(Mathf.Round((v - _min) / _step) * _step + _min, _min, _max);
            if (Mathf.IsEqualApprox(v, _value)) return;
            _value = v;
            QueueRedraw();
            _changed(v);
        }
    }

    private sealed partial class MutatorSegment : HBoxContainer
    {
        private readonly List<VxItem> _items = new();
        private int _index;

        public MutatorSegment(IReadOnlyList<string> labels, string help, Action<string> showHelp, Action<int> changed)
        {
            AddThemeConstantOverride("separation", (int)Vx.L(3));
            MouseFilter = MouseFilterEnum.Ignore;
            for (int i = 0; i < labels.Count; i++)
            {
                int at = i;
                string text = Localization.Tr(labels[i]);
                var it = new VxItem(0f, 30f, x =>
                {
                    Color bg = x.Disabled ? Vx.Light(x.Selected ? 0.14f : 0.05f)
                        : x.Selected ? Vx.Look == Vx.Finish.Slipstream ? Vx.Frost : Vx.Blue
                        : Vx.Light(x.Hot ? 0.22f : 0.10f);
                    Color ink = x.Disabled
                        ? (x.Selected ? Vx.A(Vx.Frost, 0.55f) : Vx.A(Vx.Muted, 0.45f))
                        : (x.Selected ? Vx.Ink : Vx.Frost);
                    x.DrawRect(x.Box, bg);
                    x.Put(0f, x.Size.Y * 0.5f, text, Vx.Face.Semi, 17f, ink, x.Size.X, 0);
                }, () =>
                {
                    if (at == _index) return;
                    _index = at;
                    changed(at);
                }) { TooltipText = Localization.Tr(help), OnFocus = () => showHelp(help) };
                it.MouseEntered += () => showHelp(help);
                it.CustomMinimumSize = new Vector2(Vx.Width(text, Vx.Face.Semi, 17f) + Vx.F(26), Vx.F(30));
                _items.Add(it);
                AddChild(it);
            }
        }

        public void SetState(int index, bool enabled)
        {
            _index = index;
            for (int i = 0; i < _items.Count; i++)
            {
                _items[i].Selected = i == index;
                _items[i].Disabled = !enabled;
                _items[i].QueueRedraw();
            }
        }
    }
}

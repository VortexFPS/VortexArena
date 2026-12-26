using Godot;

namespace VortexArena.Game.Menu;

/// <summary>
/// The Misc settings tab — <c>XonoticMiscSettingsTab_fill</c> (qcsrc/menu/xonotic/dialog_settings_misc.qc), TD for TD
/// on its 15.5 x 6.2 grid: Network and HTTP downloads on the left, Other on the right, "Apply immediately"
/// (<c>menu_restart</c>, live once the text shadow setting changes) along the bottom. "Advanced settings..." opens
/// the cvar list (<see cref="DialogCvarList"/>) and "Factory reset" its confirmation (<see cref="DialogSettingsReset"/>),
/// as the QC opens main.cvarsDialog and main.resetDialog.
/// </summary>
public partial class DialogSettingsMisc : QcTab
{
    public DialogSettingsMisc() : base(rows: 15.5f, columns: 6.2f, intendedWidth: 0.9f) { }

    protected override void Fill()
    {
        var apply = Qc.Command("Apply immediately", "menu_restart");
        QcApplyOnChange.Bind(apply, "r_textshadow");

        TR();
            TD(1, 3, Qc.Header("Network"));
        TR();
            TD(1, 3, Qc.Check(0, "shownetgraph", "Show netgraph", "Show a graph of packet sizes and other information"));
        TR();
            TD(1, 3, Qc.Check(0, "cl_netrepeatinput", "Packet loss compensation", "Each packet includes a copy of the previous message"));
        TR();
            TD(1, 3, Qc.Check(0, "cl_movement_errorcompensation", "Movement prediction error compensation")).Dep("cl_movement", 1, 1);
        TR();
            if (VortexArena.Legacy.Menu.MenuEngineCvarInfo.IsEngineCvar("crypto_aeslevel"))
                TD(1, 3, Qc.CheckEx(2, 1, "crypto_aeslevel", "Use encryption (AES) when available"));
        TR();
        TR();
            TD(1, 3, Qc.Header("HTTP downloads"));
        TR();
            TD(1, 1, Qc.Label("Simultaneous:"));
            TD(1, 2, Qc.Slider(1, 5, 1, "cl_curl_maxdownloads", "Maximum number of concurrent HTTP downloads"));
        TR();
            TD(1, 1, Qc.Label("Bandwidth limit:"));
            var speed = Qc.Mixed("cl_curl_maxspeed");
            foreach (int kib in new[] { 64, 128, 256, 512 })
                speed.Add(string.Format(Localization.Tr("{0} KiB/s"), kib), kib);
            foreach (int mib in new[] { 1, 2, 4, 8 })
                speed.Add(string.Format(Localization.Tr("{0} MiB/s"), mib), mib * 1024);
            TD(1, 2, speed.Add("Unlimited", 0).Done());
        // Not in the QC tab: this port's own.
        TR();
        TR();
            TD(1, 3, Qc.Header("Weapon prediction"));
        TR();
            TD(1, 1.5f, Predict("cl_predict_weapons", "Fire at once",
                "Shots, ammo and weapon changes show without waiting for the server"));
            TD(1, 1.5f, Predict("cl_predict_push", "Rocket jumps", "Your own explosions push you without waiting for the server"));
        TR();
            TD(1, 1.5f, Predict("cl_predict_hits", "Hits", "Hit sounds and damage numbers come with the shot"));
            TD(1, 1.5f, Predict("cl_predict_kills", "Kills", "The server has to allow it, because the game then knows the health of enemies in view"));
        TR();
            TD(1, 3, Predict("cl_predict_projectile_hits", "Projectile hits", "With Hits enabled, predict close projectile hits even though moving targets may dodge"));
        TR();
            TD(1, 1, Qc.Label("Projectiles:"));
            TD(1, 2, Qc.Mixed("cl_predict_projectiles", "Whether your own projectiles ease back to where the server has them or stay ahead")
                .Add("From the server", 0).Add("At once, eased", 1).Add("At once, kept ahead", 2).Done());

        GotoRC(0, 3.2f); SetFirstColumn(CurrentColumn);
            TD(1, 3, Qc.Header("Other"));
        TR();
            TD(1, 1, Qc.Label("Menu tooltips:"));
            TD(1, 2, Qc.Mixed("menu_tooltips",
                    "Menu tooltips: disabled, standard or advanced (also shows cvar or console command bound to the menu item)")
                .Add("Disabled", 0).Add("Standard", 1).Add("Advanced", 2).Done(1.2f));
        TR();
            TD(1, 1, Qc.Label("Menu animations:"));
            TD(1, 2, Qc.Mixed("menu_animations", "How fast animations in the menu occur", "S")
                .Add("Disabled", 0).AddRange(0.05f, 0.5f, 0.05f).Done(1.2f));
        TR();
            TD(1, 3, Qc.Check(0, "r_textshadow", "Text shadow", "Draw a shadow behind all text to improve readability"));
        TR();
            TD(1, 3, Qc.Check(0, "showtime", "Show current date and time", "Show current date and time of day, useful on screenshots"))
                .Multi("showtime", "showdate");
        TR();
        TR();
            TDempty(0.5f);
            TD(1, 2, Qc.Button("Map Editor Settings…", () => Menu?.Push(new DialogEditorSettings()),
                "Configure map editor workspaces, per-workspace keys, grid, lighting, hints, and accessibility"));
        TR();
            TDempty(0.5f);
            TD(1, 2, Qc.Button("Advanced settings...", () => Menu?.Push(new DialogCvarList()),
                "Advanced settings where you can tweak every single variable of the game"));
        TR();
            TDempty(0.5f);
            TD(1, 2, Qc.Button("Use the Vortex menu", () =>
            {
                MenuState.Cvars.Set(Vortex.Vx.StyleCvar, "vortex");
                MenuState.Cvars.MarkArchived(Vortex.Vx.StyleCvar);
                MenuState.SaveUserConfig();
                MenuCommand.Run("menu_restart");
            }, "Go back to the Vortex Arena menu in place of this one"));
        TR();
            TDempty(0.5f);
            TD(1, 2, Qc.Button("Factory reset", () => Menu?.Push(new DialogSettingsReset()), tint: new Color(1, 0, 0)));

        GotoRC(Rows - 1, 0);
            TD(1, Columns, apply);
    }

    /// <summary>A check box that says so when the server of the running match decides the setting for everyone.</summary>
    private static CvarValueCheckBox Predict(string cvar, string text, string tooltip)
    {
        CvarValueCheckBox box = Qc.Check(0, cvar, text, tooltip);
        string own = box.Text;
        int shown = 1;
        return box.DepFunc(() =>
        {
            int rule = MenuCommand.ServerRule(cvar);
            if (rule != shown)
            {
                shown = rule;
                box.Text = rule == 1 ? own : $"{own} {Localization.Tr(rule == 0 ? "(server: off)" : "(server: on)")}";
            }
            return true;
        });
    }
}

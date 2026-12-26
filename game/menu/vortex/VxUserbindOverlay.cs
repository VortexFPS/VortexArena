using System;
using System.Collections.Generic;
using Godot;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Native Vortex overlay for editing a custom <c>userbind1</c>..<c>userbind32</c> command slot — replaces the classic
/// <see cref="DialogUserbindEdit"/> when <see cref="Vx.Enabled"/> is true.
/// </summary>
public static class VxUserbindOverlay
{
    /// <summary>Open the native Vortex user-bind editor for <paramref name="userbind"/> (e.g. <c>"userbind1"</c>).</summary>
    public static void Open(VortexMenu host, string userbind, Action? onSaved = null)
    {
        string prefix = string.IsNullOrWhiteSpace(userbind) ? "userbind1" : userbind.Trim();
        float availW = Mathf.Max(600f, host.Window.X / Vx.S - 96f);
        float panelW = Mathf.Min(880f, availW);

        var panel = new VxPanel("User defined key bind", prefix, gap: 14f, fill: Vx.Solid);
        panel.CustomMinimumSize = new Vector2(Vx.F(panelW), 0f);

        panel.Body.AddChild(Vx.T(
            "Give this slot a name and the console command to run when pressed or released. Bind its key under Settings › Keys › User defined.",
            Vx.Face.Body, 18f, Vx.ChipText, wrap: true));

        // Show currently bound key(s) for +userbindN
        List<string> boundKeys = QcKeyBinder.KeysFor($"+{prefix}");
        var bindStrip = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(34)), MouseFilter = Control.MouseFilterEnum.Ignore };
        bindStrip.Draw += () =>
        {
            float cy = bindStrip.Size.Y * 0.5f;
            float x = Vx.Text(bindStrip, 0f, cy, Localization.Tr("Bound key:"), Vx.Face.Medium, 18f, Vx.Muted) + Vx.F(12);
            if (boundKeys.Count == 0)
            {
                Vx.Text(bindStrip, x, cy, Localization.Tr("Not bound yet"), Vx.Face.Semi, 18f, Vx.Muted);
                return;
            }
            foreach (string k in boundKeys)
                x += VxPaint.KeyCap(bindStrip, x, cy, VxSettingRow.KeyName(k), 18f) + Vx.F(8);
        };
        panel.Body.AddChild(bindStrip);

        LineEdit MakeField(string label, string cvar, string placeholder)
        {
            string initial = MenuState.Cvars.GetString(cvar);
            var box = new LineEdit
            {
                Text = initial,
                PlaceholderText = Localization.Tr(placeholder),
                CaretColumn = initial.Length,
                CustomMinimumSize = new Vector2(0f, Vx.F(42)),
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            };
            panel.Body.AddChild(Vx.Col(6f, Vx.T(label, Vx.Face.Semi, 18f, Vx.Frost), box));
            return box;
        }

        LineEdit nameBox = MakeField("Name", prefix + "_description", "e.g. Drop flag + team callout");
        LineEdit pressBox = MakeField("Command when pressed", prefix + "_press", "e.g. say_team Dropping flag!; dropweapon");
        LineEdit releaseBox = MakeField("Command when released", prefix + "_release", "Optional command when key is released");

        void SaveAndClose()
        {
            VxServers.Save(prefix + "_description", nameBox.Text);
            VxServers.Save(prefix + "_press", pressBox.Text);
            VxServers.Save(prefix + "_release", releaseBox.Text);
            MenuState.SaveUserConfig();
            host.CloseOverlay();
            onSaved?.Invoke();
        }

        nameBox.TextSubmitted += _ => pressBox.GrabFocus();
        pressBox.TextSubmitted += _ => releaseBox.GrabFocus();
        releaseBox.TextSubmitted += _ => SaveAndClose();

        var clearBtn = new VxButton("Clear", VxButton.Kind.Plain, 2, () =>
        {
            nameBox.Text = "";
            pressBox.Text = "";
            releaseBox.Text = "";
            nameBox.GrabFocus();
        });
        var cancelBtn = new VxButton("Cancel", VxButton.Kind.Plain, 2, () => host.CloseOverlay(), 140f);
        var saveBtn = new VxButton("Save", VxButton.Kind.Primary, 2, SaveAndClose, 160f);

        panel.Body.AddChild(Vx.Pad(Vx.Row(12f, clearBtn, Vx.Spring(), cancelBtn, saveBtn), 0f, 8f, 0f, 0f));

        host.Overlay(panel, nameBox);
    }
}

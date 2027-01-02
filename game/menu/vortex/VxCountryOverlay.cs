using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Game.Hud;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>The list of countries a player can show beside their name, with a box to search it.</summary>
public static class VxCountryOverlay
{
    public static void Open(VortexMenu host)
    {
        string now = Countries.Normalize(MenuState.Cvars.GetString("cl_country"));
        var panel = new VxPanel("Country", "The game never works it out by itself.", 12f, Vx.Solid) { CustomMinimumSize = new Vector2(Vx.F(560f), 0f) };
        var rows = new List<(string Name, VxItem Item)>();
        VxItem? current = null;

        void Add(VBoxContainer list, string code, string name)
        {
            var row = new VxItem(0f, 42f, x =>
            {
                if (x.Selected) x.PickedBack(); else if (x.Hot) x.DrawRect(x.Box, Vx.Light(0.14f));
                CountryFlag.Draw(x, code, Vx.F(16), x.Size.Y * 0.5f, Vx.F(21), 1f);
                x.Put(Vx.F(58), x.Size.Y * 0.5f, name, Vx.Face.Semi, 20f, null, x.Size.X - Vx.F(70));
            }, () =>
            {
                host.CloseOverlay();
                VxServers.Save("cl_country", code);
            }) { Selected = code == now };
            if (row.Selected) current = row;
            rows.Add((name, row));
            list.AddChild(row);
        }

        VBoxContainer list = Vx.Col(0f);
        Add(list, "", Localization.Tr("None"));
        foreach ((string code, string name) in Countries.All) Add(list, code, Localization.Tr(name));

        LineEdit search = VxControl.Search("", "Search", 0f, text =>
        {
            foreach ((string name, VxItem item) in rows) item.Visible = name.Contains(text.Trim(), StringComparison.CurrentCultureIgnoreCase);
        });
        search.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        search.TextSubmitted += _ => rows.Find(r => r.Item.Visible).Item?.GrabFocus();
        panel.Body.AddChild(search);
        ScrollContainer scroll = Vx.Scroll(list);
        scroll.CustomMinimumSize = new Vector2(0f, Mathf.Min(host.Window.Y * 0.6f, Vx.F(560f)));
        panel.Body.AddChild(scroll);
        panel.Body.AddChild(Vx.Row(12f, new VxButton("Cancel", VxButton.Kind.Plain, 2, host.CloseOverlay, 160f)));
        // Typing searches right away. A gamepad has no keys to type with, so it starts in the list.
        host.Overlay(panel, Vx.OnPad ? current : search);
        if (!Vx.OnPad && current is not null)
            Callable.From(() => { if (GodotObject.IsInstanceValid(current)) scroll.EnsureControlVisible(current); }).CallDeferred();
    }
}

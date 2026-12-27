using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Native Vortex overlay for inspecting and editing every console variable — replaces the classic
/// <see cref="DialogCvarList"/> when <see cref="Vx.Enabled"/> is true while preserving its glob search,
/// modified/description filters, and forced-archive / revert-archive persistence rules.
/// </summary>
public static class VxCvarListOverlay
{
    private const int SortName = 1, SortValue = 2, SortSaved = 3;

    private static CvarService Cvars => MenuState.Cvars;

    /// <summary>Open the native Vortex console variable browser overlay.</summary>
    public static void Open(VortexMenu host, Action? onClose = null)
    {
        float availW = Mathf.Max(820f, host.Window.X / Vx.S - 96f);
        float availH = Mathf.Max(560f, host.Window.Y / Vx.S - 96f);
        float panelW = Mathf.Min(1660f, availW);
        float tableH = Mathf.Clamp(availH - 430f, 240f, 540f);

        var panel = new VxPanel("Console variables", "", gap: 12f, fill: Vx.Solid);
        panel.CustomMinimumSize = new Vector2(Vx.F(panelW), 0f);

        var names = new List<string>();
        string filterText = "";
        int sortKey = SortName;
        bool sortDown = false;
        string selectedName = "";
        string selectedDefault = "";
        bool needsForcing = false;
        bool suppressValueSignal = false;

        // ---- Filter bar ----
        LineEdit filterBox = VxControl.Search("", "Filter by name, wildcard (*), or description...", 0f, null);
        filterBox.ClearButtonEnabled = true;
        filterBox.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;

        bool onlyModified = Cvars.GetFloat("menu_cvarlist_onlymodified") != 0f;
        bool searchDesc = Cvars.GetFloat("menu_cvarlist_descriptions") != 0f;

        VxTable table = null!;
        Label nameLabel = Vx.Data("", Vx.Face.Display, 22f, Vx.Cyan).Clip();
        Label typeLabel = Vx.Data("", Vx.Face.Semi, 17f, Vx.Muted);
        LineEdit valueBox = new()
        {
            CustomMinimumSize = new Vector2(0f, Vx.F(40)),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        VxButton revertBtn = null!;
        Label copyFeedback = Vx.Data("", Vx.Face.Semi, 16f, Vx.Green);
        Label descLabel = Vx.Data("", Vx.Face.Body, 17f, Vx.ChipText, wrap: true);
        descLabel.CustomMinimumSize = new Vector2(0f, Vx.F(44));

        string SaveLabel(string name, out bool willNeedForcing, out VxPaint.Tone chipTone, out string chipText)
        {
            if (HasWord(Cvars.GetString("menu_forced_saved_cvars"), name))
            {
                willNeedForcing = false;
                chipTone = VxPaint.Tone.Cyan;
                chipText = Localization.Tr("Forced");
                return Localization.Tr("forced to be saved to config.cfg");
            }
            if (HasWord(Cvars.GetString("menu_reverted_nonsaved_cvars"), name))
            {
                willNeedForcing = true;
                chipTone = VxPaint.Tone.Plain;
                chipText = Localization.Tr("Temp");
                return Localization.Tr("will not be saved");
            }
            if (Cvars.IsArchived(name))
            {
                willNeedForcing = false;
                chipTone = VxPaint.Tone.Green;
                chipText = Localization.Tr("Saved");
                return Localization.Tr("will be saved to config.cfg");
            }
            willNeedForcing = true;
            chipTone = VxPaint.Tone.Plain;
            chipText = Localization.Tr("Temp");
            return Localization.Tr("will not be saved");
        }

        void UpdateInspectorType()
        {
            if (selectedName.Length == 0)
            {
                typeLabel.Text = "";
                needsForcing = false;
                return;
            }
            typeLabel.Text = SaveLabel(selectedName, out needsForcing, out _, out _);
        }

        void UpdateRevertButton(string cur)
        {
            string defShown = selectedDefault.Length > 14 ? selectedDefault[..13] + "…" : selectedDefault;
            string caption = defShown.Length > 0 ? $"{Localization.Tr("Reset")} ({defShown})" : Localization.Tr("Reset to empty");
            revertBtn.Caption = caption;
            revertBtn.CustomMinimumSize = new Vector2(Mathf.Max(Vx.F(120), Vx.Width(caption, Vx.Face.Display, 18f) + Vx.F(32)), Vx.F(33));
            revertBtn.Disabled = cur == selectedDefault && !HasWord(Cvars.GetString("menu_forced_saved_cvars"), selectedName);
            revertBtn.QueueRedraw();
        }

        void SelectCvar(string name)
        {
            selectedName = name;
            copyFeedback.Text = "";
            if (name.Length == 0)
            {
                selectedDefault = "";
                nameLabel.Text = Localization.Tr("No variable selected");
                typeLabel.Text = "";
                descLabel.Text = "";
                suppressValueSignal = true;
                valueBox.Text = "";
                valueBox.Editable = false;
                suppressValueSignal = false;
                revertBtn.Caption = Localization.Tr("Reset");
                revertBtn.CustomMinimumSize = new Vector2(Vx.F(120), Vx.F(33));
                revertBtn.Disabled = true;
                revertBtn.QueueRedraw();
                return;
            }

            selectedDefault = Cvars.GetDefault(name);
            nameLabel.Text = name;
            string desc = Cvars.GetDescription(name);
            descLabel.Text = desc.Length > 0 ? desc : Localization.Tr("No description available.");
            UpdateInspectorType();

            string cur = Cvars.GetString(name);
            suppressValueSignal = true;
            valueBox.Editable = true;
            valueBox.Text = cur;
            valueBox.CaretColumn = cur.Length;
            suppressValueSignal = false;

            UpdateRevertButton(cur);
        }

        void ApplyValueEdit(string newValue)
        {
            if (selectedName.Length == 0) return;
            Cvars.Set(selectedName, newValue);
            if (needsForcing)
            {
                Cvars.MarkArchived(selectedName);
                SetWordList("menu_reverted_nonsaved_cvars", RemoveWord(Cvars.GetString("menu_reverted_nonsaved_cvars"), selectedName));
                string forced = Cvars.GetString("menu_forced_saved_cvars");
                SetWordList("menu_forced_saved_cvars", forced.Length == 0 ? selectedName : forced + " " + selectedName);
                UpdateInspectorType();
            }
            UpdateRevertButton(newValue);
            table.QueueRedraw();
        }

        void RevertSelected()
        {
            if (selectedName.Length == 0) return;
            suppressValueSignal = true;
            valueBox.Text = selectedDefault;
            valueBox.CaretColumn = selectedDefault.Length;
            suppressValueSignal = false;
            Cvars.Set(selectedName, selectedDefault);

            string forced = Cvars.GetString("menu_forced_saved_cvars");
            if (HasWord(forced, selectedName))
            {
                SetWordList("menu_forced_saved_cvars", RemoveWord(forced, selectedName));
                string reverted = Cvars.GetString("menu_reverted_nonsaved_cvars");
                SetWordList("menu_reverted_nonsaved_cvars", reverted.Length == 0 ? selectedName : reverted + " " + selectedName);
                Cvars.UnmarkArchived(selectedName);
            }
            UpdateInspectorType();
            revertBtn.Disabled = true;
            revertBtn.QueueRedraw();
            if (onlyModified) Reload(keepSelection: false);
            else table.QueueRedraw();
        }

        void Reload(bool keepSelection = true)
        {
            string pattern = filterText.Trim();
            if (pattern == "*")
                pattern = "";
            else if (pattern.Length > 0)
            {
                bool isPattern = pattern.Contains('*') || pattern.Contains('?');
                pattern = pattern.ToLowerInvariant();
                if (!isPattern) pattern = "*" + pattern + "*";
            }

            names.Clear();
            foreach (string name in Cvars.Names)
            {
                if (name.StartsWith('_')) continue;
                if (onlyModified && Cvars.GetString(name) == Cvars.GetDefault(name)) continue;
                if (pattern.Length > 0
                    && !ConsoleSearch.Glob(name.ToLowerInvariant(), pattern)
                    && (!searchDesc || !ConsoleSearch.Glob(Cvars.GetDescription(name).ToLowerInvariant(), pattern)))
                    continue;
                names.Add(name);
            }

            int dir = sortDown ? -1 : 1;
            names.Sort((a, b) =>
            {
                int cmp = sortKey switch
                {
                    SortValue => string.Compare(Cvars.GetString(a), Cvars.GetString(b), StringComparison.OrdinalIgnoreCase),
                    SortSaved => SavedRank(a).CompareTo(SavedRank(b)),
                    _ => string.Compare(a, b, StringComparison.Ordinal),
                } * dir;
                return cmp != 0 ? cmp : string.Compare(a, b, StringComparison.Ordinal);
            });

            table.Count = names.Count;
            panel.Note = names.Count == 1
                ? Localization.Tr("1 result")
                : Localization.Tr("%d results").Replace("%d", names.Count.ToString(CultureInfo.InvariantCulture));

            if (names.Count == 0)
            {
                table.Selected = -1;
                SelectCvar("");
                return;
            }

            int idx = keepSelection && selectedName.Length > 0 ? names.IndexOf(selectedName) : -1;
            if (idx < 0) idx = 0;
            // Don't scroll before the table has been laid out (Size.Y == 0 would scroll past row 0).
            table.Select(idx, reveal: table.Size.Y > Vx.F(40));
        }

        var modCheck = new VxCheck("Modified only", onlyModified, on =>
        {
            onlyModified = on;
            VxServers.Save("menu_cvarlist_onlymodified", on ? "1" : "0");
            Reload(keepSelection: false);
        });
        var descCheck = new VxCheck("Search descriptions", searchDesc, on =>
        {
            searchDesc = on;
            VxServers.Save("menu_cvarlist_descriptions", on ? "1" : "0");
            Reload(keepSelection: false);
        });

        filterBox.TextChanged += t =>
        {
            filterText = t;
            Reload(keepSelection: false);
        };
        filterBox.TextSubmitted += _ => table.GrabFocus();

        panel.Body.AddChild(Vx.Row(16f, filterBox, modCheck, descCheck));

        // ---- Virtualized VxTable ----
        table = new VxTable(42f)
        {
            CustomMinimumSize = new Vector2(0f, Vx.F(tableH)),
            Columns = new VxTable.Column[]
            {
                new(Localization.Tr("Variable"), 0f, -1, SortName),
                new(Localization.Tr("Value"), 340f, -1, SortValue),
                new(Localization.Tr("Default"), 240f, -1, 0),
                new(Localization.Tr("Persistence"), 136f, 0, SortSaved),
            },
            SortKey = sortKey,
            SortDown = sortDown,
            Empty = Localization.Tr("No console variables match this filter."),
            OnSelect = row => { if (row >= 0 && row < names.Count) SelectCvar(names[row]); },
            OnActivate = _ => { if (valueBox.Editable) { valueBox.GrabFocus(); valueBox.SelectAll(); } },
            OnSort = key =>
            {
                if (sortKey == key) sortDown = !sortDown;
                else { sortKey = key; sortDown = false; }
                table.SortKey = sortKey;
                table.SortDown = sortDown;
                Reload(keepSelection: true);
            },
            Cell = (t, row, col, cell, sel) =>
            {
                if (row < 0 || row >= names.Count) return;
                string k = names[row];
                string v = Cvars.GetString(k);
                string d = Cvars.GetDefault(k);
                bool changed = v != d;
                SaveLabel(k, out bool temp, out VxPaint.Tone tone, out string chip);

                float cy = cell.Position.Y + cell.Size.Y * 0.5f;
                float pad = Vx.F(10);
                float x = cell.Position.X + pad;
                float w = Mathf.Max(0f, cell.Size.X - pad * 2f);
                Color nameInk = sel
                    ? (changed ? new Color("8a4200") : Vx.Ink)
                    : (changed ? Vx.Amber : (temp ? Vx.A(Vx.Frost, 0.68f) : Vx.Frost));
                Color valInk = sel
                    ? (changed ? new Color("8a4200") : Vx.Ink)
                    : (changed ? Vx.Amber : (temp ? Vx.A(Vx.ChipText, 0.65f) : Vx.ChipText));
                Color dimInk = sel ? Vx.MutedInk : Vx.Muted;

                switch (col)
                {
                    case 0:
                        if (changed)
                        {
                            float dot = Vx.F(7);
                            t.DrawRect(new Rect2(x, Mathf.Round(cy - dot * 0.5f), dot, dot), sel ? new Color("8a4200") : Vx.Amber);
                            x += Vx.F(14);
                            w = Mathf.Max(0f, w - Vx.F(14));
                        }
                        Vx.Text(t, x, cy, k, Vx.Face.Semi, 18f, nameInk, w);
                        break;
                    case 1:
                        Vx.Text(t, x, cy, v.Length > 0 ? v : "\"\"", Vx.Face.Medium, 18f, valInk, w);
                        break;
                    case 2:
                        Vx.Text(t, x, cy, d.Length > 0 ? d : "\"\"", Vx.Face.Medium, 17f, dimInk, w);
                        break;
                    case 3:
                        float cw = VxPaint.ChipWidth(chip, 15f);
                        VxPaint.Chip(t, cell.Position.X + (cell.Size.X - cw) * 0.5f, cy, chip, tone, sel, size: 15f);
                        break;
                }
            },
        };

        var tableFrame = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        tableFrame.AddThemeStyleboxOverride("panel", new CutBox { Fill = Vx.Side, Edge = Vx.Light(0.10f), Corner = 10f });
        tableFrame.AddChild(table);
        panel.Body.AddChild(tableFrame);

        // ---- Selected variable inspector ----
        valueBox.TextChanged += txt => { if (!suppressValueSignal) ApplyValueEdit(txt); };
        valueBox.TextSubmitted += _ => table.GrabFocus();

        revertBtn = new VxButton("Reset", VxButton.Kind.Plain, 3, RevertSelected)
        {
            TooltipText = Localization.Tr("Reset to default"),
        };
        var copyBtn = new VxButton("Copy name", VxButton.Kind.Plain, 3, () =>
        {
            if (selectedName.Length == 0) return;
            DisplayServer.ClipboardSet(selectedName);
            copyFeedback.Text = Localization.Tr("Copied");
        });

        var inspector = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        inspector.AddThemeStyleboxOverride("panel", new CutBox
        {
            Fill = Vx.Side,
            Bar = Vx.Blue,
            Edge = Vx.Light(0.10f),
            Corner = 10f,
            Pad = new Vector2(Vx.F(18), Vx.F(12)),
        });
        inspector.AddChild(Vx.Col(8f,
            Vx.Row(12f, nameLabel, typeLabel, copyFeedback, copyBtn),
            Vx.Row(10f, Vx.T("Value", Vx.Face.Semi, 18f, Vx.Muted), valueBox, revertBtn),
            descLabel));
        panel.Body.AddChild(inspector);

        // ---- Footer ----
        var doneBtn = new VxButton("Done", VxButton.Kind.Primary, 2, () =>
        {
            MenuState.SaveUserConfig();
            host.CloseOverlay();
        }, 160f);

        panel.Body.AddChild(Vx.Row(12f,
            Vx.T("Enter edits the selected variable. Editing a temporary variable saves it to config.cfg; resetting reverts that.", Vx.Face.Body, 16f, Vx.Muted),
            Vx.Spring(),
            doneBtn));

        Reload(keepSelection: false);
        host.Overlay(panel, filterBox, onClose: () =>
        {
            MenuState.SaveUserConfig();
            onClose?.Invoke();
        });
    }

    private static int SavedRank(string name)
    {
        if (HasWord(Cvars.GetString("menu_forced_saved_cvars"), name)) return 2;
        if (HasWord(Cvars.GetString("menu_reverted_nonsaved_cvars"), name)) return 0;
        return Cvars.IsArchived(name) ? 1 : 0;
    }

    private static void SetWordList(string cvar, string value)
    {
        Cvars.Set(cvar, value);
        Cvars.MarkArchived(cvar);
    }

    private static bool HasWord(string list, string word)
        => list.Length > 0 && Array.IndexOf(list.Split(' ', StringSplitOptions.RemoveEmptyEntries), word) >= 0;

    private static string RemoveWord(string list, string word)
        => string.Join(' ', list.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w != word));
}

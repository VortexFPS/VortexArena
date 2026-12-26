using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Console;
using VortexArena.Game.Editor.Hud;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Native Vortex overlay for unified Map Editor Settings — replaces <see cref="DialogEditorSettings"/> inside the
/// Vortex menu while preserving full parity across all 13 <see cref="EditorSettingsPage"/>s, live cross-page search,
/// key layout presets, per-workspace keybind conflict matrix, Help/Accessibility sections, and JSON Export/Import.
/// </summary>
public static partial class VxEditorSettingsOverlay
{
    private const string SetupFileName = "editor-setup.json";

    private static readonly EditorWorkspace[] TableWorkspaces =
    {
        EditorWorkspace.Fly,
        EditorWorkspace.Radiant,
        EditorWorkspace.Blocks,
        EditorWorkspace.Decorate,
    };

    /// <summary>Open the native Vortex Map Editor Settings overlay.</summary>
    public static void Open(VortexMenu host, EditorSettingsPage? initialPage = null, Action? onClose = null)
    {
        float availW = Mathf.Max(920f, host.Window.X / Vx.S - 80f);
        float availH = Mathf.Max(580f, host.Window.Y / Vx.S - 80f);
        float panelW = Mathf.Min(1820f, availW);
        float bodyH = Mathf.Clamp(availH - 220f, 360f, 740f);

        var panel = new VxPanel("Map editor settings", "Auto-applies to config", gap: 12f, fill: Vx.Solid);
        panel.CustomMinimumSize = new Vector2(Vx.F(panelW), 0f);

        var body = new EditorSettingsBody(host, initialPage ?? EditorSettingsPage.General, bodyH);
        panel.Body.AddChild(body);

        host.Overlay(panel, body.InitialFocus, onEscape: body.HandleEscape, onClose: () =>
        {
            MenuState.SaveUserConfig();
            onClose?.Invoke();
        });
    }

    private sealed partial class EditorSettingsBody : VBoxContainer
    {
        private readonly VortexMenu _host;
        private readonly float _bodyH;

        private EditorSettingsPage _activePage;
        private string _searchQuery = "";
        private EditorCvarSpec? _focusedCvar;
        private bool _syncing;
        private bool _confirmResetAll;
        private bool _transferOpen;
        private bool _transferIsImport;

        // Key capture & conflict state
        private bool _capturingKey;
        private EditorWorkspace _captureWorkspace;
        private string _captureCommand = "";
        private VxItem? _captureCell;
        private EditorBindConflict? _pendingConflict;
        private string _lastBindStatus = "";

        private readonly LineEdit _searchEdit;
        private readonly Dictionary<EditorSettingsPage, NavRow> _navRows = new();
        private readonly ScrollContainer _centerScroll;
        private readonly VBoxContainer _centerStack;
        private readonly PanelContainer _transferPanel;
        private readonly Label _transferTitle, _transferSubtitle, _transferStatus;
        private readonly TextEdit _transferText;
        private readonly VxButton _transferPrimaryBtn, _transferFileBtn;

        // Right Help pane
        private readonly Label _helpTitle, _helpBody, _helpCvar, _helpValues, _helpNote;
        private readonly PanelContainer _helpCodeBox;
        private readonly VxButton _helpResetBtn;

        // Footer
        private readonly VxButton _resetAllBtn;

        // Dynamic bindings for current page
        private readonly List<Action> _refreshers = new();
        private readonly Dictionary<EditorKeyPreset, PresetCard> _presetCards = new();
        private readonly List<KeyCell> _keyCells = new();
        private PanelContainer? _conflictBanner;
        private Label? _conflictLabel;
        private VxButton? _conflictSwapBtn;
        private Label? _bindStatusLabel;

        // Accessibility live preview
        private Label? _a11yMeta;
        private Control? _a11yAxes;

        public Control InitialFocus => _searchEdit;

        public EditorSettingsBody(VortexMenu host, EditorSettingsPage initialPage, float bodyH)
        {
            _host = host;
            _activePage = initialPage;
            _bodyH = bodyH;
            AddThemeConstantOverride("separation", Vx.P(12));
            SizeFlagsHorizontal = SizeFlags.ExpandFill;

            // ---- Top toolbar ----
            _searchEdit = VxControl.Search("", "Search settings — \"snap\", \"autosave\", \"bake\"...", 0f, OnSearchChanged);
            _searchEdit.ClearButtonEnabled = true;
            _searchEdit.SizeFlagsHorizontal = SizeFlags.ExpandFill;

            AddChild(Vx.Row(10f,
                _searchEdit,
                new VxButton("Export", VxButton.Kind.Plain, 3, OpenExportDrawer)
                {
                    TooltipText = Localization.Tr("Export all editor settings and workspace keybinds as JSON"),
                },
                new VxButton("Import", VxButton.Kind.Plain, 3, OpenImportDrawer)
                {
                    TooltipText = Localization.Tr("Import an exported JSON editor setup"),
                },
                new VxButton("Reset page", VxButton.Kind.Plain, 3, ResetCurrentPage),
                new VxButton("Close", VxButton.Kind.Primary, 3, () => _host.CloseOverlay())));

            // ---- Three-column body ----
            // 1. Left navigation sidebar
            VBoxContainer navCol = Vx.Col(2f);
            EditorSettingsPageGroup? lastGroup = null;
            foreach (EditorSettingsPage page in EditorSettingsPageInfo.All)
            {
                EditorSettingsPageGroup grp = EditorSettingsPageInfo.Group(page);
                if (!lastGroup.HasValue || grp != lastGroup.Value)
                {
                    string head = grp switch
                    {
                        EditorSettingsPageGroup.Workspaces => "WORKSPACES",
                        EditorSettingsPageGroup.More => "MORE",
                        _ => "CORE",
                    };
                    navCol.AddChild(Vx.Pad(Vx.T(head, Vx.Face.Display, 15f, Vx.Cyan), 14f, lastGroup.HasValue ? 14f : 4f, 8f, 4f));
                    lastGroup = grp;
                }
                EditorSettingsPage captured = page;
                var row = new NavRow(EditorSettingsPageInfo.Label(page), () => SelectPage(captured));
                _navRows[page] = row;
                navCol.AddChild(row);
            }
            var navPane = MakePane(Vx.Scroll(navCol), 258f, _bodyH, padH: 8f, padV: 10f);

            // 2. Center column (settings scroll + export/import drawer)
            _centerStack = Vx.Col(6f);
            _centerScroll = Vx.Scroll(_centerStack);
            _centerScroll.CustomMinimumSize = new Vector2(0f, Vx.F(_bodyH));

            _transferTitle = Vx.T("Export editor setup", Vx.Face.Display, 22f, Vx.Frost);
            _transferSubtitle = Vx.Data("", Vx.Face.Body, 17f, Vx.ChipText, wrap: true);
            _transferText = new TextEdit
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsVertical = SizeFlags.ExpandFill,
                WrapMode = TextEdit.LineWrappingMode.None,
                ScrollSmooth = true,
            };
            _transferStatus = Vx.Data("", Vx.Face.Semi, 17f, Vx.Green, wrap: true);
            _transferStatus.Visible = false;
            _transferPrimaryBtn = new VxButton("Copy JSON", VxButton.Kind.Primary, 3, OnTransferPrimary);
            _transferFileBtn = new VxButton($"Save {SetupFileName}", VxButton.Kind.Plain, 3, OnTransferFile);
            var transferBackBtn = new VxButton("Back to settings", VxButton.Kind.Plain, 3, CloseTransferDrawer);

            VBoxContainer transferCol = Vx.Col(10f,
                _transferTitle,
                _transferSubtitle,
                _transferText,
                _transferStatus,
                Vx.Row(10f, _transferPrimaryBtn, _transferFileBtn, Vx.Spring(), transferBackBtn));
            transferCol.CustomMinimumSize = new Vector2(0f, Vx.F(_bodyH - 20f));
            _transferPanel = new PanelContainer
            {
                Visible = false,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsVertical = SizeFlags.ExpandFill,
            };
            _transferPanel.AddThemeStyleboxOverride("panel", new StyleBoxEmpty());
            _transferPanel.AddChild(transferCol);

            VBoxContainer centerHost = Vx.Col(0f, _centerScroll, _transferPanel);
            var centerPane = MakePane(centerHost, 0f, _bodyH, padH: 18f, padV: 14f);
            centerPane.SizeFlagsHorizontal = SizeFlags.ExpandFill;

            // 3. Right Help pane
            _helpTitle = Vx.Data("", Vx.Face.Display, 21f, Vx.Frost, wrap: true);
            _helpBody = Vx.Data("", Vx.Face.Body, 17f, Vx.ChipText, wrap: true);
            _helpCvar = Vx.Data("", Vx.Face.Semi, 17f, Vx.Cyan, wrap: true);
            _helpValues = Vx.Data("", Vx.Face.Medium, 16f, Vx.Muted, wrap: true);

            _helpCodeBox = new PanelContainer { Visible = false };
            _helpCodeBox.AddThemeStyleboxOverride("panel", new CutBox
            {
                Fill = Vx.A(Vx.Ink, 0.72f),
                Bar = Vx.Blue,
                Pad = new Vector2(Vx.F(12), Vx.F(8)),
            });
            _helpCodeBox.AddChild(Vx.Col(4f, _helpCvar, _helpValues));

            _helpResetBtn = new VxButton("Reset to default", VxButton.Kind.Plain, 3, ResetFocusedCvar)
            {
                Visible = false,
                SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
            };

            _helpNote = Vx.Data("", Vx.Face.Body, 16f, Vx.Muted, wrap: true);

            VBoxContainer helpCol = Vx.Col(12f, _helpTitle, _helpBody, _helpCodeBox, _helpResetBtn, Vx.Rule(), _helpNote);
            var helpPane = MakePane(Vx.Scroll(helpCol), 356f, _bodyH, padH: 18f, padV: 16f);

            AddChild(Vx.Row(14f, navPane, centerPane, helpPane));

            // ---- Footer ----
            _resetAllBtn = new VxButton("Reset everything…", VxButton.Kind.Plain, 3, OnResetEverything);
            AddChild(Vx.Row(10f,
                new VxButton("Reset this page", VxButton.Kind.Plain, 3, ResetCurrentPage),
                _resetAllBtn,
                Vx.Spring(),
                Vx.T("Open anytime: F10 in editor, or Settings › Other › Map editor", Vx.Face.Body, 16f, Vx.Muted)));

            ApplyLiveAccessibilityCvars();
            MenuState.Cvars.Changed += OnExternalCvarChanged;
            EditorBinds.Changed += OnExternalBindsChanged;

            UpdateNav();
            RebuildCenter();
            ShowPageHelp(_activePage);
        }

        public override void _ExitTree()
        {
            MenuState.Cvars.Changed -= OnExternalCvarChanged;
            EditorBinds.Changed -= OnExternalBindsChanged;
        }

        public bool HandleEscape()
        {
            if (_capturingKey)
            {
                CancelKeyCapture("Rebind cancelled.");
                return true;
            }
            if (_transferOpen)
            {
                CloseTransferDrawer();
                return true;
            }
            if (_pendingConflict.HasValue)
            {
                _pendingConflict = null;
                _lastBindStatus = "Conflict resolution cancelled.";
                RefreshKeyTable();
                return true;
            }
            return false;
        }

        public override void _Input(InputEvent e)
        {
            if (!_capturingKey) return;
            if (e is InputEventKey key)
            {
                GetViewport()?.SetInputAsHandled();
                if (!key.Pressed || key.Echo) return;
                if (key.Keycode is Key.Shift or Key.Ctrl or Key.Alt or Key.Meta) return;
                if (key.Keycode == Key.Escape)
                {
                    CancelKeyCapture("Rebind cancelled.");
                    return;
                }
                if (key.Keycode == Key.Backspace && !key.CtrlPressed && !key.AltPressed && !key.ShiftPressed)
                {
                    EditorWorkspace ws = _captureWorkspace;
                    string cmd = _captureCommand;
                    CancelKeyCapture(null);
                    EditorBinds.UnbindCommandForWorkspace(ws, cmd);
                    _lastBindStatus = $"Cleared binding for {EditorKeyPresets.DescribeCommand(cmd)} in {EditorWorkspaceInfo.Label(ws)}.";
                    RefreshKeyTable();
                    return;
                }
                string? captured = FormatCapturedKey(key);
                if (!string.IsNullOrEmpty(captured))
                    CompleteKeyCapture(captured);
                return;
            }
            if (e is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Right })
            {
                GetViewport()?.SetInputAsHandled();
                CancelKeyCapture("Rebind cancelled.");
            }
        }

        // ------------------------------------------------------------------------------------ navigation & search

        private void SelectPage(EditorSettingsPage page)
        {
            CloseTransferDrawer();
            CancelKeyCapture(null);
            _pendingConflict = null;
            _activePage = page;
            if (_searchQuery.Length > 0)
            {
                _searchQuery = "";
                _searchEdit.Text = "";
            }
            _centerScroll.ScrollVertical = 0;
            UpdateNav();
            RebuildCenter();
            ShowPageHelp(page);
        }

        private void OnSearchChanged(string text)
        {
            CloseTransferDrawer();
            CancelKeyCapture(null);
            _searchQuery = text.Trim();
            _centerScroll.ScrollVertical = 0;
            UpdateNav();
            RebuildCenter();
        }

        private void UpdateNav()
        {
            bool searching = _searchQuery.Length > 0;
            Dictionary<EditorSettingsPage, int>? counts = searching
                ? EditorCvarRegistry.CountMatchesByPage(_searchQuery)
                : null;
            foreach ((EditorSettingsPage page, NavRow row) in _navRows)
            {
                int match = counts is not null && counts.TryGetValue(page, out int c) ? c : -1;
                row.SetState(!searching && page == _activePage, match);
            }
        }

        // ----------------------------------------------------------------------------------------- center builder

        private void RebuildCenter()
        {
            _refreshers.Clear();
            _presetCards.Clear();
            _keyCells.Clear();
            _conflictBanner = null;
            _conflictLabel = null;
            _conflictSwapBtn = null;
            _bindStatusLabel = null;
            _a11yMeta = null;
            _a11yAxes = null;

            foreach (Node n in _centerStack.GetChildren()) { _centerStack.RemoveChild(n); n.QueueFree(); }

            if (_searchQuery.Length > 0)
            {
                BuildSearchResults();
                return;
            }

            _centerStack.AddChild(VxPanel.Heading(EditorSettingsPageInfo.Label(_activePage), "", out _, 20f));
            _centerStack.AddChild(Vx.Pad(Vx.Data(EditorSettingsPageInfo.Description(_activePage), Vx.Face.Body, 17f, Vx.Muted, wrap: true), 0f, 0f, 0f, 8f));

            if (_activePage == EditorSettingsPage.Controls)
                BuildPresetCards();

            foreach (EditorCvarSpec spec in EditorCvarRegistry.ForPage(_activePage))
                _centerStack.AddChild(BuildSpecRow(spec));

            switch (_activePage)
            {
                case EditorSettingsPage.Controls:
                    BuildKeybindMatrix();
                    break;
                case EditorSettingsPage.Help:
                    BuildHelpActions();
                    break;
                case EditorSettingsPage.Accessibility:
                    BuildAccessibilityExtras();
                    break;
            }
        }

        private void BuildSearchResults()
        {
            IReadOnlyList<EditorCvarSpec> matches = EditorCvarRegistry.Search(_searchQuery);
            string note = matches.Count == 1 ? "1 match" : $"{matches.Count} matches";
            _centerStack.AddChild(VxPanel.Heading($"Search: \"{_searchQuery}\"", note, out _, 20f));

            if (matches.Count == 0)
            {
                _centerStack.AddChild(Vx.Pad(Vx.T(
                    "No editor settings matched your search. Try a cvar name (e.g. cl_editor_grid) or a keyword like \"snap\", \"bake\", or \"scale\".",
                    Vx.Face.Body, 18f, Vx.Muted, wrap: true), 0f, 14f, 0f, 0f));
                return;
            }

            EditorSettingsPage? group = null;
            foreach (EditorCvarSpec spec in matches)
            {
                if (!group.HasValue || group.Value != spec.Page)
                {
                    group = spec.Page;
                    _centerStack.AddChild(Vx.Pad(Vx.T(EditorSettingsPageInfo.Label(spec.Page).ToUpperInvariant(), Vx.Face.Display, 16f, Vx.Cyan), 0f, 10f, 0f, 2f));
                }
                _centerStack.AddChild(BuildSpecRow(spec));
            }
            ShowCvarHelp(matches[0]);
        }

        // --------------------------------------------------------------------------------------- cvar row builders

        private Control BuildSpecRow(EditorCvarSpec spec)
        {
            switch (spec.ControlKind)
            {
                case EditorCvarControlKind.Toggle:
                    return BuildVxSettingRow(new VxSetting
                    {
                        Type = VxSetting.Kind.Toggle,
                        Label = spec.Label,
                        Help = spec.Help,
                        Get = () => ReadFloat(spec) != 0f ? "1" : "0",
                        Set = v => { WriteCvar(spec, v); ShowCvarHelp(spec); },
                    }, spec);

                case EditorCvarControlKind.Slider:
                    return BuildVxSettingRow(new VxSetting
                    {
                        Type = VxSetting.Kind.Slide,
                        Label = spec.Label,
                        Help = spec.Help,
                        Min = spec.Min,
                        Max = spec.Max,
                        Step = spec.Step > 0f ? spec.Step : 0.01f,
                        Format = v => FormatNumericDisplay(spec, v),
                        Get = () => FormatNumericCvar(Math.Clamp(ReadFloat(spec), spec.Min, spec.Max)),
                        Set = v => { WriteCvar(spec, v); ShowCvarHelp(spec); },
                    }, spec);

                case EditorCvarControlKind.Choice:
                {
                    IReadOnlyList<EditorCvarChoice> choices = spec.Choices ?? Array.Empty<EditorCvarChoice>();
                    return BuildVxSettingRow(new VxSetting
                    {
                        Type = VxSetting.Kind.Choice,
                        Label = spec.Label,
                        Help = spec.Help,
                        Options = choices.Select(c => (c.Label, c.Value)).ToList(),
                        Get = () => FindMatchingChoiceValue(choices, ReadString(spec)) ?? spec.DefaultValue,
                        Set = v => { WriteCvar(spec, v); ShowCvarHelp(spec); },
                    }, spec);
                }

                case EditorCvarControlKind.IntStepper:
                    return BuildStepperRow(spec);

                case EditorCvarControlKind.Text:
                default:
                    return BuildTextRow(spec);
            }
        }

        private Control BuildVxSettingRow(VxSetting setting, EditorCvarSpec spec)
        {
            var row = new VxSettingRow(_host, setting, _ => ShowCvarHelp(spec), RefreshAll, left: 14f, right: 14f, wide: 350f, h: 48f, font: 18f)
            {
                TooltipText = spec.Help,
            };
            row.MouseEntered += () => ShowCvarHelp(spec);
            _refreshers.Add(row.Refresh);
            return row;
        }

        private Control BuildStepperRow(EditorCvarSpec spec)
        {
            float step = spec.Step > 0f ? spec.Step : 1f;
            Label valLabel = Vx.Data("", Vx.Face.Semi, 19f, Vx.Frost);
            valLabel.CustomMinimumSize = new Vector2(Vx.F(96), 0f);
            valLabel.HorizontalAlignment = HorizontalAlignment.Center;

            VxButton decBtn = null!, incBtn = null!;

            void Sync()
            {
                float cur = Math.Clamp(ReadFloat(spec), spec.Min, spec.Max);
                valLabel.Text = FormatNumericDisplay(spec, cur);
                decBtn.Disabled = cur <= spec.Min + 1e-4f;
                incBtn.Disabled = cur >= spec.Max - 1e-4f;
                decBtn.QueueRedraw();
                incBtn.QueueRedraw();
            }

            void StepBy(float delta)
            {
                float cur = Math.Clamp(ReadFloat(spec), spec.Min, spec.Max);
                float next = Math.Clamp(MathF.Round((cur + delta) / step) * step, spec.Min, spec.Max);
                WriteCvar(spec, FormatNumericCvar(next));
                Sync();
                ShowCvarHelp(spec);
            }

            decBtn = new VxButton("−", VxButton.Kind.Plain, 3, () => StepBy(-step), 38f, translate: false);
            incBtn = new VxButton("+", VxButton.Kind.Plain, 3, () => StepBy(+step), 38f, translate: false);
            Sync();
            _refreshers.Add(Sync);

            return MakeInlineCard(spec, Vx.Row(6f, decBtn, valLabel, incBtn));
        }

        private Control BuildTextRow(EditorCvarSpec spec)
        {
            var edit = new LineEdit
            {
                CustomMinimumSize = new Vector2(Vx.F(260), Vx.F(36)),
                PlaceholderText = string.IsNullOrEmpty(spec.DefaultValue) ? "(empty)" : spec.DefaultValue,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
            };

            void Sync()
            {
                string cur = ReadString(spec);
                if (!string.Equals(edit.Text, cur, StringComparison.Ordinal))
                    edit.Text = cur;
            }

            Sync();
            edit.TextSubmitted += txt =>
            {
                if (_syncing) return;
                if (spec.TryValidateValue(txt, out _)) WriteCvar(spec, txt);
                ShowCvarHelp(spec);
            };
            edit.FocusExited += () =>
            {
                if (_syncing) return;
                if (spec.TryValidateValue(edit.Text, out _)) WriteCvar(spec, edit.Text);
            };
            edit.FocusEntered += () => ShowCvarHelp(spec);
            _refreshers.Add(Sync);

            return MakeInlineCard(spec, edit);
        }

        private Control MakeInlineCard(EditorCvarSpec spec, Control widget)
        {
            var box = new PanelContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Pass,
                TooltipText = spec.Help,
            };
            box.AddThemeStyleboxOverride("panel", new CutBox
            {
                Fill = Colors.Transparent,
                Under = Vx.Line,
                Pad = new Vector2(Vx.F(14), Vx.F(6)),
            });
            box.CustomMinimumSize = new Vector2(0f, Vx.F(48));
            Label lbl = Vx.Data(spec.Label, Vx.Face.Body, 18f, Vx.Frost).Clip();
            lbl.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            box.AddChild(Vx.Row(12f, lbl, widget));
            box.MouseEntered += () => ShowCvarHelp(spec);
            return box;
        }

        // ----------------------------------------------------------------------------- Controls: presets & binds

        private void BuildPresetCards()
        {
            _centerStack.AddChild(Vx.Pad(Vx.T("KEY LAYOUT PRESET", Vx.Face.Display, 16f, Vx.Cyan), 0f, 2f, 0f, 4f));
            HBoxContainer row = Vx.Row(10f);
            foreach (EditorKeyPresetDescriptor desc in EditorKeyPresets.Presets)
            {
                EditorKeyPresetDescriptor captured = desc;
                var card = new PresetCard(captured, EditorBinds.ActivePreset == captured.Preset,
                    () => ApplyPreset(captured.Preset),
                    () => ShowPresetHelp(captured));
                _presetCards[captured.Preset] = card;
                row.AddChild(card);
            }
            _centerStack.AddChild(Vx.Pad(row, 0f, 0f, 0f, 10f));
        }

        private void ApplyPreset(EditorKeyPreset preset)
        {
            CancelKeyCapture(null);
            _pendingConflict = null;
            EditorBinds.ApplyPreset(preset);
            if (EditorCvarRegistry.TryGet(EditorCvarRegistry.CvarKeyPreset, out EditorCvarSpec spec))
                WriteCvar(spec, EditorKeyPresets.Token(preset), applyPresetSideEffect: false);
            _lastBindStatus = $"Applied {EditorKeyPresets.Label(preset)} key layout across all workspaces.";
            RefreshPresetCards();
            RefreshKeyTable();
            RefreshAll();
            ShowPresetHelp(EditorKeyPresets.GetDescriptor(preset));
        }

        private void RefreshPresetCards()
        {
            foreach ((EditorKeyPreset p, PresetCard card) in _presetCards)
                if (IsInstanceValid(card)) card.SetActive(EditorBinds.ActivePreset == p);
        }

        private void BuildKeybindMatrix()
        {
            _centerStack.AddChild(Vx.Gap(h: 10f));
            _centerStack.AddChild(VxPanel.Heading("Workspace keybinds", "Click any key cell to rebind", out _, 18f));

            // Conflict banner (hidden until needed)
            _conflictBanner = new PanelContainer { Visible = false, SizeFlagsHorizontal = SizeFlags.ExpandFill };
            _conflictBanner.AddThemeStyleboxOverride("panel", new CutBox
            {
                Fill = Vx.A(Vx.Amber, 0.14f),
                Bar = Vx.Amber,
                Edge = Vx.A(Vx.Amber, 0.45f),
                Pad = new Vector2(Vx.F(14), Vx.F(10)),
            });
            _conflictLabel = Vx.Data("", Vx.Face.Semi, 17f, Vx.Frost, wrap: true);
            _conflictSwapBtn = new VxButton("Swap keys", VxButton.Kind.Primary, 3, () => ResolveConflict(EditorBindConflictResolution.Swap));
            var replaceBtn = new VxButton("Replace (unbind old)", VxButton.Kind.Plain, 3, () => ResolveConflict(EditorBindConflictResolution.Replace));
            var cancelBtn = new VxButton("Cancel", VxButton.Kind.Plain, 3, () => ResolveConflict(EditorBindConflictResolution.Cancel));
            _conflictBanner.AddChild(Vx.Col(8f, _conflictLabel, Vx.Row(8f, _conflictSwapBtn, replaceBtn, cancelBtn)));
            _centerStack.AddChild(_conflictBanner);

            _bindStatusLabel = Vx.Data(_lastBindStatus, Vx.Face.Semi, 16f, Vx.Green, wrap: true);
            _bindStatusLabel.Visible = _lastBindStatus.Length > 0;
            _centerStack.AddChild(_bindStatusLabel);

            // Header row
            const float cellW = 104f;
            HBoxContainer hdr = Vx.Row(6f);
            Label actHdr = Vx.T("ACTION", Vx.Face.Display, 15f, Vx.Muted);
            actHdr.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            hdr.AddChild(actHdr);
            foreach (EditorWorkspace ws in TableWorkspaces)
            {
                Label wsHdr = Vx.Data(EditorWorkspaceInfo.Label(ws).ToUpperInvariant(), Vx.Face.Display, 15f, Vx.Muted);
                wsHdr.CustomMinimumSize = new Vector2(Vx.F(cellW), 0f);
                wsHdr.HorizontalAlignment = HorizontalAlignment.Center;
                hdr.AddChild(wsHdr);
            }
            _centerStack.AddChild(Vx.Pad(hdr, 12f, 4f, 12f, 2f));

            string? lastCat = null;
            foreach (EditorBindActionSpec action in EditorKeyPresets.Actions)
            {
                if (!string.Equals(lastCat, action.Category, StringComparison.Ordinal))
                {
                    lastCat = action.Category;
                    _centerStack.AddChild(Vx.Pad(Vx.T(action.Category.ToUpperInvariant(), Vx.Face.Display, 15f, Vx.Cyan), 12f, 10f, 0f, 2f));
                }

                EditorBindActionSpec act = action;
                HBoxContainer row = Vx.Row(6f);
                Label lbl = Vx.Data(act.Label, Vx.Face.Body, 17f, Vx.Frost).Clip();
                lbl.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                row.AddChild(lbl);

                foreach (EditorWorkspace ws in TableWorkspaces)
                {
                    EditorWorkspace workspace = ws;
                    KeyCell cell = null!;
                    cell = new KeyCell(cellW,
                        () => BeginKeyCapture(workspace, act, cell),
                        () => ShowActionHelp(act, workspace));
                    row.AddChild(cell);
                    _keyCells.Add(cell);
                    cell.Workspace = workspace;
                    cell.Command = act.Command;
                }

                var rowWrap = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Pass };
                rowWrap.AddThemeStyleboxOverride("panel", new CutBox
                {
                    Fill = Colors.Transparent,
                    Under = Vx.Light(0.10f),
                    Pad = new Vector2(Vx.F(12), Vx.F(4)),
                });
                rowWrap.AddChild(row);
                rowWrap.MouseEntered += () => ShowActionHelp(act, EditorBinds.ActiveWorkspace);
                _centerStack.AddChild(rowWrap);
            }

            RefreshKeyTable();
        }

        private void BeginKeyCapture(EditorWorkspace ws, EditorBindActionSpec action, KeyCell cell)
        {
            CancelKeyCapture(null);
            _pendingConflict = null;
            _capturingKey = true;
            _captureWorkspace = ws;
            _captureCommand = action.Command;
            _captureCell = cell;
            cell.SetState("Press key…", bound: true, capturing: true);

            _focusedCvar = null;
            _helpTitle.Text = $"{action.Label} · {EditorWorkspaceInfo.Label(ws)}";
            _helpBody.Text = "Press the key you want (with optional Ctrl / Shift / Alt). Esc cancels, Backspace clears this binding.";
            _helpCodeBox.Visible = true;
            _helpCvar.Text = action.Command;
            _helpValues.Text = $"Current key: {EditorBinds.KeyLabelForWorkspace(ws, action.Command)}";
            _helpResetBtn.Visible = false;
            _helpNote.Text = "If a key is already used in this workspace, you are asked whether to Swap or Replace — nothing is silently unbound.";
        }

        private void CancelKeyCapture(string? status)
        {
            _capturingKey = false;
            _captureCommand = "";
            _captureCell = null;
            if (!string.IsNullOrEmpty(status)) _lastBindStatus = status;
            RefreshKeyTable();
        }

        private void CompleteKeyCapture(string normalizedKey)
        {
            EditorWorkspace ws = _captureWorkspace;
            string cmd = _captureCommand;
            _capturingKey = false;
            _captureCommand = "";
            _captureCell = null;

            EditorBindConflict? conflict = EditorBinds.FindConflict(ws, normalizedKey, cmd);
            if (conflict.HasValue)
            {
                _pendingConflict = conflict;
                _lastBindStatus = "";
                RefreshKeyTable();
                ShowConflictHelp(conflict.Value);
                return;
            }

            EditorRebindResult result = EditorBinds.RebindForWorkspace(ws, normalizedKey, cmd, EditorBindConflictResolution.Replace);
            _lastBindStatus = result.Summary;
            RefreshKeyTable();
        }

        private void ResolveConflict(EditorBindConflictResolution res)
        {
            if (_pendingConflict is not { } c) return;
            _pendingConflict = null;
            EditorRebindResult result = EditorBinds.RebindForWorkspace(c.Workspace, c.Key, c.NewCommand, res);
            _lastBindStatus = result.Summary;
            RefreshKeyTable();
        }

        private void RefreshKeyTable()
        {
            if (_conflictBanner is not null && IsInstanceValid(_conflictBanner))
            {
                bool has = _pendingConflict.HasValue;
                _conflictBanner.Visible = has;
                if (has && _conflictLabel is not null)
                {
                    EditorBindConflict c = _pendingConflict!.Value;
                    _conflictLabel.Text = c.Describe();
                    if (_conflictSwapBtn is not null)
                    {
                        bool canSwap = !string.IsNullOrEmpty(c.PreviousKeyForNewCommand);
                        _conflictSwapBtn.Caption = canSwap
                            ? $"Swap with [{EditorGlyphParser.FormatKeyLabel(c.PreviousKeyForNewCommand)}]"
                            : "Swap (unbind old)";
                    }
                }
            }

            if (_bindStatusLabel is not null && IsInstanceValid(_bindStatusLabel))
            {
                _bindStatusLabel.Visible = _lastBindStatus.Length > 0;
                _bindStatusLabel.Text = _lastBindStatus;
            }

            foreach (KeyCell cell in _keyCells)
            {
                if (!IsInstanceValid(cell)) continue;
                if (_capturingKey && ReferenceEquals(cell, _captureCell)) continue;
                string? raw = EditorBinds.RawKeyForWorkspace(cell.Workspace, cell.Command);
                bool bound = !string.IsNullOrEmpty(raw);
                cell.SetState(bound ? FormatKeyComboDisplay(raw!) : "—", bound, capturing: false);
            }
        }

        // ------------------------------------------------------------------------------- Help & Accessibility

        private void BuildHelpActions()
        {
            _centerStack.AddChild(Vx.Gap(h: 12f));
            _centerStack.AddChild(VxPanel.Heading("Hints & guided tour", "", out _, 18f));
            _centerStack.AddChild(Vx.Row(12f,
                new VxButton("Reset learned hints", VxButton.Kind.Plain, 2, () =>
                {
                    MenuCommand.Run("editor_hints_reset");
                    VxServers.Save(EditorHudShell.CvarHintsLearned, "");
                    ShowInfoHelp("Learned hints reset", "All contextual input hint usage counts were cleared (editor_hints_reset). Hints will reappear in the viewport strip until learned again.");
                }),
                new VxButton("Replay first-run tour", VxButton.Kind.Plain, 2, () =>
                {
                    MenuCommand.Run("editor_tour");
                    ShowInfoHelp("First-run tour", "Triggered editor_tour to walk through workspaces, cursor mode (Tab), tool rail, and playtest (F9).");
                })));
        }

        private void BuildAccessibilityExtras()
        {
            if (EditorCvarRegistry.TryGet(EditorHudShell.CvarCursorHold, out EditorCvarSpec holdSpec))
            {
                _centerStack.AddChild(Vx.Gap(h: 8f));
                _centerStack.AddChild(Vx.T("HOLD VS TOGGLE INPUTS", Vx.Face.Display, 16f, Vx.Cyan));
                _centerStack.AddChild(BuildSpecRow(holdSpec));
            }

            _centerStack.AddChild(Vx.Gap(h: 10f));
            _centerStack.AddChild(VxPanel.Heading("Live accessibility preview", "", out _, 18f));

            _a11yMeta = Vx.Data("", Vx.Face.Semi, 17f, Vx.Frost, wrap: true);
            _a11yAxes = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(34)), MouseFilter = MouseFilterEnum.Ignore };
            _a11yAxes.Draw += () =>
            {
                float x = 0f, cy = _a11yAxes.Size.Y * 0.5f;
                x += DrawAxisChip(_a11yAxes, x, cy, "X Axis", EditorHudPalette.AxisX) + Vx.F(10);
                x += DrawAxisChip(_a11yAxes, x, cy, "Y Axis", EditorHudPalette.AxisY) + Vx.F(10);
                DrawAxisChip(_a11yAxes, x, cy, "Z Axis", EditorHudPalette.AxisZ);
            };

            var card = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            card.AddThemeStyleboxOverride("panel", new CutBox
            {
                Fill = Vx.A(Vx.Ink, 0.65f),
                Edge = Vx.Light(0.16f),
                Corner = 8f,
                Pad = new Vector2(Vx.F(16), Vx.F(12)),
            });
            card.AddChild(Vx.Col(10f, _a11yMeta, _a11yAxes));
            _centerStack.AddChild(card);
            RefreshAccessibilityPreview();
        }

        private static float DrawAxisChip(CanvasItem on, float x, float cy, string label, Color color)
        {
            float w = Vx.Width(label, Vx.Face.Semi, 17f) + Vx.F(22);
            float h = Vx.F(28);
            var r = new Rect2(x, Mathf.Round(cy - h * 0.5f), w, h);
            on.DrawRect(r, new Color(color.R, color.G, color.B, 0.25f));
            Vx.Outline(on, r, color, Vx.L(1.5f));
            Vx.Text(on, x, cy, label, Vx.Face.Semi, 17f, Vx.Frost, w, 0);
            return w;
        }

        private void RefreshAccessibilityPreview()
        {
            if (_a11yMeta is null || !IsInstanceValid(_a11yMeta)) return;
            float scale = EditorHudStyle.ClampScale(MenuState.Cvars.GetFloat(EditorHudShell.CvarHudScale) is > 0f and var sc ? sc : 1f);
            bool hc = MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarHighContrast) != 0f;
            bool alt = MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarAltAxisColors) != 0f;
            bool rm = MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarReduceMotion) != 0f;
            bool hold = MenuState.Cvars.GetFloat(EditorHudShell.CvarCursorHold) != 0f;
            _a11yMeta.Text =
                $"Scale: {scale.ToString("0.00", CultureInfo.InvariantCulture)}×  ·  "
                + $"Contrast: {(hc ? "High" : "Standard")}  ·  "
                + $"Motion: {(rm ? "Reduced" : "Standard")}  ·  "
                + $"Cursor key: {(hold ? "Hold" : "Toggle")}  ·  "
                + $"Axes: {(alt ? "Alternative (colour-blind safe)" : "RGB standard")}";
            _a11yAxes?.QueueRedraw();
        }

        // --------------------------------------------------------------------------------------- Export / Import

        private void OpenExportDrawer()
        {
            CancelKeyCapture(null);
            _transferOpen = true;
            _transferIsImport = false;
            _centerScroll.Visible = false;
            _transferPanel.Visible = true;
            _transferTitle.Text = Localization.Tr("Export editor setup");
            _transferSubtitle.Text = Localization.Tr("Deterministic JSON snapshot of all registered cl_editor_* cvars, key layout preset, and per-workspace keybinds.");
            _transferText.Editable = false;
            _transferText.Text = EditorSetupSerializer.Export(
                name => MenuState.Cvars.Has(name) ? MenuState.Cvars.GetString(name) : null,
                EditorBinds.ExportWorkspaceBinds(),
                EditorBinds.ActivePreset);
            _transferPrimaryBtn.Caption = Localization.Tr("Copy JSON");
            _transferFileBtn.Caption = $"{Localization.Tr("Save")} {SetupFileName}";
            SetTransferStatus(null, false);
        }

        private void OpenImportDrawer()
        {
            CancelKeyCapture(null);
            _transferOpen = true;
            _transferIsImport = true;
            _centerScroll.Visible = false;
            _transferPanel.Visible = true;
            _transferTitle.Text = Localization.Tr("Import editor setup");
            _transferSubtitle.Text = Localization.Tr("Paste a previously exported JSON setup or load editor-setup.json. Every cvar and bind is validated strictly before applying.");
            _transferText.Editable = true;
            _transferText.Text = "";
            _transferPrimaryBtn.Caption = Localization.Tr("Apply setup");
            _transferFileBtn.Caption = $"{Localization.Tr("Load")} {SetupFileName}";
            SetTransferStatus(null, false);
        }

        private void CloseTransferDrawer()
        {
            _transferOpen = false;
            _transferPanel.Visible = false;
            _centerScroll.Visible = true;
        }

        private void OnTransferPrimary()
        {
            if (!_transferIsImport)
            {
                DisplayServer.ClipboardSet(_transferText.Text);
                SetTransferStatus("Copied setup JSON to clipboard.", false);
                return;
            }

            string raw = _transferText.Text;
            if (string.IsNullOrWhiteSpace(raw))
            {
                string clip = DisplayServer.ClipboardGet();
                if (!string.IsNullOrWhiteSpace(clip)) { _transferText.Text = clip; raw = clip; }
            }

            if (!EditorSetupSerializer.Import(raw, out Dictionary<string, string> cvars,
                    out Dictionary<EditorWorkspace, Dictionary<string, string>> binds,
                    out EditorKeyPreset preset, out string? error))
            {
                SetTransferStatus($"Import rejected: {error}", true);
                return;
            }

            _syncing = true;
            try
            {
                foreach ((string name, string val) in cvars)
                {
                    MenuState.Cvars.Set(name, val);
                    if (EditorCvarRegistry.TryGet(name, out EditorCvarSpec spec) && spec.Persist)
                        MenuState.Cvars.MarkArchived(name);
                }
            }
            finally { _syncing = false; }

            EditorBinds.ImportWorkspaceBinds(binds, preset);
            ApplyLiveAccessibilityCvars();
            MenuState.SaveUserConfig();
            SetTransferStatus($"Imported {cvars.Count} settings and {binds.Count} workspace bind layers ({EditorKeyPresets.Label(preset)}).", false);
            RebuildCenter();
            RefreshAll();
        }

        private void OnTransferFile()
        {
            string path = Path.Combine(VmapService.EditorOutputDirectory(), SetupFileName);
            if (!_transferIsImport)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, _transferText.Text);
                    SetTransferStatus($"Saved setup to {path}", false);
                    Log.Info($"editor settings: exported setup to {path}");
                }
                catch (Exception ex) { SetTransferStatus($"Could not save file: {ex.Message}", true); }
                return;
            }

            try
            {
                if (!File.Exists(path)) { SetTransferStatus($"No saved setup found at {path}", true); return; }
                _transferText.Text = File.ReadAllText(path);
                SetTransferStatus($"Loaded {path} — click Apply setup to validate and apply.", false);
            }
            catch (Exception ex) { SetTransferStatus($"Could not read file: {ex.Message}", true); }
        }

        private void SetTransferStatus(string? message, bool isError)
        {
            if (string.IsNullOrWhiteSpace(message)) { _transferStatus.Visible = false; return; }
            _transferStatus.Visible = true;
            _transferStatus.Text = message;
            _transferStatus.AddThemeColorOverride("font_color", isError ? Vx.Red : Vx.Green);
        }

        // --------------------------------------------------------------------------------------- Help & Reset

        private void ShowPageHelp(EditorSettingsPage page)
        {
            _focusedCvar = null;
            _helpTitle.Text = EditorSettingsPageInfo.Label(page);
            _helpBody.Text = EditorSettingsPageInfo.Description(page);
            _helpCodeBox.Visible = false;
            _helpResetBtn.Visible = false;
            _helpNote.Text = "Hover or click any setting to see its console variable, current value, default, and one-click reset.";
        }

        private void ShowCvarHelp(EditorCvarSpec spec)
        {
            _focusedCvar = spec;
            string cur = ReadString(spec);
            bool modified = !string.Equals(cur, spec.DefaultValue, StringComparison.OrdinalIgnoreCase);
            _helpTitle.Text = spec.Label;
            _helpBody.Text = spec.Help;
            _helpCodeBox.Visible = true;
            _helpCvar.Text = spec.Name;
            _helpValues.Text = $"Current: {QuoteIfNeeded(cur)}   ·   Default: {QuoteIfNeeded(spec.DefaultValue)}";
            _helpResetBtn.Visible = modified;
            _helpNote.Text = spec.Persist
                ? "Saved automatically to your user configuration when changed."
                : "Session-only setting (reverts to default on next launch).";
        }

        private void ShowPresetHelp(EditorKeyPresetDescriptor desc)
        {
            _focusedCvar = null;
            _helpTitle.Text = $"{desc.Label} key layout";
            _helpBody.Text = desc.Description;
            _helpCodeBox.Visible = true;
            _helpCvar.Text = EditorCvarRegistry.CvarKeyPreset;
            _helpValues.Text = $"Active preset: {EditorKeyPresets.Label(EditorBinds.ActivePreset)}";
            _helpResetBtn.Visible = false;
            _helpNote.Text = "Applying a preset replaces the per-workspace keybind layers for Fly, Radiant, Blocks, and Decorate.";
        }

        private void ShowActionHelp(EditorBindActionSpec action, EditorWorkspace ws)
        {
            _focusedCvar = null;
            _helpTitle.Text = $"{action.Label} · {EditorWorkspaceInfo.Label(ws)}";
            _helpBody.Text = action.Description;
            _helpCodeBox.Visible = true;
            _helpCvar.Text = action.Command;
            _helpValues.Text = $"Bound key: {EditorBinds.KeyLabelForWorkspace(ws, action.Command)}";
            _helpResetBtn.Visible = false;
            _helpNote.Text = "Click a workspace cell to rebind. Press Backspace while capturing to clear, or Esc to cancel.";
        }

        private void ShowConflictHelp(EditorBindConflict conflict)
        {
            _focusedCvar = null;
            _helpTitle.Text = "Keybind conflict";
            _helpBody.Text = conflict.Describe();
            _helpCodeBox.Visible = true;
            _helpCvar.Text = conflict.NewCommand;
            _helpValues.Text = $"Conflicts with: {conflict.ExistingCommand}";
            _helpResetBtn.Visible = false;
            _helpNote.Text = "Choose Swap keys, Replace (unbind old), or Cancel in the banner above the table.";
        }

        private void ShowInfoHelp(string title, string body)
        {
            _focusedCvar = null;
            _helpTitle.Text = title;
            _helpBody.Text = body;
            _helpCodeBox.Visible = false;
            _helpResetBtn.Visible = false;
            _helpNote.Text = "All changes apply immediately.";
        }

        private void ResetFocusedCvar()
        {
            if (_focusedCvar is not { } spec) return;
            WriteCvar(spec, spec.DefaultValue);
            RefreshAll();
            ShowCvarHelp(spec);
        }

        private void ResetCurrentPage()
        {
            CancelKeyCapture(null);
            _pendingConflict = null;
            IReadOnlyList<EditorCvarSpec> specs = EditorCvarRegistry.ForPage(_activePage);
            foreach (EditorCvarSpec spec in specs)
                WriteCvar(spec, spec.DefaultValue);
            if (_activePage == EditorSettingsPage.Controls)
            {
                EditorBinds.Reset();
                _lastBindStatus = "Reset all workspace keybinds to Vortex defaults.";
                RefreshPresetCards();
                RefreshKeyTable();
            }
            RefreshAll();
            ShowInfoHelp($"Reset {EditorSettingsPageInfo.Label(_activePage)}", $"Restored {specs.Count} setting(s) on this page to their shipped defaults.");
        }

        private void OnResetEverything()
        {
            if (!_confirmResetAll)
            {
                _confirmResetAll = true;
                _resetAllBtn.Caption = Localization.Tr("Confirm reset all?");
                ShowInfoHelp("Confirm reset everything", "Click \"Confirm reset all?\" once more to restore every editor cvar across all 13 pages and reset all workspace keybinds to Vortex defaults.");
                return;
            }
            _confirmResetAll = false;
            _resetAllBtn.Caption = Localization.Tr("Reset everything…");
            CancelKeyCapture(null);
            _pendingConflict = null;
            foreach (EditorCvarSpec spec in EditorCvarRegistry.All)
                WriteCvar(spec, spec.DefaultValue, applyPresetSideEffect: false);
            EditorBinds.Reset();
            ApplyLiveAccessibilityCvars();
            RefreshAll();
            RefreshPresetCards();
            RefreshKeyTable();
            ShowInfoHelp("All editor settings reset", $"Restored all {EditorCvarRegistry.All.Count} editor settings and workspace keybinds to shipped defaults.");
        }

        // ------------------------------------------------------------------------------------- cvar persistence

        private void WriteCvar(EditorCvarSpec spec, string value, bool applyPresetSideEffect = true)
        {
            _syncing = true;
            try
            {
                MenuState.Cvars.Set(spec.Name, value);
                if (spec.Persist) MenuState.Cvars.MarkArchived(spec.Name);

                if (string.Equals(spec.Name, EditorCvarRegistry.CvarAutosaveInterval, StringComparison.OrdinalIgnoreCase))
                    VxServers.Save("cl_editor_autosave", value);
                else if (string.Equals(spec.Name, "cl_editor_autosave", StringComparison.OrdinalIgnoreCase))
                    VxServers.Save(EditorCvarRegistry.CvarAutosaveInterval, value);

                if (applyPresetSideEffect
                    && string.Equals(spec.Name, EditorCvarRegistry.CvarKeyPreset, StringComparison.OrdinalIgnoreCase)
                    && EditorKeyPresets.TryParse(value, out EditorKeyPreset parsed))
                {
                    EditorBinds.ApplyPreset(parsed);
                    RefreshPresetCards();
                    RefreshKeyTable();
                }
            }
            finally { _syncing = false; }

            if (spec.Name is EditorHudShell.CvarHudScale
                or EditorCvarRegistry.CvarHighContrast
                or EditorCvarRegistry.CvarAltAxisColors
                or EditorCvarRegistry.CvarReduceMotion
                or EditorHudShell.CvarCursorHold)
            {
                ApplyLiveAccessibilityCvars();
            }
        }

        private void ApplyLiveAccessibilityCvars()
        {
            EditorHudPalette.HighContrast = MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarHighContrast) != 0f;
            EditorHudPalette.AltAxisColors = MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarAltAxisColors) != 0f;
            RefreshAccessibilityPreview();
        }

        private void OnExternalCvarChanged(string name)
        {
            if (_syncing) return;
            if (!name.StartsWith("cl_editor_", StringComparison.OrdinalIgnoreCase)) return;
            RefreshAll();
            ApplyLiveAccessibilityCvars();
            if (_focusedCvar is { } spec && string.Equals(spec.Name, name, StringComparison.OrdinalIgnoreCase))
                ShowCvarHelp(spec);
        }

        private void OnExternalBindsChanged()
        {
            RefreshPresetCards();
            RefreshKeyTable();
        }

        private void RefreshAll()
        {
            foreach (Action r in _refreshers) r();
        }

        // --------------------------------------------------------------------------------------- formatting

        private static string ReadString(EditorCvarSpec spec)
            => MenuState.Cvars.Has(spec.Name) ? MenuState.Cvars.GetString(spec.Name) : spec.DefaultValue;

        private static float ReadFloat(EditorCvarSpec spec)
        {
            string raw = ReadString(spec);
            if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v))
                return v;
            return float.TryParse(spec.DefaultValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float d) ? d : 0f;
        }

        private static string FormatNumericCvar(float value)
        {
            if (MathF.Abs(value) < 1e-5f) value = 0f;
            return value.ToString("0.####", CultureInfo.InvariantCulture);
        }

        private static string FormatNumericDisplay(EditorCvarSpec spec, float value)
        {
            string num = FormatNumericCvar(value);
            return string.IsNullOrEmpty(spec.Unit) ? num : $"{num}{spec.Unit}";
        }

        private static string QuoteIfNeeded(string s)
            => string.IsNullOrEmpty(s) || s.Contains(' ') ? $"\"{s}\"" : s;

        private static string? FindMatchingChoiceValue(IReadOnlyList<EditorCvarChoice> choices, string raw)
        {
            for (int i = 0; i < choices.Count; i++)
            {
                if (string.Equals(choices[i].Value, raw, StringComparison.OrdinalIgnoreCase))
                    return choices[i].Value;
                if (float.TryParse(choices[i].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float cv)
                    && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float rv)
                    && MathF.Abs(cv - rv) <= 1e-4f)
                    return choices[i].Value;
            }
            return null;
        }

        private static string? FormatCapturedKey(InputEventKey key)
        {
            string? rawMain = BindInput.EventKey(key);
            if (string.IsNullOrWhiteSpace(rawMain)) return null;
            string main = EditorKeyPresets.NormalizeKey(rawMain);
            if (main.Length == 0) return null;
            string combo = "";
            if (key.CtrlPressed) combo += "ctrl+";
            if (key.AltPressed) combo += "alt+";
            if (key.ShiftPressed) combo += "shift+";
            combo += main;
            return EditorKeyPresets.NormalizeKey(combo);
        }

        private static string FormatKeyComboDisplay(string normalizedKey)
        {
            IReadOnlyList<EditorInputGlyph> glyphs = EditorGlyphParser.Parse(normalizedKey);
            if (glyphs.Count == 0) return EditorGlyphParser.FormatKeyLabel(normalizedKey);
            string s = "";
            for (int i = 0; i < glyphs.Count; i++) s += glyphs[i].Label;
            return s;
        }

        private static PanelContainer MakePane(Control inner, float w, float h, float padH, float padV)
        {
            var pane = new PanelContainer { MouseFilter = MouseFilterEnum.Stop };
            if (w > 0f) pane.CustomMinimumSize = new Vector2(Vx.F(w), Vx.F(h));
            else pane.CustomMinimumSize = new Vector2(0f, Vx.F(h));
            pane.AddThemeStyleboxOverride("panel", new CutBox
            {
                Fill = Vx.Side,
                Edge = Vx.Light(0.10f),
                Corner = 10f,
                Pad = new Vector2(Vx.F(padH), Vx.F(padV)),
            });
            pane.AddChild(inner);
            return pane;
        }

        // --------------------------------------------------------------------------------------- helper controls

        private sealed partial class NavRow : VxItem
        {
            private readonly string _label;
            private int _matches = -1;

            public NavRow(string label, Action select)
            {
                _label = Localization.Tr(label);
                CustomMinimumSize = new Vector2(0f, Vx.F(42));
                SizeFlagsHorizontal = SizeFlags.ExpandFill;
                OnPress = select;
            }

            public void SetState(bool active, int matches)
            {
                Selected = active;
                _matches = matches;
                QueueRedraw();
            }

            protected override void Paint()
            {
                if (Selected) Vx.PaintSelection(this, Box);
                else if (Hot) DrawRect(Box, Vx.Light(0.10f));
                float cy = Size.Y * 0.5f;
                bool dimZero = _matches == 0 && !Selected;
                Color ink = Selected ? Vx.SelectionText : dimZero ? Vx.A(Vx.Muted, 0.45f) : Hot ? Vx.Frost : Vx.ChipText;
                float rightPad = _matches >= 0 ? Vx.F(44) : Vx.F(12);
                Put(Vx.F(14), cy, _label, Vx.Face.Semi, 18f, ink, Mathf.Max(0f, Size.X - Vx.F(14) - rightPad));
                if (_matches >= 0)
                    Put(Size.X - Vx.F(40), cy, _matches.ToString(CultureInfo.InvariantCulture), Vx.Face.Semi, 16f,
                        _matches > 0 ? (Selected ? Vx.SelectionText : Vx.Cyan) : Vx.A(Vx.Muted, 0.45f), Vx.F(28), 1);
            }
        }

        private sealed partial class PresetCard : VxItem
        {
            private readonly EditorKeyPresetDescriptor _desc;

            public PresetCard(EditorKeyPresetDescriptor desc, bool active, Action pick, Action hover)
            {
                _desc = desc;
                Selected = active;
                CustomMinimumSize = new Vector2(0f, Vx.F(138));
                SizeFlagsHorizontal = SizeFlags.ExpandFill;
                OnPress = pick;
                OnFocus = hover;
                MouseEntered += hover;

                Label body = Vx.Data(desc.Description, Vx.Face.Body, 15f, Vx.ChipText, wrap: true);
                body.VerticalAlignment = VerticalAlignment.Top;
                body.MaxLinesVisible = 3;
                AddChild(Vx.Pad(body, 12f, 38f, 12f, 38f).At(0f, 0f, 0f, 0f));
            }

            public void SetActive(bool active) { Selected = active; QueueRedraw(); }

            protected override void Paint()
            {
                Color bg = Selected ? Vx.A(Vx.Blue, 0.18f) : Vx.Light(Hot ? 0.14f : 0.08f);
                Vx.Cut(GetCanvasItem(), Box, bg, Vx.F(10));
                if (Selected) Vx.Outline(this, Box, Vx.Blue, Vx.L(2));
                else Vx.Outline(this, Box, Vx.Light(Hot ? 0.30f : 0.14f), Vx.L(1));

                float pad = Vx.F(12);
                float w = Mathf.Max(0f, Size.X - pad * 2f);
                Put(pad, Vx.F(22), _desc.Label, Vx.Face.Display, 18f, Selected ? Vx.Cyan : Vx.Frost, w);

                float x = pad, ky = Size.Y - Vx.F(24);
                foreach (string k in _desc.PreviewKeys)
                {
                    float kw = Mathf.Max(Vx.F(24), Vx.Width(k, Vx.Face.Semi, 15f) + Vx.F(12));
                    if (x + kw > Size.X - pad) break;
                    x += VxPaint.KeyCap(this, x, ky, k, 15f) + Vx.F(6);
                }
            }
        }

        private sealed partial class KeyCell : VxItem
        {
            public EditorWorkspace Workspace;
            public string Command = "";
            private string _text = "—";
            private bool _bound;
            private bool _capturing;

            public KeyCell(float width, Action click, Action hover)
            {
                CustomMinimumSize = new Vector2(Vx.F(width), Vx.F(32));
                SizeFlagsVertical = SizeFlags.ShrinkCenter;
                OnPress = click;
                OnFocus = hover;
                MouseEntered += hover;
            }

            public void SetState(string text, bool bound, bool capturing)
            {
                _text = text;
                _bound = bound;
                _capturing = capturing;
                QueueRedraw();
            }

            protected override void Paint()
            {
                Color fill = _capturing ? Vx.Blue : _bound ? Vx.Light(Hot ? 0.22f : 0.12f) : Vx.Light(Hot ? 0.14f : 0.04f);
                DrawRect(Box, fill);
                Vx.Outline(this, Box, _capturing ? Vx.Cyan : _bound ? Vx.Light(0.32f) : Vx.Light(0.12f), Vx.L(1.25f));
                Color ink = _capturing ? Vx.OnBlue : _bound ? Vx.Frost : Vx.A(Vx.Muted, 0.55f);
                Put(Vx.F(4), Size.Y * 0.5f, _text, Vx.Face.Semi, 16f, ink, Size.X - Vx.F(8), 0);
            }
        }
    }
}

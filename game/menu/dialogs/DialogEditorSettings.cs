using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Menu;

/// <summary>
/// Menu-stack host for <see cref="EditorSettingsDialog"/> so the unified Map Editor Settings dialog can be
/// opened cleanly from the game's main Settings menu (Settings › Game › Map Editor or Settings › Misc) or via
/// <c>editor_settings</c> / <c>menu_cmd directmenu EditorSettings</c> even outside an active editor session
/// (backlog S1, overhaul plan §10).
/// </summary>
public partial class DialogEditorSettings : MenuScreen, ISelfFramedDialog
{
    private readonly EditorSettingsPage? _initialPage;
    private EditorSettingsDialog _dialog = null!;
    private bool _closing;

    public DialogEditorSettings() : this(null) { }

    public DialogEditorSettings(EditorSettingsPage? initialPage)
    {
        _initialPage = initialPage;
    }

    protected override void BuildUi()
    {
        Name = "DialogEditorSettings";
        MouseFilter = MouseFilterEnum.Stop;

        _dialog = new EditorSettingsDialog
        {
            CommandSink = MenuCommand.Run,
        };
        float scale = MenuState.Cvars.Has(EditorHudShell.CvarHudScale)
            ? MenuState.Cvars.GetFloat(EditorHudShell.CvarHudScale)
            : 1f;
        EditorHudPalette.HighContrast = MenuState.Cvars.Has(EditorCvarRegistry.CvarHighContrast)
            && MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarHighContrast) != 0f;
        EditorHudPalette.AltAxisColors = MenuState.Cvars.Has(EditorCvarRegistry.CvarAltAxisColors)
            && MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarAltAxisColors) != 0f;
        _dialog.ApplyHudScale(scale, forceRefresh: true);
        _dialog.CloseRequested += OnDialogClosed;
        AddChild(_dialog);
        _dialog.Open(_initialPage);
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape }
            && _dialog is { IsOpen: true }
            && _dialog.HandleEscape())
        {
            GetViewport()?.SetInputAsHandled();
        }
    }

    public override void _ExitTree()
    {
        MenuState.SaveUserConfig();
    }

    private void OnDialogClosed()
    {
        if (_closing)
            return;
        _closing = true;
        GoBack();
    }
}

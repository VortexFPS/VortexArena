using System;
using Godot;
using VortexArena.Common.Menu;

namespace VortexArena.Game.Menu;

/// <summary>
/// Classic-menu confirmation modal shown before opening an external web link in the OS browser
/// (used by <see cref="DialogDisclaimer"/>). Shows the exact URL in a selectable read-only field
/// and lets the player cancel with Cancel or Escape.
/// </summary>
public sealed partial class DialogExternalLinkConfirm : MenuScreen, ISelfFramedDialog
{
    private readonly string _url;
    private readonly Action<string> _onConfirm;

    public DialogExternalLinkConfirm(string url, Action<string> onConfirm)
    {
        _url = url.Trim();
        _onConfirm = onConfirm;
    }

    protected override void BuildUi()
    {
        Name = "DialogExternalLinkConfirm";

        var dim = new ColorRect
        {
            Color = new Color(0, 0, 0, 0.62f),
            MouseFilter = MouseFilterEnum.Stop,
        };
        dim.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(dim);

        var center = new CenterContainer();
        center.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(center);

        var panel = new PanelContainer();
        center.AddChild(panel);

        var margin = new MarginContainer();
        foreach (string side in new[] { "margin_left", "margin_right", "margin_top", "margin_bottom" })
            margin.AddThemeConstantOverride(side, 28);
        panel.AddChild(margin);

        var column = new VBoxContainer { CustomMinimumSize = new Vector2(560, 0) };
        column.AddThemeConstantOverride("separation", 14);
        margin.AddChild(column);

        column.AddChild(MakeTitle(ExternalLinkGuard.PromptTitle));

        Label body = MakeLabel(ExternalLinkGuard.PromptBody);
        body.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        body.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        column.AddChild(body);

        var urlBox = new LineEdit
        {
            Text = _url,
            Editable = false,
            SelectingEnabled = true,
            CaretBlink = false,
            CustomMinimumSize = new Vector2(560, 38),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        urlBox.AddThemeColorOverride("font_uneditable_color", MenuSkin.Bright);
        column.AddChild(urlBox);

        column.AddChild(Ui.Spacer());

        Button open = MakeButton(ExternalLinkGuard.OpenButtonLabel, OnConfirm);
        Button cancel = MakeButton(ExternalLinkGuard.CancelButtonLabel, GoBack);
        column.AddChild(MakeButtonBar(open, cancel));
        Menu?.FocusOnOpen(cancel);
    }

    public override void _Input(InputEvent e)
    {
        if (!IsVisibleInTree() || Menu is null || !ReferenceEquals(Menu.Current, this))
            return;
        if (e is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape }
            or InputEventJoypadButton { Pressed: true, ButtonIndex: JoyButton.B })
        {
            GetViewport().SetInputAsHandled();
            GoBack();
        }
    }

    private void OnConfirm()
    {
        GoBack();
        _onConfirm(_url);
    }
}

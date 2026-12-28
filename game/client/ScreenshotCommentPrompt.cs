using System;
using Godot;

namespace VortexArena.Game.Client;

/// <summary>
/// Lightweight, non-blocking overlay prompt shown AFTER a screenshot has been captured and written when
/// <c>screenshotcomments 1</c> is enabled. Lets the developer type a single- or multi-line note that saves
/// to a paired <c>&lt;screenshot_basename&gt;.txt</c> file beside the image.
///
/// <para><b>Capture &amp; input hygiene.</b> Opening releases OS mouse capture via
/// <see cref="MouseCapture.OverlayWantsCursor"/> and raises <see cref="IsOpen"/> so gameplay input and
/// hotkeys yield cleanly; submitting (Enter or Save) or cancelling (Escape or Skip) hides the layer,
/// detaches its CanvasLayer, and immediately restores cursor capture.</para>
/// </summary>
public sealed partial class ScreenshotCommentPrompt : CanvasLayer
{
    /// <summary>True while the screenshot comment dialog is visible and owns keyboard/mouse focus.</summary>
    public static volatile bool IsOpen;

    private Control _backdrop = null!;
    private Label _fileLabel = null!;
    private TextEdit _input = null!;
    private Action<string>? _onSubmit;
    private Action? _onCancel;

    public override void _Ready()
    {
        Layer = 205;
        ProcessMode = ProcessModeEnum.Always;
        BuildUi();
        Visible = false;
        CanvasLayerDetach.SetActive(this, false);
    }

    private void BuildUi()
    {
        _backdrop = new Control
        {
            Name = "Backdrop",
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _backdrop.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_backdrop);

        var dim = new ColorRect
        {
            Color = new Color(0.03f, 0.05f, 0.08f, 0.55f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _backdrop.AddChild(dim);

        var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _backdrop.AddChild(center);

        var card = new PanelContainer
        {
            CustomMinimumSize = new Vector2(560f, 0f),
        };
        var cardStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.07f, 0.09f, 0.13f, 0.96f),
            BorderColor = new Color(0.24f, 0.62f, 0.96f, 0.9f),
            BorderWidthTop = 2,
            BorderWidthBottom = 2,
            BorderWidthLeft = 2,
            BorderWidthRight = 2,
            CornerRadiusTopLeft = 6,
            CornerRadiusTopRight = 6,
            CornerRadiusBottomLeft = 6,
            CornerRadiusBottomRight = 6,
            ContentMarginLeft = 20,
            ContentMarginRight = 20,
            ContentMarginTop = 16,
            ContentMarginBottom = 16,
        };
        card.AddThemeStyleboxOverride("panel", cardStyle);
        center.AddChild(card);

        var vbox = new VBoxContainer();
        vbox.AddThemeConstantOverride("separation", 10);
        card.AddChild(vbox);

        var title = new Label { Text = "Screenshot Comment" };
        title.AddThemeFontSizeOverride("font_size", 20);
        title.AddThemeColorOverride("font_color", new Color(0.92f, 0.96f, 1.0f));
        vbox.AddChild(title);

        _fileLabel = new Label
        {
            Text = "",
            ClipText = true,
        };
        _fileLabel.AddThemeFontSizeOverride("font_size", 14);
        _fileLabel.AddThemeColorOverride("font_color", new Color(0.55f, 0.78f, 0.98f));
        vbox.AddChild(_fileLabel);

        _input = new TextEdit
        {
            CustomMinimumSize = new Vector2(520f, 96f),
            PlaceholderText = "Type a note to attach to this screenshot…",
            WrapMode = TextEdit.LineWrappingMode.Boundary,
        };
        _input.AddThemeFontSizeOverride("font_size", 15);
        _input.GuiInput += OnInputGuiInput;
        vbox.AddChild(_input);

        var hint = new Label { Text = "Enter: Save comment   •   Shift+Enter: New line   •   Esc: Skip" };
        hint.AddThemeFontSizeOverride("font_size", 13);
        hint.AddThemeColorOverride("font_color", new Color(0.68f, 0.74f, 0.82f));
        vbox.AddChild(hint);

        var buttons = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.End,
        };
        buttons.AddThemeConstantOverride("separation", 10);
        vbox.AddChild(buttons);

        var cancelBtn = new Button
        {
            Text = "Skip (Esc)",
            CustomMinimumSize = new Vector2(120f, 34f),
        };
        cancelBtn.Pressed += Cancel;
        buttons.AddChild(cancelBtn);

        var saveBtn = new Button
        {
            Text = "Save Comment",
            CustomMinimumSize = new Vector2(150f, 34f),
        };
        saveBtn.Pressed += Submit;
        buttons.AddChild(saveBtn);
    }

    /// <summary>Open the prompt for <paramref name="screenshotFileName"/> and grab keyboard + pointer focus.</summary>
    public void Open(string screenshotFileName, Action<string> onSubmit, Action onCancel)
    {
        _onSubmit = onSubmit;
        _onCancel = onCancel;
        _fileLabel.Text = $"Saved: {screenshotFileName}";
        _input.Text = "";
        Visible = true;
        CanvasLayerDetach.SetActive(this, true);
        IsOpen = true;
        MouseCapture.OverlayWantsCursor = true;
        Callable.From(() =>
        {
            if (IsOpen && IsInstanceValid(_input))
                _input.GrabFocus();
        }).CallDeferred();
    }

    /// <summary>Close the prompt without saving a comment and restore mouse capture.</summary>
    public void Cancel()
    {
        if (!IsOpen)
            return;
        Action? cb = _onCancel;
        CloseInternal();
        cb?.Invoke();
    }

    /// <summary>Submit the entered comment text and close the prompt.</summary>
    public void Submit()
    {
        if (!IsOpen)
            return;
        string text = _input.Text;
        Action<string>? cb = _onSubmit;
        CloseInternal();
        cb?.Invoke(text);
    }

    /// <summary>Close silently (used before taking another screenshot so the dialog never enters the frame).</summary>
    public void ForceCloseSilent()
    {
        if (!IsOpen && !Visible)
            return;
        CloseInternal();
    }

    private void CloseInternal()
    {
        _onSubmit = null;
        _onCancel = null;
        IsOpen = false;
        Visible = false;
        CanvasLayerDetach.SetActive(this, false);
        MouseCapture.OverlayWantsCursor = false;
    }

    private void OnInputGuiInput(InputEvent @event)
    {
        if (!IsOpen || @event is not InputEventKey key || !key.Pressed)
            return;

        if (key.Keycode is Key.Enter or Key.KpEnter && !key.ShiftPressed)
        {
            _input.AcceptEvent();
            Submit();
            return;
        }
        if (key.Keycode == Key.Escape)
        {
            _input.AcceptEvent();
            Cancel();
        }
    }

    public override void _Input(InputEvent @event)
    {
        if (!IsOpen)
            return;
        if (@event is InputEventKey key && key.Keycode == Key.Escape)
        {
            GetViewport().SetInputAsHandled();
            if (!key.Pressed)
                Cancel();
        }
    }

    public override void _ExitTree()
    {
        if (IsOpen)
            CloseInternal();
    }
}

using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Engine.Console;

namespace VortexArena.Game.Console;

/// <summary>
/// The thin strip above the input line: pinned values, then macro buttons. Hidden, and so 0 pixels high, while
/// nothing is pinned. More chips than fit are reached with the mouse wheel.
/// </summary>
public partial class ConsoleWatchBar : ScrollContainer
{
    private readonly List<Button> _watchChips = new();
    private HBoxContainer _row = null!;
    private Font? _font;
    private int _px;

    private ConsolePins? _pins;
    private IReadOnlyList<string>? _watches;
    private IReadOnlyList<ConsoleMacro>? _macros;

    /// <summary>A macro button was clicked.</summary>
    public Action<ConsoleMacro>? RunMacro;

    /// <summary>A macro button was right-clicked: change it.</summary>
    public Action<ConsoleMacro>? EditMacro;

    public override void _Ready()
    {
        Visible = false;
        HorizontalScrollMode = ScrollMode.ShowNever;
        VerticalScrollMode = ScrollMode.Disabled;       // disabled, so the row's height is this control's height
        _row = new HBoxContainer { Name = "Chips", SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _row.AddThemeConstantOverride("separation", 4);
        AddChild(_row);
    }

    public void SetFont(Font font, int px)
    {
        _font = font;
        _px = px;
        _watches = null;                                // the chips are made again in the new size
    }

    /// <summary>Show or hide the strip and match its chips to the pins. True while it is showing.</summary>
    public bool Refresh(ConsolePins pins, bool enabled)
    {
        bool show = enabled && !pins.IsEmpty;
        if (Visible != show)
            Visible = show;
        if (!show)
            return false;
        _pins = pins;
        // The lists are only replaced when a pin changes, so comparing the references is enough.
        if (!ReferenceEquals(_watches, pins.Watches) || !ReferenceEquals(_macros, pins.Macros))
            Rebuild(pins);
        return true;
    }

    private void Rebuild(ConsolePins pins)
    {
        foreach (Node child in _row.GetChildren())
        {
            _row.RemoveChild(child);
            child.QueueFree();
        }
        _watchChips.Clear();
        _watches = pins.Watches;
        _macros = pins.Macros;

        foreach (string watch in _watches)
        {
            Button chip = Chip(watch, $"{watch}: right-click to unpin");
            chip.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Right })
                    _pins?.Unpin(watch);
            };
            _watchChips.Add(chip);
        }
        foreach (ConsoleMacro macro in _macros)
        {
            Button chip = Chip("▸ " + macro.Name, $"{macro.Body}\n(click to run, right-click to edit)");
            chip.AddThemeColorOverride("font_color", ConsoleLook.Accent);
            chip.Pressed += () => RunMacro?.Invoke(macro);
            chip.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Right })
                    EditMacro?.Invoke(macro);
            };
        }
        UpdateValues(ConsoleLiveStats.None, 0f);
    }

    private Button Chip(string text, string tooltip)
    {
        Button chip = ConsoleLook.Style(new Button { Text = text, TooltipText = tooltip });
        if (_font is not null)
            ConsoleLook.SetFont(chip, _font, _px);
        _row.AddChild(chip);
        return chip;
    }

    /// <summary>Put the current values on the watch chips.</summary>
    public void UpdateValues(in ConsoleLiveStats stats, float fps)
    {
        if (_pins is null || _watches is null)
            return;
        for (int i = 0; i < _watchChips.Count; i++)
        {
            (string value, bool notable) = _pins.Read(_watches[i], stats, fps);
            string text = _watches[i] + " " + value;
            Button chip = _watchChips[i];
            if (chip.Text == text)
                continue;
            // Never shrink: a chip that breathes with its number pushes every chip after it around.
            chip.CustomMinimumSize = new Vector2(Math.Max(chip.CustomMinimumSize.X, chip.Size.X), 0f);
            chip.Text = text;
            chip.AddThemeColorOverride("font_color", notable ? ConsoleLook.Good : ConsoleLook.Text);
        }
    }
}

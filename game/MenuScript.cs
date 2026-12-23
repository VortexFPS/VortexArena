using System;
using System.Globalization;
using Godot;

namespace VortexArena.Game;

/// <summary>
/// Works a menu from the command line and takes pictures of it: <c>--menu-script "wait 60; shot a.png; press Down;
/// type fps; shot b.png"</c>. One launch can so check many pages, and that keys and clicks do what they should.
///
/// <para>Steps, separated by semicolons: <c>wait N</c> (frames), <c>press KEY</c> (Godot's key name),
/// <c>hold KEY</c> and <c>release KEY</c>,
/// <c>pad BUTTON</c> (a gamepad's: A, B, DpadDown, LeftShoulder, or LeftTrigger; <c>pad +A</c> only presses it,
/// <c>pad -A</c> lets it go), <c>axis AXIS VALUE</c> (a stick: LeftX, LeftY, RightX, RightY; -1 to 1, until changed), <c>type TEXT</c>, <c>move X Y</c>, <c>click X Y</c> (window pixels), <c>go TAB/PAGE</c> (the Vortex menu),
/// <c>run COMMAND</c> (the console), <c>shot FILE</c>. The game quits after the last one.</para>
/// </summary>
public sealed partial class MenuScript : Node
{
    public string[] Steps { get; init; } = Array.Empty<string>();

    public override async void _Ready()
    {
        foreach (string raw in Steps)
        {
            string step = raw.Trim();
            int cut = step.IndexOf(' ');
            string verb = cut < 0 ? step : step[..cut], rest = cut < 0 ? "" : step[(cut + 1)..].Trim();
            switch (verb)
            {
                case "": continue;
                case "wait": await Frames(int.TryParse(rest, out int n) ? n : 30); continue;
                case "press": Press(OS.FindKeycodeFromString(rest), '\0'); break;
                case "hold": Hold(OS.FindKeycodeFromString(rest), true); break;
                case "release": Hold(OS.FindKeycodeFromString(rest), false); break;
                case "pad": Pad(rest); break;
                case "axis":
                    string[] a = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (a.Length == 2 && Enum.TryParse(a[0], true, out JoyAxis axis) && float.TryParse(a[1], CultureInfo.InvariantCulture, out float v)) Axis(axis, v);
                    else GD.PrintErr($"[MenuScript] bad step '{step}'");
                    break;
                case "type": foreach (char c in rest) Press(Key.None, c); break;
                case "move": Point(rest, false); break;
                case "click": Point(rest, true); break;
                case "go": (FindMenu(GetTree().Root))?.Go(rest, instant: true); await Frames(20); break;
                case "run": Menu.MenuCommand.Run(rest); break;
                case "shot": await Shot(rest); break;
                default: GD.PrintErr($"[MenuScript] unknown step '{step}'"); break;
            }
            await Frames(4);
        }
        Main.Quit(GetTree(), 0);
    }

    private async System.Threading.Tasks.Task Frames(int n)
    {
        for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private static Menu.Vortex.VortexMenu? FindMenu(Node at)
    {
        if (at is Menu.Vortex.VortexMenu m) return m;
        foreach (Node n in at.GetChildren()) if (FindMenu(n) is { } found) return found;
        return null;
    }

    private static void Press(Key key, char c)
    {
        foreach (bool down in new[] { true, false })
            Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Unicode = c, Pressed = down });
    }

    private static void Hold(Key key, bool down) =>
        Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Pressed = down });

    private static void Pad(string button)
    {
        bool[] edges = button.StartsWith('+') ? new[] { true } : button.StartsWith('-') ? new[] { false } : new[] { true, false };
        button = button.TrimStart('+', '-');
        if (button.ToLowerInvariant() is "lefttrigger" or "righttrigger")
        {
            foreach (bool down in edges) Axis(button[0] is 'l' or 'L' ? JoyAxis.TriggerLeft : JoyAxis.TriggerRight, down ? 1f : 0f);
            return;
        }
        if (!Enum.TryParse(button, true, out JoyButton b)) { GD.PrintErr($"[MenuScript] no gamepad button '{button}'"); return; }
        foreach (bool down in edges)
            Input.ParseInputEvent(new InputEventJoypadButton { ButtonIndex = b, Pressed = down, Pressure = down ? 1f : 0f });
    }

    private static void Axis(JoyAxis axis, float value) => Input.ParseInputEvent(new InputEventJoypadMotion { Axis = axis, AxisValue = value });

    private static void Point(string at, bool click)
    {
        string[] t = at.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (t.Length != 2) return;
        var p = new Vector2(float.Parse(t[0], CultureInfo.InvariantCulture), float.Parse(t[1], CultureInfo.InvariantCulture));
        Input.ParseInputEvent(new InputEventMouseMotion { Position = p, GlobalPosition = p });
        if (!click) return;
        foreach (bool down in new[] { true, false })
            Input.ParseInputEvent(new InputEventMouseButton { Position = p, GlobalPosition = p, ButtonIndex = MouseButton.Left, Pressed = down, ButtonMask = down ? MouseButtonMask.Left : 0 });
    }

    private async System.Threading.Tasks.Task Shot(string path)
    {
        await Frames(2);
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        Error err = GetViewport().GetTexture().GetImage() is { } img ? img.SavePng(path) : Error.Unavailable;
        if (err == Error.Ok) GD.Print($"[MenuScript] {path}"); else GD.PrintErr($"[MenuScript] '{path}': {err}");
    }
}

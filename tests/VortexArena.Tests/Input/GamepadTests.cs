using System;
using System.IO;
using System.Linq;
using VortexArena.Common.Input;
using VortexArena.Engine.Console;
using VortexArena.Legacy.Csqc;
using Xunit;

namespace VortexArena.Tests.Input;

/// <summary>The gamepad without a gamepad: stick arithmetic, triggers, which device was used last, names and hints.</summary>
public sealed class GamepadTests : IDisposable
{
    private static readonly GamepadSettings Plain = new(true, 200f, 100f, 0.15f, 0.12f, 1f, false, false, 0f);

    public GamepadTests() => Reset();
    public void Dispose() => Reset();

    private static void Reset()
    {
        BindTable.Reset();
        BindHints.Device = InputDevice.Keyboard;
        BindHints.Mode = HintMode.Auto;
        BindHints.Style = PadStyle.Xbox;
        BindHints.Label = key => GamepadKeys.Label(key, BindHints.Style) ?? key;
    }

    [Fact]
    public void DeadZone_Is_Round_And_Has_No_Step_At_Its_Edge()
    {
        Assert.Equal((0f, 0f), GamepadMath.Stick(0.1f, 0.1f, 0.15f));     // 0.14 from the middle
        (float x, float y) = GamepadMath.Stick(0.12f, 0.12f, 0.15f);      // 0.17: just outside, though each axis is inside
        Assert.InRange(x, 0.001f, 0.03f);
        Assert.Equal(x, y, 5);
        Assert.Equal((0f, 0f), GamepadMath.Stick(float.NaN, 0f, 0.15f));
        Assert.Equal((0f, 0f), GamepadMath.Stick(0f, 0f, 0f));
    }

    [Fact]
    public void A_Full_Push_Is_One_In_Every_Direction()
    {
        for (int i = 0; i < 16; i++)
        {
            float a = i * MathF.PI / 8f;
            (float x, float y) = GamepadMath.Stick(MathF.Cos(a), MathF.Sin(a), 0.2f, 3f);
            Assert.Equal(MathF.Cos(a), x, 4);
            Assert.Equal(MathF.Sin(a), y, 4);
        }
        (float cx, float cy) = GamepadMath.Stick(1f, 1f, 0.2f);           // a square gate: the corner is not faster
        Assert.Equal(1f, MathF.Sqrt(cx * cx + cy * cy), 4);
    }

    [Fact]
    public void Curve_Slows_The_Middle_And_Leaves_The_End()
    {
        float straight = GamepadMath.Stick(0.5f, 0f, 0.1f, 1f).X, bent = GamepadMath.Stick(0.5f, 0f, 0.1f, 2f).X;
        Assert.Equal(straight * straight, bent, 4);
        Assert.Equal(1f, GamepadMath.Stick(1f, 0f, 0.1f, 2f).X, 4);
    }

    [Fact]
    public void Look_Turns_The_Same_At_Any_Frame_Rate()
    {
        float Turned(int fps)
        {
            float yaw = 0f;
            for (int i = 0; i < fps; i++) yaw += GamepadMath.Look(1f, 0f, Plain, 1f / fps).Yaw;
            return yaw;
        }
        Assert.Equal(-200f, Turned(30), 1);
        Assert.Equal(-200f, Turned(240), 1);
        Assert.Equal((0f, 0f), GamepadMath.Look(1f, 1f, Plain, 0f));
    }

    [Fact]
    public void Look_And_Move_Go_The_Right_Way()
    {
        Assert.Equal(100f, GamepadMath.Look(0f, 1f, Plain, 1f).Pitch, 3);                              // stick towards you: look down
        Assert.Equal(-100f, GamepadMath.Look(0f, 1f, Plain with { Invert = true }, 1f).Pitch, 3);
        (float forward, float side) = GamepadMath.Move(0f, -1f, Plain);
        Assert.Equal(1f, forward, 3);
        Assert.Equal(0f, side, 3);
        Assert.Equal(1f, GamepadMath.Move(1f, 0f, Plain).Side, 3);
    }

    [Fact]
    public void Trigger_Does_Not_Chatter_At_Its_Edge()
    {
        var t = new TriggerButton();
        Assert.Null(t.Move(0.49f));
        Assert.True(t.Move(0.51f));
        Assert.Null(t.Move(0.45f));
        Assert.Null(t.Move(0.9f));
        Assert.False(t.Move(0.4f));
        Assert.Null(t.Move(0.45f));
    }

    [Fact]
    public void Small_Movements_Do_Not_Switch_The_Device()
    {
        var d = new InputDeviceTracker();
        Assert.False(d.Axis(0.2f));
        Assert.False(d.Axis(-0.45f));
        Assert.Equal(InputDevice.Keyboard, d.Last);
        Assert.True(d.Axis(-0.8f));
        Assert.Equal(InputDevice.Gamepad, d.Last);
        for (int i = 0; i < 100; i++) Assert.False(d.Mouse(2f, i));       // a knock now and then
        Assert.False(d.Mouse(30f, 200.0));
        Assert.True(d.Mouse(30f, 200.1));
        Assert.True(d.Button(InputDevice.Gamepad));
        Assert.False(d.Button(InputDevice.Gamepad));
        Assert.True(d.Button(InputDevice.Keyboard));
    }

    [Fact]
    public void Every_Button_Has_A_DarkPlaces_Name_And_A_Label()
    {
        Assert.Equal(20, GamepadKeys.Names.Distinct().Count());
        foreach (string key in GamepadKeys.Names)
        {
            int number = CsqcKeys.StringToKeynum(key);
            Assert.True(number >= 768, key);
            Assert.Equal(key, GamepadKeys.Canonical(CsqcKeys.KeynumToString(number)));
            foreach (PadStyle style in Enum.GetValues<PadStyle>()) Assert.False(string.IsNullOrEmpty(GamepadKeys.Label(key, style)));
        }
        Assert.Equal("X360_A", GamepadKeys.FromButton(0));
        Assert.Equal("X360_DPAD_UP", GamepadKeys.FromButton(11));
        Assert.Null(GamepadKeys.FromButton(5));       // the system's own button
        Assert.Null(GamepadKeys.FromButton(-1));
        Assert.Equal("X360_START", GamepadKeys.Canonical("x360_start"));
        Assert.False(GamepadKeys.IsPad("MOUSE1"));
        Assert.False(GamepadKeys.IsPad("JOY1"));
    }

    [Theory]
    [InlineData("Xbox Series X Controller", PadStyle.Xbox, "RT")]
    [InlineData("DualSense Wireless Controller", PadStyle.PlayStation, "R2")]
    [InlineData("Nintendo Switch Pro Controller", PadStyle.Nintendo, "ZR")]
    [InlineData("", PadStyle.Xbox, "RT")]
    public void Labels_Follow_The_Maker(string name, PadStyle style, string label)
    {
        Assert.Equal(style, GamepadKeys.StyleOf(name));
        Assert.Equal(label, GamepadKeys.Label(GamepadKeys.RightTrigger, style));
    }

    [Fact]
    public void Hint_Names_The_Key_Of_The_Device_In_Use()
    {
        BindTable.Bind("MOUSE1", "+fire");
        BindTable.Bind(GamepadKeys.RightTrigger, "+fire");
        BindTable.Bind("R", "weapon_reload");
        Assert.Equal("MOUSE1", BindHints.CommandKey("fire", "+attack"));      // +attack and +fire are one button
        int version = BindHints.Version;
        BindHints.Device = InputDevice.Gamepad;
        Assert.NotEqual(version, BindHints.Version);
        Assert.Equal("RT", BindHints.CommandKey("fire", "+attack"));
        Assert.Equal("R", BindHints.CommandKey("reload", "weapon_reload"));   // no button does it, but the key works
        Assert.Equal("jump", BindHints.CommandKey("jump", "+jump"));

        BindHints.Mode = HintMode.Keyboard;
        Assert.Equal("MOUSE1", BindHints.CommandKey("fire", "+attack"));
        BindHints.Mode = HintMode.Gamepad;
        BindHints.Device = InputDevice.Keyboard;
        Assert.Equal("RT", BindHints.CommandKey("fire", "+attack"));
        Assert.Equal("reload", BindHints.CommandKey("reload", "weapon_reload"));
        BindHints.Mode = HintMode.None;
        Assert.Equal("fire", BindHints.CommandKey("fire", "+attack"));
    }

    [Theory]
    [InlineData("auto", HintMode.Auto)]
    [InlineData("", HintMode.Auto)]
    [InlineData("Keyboard", HintMode.Keyboard)]
    [InlineData("gamepad", HintMode.Gamepad)]
    [InlineData("none", HintMode.None)]
    public void Hint_Mode_Words(string text, HintMode mode) => Assert.Equal(mode, BindHints.ParseMode(text));

    [Fact]
    public void Stick_And_Keys_Share_One_Axis()
    {
        BindTable.Bind("W", "+forward");
        BindTable.SetStick(0.5f, -0.25f);
        Assert.Equal(0.5f, BindTable.Forward);
        Assert.Equal(-0.25f, BindTable.Side);
        BindTable.HandleBind("W", true, _ => { });
        Assert.Equal(1f, BindTable.Forward);
        Assert.Equal(1f, BindTable.KeyForward);
        BindTable.SetStick(-0.5f, 0f);
        Assert.Equal(0.5f, BindTable.Forward);
    }

    [Fact]
    public void Defaults_Do_Not_Take_A_Button_The_Player_Bound()
    {
        BindTable.Bind(GamepadKeys.A, "+hook");
        Assert.False(BindTable.BindIfFree(GamepadKeys.A, "+jump"));
        Assert.True(BindTable.BindIfFree(GamepadKeys.B, "+crouch"));
        Assert.Equal("+hook", BindTable.Get(GamepadKeys.A));
        Assert.Equal("+crouch", BindTable.Get(GamepadKeys.B));
    }

    [Fact]
    public void Shipped_Binds_Name_Real_Buttons_Once()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "VortexArena.csproj"))) root = Path.GetDirectoryName(root)!;
        string[] keys = File.ReadLines(Path.Combine(root, "data", "core.pk3dir", "vortex-binds.cfg"))
            .Where(l => l.StartsWith("bind ", StringComparison.Ordinal)).Select(l => l.Split(' ')[1])
            .Where(k => GamepadKeys.Canonical(k) is not null).ToArray(); // the file binds keyboard keys too
        Assert.Equal(16, keys.Length);
        Assert.Equal(16, keys.Distinct().Count());
        Assert.All(keys, k => Assert.Equal(k, GamepadKeys.Canonical(k)));
    }
}

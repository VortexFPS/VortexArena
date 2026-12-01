using System;
using System.Collections.Generic;
using VortexArena.Common.Config;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

public class ConsoleBindCanonicalizationTests
{
    private static (ConfigInterpreter Interp, List<string> Output) NewConsole(Func<string, string?>? canonicalize)
    {
        BindTable.Reset();
        var cvars = new CvarService();
        var interp = new ConfigInterpreter(cvars, _ => null);
        var output = new List<string>();
        var commands = new ConsoleCommands(interp, cvars, output.Add)
        {
            CanonicalBindKey = canonicalize,
        };
        return (interp, output);
    }

    [Fact]
    public void NamedKeysAreStoredUnderTheSameStringsAsLiveInputEvents()
    {
        var (interp, _) = NewConsole(key => key switch
        {
            "UPARROW" => "Up",
            "KP_INS" => "Kp0",
            _ => key,
        });
        interp.ExecuteLine("bind UPARROW +forward");
        interp.ExecuteLine("bind KP_INS +jump");

        Assert.Equal("+forward", BindTable.Get("Up"));
        Assert.Equal("+jump", BindTable.Get("Kp0"));
        Assert.Equal("", BindTable.Get("UPARROW"));

        BindTable.HandleBind("Up", true, _ => { });
        Assert.Equal(1f, BindTable.Forward);
        BindTable.HandleBind("Up", false, _ => { });
        Assert.Equal(0f, BindTable.Forward);
    }

    [Fact]
    public void UnbindUsesTheSameCanonicalKeyAsBindAndQuery()
    {
        var (interp, output) = NewConsole(key => key == "UPARROW" ? "Up" : key);
        interp.ExecuteLine("bind UPARROW +forward");
        interp.ExecuteLine("bind UPARROW");
        Assert.Contains(output, line => line.Contains("+forward"));

        interp.ExecuteLine("unbind UPARROW");
        Assert.Equal("", BindTable.Get("Up"));
    }

    [Fact]
    public void UnsupportedKeyCannotIntroduceAnUnreachableBinding()
    {
        var (interp, output) = NewConsole(key => key.StartsWith("JOY", StringComparison.Ordinal) ? null : key);
        interp.ExecuteLine("bind JOY5 +jump");

        Assert.Empty(BindTable.List());
        Assert.Contains(output, line => line.Contains("Unknown key"));
    }

    [Fact]
    public void HeadlessConsoleWithoutHostTranslatorPreservesExistingBehavior()
    {
        var (interp, _) = NewConsole(null);
        interp.ExecuteLine("bind x +forward");

        Assert.Equal("+forward", BindTable.Get("x"));
        interp.ExecuteLine("unbind x");
        Assert.Equal("", BindTable.Get("x"));
    }
}

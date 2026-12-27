using VortexArena.Common.Menu;
using Xunit;
using static VortexArena.Common.Menu.ServerRowSelection;

namespace VortexArena.Tests;

/// <summary>A click on a server picks it; only a double click, or Enter or Join on the picked one, joins.</summary>
public class ServerRowSelectionTests
{
    [Fact]
    public void SingleClicksNeverJoin()
    {
        var s = new ServerRowSelection();
        Assert.Equal(Answer.Select, s.Click("a:1"));
        Assert.Equal(Answer.Select, s.Click("a:1"));
        Assert.Equal(Answer.Select, s.Click("b:1"));
        Assert.True(s.Has("B:1"));
        Assert.False(s.Has("a:1"));
    }

    [Fact]
    public void ADoubleClickJoinsThePickedServer()
    {
        var s = new ServerRowSelection();
        s.Click("a:1");
        Assert.Equal(Answer.Join, s.Activate("a:1"));
    }

    [Fact]
    public void ARowThatChangedUnderThePointerIsPickedNotJoined()
    {
        var s = new ServerRowSelection();
        s.Click("a:1");
        Assert.Equal(Answer.Select, s.Activate("b:1"));
        Assert.Equal(Answer.Join, s.Activate("b:1"));
    }

    [Fact]
    public void ThePickLastsAsLongAsItsServerIsShown()
    {
        var s = new ServerRowSelection();
        s.Click("a:1");
        s.Keep(new[] { "b:1", "A:1" });
        Assert.Equal("a:1", s.Address);
        s.Keep(new[] { "b:1" });
        Assert.Equal("", s.Address);
        Assert.False(s.Has(""));
    }

    [Fact]
    public void AnEmptyRowDoesNothing()
    {
        var s = new ServerRowSelection();
        Assert.Equal(Answer.Nothing, s.Click(""));
        Assert.Equal(Answer.Nothing, s.Activate(null));
    }
}

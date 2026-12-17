using Vx.Commands;
using Xunit;

namespace VortexArena.Tests;

public sealed class VxRenderThreadLaunchTests
{
    [Theory]
    [InlineData("--rendering-method", "gl_compatibility")]
    [InlineData("--rendering-driver", "opengl3")]
    [InlineData("--rendering-driver", "opengl3_angle")]
    [InlineData("--rendering-driver", "opengl3_es")]
    public void CompatibilityFlags_InjectRenderThreadSafe_WithoutStickyOverride(string flag, string value)
    {
        RenderThread.LaunchArgsPlan plan = RenderThread.PrepareLaunchArgs(["debug", flag, value, "--map", "fuse"]);

        Assert.Null(plan.StickySeparate);
        Assert.True(plan.ForcedCompatibilitySafe);
        Assert.Equal([flag, value, "--map", "fuse", "--render-thread", "safe"], plan.GameArgs);
    }

    [Theory]
    [InlineData("--rendering-method=gl_compatibility")]
    [InlineData("--rendering-driver=opengl3")]
    public void CompatibilityEqualsForm_InjectsRenderThreadSafe(string combinedFlag)
    {
        RenderThread.LaunchArgsPlan plan = RenderThread.PrepareLaunchArgs([combinedFlag]);

        Assert.Null(plan.StickySeparate);
        Assert.True(plan.ForcedCompatibilitySafe);
        Assert.Equal([combinedFlag, "--render-thread", "safe"], plan.GameArgs);
    }

    [Fact]
    public void CompatibilityWithDoubleDash_InsertsRenderThreadSafeBeforeSeparator()
    {
        RenderThread.LaunchArgsPlan plan = RenderThread.PrepareLaunchArgs(
            ["--rendering-method", "gl_compatibility", "--", "--map", "fuse"]);

        Assert.True(plan.ForcedCompatibilitySafe);
        Assert.Equal(
            ["--rendering-method", "gl_compatibility", "--render-thread", "safe", "--", "--map", "fuse"],
            plan.GameArgs);
    }

    [Theory]
    [InlineData("safe")]
    [InlineData("separate")]
    [InlineData("unsafe")]
    public void ExplicitGodotRenderThreadFlag_IsPreservedAndNotTreatedAsVxStickySwitch(string mode)
    {
        RenderThread.LaunchArgsPlan plan = RenderThread.PrepareLaunchArgs(
            ["--rendering-method", "gl_compatibility", "--render-thread", mode, "--map", "fuse"]);

        Assert.Null(plan.StickySeparate);
        Assert.False(plan.ForcedCompatibilitySafe);
        Assert.Equal(["--rendering-method", "gl_compatibility", "--render-thread", mode, "--map", "fuse"], plan.GameArgs);
    }

    [Fact]
    public void ExplicitGodotRenderThreadEqualsForm_IsPreserved()
    {
        RenderThread.LaunchArgsPlan plan = RenderThread.PrepareLaunchArgs(
            ["--rendering-method=gl_compatibility", "--render-thread=separate"]);

        Assert.Null(plan.StickySeparate);
        Assert.False(plan.ForcedCompatibilitySafe);
        Assert.Equal(["--rendering-method=gl_compatibility", "--render-thread=separate"], plan.GameArgs);
    }

    [Fact]
    public void BareVxRenderThreadFlags_RemainStickySwitchesAndAreStrippedFromGameArgs()
    {
        RenderThread.LaunchArgsPlan off = RenderThread.PrepareLaunchArgs(["debug", "--no-render-thread", "--map", "fuse"]);
        Assert.False(off.StickySeparate);
        Assert.False(off.ForcedCompatibilitySafe);
        Assert.Equal(["--map", "fuse"], off.GameArgs);

        RenderThread.LaunchArgsPlan on = RenderThread.PrepareLaunchArgs(["debug", "--render-thread", "--map", "fuse"]);
        Assert.True(on.StickySeparate);
        Assert.False(on.ForcedCompatibilitySafe);
        Assert.Equal(["--map", "fuse"], on.GameArgs);
    }

    [Fact]
    public void ForwardPlusAndDefaultLaunches_AreUnchanged()
    {
        RenderThread.LaunchArgsPlan plain = RenderThread.PrepareLaunchArgs(["debug", "--map", "fuse"]);
        Assert.Null(plain.StickySeparate);
        Assert.False(plain.ForcedCompatibilitySafe);
        Assert.Equal(["--map", "fuse"], plain.GameArgs);

        RenderThread.LaunchArgsPlan forward = RenderThread.PrepareLaunchArgs(
            ["--rendering-method", "forward_plus", "--map", "fuse"]);
        Assert.Null(forward.StickySeparate);
        Assert.False(forward.ForcedCompatibilitySafe);
        Assert.Equal(["--rendering-method", "forward_plus", "--map", "fuse"], forward.GameArgs);
    }
}

using Godot;
using VortexArena.Common.Menu;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Menu.Vortex;

namespace VortexArena.Game.Menu.Stage;

/// <summary>
/// Keeps the one <see cref="MenuStage"/> of the session. Menus come and go, also a new one after every match; the scene
/// belongs to the shell, so that it can wait in memory while a match has the screen and be there again in the frame the
/// menu is. <c>menu_stage_keep_warm 0</c> gives its memory back during matches instead.
/// </summary>
/// <remarks>When to pause and when to let go is decided in <see cref="StageCachePolicy"/>. Main thread only.</remarks>
internal static class MenuStageHost
{
    private static readonly StageCachePolicy s_policy = new();
    private static Node? s_owner;
    private static MenuStage? s_stage;
    private static VirtualFileSystem? s_vfs;
    private static object? s_user;                  // the menu on screen
    private static bool s_away;                     // hidden for a match, not by a page of the menu

    private static bool KeepWarm => Vx.Enabled && MenuState.Cvars.GetFloat(StageCachePolicy.KeepWarmCvar) != 0f;

    /// <summary>The scene's node goes under <paramref name="owner"/>, which outlives every menu and match.</summary>
    public static void Attach(Node owner)
    {
        s_owner = owner;
        MenuState.Cvars.Changed -= OnCvar;
        MenuState.Cvars.Changed += OnCvar;
    }

    /// <summary>Start to load the scene while the game is still starting, so that it is there when the menu is or soon after.</summary>
    /// <param name="menuIsFirst">The game opens on a menu page with the scene behind it, not in a match.</param>
    public static void PrepareEarly(bool menuIsFirst)
    {
        bool canDraw = Vx.Enabled && MenuState.Vfs is not null && DisplayServer.GetName() != "headless";
        if (StageCachePolicy.PreparesAtBoot((int)MenuState.Cvars.GetFloat(MenuStage.QualityCvar), menuIsFirst, canDraw))
            Show(null, MenuState.Vfs!, "title");
    }

    /// <summary>A menu page with the scene behind it is on screen. Returns the scene, made, woken up or as it was.</summary>
    public static MenuStage? Show(object? user, VirtualFileSystem vfs, string shot)
    {
        if (s_owner is null || !GodotObject.IsInstanceValid(s_owner)) return null;
        if (s_stage is not null && (!GodotObject.IsInstanceValid(s_stage) || !ReferenceEquals(vfs, s_vfs))) Drop();
        (s_user, s_away) = (user, false);
        switch (s_policy.On(StageEvent.Shown, KeepWarm))
        {
            case StageAction.Create:
                s_vfs = vfs;
                s_stage = new MenuStage { Name = "MenuStage", SharedVfs = vfs, StartShot = shot, Background = true, ProcessMode = Node.ProcessModeEnum.Always };
                s_owner.AddChild(s_stage);
                break;
            case StageAction.Resume:
                s_stage!.Resume(shot);
                s_stage.RestHero(instant: true);        // the page before may have left without a word
                break;
        }
        return s_stage;
    }

    /// <summary>The menu does not need the scene now.</summary>
    /// <param name="user">Who says so. A menu that another one has replaced has no say any more.</param>
    public static void Hide(object user, StageEvent why)
    {
        if (s_user is not null && !ReferenceEquals(user, s_user)) return;
        s_user = null;
        s_away = why == StageEvent.Away;
        Do(s_policy.On(why, KeepWarm));
    }

    /// <summary>Whether this menu is the one the scene is shown for.</summary>
    public static bool Serves(object user) => ReferenceEquals(user, s_user);

    /// <summary>Let go of the scene, for something that makes its own.</summary>
    public static void Drop()
    {
        Do(s_policy.On(StageEvent.Shutdown, false));
        s_policy.Lost();
    }

    /// <summary>The shell goes away.</summary>
    public static void Shutdown()
    {
        MenuState.Cvars.Changed -= OnCvar;
        Drop();
        (s_owner, s_user) = (null, null);
    }

    private static void Do(StageAction action)
    {
        if (action == StageAction.Pause && GodotObject.IsInstanceValid(s_stage)) s_stage!.Pause();
        if (action != StageAction.Release) return;
        if (GodotObject.IsInstanceValid(s_stage))
        {
            s_stage!.Release();
            s_stage.QueueFree();
        }
        (s_stage, s_vfs) = (null, null);
    }

    /// <summary>The memory is wanted back while a match is on.</summary>
    private static void OnCvar(string name)
    {
        if (name == StageCachePolicy.KeepWarmCvar && s_away && !KeepWarm) Do(s_policy.On(StageEvent.Away, false));
    }
}

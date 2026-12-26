using System;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Net;

namespace VortexArena.Game.Menu;

/// <summary>
/// The player's account, for the menu. Off until <see cref="ServerCvar"/> names an account server; the game asks nothing of
/// it to play.
/// </summary>
public static class PlayerAccount
{
    public const string ServerCvar = "menu_account_server";

    private static AccountDesk? _desk;
    private static string _server = "";
    private static string? _fingerprint;

    public static void RegisterDefaults(CvarService c) => c.Register(ServerCvar, "", CvarFlags.Save,
        "address of the player account server, https://host (http only for localhost); empty: no accounts and no sign-in in the menu");

    /// <summary>Follows the cvar: cheap enough to ask every frame.</summary>
    public static AccountDesk Desk
    {
        get
        {
            _desk ??= new AccountDesk(UserPaths.Resolve(""), System.Environment.MachineName, OS.GetName());
            string server = MenuState.Cvars.GetString(ServerCvar);
            if (server != _server) _desk.Use(_server = server);
            return _desk;
        }
    }

    public static bool SignedIn => Desk.View.State == AccountState.SignedIn;

    /// <summary>What stands under the player's name at the top right, and the page it opens. Empty without an account server.</summary>
    public static string Entry => Desk.View.State switch { AccountState.Off => "", AccountState.SignedIn => "Account", _ => "Sign in" };

    /// <summary>This computer's player key, by which game servers know the player. Null when its file cannot be read.</summary>
    public static string? KeyFingerprint
    {
        get
        {
            if (_fingerprint is not null) return _fingerprint;
            try { using PlayerIdentity key = Key(); return _fingerprint = key.Fingerprint; }
            catch (Exception e) { Log.Warn($"[account] player key: {e.GetType().Name}"); return null; }
        }
    }

    public static PlayerIdentity Key() => PlayerIdentityFile.LoadOrCreate(UserPaths.Resolve(PlayerIdentityFile.FileName));

    /// <summary>Show a page of the account server in the browser. May be called from any thread.</summary>
    public static void Browse(string page) => Callable.From(() =>
    {
        // An automated check of the menu must not open windows on the desktop of whoever is at the computer.
        if (Array.IndexOf(OS.GetCmdlineArgs(), "--menu-script") >= 0) GD.Print($"[account] page to open: {page}");
        else OS.ShellOpen(page);
    }).CallDeferred();
}

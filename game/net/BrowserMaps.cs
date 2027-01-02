using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common;
using VortexArena.Game.Menu;

namespace VortexArena.Game.Net;

/// <summary>
/// Map packs for a game that runs in a page. The page starts with the map it was opened for, so a server on another
/// map, or one that changes map, names one that is not there yet. The page offers <c>globalThis.vortexMaps</c> with
/// <c>want(name)</c>, which starts the download into the game's files, and <c>state(name)</c>, which answers
/// "loading", "ready" or "failed".
/// </summary>
internal static class BrowserMaps
{
    private const double GiveUpSeconds = 60.0;

    // The name comes from a server and goes into a script, so nothing but a plain file name passes.
    private static readonly Regex PlainName = new("^[A-Za-z0-9_][A-Za-z0-9_.+-]{0,63}$", RegexOptions.CultureInvariant);

    /// <summary>True when the page should be asked for <paramref name="map"/>.</summary>
    public static bool Missing(string map)
        => HostThreads.Browser && PlainName.IsMatch(map) && MenuState.Vfs is { } files && !files.Exists($"maps/{map}.bsp");

    /// <summary>Gets the map from the page and mounts it. False when the page has no such map or takes too long.</summary>
    public static async Task<bool> Fetch(SceneTree tree, string map)
    {
        if (!PlainName.IsMatch(map))
            return false;
        JavaScriptBridge.Eval($"globalThis.vortexMaps && globalThis.vortexMaps.want('{map}')", true);
        ulong until = Time.GetTicksMsec() + (ulong)(GiveUpSeconds * 1000.0); // capture-audit: map download limit in a page; captures do not run there
        while (Time.GetTicksMsec() < until) // capture-audit: map download limit in a page
        {
            string state = JavaScriptBridge.Eval($"globalThis.vortexMaps ? globalThis.vortexMaps.state('{map}') : 'failed'", true).AsString();
            if (state == "ready")
            {
                GD.Print($"[BrowserMaps] {map}: {MenuState.RescanContent()}");
                return true;
            }
            if (state != "loading")
                break;
            await tree.ToSignal(tree.CreateTimer(0.1, processAlways: true), SceneTreeTimer.SignalName.Timeout);
        }
        GD.PrintErr($"[BrowserMaps] the page could not get the map '{map}'.");
        return false;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>What the installed maps support is read from their files, which takes a moment the first time.</summary>
public static class VxMaps
{
    private static readonly List<(GodotObject Page, Action Then)> Waiting = new();
    private static bool _reading;

    /// <summary>True when every map's details are at hand. Otherwise they are read off the main thread and
    /// <paramref name="then"/> runs once they are, if <paramref name="page"/> is still there.</summary>
    public static bool Ready(GodotObject page, Action then)
    {
        IReadOnlyList<string> all = MapList.Available();
        var catalog = MapInfoCache.Catalog;
        if (!_reading && all.All(m => catalog.IsLoaded(m)))
            return true;
        Waiting.RemoveAll(w => ReferenceEquals(w.Page, page));
        Waiting.Add((page, then));
        if (_reading)
            return false;
        _reading = true;
        Task.Run(() =>
        {
            try
            {
                foreach (string m in all)
                {
                    if (!ReferenceEquals(catalog, MapInfoCache.Catalog)) break;
                    catalog.Get(m);
                }
            }
            finally
            {
                Callable.From(() =>
                {
                    _reading = false;
                    var tell = Waiting.ToArray();
                    Waiting.Clear();
                    foreach ((GodotObject p, Action t) in tell) if (GodotObject.IsInstanceValid(p)) t();
                }).CallDeferred();
            }
        });
        return false;
    }
}

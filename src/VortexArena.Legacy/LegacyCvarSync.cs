using System;
using System.Collections.Generic;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Legacy.Menu;

namespace VortexArena.Legacy;

/// <summary>
/// Bidirectional live cvar bridge between Vortex's native player cvar store (<c>MenuState.Cvars</c>)
/// and a legacy session's cvar store (both standalone private sessions and sessions launched through
/// <c>LegacyMenu</c>'s shared console).
///
/// Only player preferences (<see cref="LegacyPlayerCvars"/> and <see cref="LegacyAudioCvars"/>) cross,
/// with virtual-alias resolution (<c>name</c> &lt;-&gt; <c>_cl_name</c>, <c>showfps</c> &lt;-&gt;
/// <c>cl_showfps</c>, <c>_cl_rate</c> &lt;-&gt; <c>rate</c>, etc.) and a re-entrancy guard to prevent
/// feedback loops. The player's model is the one setting that is not copied as it is: see
/// <see cref="LegacyPlayerCvars.Appearance"/>.
/// </summary>
public sealed class LegacyCvarSync : IDisposable
{
    private static readonly Dictionary<string, string> AliasToReal = BuildAliasToReal();
    private static readonly Dictionary<string, string[]> RealToAliases = BuildRealToAliases();

    private readonly CvarService _player;
    private readonly CvarService _legacy;
    private readonly Action<string>? _onPlayerSyncedToLegacy;
    private bool _syncing;
    private bool _disposed;

    public LegacyCvarSync(CvarService player, CvarService legacy, Action<string>? onPlayerSyncedToLegacy = null)
    {
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _legacy = legacy ?? throw new ArgumentNullException(nameof(legacy));
        _onPlayerSyncedToLegacy = onPlayerSyncedToLegacy;

        _player.Changed += OnPlayerChanged;
        _legacy.Changed += OnLegacyChanged;
    }

    /// <summary>
    /// True if <paramref name="store"/> knows <paramref name="name"/> directly or via any DarkPlaces
    /// virtual alias (<see cref="LegacyConsole.VirtualCvars"/>).
    /// </summary>
    public static bool HasTarget(ICvarService store, string name)
    {
        if (store.Has(name)) return true;
        string lower = name.ToLowerInvariant();
        if (AliasToReal.TryGetValue(lower, out string? real) && store.Has(real)) return true;
        if (RealToAliases.TryGetValue(lower, out string[]? aliases))
            foreach (string alias in aliases)
                if (store.Has(alias)) return true;
        return false;
    }

    /// <summary>Resolves a DarkPlaces virtual alias to its canonical cvar name (or returns <paramref name="name"/>).</summary>
    public static string CanonicalName(string name) =>
        AliasToReal.TryGetValue(name.ToLowerInvariant(), out string? real) ? real : name;

    private void OnPlayerChanged(string name)
    {
        if (_disposed || _syncing) return;
        _syncing = true;
        bool changed = false;
        string syncedName = name;
        try
        {
            if (LegacyPlayerCvars.IsAppearance(name))
                changed = LegacyPlayerCvars.CopyAppearance(_player, _legacy);
            else if (LegacyPlayerCvars.IsLegacyChase(name))
            {
                changed = LegacyPlayerCvars.CopyChase(_player, _legacy);
                syncedName = "chase_active";
            }
            else
                changed = SyncAcross(_player, _legacy, name, out syncedName);
        }
        finally
        {
            _syncing = false;
        }
        if (changed)
            _onPlayerSyncedToLegacy?.Invoke(syncedName);
    }

    private void OnLegacyChanged(string name)
    {
        if (_disposed || _syncing) return;
        _syncing = true;
        try
        {
            if (LegacyPlayerCvars.IsAppearance(name))
                LegacyPlayerCvars.ReturnAppearance(_legacy, _player, name);
            else if (LegacyPlayerCvars.IsSessionChaseActive(name))
                LegacyPlayerCvars.ReturnChase(_legacy, _player, name);
            else
                SyncAcross(_legacy, _player, name, out _);
        }
        finally
        {
            _syncing = false;
        }
    }

    private static bool SyncAcross(ICvarService source, ICvarService dest, string name, out string syncedTarget)
    {
        syncedTarget = name;
        if (LegacyAudioCvars.Copy(source, dest, name))
            return true;

        bool changed = false;
        if (LegacyPlayerCvars.Copy(source, dest, name))
            changed = true;

        string lower = name.ToLowerInvariant();
        if (AliasToReal.TryGetValue(lower, out string? real))
        {
            if (LegacyPlayerCvars.CopyAs(source, dest, name, real))
            {
                changed = true;
                syncedTarget = real;
            }
            if (RealToAliases.TryGetValue(real, out string[]? siblings))
            {
                foreach (string sibling in siblings)
                    if (!sibling.Equals(lower, StringComparison.Ordinal) && LegacyPlayerCvars.CopyAs(source, dest, name, sibling))
                        changed = true;
            }
        }
        else if (RealToAliases.TryGetValue(lower, out string[]? aliases))
        {
            foreach (string alias in aliases)
                if (LegacyPlayerCvars.CopyAs(source, dest, name, alias))
                    changed = true;
        }

        return changed;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _player.Changed -= OnPlayerChanged;
        _legacy.Changed -= OnLegacyChanged;
    }

    private static Dictionary<string, string> BuildAliasToReal()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string alias, string cvar) in LegacyConsole.VirtualCvars)
            map[alias.ToLowerInvariant()] = cvar.ToLowerInvariant();
        return map;
    }

    private static Dictionary<string, string[]> BuildRealToAliases()
    {
        var lists = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach ((string alias, string cvar) in LegacyConsole.VirtualCvars)
        {
            string real = cvar.ToLowerInvariant();
            if (!lists.TryGetValue(real, out List<string>? list))
                lists[real] = list = new List<string>();
            list.Add(alias.ToLowerInvariant());
        }
        var map = new Dictionary<string, string[]>(lists.Count, StringComparer.Ordinal);
        foreach (var kv in lists)
            map[kv.Key] = kv.Value.ToArray();
        return map;
    }
}

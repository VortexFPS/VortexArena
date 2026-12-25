namespace VortexArena.Common.Framework;

/// <summary>
/// Anything enumerated by a registry (weapons, items, mutators, gametypes, stats, net messages…).
/// The C# successor to QuakeC's REGISTER_* + [[accumulate]] system (planning/decisions/ADR-0003).
/// </summary>
public interface IRegistered
{
    int RegistryId { get; set; }
    /// <summary>Stable identifier used for ordering and the client/server content hash.</summary>
    string RegistryName { get; }
}

/// <summary>Base for the attributes a source generator (or reflection bootstrap) scans for.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public abstract class GameRegistryAttribute : Attribute { }

public sealed class WeaponAttribute : GameRegistryAttribute { }
public sealed class ItemAttribute : GameRegistryAttribute { }
public sealed class MutatorAttribute : GameRegistryAttribute { }
public sealed class GameTypeAttribute : GameRegistryAttribute { }
public sealed class MonsterAttribute : GameRegistryAttribute { }

/// <summary>
/// A typed, ordered catalog. Population is pluggable: reflection now (<see cref="GameRegistries"/>),
/// a Roslyn source generator later. Order is made deterministic via <see cref="Sort"/> so the
/// client and server agree (the analogue of registry_net.qh's hash handshake).
/// </summary>
public static class Registry<T> where T : class, IRegistered
{
    private static readonly List<T> _all = new();
    private static readonly Dictionary<string, T> _byName = new(StringComparer.Ordinal);

    // Entries added by a server mod after boot. Kept apart so Sort() can place them after the built-in ones;
    // empty (and never consulted by a lookup) unless a mod is loaded.
    private static readonly Dictionary<T, int> _modItems = new(ReferenceEqualityComparer.Instance);
    private static int _batch;

    public static IReadOnlyList<T> All => _all;
    public static int Count => _all.Count;

    public static T? ByName(string name) => _byName.TryGetValue(name, out var v) ? v : null;
    public static T ById(int id) => _all[id];

    /// <summary>Idempotent registration (by RegistryName).</summary>
    public static void Register(T item)
    {
        if (string.IsNullOrEmpty(item.RegistryName) || _byName.ContainsKey(item.RegistryName)) return;
        item.RegistryId = _all.Count;
        _all.Add(item);
        _byName[item.RegistryName] = item;
    }

    /// <summary>
    /// Register an entry that a server mod brought along. It sorts after every built-in entry, so loading a mod
    /// never renumbers built-in content: <see cref="IRegistered.RegistryId"/> goes over the network (weapon ids,
    /// the owned-weapon bit set), and a client without the mod would otherwise read each id as another weapon.
    /// Returns false when the name is empty or already taken. Call <see cref="Sort"/> afterwards.
    /// </summary>
    internal static bool RegisterMod(T item)
    {
        string name = item.RegistryName;
        if (string.IsNullOrEmpty(name) || _byName.ContainsKey(name)) return false;
        item.RegistryId = _all.Count;
        _all.Add(item);
        _byName.Add(name, item);
        _modItems.Add(item, _batch);
        return true;
    }

    /// <summary>Remove one entry a mod registered. Call <see cref="Sort"/> afterwards to renumber.</summary>
    internal static bool UnregisterMod(T item)
    {
        if (!_modItems.Remove(item)) return false;
        _all.RemoveAll(entry => ReferenceEquals(entry, item));
        // A mod may have changed its entry's name since; remove by reference, not by the current name.
        foreach ((string name, T value) in _byName)
        {
            if (!ReferenceEquals(value, item)) continue;
            _byName.Remove(name);
            break;
        }
        return true;
    }

    /// <summary>
    /// Sort by RegistryName (ordinal) and renumber, for deterministic CL/SV ordering. Entries from server mods
    /// follow built-ins in load order, sorted by name within each assembly.
    /// </summary>
    public static void Sort()
    {
        _all.Sort(static (a, b) =>
        {
            if (_modItems.Count > 0)
            {
                int byOrigin = _modItems.GetValueOrDefault(a, -1).CompareTo(_modItems.GetValueOrDefault(b, -1));
                if (byOrigin != 0) return byOrigin;
                // Existing mods may even have changed their registry names since OnLoad.
                if (_modItems.TryGetValue(a, out int batch) && batch != _batch)
                    return a.RegistryId.CompareTo(b.RegistryId);
            }
            return string.CompareOrdinal(a.RegistryName, b.RegistryName);
        });
        // Freeze this batch before the next assembly registers. Its OnLoad may retain these IDs.
        _batch++;
        for (int i = 0; i < _all.Count; i++)
            if (_all[i].RegistryId != i) _all[i].RegistryId = i;
    }

    /// <summary>FNV-1a hash over registry names in order; client and server must match.</summary>
    public static uint ContentHash()
    {
        uint h = 2166136261u;
        foreach (var it in _all)
            foreach (char c in it.RegistryName) { h ^= c; h *= 16777619u; }
        return h;
    }

    internal static void Clear()
    {
        _all.Clear();
        _byName.Clear();
        _modItems.Clear();
        _batch = 0;
    }
}

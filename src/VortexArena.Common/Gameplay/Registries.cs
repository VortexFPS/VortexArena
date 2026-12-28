using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using VortexArena.Common.Framework;

namespace VortexArena.Common.Gameplay;

// Per-category catalog accessors (the C# successors to QC's FOREACH(Weapons, …) targets).

public static class Weapons
{
    public static IReadOnlyList<Weapon> All => Registry<Weapon>.All;
    public static int Count => Registry<Weapon>.Count;
    public static Weapon? ByName(string name) => Registry<Weapon>.ByName(name);
    public static Weapon ById(int id) => Registry<Weapon>.ById(id); // RegistryId == index; caller guards 0 ≤ id < Count
    public static uint Hash => Registry<Weapon>.ContentHash();

    /// <summary>
    /// Re-seed every weapon's balance block from the live <c>g_balance_*</c> cvars (QC re-reading WEP_CVAR
    /// autocvars). Call after the config interpreter loads a balance set so weapons pick up the real values
    /// (and again if the balance changes at runtime, e.g. a ruleset vote that exec's a different bal-wep cfg).
    /// </summary>
    public static void ConfigureAll()
    {
        foreach (Weapon w in Registry<Weapon>.All)
        {
            try { w.Configure(); }
            catch (Exception e) when (GameRegistries.IsModAssemblyRegistered(w.GetType().Assembly))
            {
                // During a match the weapon id is already in use. Keep the slot and refresh the others.
                Diagnostics.Log.Warn($"mod weapon {w.NetName} could not refresh its balance: {e.Message}");
            }
        }
    }

    // ---- central NetName→ammo-type / superweapon registry (QC the weapon ATTRIBs) ----

    /// <summary>QC <c>w.ammo_type</c>: the resource a weapon consumes (RES_NONE for ammo-less weapons / unknown name).</summary>
    public static ResourceType AmmoTypeOf(string netName) => ByName(netName)?.AmmoType ?? ResourceType.None;

    /// <summary>QC <c>w.m_wepset &amp; WEPSET_SUPERWEAPONS</c>: is this weapon a timed superweapon?</summary>
    public static bool IsSuperWeapon(string netName) => ByName(netName)?.IsSuperWeapon ?? false;

    /// <summary>The superweapon set (QC WEPSET_SUPERWEAPONS) — every weapon with WEP_FLAG_SUPERWEAPON.</summary>
    public static IEnumerable<Weapon> Superweapons
    {
        get { foreach (var w in Registry<Weapon>.All) if (w.IsSuperWeapon) yield return w; }
    }

    private static string[]? _superweaponNames;
    private static int _superweaponNamesGen = -1;
    private static int _superweaponNamesCount = -1;

    private static string[] GetSuperweaponNames()
    {
        int gen = GameRegistries.ResetGeneration;
        int cnt = Registry<Weapon>.Count;
        if (_superweaponNames is not null && _superweaponNamesGen == gen && _superweaponNamesCount == cnt)
            return _superweaponNames;
        var list = new List<string>(4);
        IReadOnlyList<Weapon> all = Registry<Weapon>.All;
        for (int i = 0; i < all.Count; i++)
            if (all[i].IsSuperWeapon) list.Add(all[i].NetName);
        string[] arr = list.ToArray();
        _superweaponNames = arr;
        _superweaponNamesGen = gen;
        _superweaponNamesCount = cnt;
        return arr;
    }

    /// <summary>Zero-allocation overload for <see cref="Player.OwnedWeapons"/> (avoids boxing <see cref="HashSet{T}.Enumerator"/>).</summary>
    public static bool OwnsAnySuperWeapon(HashSet<string> ownedNetNames)
    {
        if (ownedNetNames.Count == 0) return false;
        string[] supers = GetSuperweaponNames();
        for (int i = 0; i < supers.Length; i++)
            if (ownedNetNames.Contains(supers[i])) return true;
        return false;
    }

    /// <summary>QC <c>STAT(WEAPONS) &amp; WEPSET_SUPERWEAPONS</c>: does this owned-weapon set contain any superweapon?</summary>
    public static bool OwnsAnySuperWeapon(IEnumerable<string> ownedNetNames)
    {
        if (ownedNetNames is HashSet<string> set)
            return OwnsAnySuperWeapon(set);
        foreach (string n in ownedNetNames)
            if (IsSuperWeapon(n)) return true;
        return false;
    }
}

public static class Items
{
    public static IReadOnlyList<Pickup> All => Registry<Pickup>.All;
    public static int Count => Registry<Pickup>.Count;
    public static Pickup? ByName(string name) => Registry<Pickup>.ByName(name);
    public static uint Hash => Registry<Pickup>.ContentHash();
}

public static class Mutators
{
    public static IReadOnlyList<MutatorBase> All => Registry<MutatorBase>.All;
    public static int Count => Registry<MutatorBase>.Count;
    public static MutatorBase? ByName(string name) => Registry<MutatorBase>.ByName(name);
    public static uint Hash => Registry<MutatorBase>.ContentHash();
}

public static class GameTypes
{
    public static IReadOnlyList<GameType> All => Registry<GameType>.All;
    public static int Count => Registry<GameType>.Count;
    public static GameType? ByName(string name) => Registry<GameType>.ByName(name);
    public static uint Hash => Registry<GameType>.ContentHash();

    /// <summary>Registered gametypes visible in player-facing gamemode selection UIs.</summary>
    public static IEnumerable<GameType> MenuVisible => Registry<GameType>.All.Where(g => !g.IsHiddenInMenu);

    /// <summary>True when <paramref name="name"/> resolves to a registered gametype visible in player-facing menus.</summary>
    public static bool IsVisibleInMenu(string? name) =>
        !string.IsNullOrEmpty(name) && ByName(name) is { IsHiddenInMenu: false };

    /// <summary>True when <paramref name="name"/> resolves to a registered gametype hidden from player-facing menus.</summary>
    public static bool IsHidden(string? name) =>
        !string.IsNullOrEmpty(name) && ByName(name) is { IsHiddenInMenu: true };
}

/// <summary>
/// Populates the registries. The body of <see cref="Bootstrap"/> is the source-generated
/// <c>GeneratedRegistrations.RegisterAll()</c> (emitted into this assembly by <c>VortexArena.SourceGen</c>
/// from the <c>[Weapon]</c>/<c>[Item]</c>/<c>[Mutator]</c>/<c>[GameType]</c>/<c>[Monster]</c>/<c>[Turret]</c>/
/// <c>[Vehicle]</c> markers — ADR-0003, the C# successor to QC's REGISTER_* / [[accumulate]] compile-time
/// registration, lib/registry.qh). A reflection scan remains ONLY for explicitly-passed extra (mod)
/// assemblies; registrable content in the port itself must live in <c>VortexArena.Common</c>.
/// Bootstrap is idempotent (the <c>_done</c> flag; use <see cref="Reset"/> in tests to re-run it).
/// </summary>
public static class GameRegistries
{
    private static bool _done;
    public static int ResetGeneration { get; private set; }

    public static void Bootstrap(params Assembly[] extraAssemblies)
    {
        if (_done) return;
        _done = true;

        // Compile-time registration tables (no reflection). RegisterAll() also Sort()s every touched
        // catalog, so after this call the registries are already in their deterministic CL/SV order
        // (ordinal RegistryName — same final order the old AppDomain reflection scan produced).
        GeneratedRegistrations.RegisterAll();

        // The sound catalog (SoundsList → Sounds registry). NOT one of the [attribute] marker catalogs, so the
        // generator doesn't emit it — register it here so Sounds.All is populated at process boot like the others
        // (GameInit also calls this; it's idempotent). Without this it was empty until a world booted, so anything
        // reading Sounds.All at the MENU — e.g. the game-load asset warm — saw zero sounds.
        Sounds.RegisterAll();

        // Extension hook: mod/expansion assemblies passed explicitly still register via reflection
        // (the generator only sees Common's compilation). No caller in the port passes any today.
        if (extraAssemblies.Length > 0)
        {
            foreach (var asm in extraAssemblies)
            {
                foreach (var t in SafeGetTypes(asm))
                {
                    if (t is null || t.IsAbstract) continue;
                    if (t.GetCustomAttribute<GameRegistryAttribute>() is null) continue;

                    object? inst;
                    try { inst = Activator.CreateInstance(t); }
                    catch { continue; }

                    switch (inst)
                    {
                        case Weapon w: Registry<Weapon>.Register(w); break;
                        case Pickup p: Registry<Pickup>.Register(p); break;
                        case MutatorBase m: Registry<MutatorBase>.Register(m); break;
                        case GameType g: Registry<GameType>.Register(g); break;
                        case Monster mo: Registry<Monster>.Register(mo); break;
                        case Turret tu: Registry<Turret>.Register(tu); break;
                        case Vehicle ve: Registry<Vehicle>.Register(ve); break;
                    }
                }
            }

            // Re-sort: the extras were appended after the generated tables' Sort().
            SortAll();
        }

        // Seed each weapon's balance block from its g_balance_* cvars (QC W_PROPS at progs init). At this point
        // no .cfg is loaded yet, so this stamps the stock fallbacks; Weapons.ConfigureAll() re-runs it after the
        // config interpreter loads the real balance table. Without this, every weapon's balance struct stays at
        // its zero default and weapons fire with no damage/speed. Must stay AFTER the Sort()s.
        Weapons.ConfigureAll();
    }

    // ---- content from server mods, loaded after Bootstrap ----

    /// <summary>
    /// The most weapons the game can address: the owned-weapon set (<see cref="WepSet"/>) is a 64-bit mask
    /// indexed by <see cref="IRegistered.RegistryId"/>, and that mask is what goes over the network.
    /// </summary>
    public const int MaxWeapons = 64;

    // Per mod assembly: how to undo each registration, in the order they were made.
    private static readonly Dictionary<Assembly, List<Action>> _modAssemblies = new();

    /// <summary>
    /// Register every <c>[Weapon]</c>, <c>[Item]</c>, <c>[Mutator]</c>, <c>[GameType]</c>, <c>[Monster]</c>,
    /// <c>[Turret]</c> and <c>[Vehicle]</c> class of a server mod. Safe after <see cref="Bootstrap"/> (which it
    /// runs first when needed), and a second call for the same assembly does nothing.
    ///
    /// Mod entries get ids after all built-in ones, so built-in ids do not move. Weapons, items, monsters,
    /// turrets and vehicles also get their map classname (<c>weapon_x</c>, <c>item_x</c>, <c>monster_x</c>,
    /// <c>turret_x</c>, <c>vehicle_x</c>) unless something else already owns it.
    ///
    /// One bad class does not stop the rest: it is left out and described in the result. Call this between
    /// matches or while a world boots, not in the middle of a match.
    /// </summary>
    public static ModAssemblyResult RegisterModAssembly(Assembly asm)
    {
        ArgumentNullException.ThrowIfNull(asm);
        Bootstrap();

        var problems = new List<string>();
        if (asm == typeof(GameRegistries).Assembly)
        {
            problems.Add("this is the game's own assembly; its content is already registered");
            return new ModAssemblyResult(0, problems);
        }
        if (_modAssemblies.ContainsKey(asm)) return new ModAssemblyResult(0, problems);

        var undo = new List<Action>();
        _modAssemblies[asm] = undo;
        var weapons = new Dictionary<Weapon, List<Action>>(ReferenceEqualityComparer.Instance);
        int registered = 0;
        foreach (Type t in ModTypes(asm, problems))
        {
            if (t.IsAbstract || t.ContainsGenericParameters) continue;
            int checkpoint = undo.Count;
            object? content = null;
            try
            {
                if (t.GetCustomAttribute<GameRegistryAttribute>() is null) continue;
                content = Activator.CreateInstance(t);
                // Keep each weapon's rollback separate until Configure has seen the sorted ids.
                List<Action> changes = content is Weapon ? new() : undo;
                if (content is Weapon weapon)
                {
                    weapons.Add(weapon, changes);
                    undo.Add(() => UndoAll(changes));
                }
                if (TryRegisterModContent(content, changes, out string? problem)) registered++;
                else problems.Add($"{t.FullName}: {problem}");
            }
            catch (Exception e)
            {
                // One faulty class must not leave half-registered content in a usable assembly.
                UndoAll(undo, checkpoint);
                Exception cause = e is TargetInvocationException { InnerException: { } inner } ? inner : e;
                problems.Add($"{t.FullName}: {cause.GetType().Name}: {cause.Message}");
            }
        }

        SortAll();
        int failed = 0;
        foreach (Weapon w in Registry<Weapon>.All.Where(weapons.ContainsKey).ToArray())
        {
            try { w.Configure(); }
            catch (Exception e)
            {
                problems.Add($"{w.GetType().FullName}.Configure: {e.GetType().Name}: {e.Message}");
                UndoAll(weapons[w]);
                failed++;
            }
        }
        if (failed != 0) Registry<Weapon>.Sort();
        return new ModAssemblyResult(registered - failed, problems);
    }

    /// <summary>
    /// Undo <see cref="RegisterModAssembly"/>: unsubscribe the mod's mutators and gametypes, drop its entries
    /// and map classnames, and close the gap in the ids. False when the assembly was not registered.
    /// Entities that still point at the mod's content must be gone first, so do this as a world shuts down.
    /// </summary>
    public static bool UnregisterModAssembly(Assembly asm)
    {
        ArgumentNullException.ThrowIfNull(asm);
        if (!_modAssemblies.Remove(asm, out List<Action>? undo)) return false;
        UndoAll(undo);
        SortAll();
        return true;
    }

    /// <summary>Whether <see cref="RegisterModAssembly"/> has run for this assembly and was not undone.</summary>
    public static bool IsModAssemblyRegistered(Assembly asm) => _modAssemblies.ContainsKey(asm);

    private static void UndoAll(List<Action> undo, int checkpoint = 0)
    {
        for (int i = undo.Count - 1; i >= checkpoint; i--)
        {
            // Unhook/Deactivate are the mod's code: one that throws must not keep the rest registered.
            try { undo[i](); }
            catch (Exception e)
            {
                Diagnostics.Log.Warn($"mod content did not unregister cleanly: {e.GetType().Name}: {e.Message}");
            }
        }
        undo.RemoveRange(checkpoint, undo.Count - checkpoint);
    }

    private static bool TryRegisterModContent(object? content, List<Action> undo, [NotNullWhen(false)] out string? problem)
    {
        problem = null;
        switch (content)
        {
            case Weapon w:
                if (Registry<Weapon>.Count >= MaxWeapons)
                {
                    problem = $"the game cannot hold more than {MaxWeapons} weapons";
                    return false;
                }
                if (!Add(w, undo, out problem)) return false;
                if (!SpawnFuncs.All.ContainsKey("weapon_" + w.NetName))
                {
                    string className = ItemSpawnFuncs.RegisterWeapon(w);
                    undo.Add(() => SpawnFuncs.Unregister(className));
                }
                return true;
            case Pickup p:
                if (!Add(p, undo, out problem)) return false;
                string item = p.NetName;
                AddSpawnFunc("item_" + item, e => ItemSpawnFuncs.SpawnModItem(e, item), undo);
                return true;
            case MutatorBase m:
                if (!Add(m, undo, out problem)) return false;
                undo.Add(() => MutatorActivation.Remove(m));
                return true;
            case GameType g:
                if (!Add(g, undo, out problem)) return false;
                undo.Add(g.Deactivate);
                return true;
            case Monster mo:
                if (!Add(mo, undo, out problem)) return false;
                string monster = mo.NetName;
                AddSpawnFunc("monster_" + monster, e => MonsterSpawnFuncs.Spawn(e, monster), undo);
                return true;
            case Turret tu:
                if (!Add(tu, undo, out problem)) return false;
                string turret = tu.NetName;
                AddSpawnFunc("turret_" + turret, e => TurretSpawnFuncs.Spawn(e, turret), undo);
                return true;
            case Vehicle ve:
                if (!Add(ve, undo, out problem)) return false;
                string vehicle = ve.NetName;
                AddSpawnFunc("vehicle_" + vehicle, e => VehicleSpawnFuncs.Spawn(e, vehicle), undo);
                return true;
            default:
                problem = "has a registry attribute but is none of the registered kinds of content";
                return false;
        }
    }

    private static bool Add<T>(T item, List<Action> undo, [NotNullWhen(false)] out string? problem)
        where T : class, IRegistered
    {
        problem = null;
        if (!Registry<T>.RegisterMod(item))
        {
            problem = string.IsNullOrEmpty(item.RegistryName)
                ? "has no NetName"
                : $"the {typeof(T).Name} name '{item.RegistryName}' is already taken";
            return false;
        }
        undo.Add(() => Registry<T>.UnregisterMod(item));
        return true;
    }

    private static void AddSpawnFunc(string className, Action<Entity> spawn, List<Action> undo)
    {
        if (SpawnFuncs.All.ContainsKey(className)) return;
        SpawnFuncs.Register(className, spawn);
        undo.Add(() => SpawnFuncs.Unregister(className));
    }

    private static IEnumerable<Type> ModTypes(Assembly asm, List<string> problems)
    {
        Type?[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException e)
        {
            types = e.Types;
            foreach (string message in e.LoaderExceptions.Select(x => x?.Message ?? "unknown").Distinct().Take(8))
                problems.Add("some types could not be loaded: " + message);
        }
        // A fixed order, so that two classes claiming one name resolve the same way on every run.
        return types.OfType<Type>().OrderBy(static t => t.FullName, StringComparer.Ordinal);
    }

    private static void SortAll()
    {
        Registry<Weapon>.Sort();
        Registry<Pickup>.Sort();
        Registry<MutatorBase>.Sort();
        Registry<GameType>.Sort();
        Registry<Monster>.Sort();
        Registry<Turret>.Sort();
        Registry<Vehicle>.Sort();
    }

    /// <summary>Reset (test support).</summary>
    public static void Reset()
    {
        _done = false;
        ResetGeneration++;
        // Content of server mods first: this also takes back the map classnames, which the clears below do not.
        foreach (List<Action> undo in _modAssemblies.Values) UndoAll(undo);
        _modAssemblies.Clear();
        // Unsubscribe any active mutator hooks before dropping the instances, so the global hook chains don't
        // retain handlers bound to about-to-be-discarded mutators (QC: a progs reload tears down the chains too).
        MutatorActivation.DeactivateAll();
        // Same for the active gametype: a booted gametype subscribes its own handlers to the global hook chains
        // (e.g. CTS's Shotgun-only PlayerSpawn/PlayerPreThink), and those are NOT mutator hooks so the loop above
        // misses them. Without this, a discarded gametype's handlers leaked into the next world (a CTS test world
        // forced Shotgun-only spawns onto a later DM/arena world). Deactivate is idempotent per gametype.
        foreach (GameType gt in Registry<GameType>.All)
            gt.Deactivate();
        Registry<Weapon>.Clear();
        Registry<Pickup>.Clear();
        Registry<MutatorBase>.Clear();
        Registry<GameType>.Clear();
        Registry<Monster>.Clear();
        Registry<Turret>.Clear();
        Registry<Vehicle>.Clear();
    }

    private static IEnumerable<Type?> SafeGetTypes(Assembly a)
    {
        try { return a.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types; }
        catch { return Array.Empty<Type?>(); }
    }
}

/// <summary>
/// What <see cref="GameRegistries.RegisterModAssembly"/> did: how many entries it added, and one line for each
/// class it had to leave out.
/// </summary>
public sealed record ModAssemblyResult(int Registered, IReadOnlyList<string> Problems);

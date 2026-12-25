using System.Reflection;
using System.Runtime.Loader;
using VortexArena.Common.Modding;

namespace VortexArena.Server.Modding;

/// <summary>
/// Loads one server mod and the libraries in its folder, and can be unloaded again.
///
/// The game's own assemblies (<c>VortexArena.*</c>) always come from the running host, even when the mod's
/// folder holds a copy of them. A second copy would have its own <see cref="IVortexServerMod"/>, its own
/// registries and its own hook chains, and the mod would never be found or would register into a void.
///
/// Files are read into memory instead of mapped, so a mod can be rebuilt while the server runs and is picked up
/// on the next map.
/// </summary>
public sealed class ServerModLoadContext : AssemblyLoadContext
{
    // Not simply Default: Godot loads the game's assemblies into a context of its own, and it is that copy the
    // mod has to share. In tests and other plain .NET hosts the two are the same.
    private static readonly AssemblyLoadContext Host =
        GetLoadContext(typeof(IVortexServerMod).Assembly) ?? Default;

    private readonly string _directory;
    private readonly AssemblyDependencyResolver? _resolver;

    public ServerModLoadContext(string assemblyPath)
        : base("server-mod:" + Path.GetFileNameWithoutExtension(assemblyPath), isCollectible: true)
    {
        AssemblyPath = Path.GetFullPath(assemblyPath);
        _directory = Path.GetDirectoryName(AssemblyPath)!;
        // Reads the .deps.json beside the mod. Without that file, or in a host that has no resolver, the plain
        // look into the folder below is all there is, which suits a mod that ships its libraries next to it.
        try { _resolver = new AssemblyDependencyResolver(AssemblyPath); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or DllNotFoundException) { }
    }

    public string AssemblyPath { get; }

    /// <summary>Loads the mod's own assembly.</summary>
    public Assembly LoadMod() => LoadFile(AssemblyPath);

    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name is not { Length: > 0 } simpleName) return null;
        if (IsHostName(simpleName) && FromHost(name) is { } shared) return shared;

        if (_resolver?.ResolveAssemblyToPath(name) is { } resolved && File.Exists(resolved)) return LoadFile(resolved);
        string beside = Path.Combine(_directory, simpleName + ".dll");
        if (File.Exists(beside)) return LoadFile(beside);

        // Something the host has loaded and Default does not know; null hands the rest (.NET itself) to Default.
        return LoadedInHost(simpleName);
    }

    protected override IntPtr LoadUnmanagedDll(string name)
    {
        if (_resolver?.ResolveUnmanagedDllToPath(name) is { } resolved) return LoadUnmanagedDllFromPath(resolved);
        foreach (string file in new[] { name, name + ".dll", "lib" + name + ".so", "lib" + name + ".dylib" })
        {
            string beside = Path.Combine(_directory, file);
            if (File.Exists(beside)) return LoadUnmanagedDllFromPath(beside);
        }
        return IntPtr.Zero;
    }

    private static bool IsHostName(string name) =>
        name.StartsWith("VortexArena", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "GodotSharp", StringComparison.OrdinalIgnoreCase);

    // Null when the host has no such assembly: a mod may call its own library VortexArena.Something.
    private static Assembly? FromHost(AssemblyName name)
    {
        if (LoadedInHost(name.Name!) is { } loaded) return loaded;
        // By simple name: the mod may be built against another version of the game than the one that runs it.
        try { return Host.LoadFromAssemblyName(new AssemblyName(name.Name!)); }
        catch (Exception e) when (e is IOException or BadImageFormatException) { return null; }
    }

    private static Assembly? LoadedInHost(string simpleName)
    {
        foreach (Assembly a in Host.Assemblies)
            if (string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase)) return a;
        return null;
    }

    private Assembly LoadFile(string path)
    {
        using MemoryStream image = new(File.ReadAllBytes(path));
        string symbols = Path.ChangeExtension(path, ".pdb");
        if (!File.Exists(symbols)) return LoadFromStream(image);
        using MemoryStream pdb = new(File.ReadAllBytes(symbols));
        return LoadFromStream(image, pdb);
    }
}

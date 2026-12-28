using System.Diagnostics;
using VortexArena.Common.MapCameras;
using VortexArena.Engine.MapCameras;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;

const string Usage = """
    map-cameras: write maps/cameras/<map>.json for maps that have none, from their geometry alone.

      --data <dir>    the game's data folder (holds core.pk3dir and maps/*.pk3)
      --map <name>    one map; may be given again
      --all           every map found
      --out <dir>     where maps/cameras/ goes (default: <data>/core.pk3dir)
      --force         also replace files saved by hand
      --list          only name the maps found
    """;

string data = "", output = "";
var maps = new List<string>();
bool all = false, force = false, list = false;
for (int i = 0; i < args.Length; i++)
{
    string? Value() => i + 1 < args.Length ? args[++i] : null;
    switch (args[i])
    {
        case "--data": data = Value() ?? ""; break;
        case "--out": output = Value() ?? ""; break;
        case "--map": if (Value() is { } m) maps.Add(m); break;
        case "--all": all = true; break;
        case "--force": force = true; break;
        case "--list": list = true; break;
        default: Console.Error.WriteLine(Usage); return 2;
    }
}
if (!Directory.Exists(data) || maps.Count == 0 && !all && !list)
{
    Console.Error.WriteLine(Usage);
    return 2;
}
if (output.Length == 0) output = Path.Combine(data, "core.pk3dir");

using var vfs = new VirtualFileSystem();
vfs.MountContentRoot(data);
if (all || list)
    maps = vfs.Find("maps/", ".bsp").Select(p => Path.GetFileNameWithoutExtension(p)!)
        .Where(m => !m.StartsWith('_')).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
if (list)
{
    foreach (string m in maps) Console.WriteLine(m);
    return 0;
}

int failed = 0;
foreach (string map in maps)
{
    if (MapCameraCatalog.FileFor(map) is not { } file || !vfs.Exists($"maps/{map}.bsp"))
    {
        Console.Error.WriteLine($"{map}: no such map");
        failed++;
        continue;
    }
    string path = Path.Combine(output, file);
    if (!force && File.Exists(path) && MapCameraCatalog.Parse(map, File.ReadAllText(path)) is { Generated: false, Cameras.Count: > 0 })
    {
        Console.WriteLine($"{map}: kept, saved by hand");
        continue;
    }
    var clock = Stopwatch.StartNew();
    MapSpace space = MapSpace.FromBsp(map, BspMapSource.Read(vfs, $"maps/{map}.bsp"));
    long loaded = clock.ElapsedMilliseconds;
    MapCameraCatalog catalog = MapCameraGenerator.Generate(space);
    if (catalog.Cameras.Count == 0)
    {
        Console.Error.WriteLine($"{map}: found no camera");
        failed++;
        continue;
    }
    catalog.WriteTo(output);
    Console.WriteLine($"{map}: {catalog.Cameras.Count} cameras ({string.Join(", ", catalog.Cameras.Select(c => c.Id))}), "
        + $"loaded in {loaded} ms, solved in {clock.ElapsedMilliseconds - loaded} ms");
}
return failed == 0 ? 0 : 1;

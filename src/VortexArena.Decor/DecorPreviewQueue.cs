using VortexArena.Common.Atmosphere;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Serialized preview jobs for one immutable interpretation. The UI owns Submit and TryTake.
/// A newer request replaces any waiting recipe. Only the newest result may be displayed or baked.
/// </summary>
public sealed class DecorPreviewQueue
{
    private readonly VmapDocument _snapshot;
    private VmapDocument? _solids;
    private readonly InterpretedMap _map;
    private DecorFieldSampler? _fields;
    private Task<Result>? _active;
    private volatile Request? _latest;

    private sealed record Request(DecorRecipeState Recipe, DecorThemePack Theme, DecorThemeCatalog Catalog,
        DecorFairnessSettings Settings, int? Room, DecorSolution? Existing,
        Func<VmapDocument, DecorSolution, object?>? Prepare, string? Sky, string? SkyLight);

    /// <param name="Prepared">What the request's last stage made of the solution, or null.</param>
    public sealed record Result(DecorSolution? Solution, Exception? Error, object? Prepared = null,
        Exception? PrepareError = null);

    public DecorPreviewQueue(VmapDocument source, InterpretedMap map)
    {
        _map = map;
        // No mutable editor document, Godot object or live brush is touched from the worker.
        _snapshot = DecorInterpretJob.Capture(source);
    }

    /// <summary>Solve against the copy an interpretation already made, instead of copying the map again.</summary>
    public DecorPreviewQueue(DecorInterpretJob.Result interpreted)
    {
        _map = interpreted.Map;
        _snapshot = interpreted.Snapshot;
    }

    // Worker only: the map with its blocks expressed as brushes.
    private VmapDocument Solids()
    {
        var doc = new VmapDocument();
        doc.Brushes.AddRange(_snapshot.Brushes);
        doc.Patches.AddRange(_snapshot.Patches);
        doc.Meshes.AddRange(_snapshot.Meshes);
        doc.Entities.AddRange(_snapshot.Entities);
        if (_snapshot.Blocks.TotalBlockCount > 0)
        {
            int id = -1;
            doc.Brushes.AddRange(VmapBlockConvert.BuildBrushes(_snapshot.Blocks, () => id--));
        }
        return doc;
    }

    // Worker only. The copy of the map belongs to this queue.
    private static void Put(VmapDocument doc, string key, string? value)
    {
        if (doc.Worldspawn() is not { } world) return;
        if (value is null) world.Fields.Remove(key);
        else world.Fields[key] = value;
    }

    private volatile string _stage = "";
    public string? Stage => _latest != null ? "Waiting for previous edit" :
        _active == null ? null : _active.IsCompleted ? "Ready to apply" : _stage;
    private void Report(string stage) => _stage = stage;

    public bool Pending => _active != null;

    /// <param name="prepare">Optional last stage on the worker: work the display needs, from the map copy and its
    /// solution. A superseded request skips it. If it fails, the solution still arrives, without prepared data.</param>
    /// <param name="world">The map's worldspawn as it is now. Its sky can change without a new copy of the map.</param>
    public void Submit(DecorRecipeState recipe, DecorThemePack theme, DecorThemeCatalog catalog,
        DecorFairnessSettings settings, int? room = null, DecorSolution? existing = null,
        Func<VmapDocument, DecorSolution, object?>? prepare = null, VmapEntity? world = null)
    {
        // Coalescing multiple edits can invalidate more than one room.
        var request = new Request(recipe.Clone(), theme, catalog, settings,
            Pending ? null : room, Pending ? null : existing, prepare,
            world?.Fields.GetValueOrDefault(AtmoKeys.Sky), world?.Fields.GetValueOrDefault(AtmoKeys.Light));
        if (Pending) _latest = request;
        else Start(request);
    }

    public Result? TryTake()
    {
        if (_active is not { IsCompleted: true }) return null;
        var result = _active.GetAwaiter().GetResult();
        _active = null;
        if (_latest is not { } next) return result;
        _latest = null;
        Start(next);
        return null;
    }

    private void Start(Request request)
    {
        Report("Reading surfaces");
        _active = Task.Run(() =>
        {
            try
            {
                var doc = _solids ??= Solids();
                _fields ??= new DecorFieldSampler(doc, _map);
                Put(doc, AtmoKeys.Sky, request.Sky);
                Put(doc, AtmoKeys.Light, request.SkyLight);
                Report("Planning rooms");
                var solution = request.Room is int room && request.Existing != null
                    ? DecorSolver.SolveRoom(doc, _map, room, request.Theme, request.Existing,
                        _fields, request.Recipe, request.Catalog, request.Settings, keepEditable: true, progress: Report)
                    : DecorSolver.Solve(doc, _map, request.Theme, request.Recipe,
                        _fields, request.Catalog, request.Settings, keepEditable: true, progress: Report);
                if (request.Prepare is null || _latest != null) return new Result(solution, null);
                try
                {
                    Report("Building materials");
                    return new Result(solution, null, request.Prepare(_snapshot, solution));
                }
                catch (Exception error)
                {
                    return new Result(solution, null, null, error);
                }
            }
            catch (Exception error)
            {
                return new Result(null, error);
            }
        });
    }
}

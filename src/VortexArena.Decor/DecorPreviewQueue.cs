using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Serialized preview jobs for one immutable interpretation. The UI owns Submit and TryTake.
/// A newer request replaces any waiting recipe. Only the newest result may be displayed or baked.
/// </summary>
public sealed class DecorPreviewQueue
{
    private readonly VmapDocument _snapshot = new();
    private readonly InterpretedMap _map;
    private DecorFieldSampler? _fields;
    private Task<Result>? _active;
    private Request? _latest;

    private sealed record Request(DecorRecipeState Recipe, DecorThemePack Theme, DecorThemeCatalog Catalog,
        DecorFairnessSettings Settings, int? Room, DecorSolution? Existing);

    public sealed record Result(DecorSolution? Solution, Exception? Error);

    public DecorPreviewQueue(VmapDocument source, InterpretedMap map)
    {
        _map = map;
        // No mutable editor document, Godot object or live brush is touched from the worker.
        foreach (var b in source.Brushes) _snapshot.Brushes.Add(b.Clone());
        foreach (var p in source.Patches) _snapshot.Patches.Add(p.Clone());
        foreach (var m in source.Meshes) _snapshot.Meshes.Add(m.Clone());
        foreach (var e in source.Entities) _snapshot.Entities.Add(e.Clone());
        if (source.Blocks.TotalBlockCount > 0)
        {
            int id = -1;
            _snapshot.Brushes.AddRange(VmapBlockConvert.BuildBrushes(source.Blocks, () => id--));
        }
    }

    public bool Pending => _active != null;

    public void Submit(DecorRecipeState recipe, DecorThemePack theme, DecorThemeCatalog catalog,
        DecorFairnessSettings settings, int? room = null, DecorSolution? existing = null)
    {
        // Coalescing multiple edits can invalidate more than one room.
        var request = new Request(recipe.Clone(), theme, catalog, settings,
            Pending ? null : room, Pending ? null : existing);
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
        _active = Task.Run(() =>
        {
            try
            {
                _fields ??= new DecorFieldSampler(_snapshot, _map);
                var solution = request.Room is int room && request.Existing != null
                    ? DecorSolver.SolveRoom(_snapshot, _map, room, request.Theme, request.Existing,
                        _fields, request.Recipe, request.Catalog, request.Settings)
                    : DecorSolver.Solve(_snapshot, _map, request.Theme, request.Recipe,
                        _fields, request.Catalog, request.Settings);
                return new Result(solution, null);
            }
            catch (Exception error)
            {
                return new Result(null, error);
            }
        });
    }
}

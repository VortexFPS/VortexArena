using System.Globalization;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// How a map's brush entities take part in decoration. A map is dressed once, for its standard mode, so walls
/// that only another mode builds (Stormkeep's race barriers) are absent here just as they are in the game.
/// </summary>
internal sealed class DecorEntityBrushes
{
    private readonly HashSet<int> _absent = [];
    private readonly HashSet<int> _fixed = [];
    private readonly HashSet<int> _moving = [];

    public DecorEntityBrushes(VmapDocument doc)
    {
        var mode = new MapEntityFilter.GametypeContext("dm", TeamPlay: false, HasTeamSpawns(doc));
        foreach (var entity in doc.Entities)
        {
            if (entity.BrushIds.Count == 0) continue;
            string name = (entity.ClassName ?? string.Empty).ToLowerInvariant();
            if (name is "" or "worldspawn") continue;
            var target = !MapEntityFilter.ShouldKeepEntity(entity.Fields, mode) || PassesThrough(name) ? _absent
                : StandsStill(name) ? _fixed : Moves(name) ? _moving : null;
            target?.UnionWith(entity.BrushIds);
        }
    }

    /// <summary>Nothing to build against: a trigger volume, a ghost, a wall this mode leaves out, or a former decoration.</summary>
    public bool Absent(VmapBrush brush) => _absent.Contains(brush.Id) || brush.IsFromDecoration;

    /// <summary>Solid, but not part of the fixed architecture, so it is never skinned or trimmed.</summary>
    public bool Detached(VmapBrush brush)
        => _moving.Contains(brush.Id) || brush.SubmodelIndex > 0 && !_fixed.Contains(brush.Id);

    private static bool PassesThrough(string name)
        => name.StartsWith("trigger_", StringComparison.Ordinal) || name.StartsWith("info_", StringComparison.Ordinal)
            || name.StartsWith("target_", StringComparison.Ordinal)
            || name is "func_illusionary" or "func_clientillusionary" or "func_ladder" or "func_bobbing";

    private static bool StandsStill(string name) => name is "func_wall" or "func_static" or "func_clientwall";

    private static bool Moves(string name)
        => name.StartsWith("func_door", StringComparison.Ordinal) || name.StartsWith("func_assault", StringComparison.Ordinal)
            || name is "func_plat" or "func_button" or "func_train" or "func_pendulum" or "func_rotating"
                or "func_conveyor" or "func_fourier" or "func_vectormamamam" or "func_breakable";

    private static bool HasTeamSpawns(VmapDocument doc)
        => doc.Entities.Any(e => e.ClassName?.StartsWith("info_player_", StringComparison.Ordinal) == true
            && e.Fields.TryGetValue("team", out string? team)
            && float.TryParse(team, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && value != 0);
}

using System.Collections.Generic;
using System.Globalization;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Collision;

namespace VortexArena.Game;

/// <summary>
/// Shared helpers for turning a parsed map (<see cref="BspData"/>) into the per-gametype view both the
/// walkable <see cref="GameDemo"/> and the networked <see cref="VortexArena.Game.Net.NetGame"/> listen server
/// need. Today this is the gametype-conditional inline-brush filter (QC <c>SV_OnEntityPreSpawnFunction</c>),
/// single-sourced here so a map's render geometry and its collision agree on which <c>"*N"</c> brush entities
/// a given gametype drops — they MUST match, or a filtered barrier would render without colliding (or vice
/// versa). <see cref="GameDemo"/> historically owned this privately; it now delegates here.
/// </summary>
public static class GameMapView
{
    /// <summary>
    /// Resolve which inline <c>"*N"</c> brush entities the <paramref name="gametype"/> filters out (QC
    /// <c>SV_OnEntityPreSpawnFunction</c>) — so neither their collision brushes nor their render faces are
    /// built. Mirrors the gametype context the server's <see cref="MapEntityFilter"/> uses: teamplay comes
    /// from the active gametype registry; have-team-spawns from whether any <c>info_player_*</c> carries a
    /// non-zero <c>team</c> key (QC <c>have_team_spawns</c>). Returns null when nothing is filtered (a map with
    /// no <c>gametypefilter</c> entities) so the per-face/per-brush check stays free.
    /// </summary>
    public static IReadOnlySet<int>? ComputeDroppedSubmodels(BspData bsp, string gametype)
    {
        IReadOnlySet<int> dropped = MapEntityFilter.DroppedSubmodels(bsp, GametypeContext(bsp, gametype));
        return dropped.Count == 0 ? null : dropped;
    }

    /// <summary>
    /// <see cref="VmapDocument"/> counterpart of <see cref="ComputeDroppedSubmodels(BspData, string)"/>:
    /// resolves which inline <c>"*N"</c> brush entities <paramref name="gametype"/> drops so render and
    /// collision agree on <c>.vmap</c> maps just as they do on compiled <c>.bsp</c> maps.
    /// </summary>
    public static IReadOnlySet<int>? ComputeDroppedSubmodels(VmapDocument doc, string gametype)
    {
        IReadOnlySet<int> dropped = MapEntityFilter.DroppedSubmodels(doc, GametypeContext(doc, gametype));
        return dropped.Count == 0 ? null : dropped;
    }

    public static MapEntityFilter.GametypeContext GametypeContext(VmapDocument doc, string gametype)
    {
        string shortName = string.IsNullOrWhiteSpace(gametype) ? "dm" : gametype.Trim();
        GameType? gt = GameTypes.ByName(shortName);
        bool teamplay = gt?.TeamGame ?? false;

        bool haveTeamSpawns = false;
        foreach (VmapEntity ent in doc.Entities)
        {
            if (string.IsNullOrEmpty(ent.ClassName)
                || !ent.ClassName.StartsWith("info_player_", System.StringComparison.Ordinal))
                continue;
            if (ent.Fields.TryGetValue("team", out string? tm) && float.TryParse(tm,
                    NumberStyles.Float, CultureInfo.InvariantCulture, out float tv) && tv != 0f)
            {
                haveTeamSpawns = true;
                break;
            }
        }

        return new MapEntityFilter.GametypeContext(shortName, teamplay, haveTeamSpawns);
    }

    public static MapEntityFilter.GametypeContext GametypeContext(BspData bsp, string gametype, bool embedded = false)
    {
        string shortName = string.IsNullOrWhiteSpace(gametype) ? "dm" : gametype.Trim();

        // teamplay: the active gametype's team flag (QC GAMETYPE_FLAG_TEAMPLAY → teamplay). DM / unknown = FFA.
        GameType? gt = GameTypes.ByName(shortName);
        bool teamplay = gt?.TeamGame ?? false;

        // have_team_spawns: does the map ship team-tagged spawn points? (QC have_team_spawns > 0 — set when any
        // info_player_* carries a non-zero "team"). Only meaningful in team games; cheap to compute regardless.
        bool haveTeamSpawns = false;
        var entities = embedded ? bsp.EmbeddedEntities ?? bsp.Entities : bsp.Entities;
        foreach (IReadOnlyDictionary<string, string> ent in entities)
        {
            if (!ent.TryGetValue("classname", out string? cn) || cn is null ||
                !cn.StartsWith("info_player_", System.StringComparison.Ordinal))
                continue;
            if (ent.TryGetValue("team", out string? tm) && float.TryParse(tm,
                    NumberStyles.Float, CultureInfo.InvariantCulture, out float tv) && tv != 0f)
            {
                haveTeamSpawns = true;
                break;
            }
        }

        return new MapEntityFilter.GametypeContext(shortName, teamplay, haveTeamSpawns);
    }
}

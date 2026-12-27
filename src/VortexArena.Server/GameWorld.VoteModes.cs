using VortexArena.Common.Gameplay;
using VortexArena.Common.Voting;

namespace VortexArena.Server;

/// <summary>Modes as something to vote for: the <c>votemode</c> command and the mode tiles of the vote menu.</summary>
public sealed partial class GameWorld
{
    /// <summary>Whether a map can be played in a mode; the host answers from its map catalog. Null = any map can.</summary>
    public Func<string, string, bool>? MapSupportsMode { get; set; }

    /// <summary>The mode behind a name of <c>sv_vote_gametype_options</c>, or null when there is none.</summary>
    internal static string? VotedModeType(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (GameTypes.ByName(name) is { } type) return type.NetName;
        return GameTypes.ByName(Cvars.String($"sv_vote_gametype_{name}_type"))?.NetName;
    }

    /// <summary>The modes players may pick from: those of <c>sv_vote_gametype_options</c>, without the ones hidden from
    /// menus and without those no map has.</summary>
    internal List<VoteModeOption> VotableModes()
    {
        var modes = new List<VoteModeOption>();
        foreach (string name in Cvars.String("sv_vote_gametype_options").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (VotedModeType(name) is not { } type || GameTypes.IsHidden(type) || modes.Exists(m => m.Id == name)) continue;
            if (type != GameType?.NetName && HasMapsForGametype?.Invoke(type) == false) continue;
            GameType mode = GameTypes.ByName(type)!;
            bool own = GameTypes.ByName(name) is null;   // the operator's own name and words for it
            string label = own ? Cvars.String($"sv_vote_gametype_{name}_name") : mode.DisplayName;
            string text = own ? Cvars.String($"sv_vote_gametype_{name}_description") : mode.MenuSummary ?? "";
            modes.Add(new VoteModeOption(name, label.Length > 0 ? label : name, text, "mode_" + type));
        }
        return modes;
    }

    /// <summary>Why a <c>votemode</c> cannot be carried out, or null when it can.</summary>
    internal string? ValidateVotedMode(string mode, string map, bool listedOnly)
    {
        if (VotedModeType(mode) is not { } type
            || (listedOnly && !VotableModes().Exists(m => m.Id.Equals(mode, StringComparison.OrdinalIgnoreCase))))
            return "This mode is not available on this server.";
        if (HasMapsForGametype?.Invoke(type) == false) return "This server has no map for this mode.";
        if (map.Length == 0) return null;
        if (!Rotation.MapExists(map) || !Rotation.CanListMap(map)) return "This map is not available on this server.";
        return CanPlay(map, type) ? null : $"The map \"{map}\" does not support this mode.";
    }

    private bool CanPlay(string map, string mode) => MapSupportsMode?.Invoke(map, mode) != false;

    /// <summary>End the match and go on in another mode: on <paramref name="map"/>, else on this map if it has the mode,
    /// else on the next map of the rotation that does. Returns the map, or null when no map has the mode.</summary>
    internal string? PlayMode(string mode, string map)
    {
        if (!SwitchGametype(mode)) return null;
        if (map.Length == 0) map = MapName;
        if (map.Length == 0 || !CanPlay(map, CatalogGametype))
        {
            Rotation.Init(MapName);
            map = Rotation.GetNextMap();
            if (map.Length == 0) return null;
        }
        QueuedNextMap = map;
        EndMatch();
        return map;
    }
}

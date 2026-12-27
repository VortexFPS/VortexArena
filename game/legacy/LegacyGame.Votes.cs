using System;
using System.Collections.Generic;
using System.Globalization;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Voting;
using VortexArena.Game.Menu;

namespace VortexArena.Game.Legacy;

public partial class LegacyGame
{
    private VoteLink? _votes;

    /// <summary>This match's voting, for the menu. A stock server sends no menu, so it is this client's own.</summary>
    public IVoteSource? Votes => InGame && !Ended && DemoPath is null or "" ? _votes ??= new VoteLink(this) : null;

    private string ProgramString(string name) =>
        !Ended && _session?.Host is { Initialized: true } host && host.Vm.FindGlobal(name) is { Type: VortexArena.QuakeC.QcType.String } def
            ? host.Vm.GetString(host.Vm.GlobalInt(def.Offset)) : "";

    private sealed class VoteLink(LegacyGame game) : IVoteSource
    {
        private readonly FallbackVoteMenu _fallback = new();

        public VoteMenu Menu
        {
            get
            {
                (string map, string mode, string server) = game.MatchInfo;
                return _fallback.For(map, mode, game.IsTeamplay, server);
            }
        }

        public VoteMenuState? State => null;

        // client/hud/panel/vote.qh: what the server's own client program knows of the vote. It is told neither who called
        // it, how many may vote, nor when it ends.
        public VoteStatus Vote
        {
            get
            {
                if (game.ProgramGlobal("vote_active") is not { } active || active == 0f) return VoteStatus.None;
                int Count(string name) => (int)Math.Clamp(game.ProgramGlobal(name) ?? 0f, 0f, 255f);
                int yes = Count("vote_yescount"), no = Count("vote_nocount"), needed = Count("vote_needed");
                return new VoteStatus
                {
                    Active = true, Label = VoteMenuLimits.Plain(game.ProgramString("vote_called_vote"), 160),
                    Yes = yes, No = no, Needed = needed,
                    // A plain majority of this many needs that number of votes.
                    Voters = Math.Max(yes + no, needed * 2 - 1),
                    Own = Math.Sign(game.ProgramGlobal("vote_highlighted") ?? 0f),
                };
            }
        }

        public float Now => 0f;

        public IReadOnlyList<VotePlayer> Players
        {
            get
            {
                var players = new List<VotePlayer>();
                if (game._session?.State is not { } state) return players;
                for (int i = 0; i < state.MaxClients && i < state.Scores.Length; i++)
                    if (state.Scores[i].Name is { } name && !string.IsNullOrWhiteSpace(name))
                        players.Add(new VotePlayer("#" + (i + 1).ToString(CultureInfo.InvariantCulture), name, 0, state.Scores[i].Frags == -666));
                return players;
            }
        }

        public IReadOnlyList<int> Teams => game.IsTeamplay ? [VortexArena.Common.Gameplay.Teams.Red, VortexArena.Common.Gameplay.Teams.Blue] : [];

        public bool Call(VoteTile tile, string value)
        {
            if (VoteBoard.FallbackCommand(tile, value) is not { } line) return false;
            Send(line);
            return true;
        }

        public void Answer(string choice) => Send("vote " + choice);

        // "cmd": to the server as the player's own words, past the client's aliases.
        private void Send(string line) => game.ConsoleCommand("cmd " + line);
    }
}

using VortexArena.Common.Voting;

namespace VortexArena.Net;

// The bodies of the vote messages. A client trusts nothing in them but their meaning: counts are held to the limits
// of the menu, and words are cleaned again before anything draws them.

/// <summary>The running vote, or none (server → client).</summary>
public static class VoteStatusWire
{
    private const int MaxVoters = 255, MaxName = 64, MaxLabel = 200;

    public static void Write(BitWriter writer, VoteStatus status)
    {
        writer.WriteBool(status.Active);
        if (!status.Active) return;
        writer.WriteString(WireText.Clip(status.Caller, MaxName));
        writer.WriteString(WireText.Clip(status.Label, MaxLabel));
        writer.WriteUShort(WireText.Count(status.Yes));
        writer.WriteUShort(WireText.Count(status.No));
        writer.WriteUShort(WireText.Count(status.Abstained));
        writer.WriteUShort(WireText.Count(status.Needed));
        writer.WriteUShort(WireText.Count(status.Voters));
        writer.WriteFloat(status.ServerTime);
        writer.WriteFloat(status.EndTime);
        writer.WriteFloat(status.Duration);
        writer.WriteSByte(status.Own);
        writer.WriteBool(status.CanStop);
        int voters = Math.Min(status.VoterList.Count, MaxVoters);
        writer.WriteByte((byte)voters);
        for (int i = 0; i < voters; i++)
        {
            writer.WriteUShort((ushort)status.VoterList[i].NetId);
            writer.WriteSByte(status.VoterList[i].Choice);
        }
    }

    public static VoteStatus? Read(ref BitReader reader)
    {
        bool active = reader.ReadBool();
        if (reader.BadRead) return null;
        if (!active) return VoteStatus.None;
        var status = new VoteStatus
        {
            Active = true,
            Caller = WireText.Clip(reader.ReadString(), MaxName),
            Label = WireText.Clip(reader.ReadString(), MaxLabel),
            Yes = reader.ReadUShort(),
            No = reader.ReadUShort(),
            Abstained = reader.ReadUShort(),
            Needed = reader.ReadUShort(),
            Voters = reader.ReadUShort(),
            ServerTime = reader.ReadFloat(),
            EndTime = reader.ReadFloat(),
            Duration = reader.ReadFloat(),
            Own = reader.ReadSByte(),
            CanStop = reader.ReadBool(),
        };
        int count = reader.ReadByte();
        var voters = new List<VoteVoter>();
        for (int i = 0; i < count && !reader.BadRead; i++)
            voters.Add(new VoteVoter(reader.ReadUShort(), reader.ReadSByte()));
        if (reader.BadRead || status.Own is not (0 or 1 or -1 or -2)
            || !float.IsFinite(status.ServerTime) || !float.IsFinite(status.EndTime) || !float.IsFinite(status.Duration))
            return null;
        return status with { VoterList = voters };
    }
}

/// <summary>What can be voted for (server → client). The commands behind the tiles are never written.</summary>
public static class VoteMenuWire
{
    private const int MaxMaps = 4096, MaxMapName = 64;

    public static void Write(BitWriter writer, VoteMenu? menu)
    {
        writer.WriteBool(menu is not null);
        if (menu is null) return;
        writer.WriteLong(menu.Revision);
        writer.WriteString(menu.Title);
        writer.WriteByte((byte)menu.Sections.Count);
        foreach (VoteSection section in menu.Sections)
        {
            writer.WriteString(section.Id);
            writer.WriteString(section.Label);
            writer.WriteByte((byte)section.Tiles.Count);
            foreach (VoteTile tile in section.Tiles)
            {
                writer.WriteString(tile.Id);
                writer.WriteString(tile.Label);
                writer.WriteString(tile.Text);
                writer.WriteString(tile.Icon);
                writer.WriteByte((byte)tile.Input);
                if (tile.Input == VoteInput.Number)
                {
                    writer.WriteFloat(tile.Min);
                    writer.WriteFloat(tile.Max);
                    writer.WriteFloat(tile.Step);
                }
                writer.WriteBool(tile.Confirm);
                writer.WriteBool(tile.Pin);
            }
        }
        writer.WriteUShort((ushort)Math.Min(menu.Maps.Count, MaxMaps));
        for (int i = 0; i < menu.Maps.Count && i < MaxMaps; i++) writer.WriteString(menu.Maps[i]);
        int modes = Math.Min(menu.Modes.Count, VoteMenuLimits.MaxModes);
        writer.WriteByte((byte)modes);
        for (int i = 0; i < modes; i++)
        {
            writer.WriteString(menu.Modes[i].Id);
            writer.WriteString(menu.Modes[i].Label);
        }
    }

    /// <summary>False for anything malformed. A null <paramref name="menu"/> is a server that offers none.</summary>
    public static bool TryRead(ref BitReader reader, out VoteMenu? menu)
    {
        menu = null;
        if (reader.Remaining > VoteMenuLimits.MaxBytes * 2) return false;
        if (!reader.ReadBool()) return !reader.BadRead;
        int revision = reader.ReadLong();
        string title = VoteMenuLimits.Plain(reader.ReadString(), VoteMenuLimits.MaxTitle);
        int sectionCount = reader.ReadByte(), tileCount = 0;
        if (reader.BadRead || sectionCount > VoteMenuLimits.MaxSections) return false;
        var sections = new List<VoteSection>(sectionCount);
        for (int s = 0; s < sectionCount; s++)
        {
            string id = reader.ReadString();
            string label = VoteMenuLimits.Plain(reader.ReadString(), VoteMenuLimits.MaxLabel);
            int count = reader.ReadByte();
            tileCount += count;
            if (reader.BadRead || tileCount > VoteMenuLimits.MaxTiles || !VoteMenuLimits.IsId(id)) return false;
            var tiles = new List<VoteTile>(count);
            for (int t = 0; t < count; t++)
            {
                var tile = new VoteTile
                {
                    Id = reader.ReadString(),
                    Label = VoteMenuLimits.Plain(reader.ReadString(), VoteMenuLimits.MaxLabel),
                    Text = VoteMenuLimits.Plain(reader.ReadString(), VoteMenuLimits.MaxText),
                    Icon = reader.ReadString(),
                    Input = (VoteInput)reader.ReadByte(),
                };
                if (tile.Input == VoteInput.Number)
                    tile = tile with { Min = reader.ReadFloat(), Max = reader.ReadFloat(), Step = reader.ReadFloat() };
                tile = tile with { Confirm = reader.ReadBool(), Pin = reader.ReadBool() };
                if (reader.BadRead || !VoteMenuLimits.IsId(tile.Id) || tile.Input > VoteInput.Number
                    || !float.IsFinite(tile.Min) || !float.IsFinite(tile.Max) || !(tile.Step > 0f) || !float.IsFinite(tile.Step) || tile.Max < tile.Min)
                    return false;
                tiles.Add(tile);
            }
            sections.Add(new VoteSection(id, label, s, tiles));
        }

        int mapCount = reader.ReadUShort();
        if (reader.BadRead || mapCount > MaxMaps) return false;
        var maps = new List<string>();
        for (int i = 0; i < mapCount && !reader.BadRead; i++)
        {
            string map = reader.ReadString();
            if (map.Length is > 0 and <= MaxMapName) maps.Add(map);
        }
        int modeCount = reader.ReadByte();
        if (reader.BadRead || modeCount > VoteMenuLimits.MaxModes) return false;
        var modes = new List<VoteMode>();
        for (int i = 0; i < modeCount && !reader.BadRead; i++)
            modes.Add(new VoteMode(reader.ReadString(), VoteMenuLimits.Plain(reader.ReadString(), VoteMenuLimits.MaxLabel)));
        if (reader.BadRead) return false;
        menu = new VoteMenu(revision, title, sections) { Maps = maps, Modes = modes };
        return true;
    }
}

/// <summary>What of the menu the player can call now (server → client).</summary>
public static class VoteMenuStateWire
{
    public static void Write(BitWriter writer, VoteMenuState state)
    {
        writer.WriteLong(state.Revision);
        writer.WriteFloat(state.ServerTime);
        WriteState(writer, state.Caller);
        writer.WriteByte((byte)state.Tiles.Count);
        foreach (VoteTileState tile in state.Tiles) WriteState(writer, tile);
    }

    public static VoteMenuState? Read(ref BitReader reader)
    {
        int revision = reader.ReadLong();
        float time = reader.ReadFloat();
        VoteTileState? caller = ReadState(ref reader);
        int count = reader.ReadByte();
        if (reader.BadRead || caller is null || count > VoteMenuLimits.MaxTiles || !float.IsFinite(time)) return null;
        var tiles = new List<VoteTileState>(count);
        for (int i = 0; i < count; i++)
        {
            if (ReadState(ref reader) is not { } tile) return null;
            tiles.Add(tile);
        }
        return new VoteMenuState(revision, time, caller.Value, tiles);
    }

    private static void WriteState(BitWriter writer, VoteTileState state)
    {
        writer.WriteByte((byte)state.Status);
        if (state.Status == VoteTileStatus.Waiting) writer.WriteFloat(state.Until);
        if (state.Status == VoteTileStatus.NotAllowed) writer.WriteString(WireText.Clip(state.Reason, VoteMenuLimits.MaxText));
    }

    private static VoteTileState? ReadState(ref BitReader reader)
    {
        var status = (VoteTileStatus)reader.ReadByte();
        float until = status == VoteTileStatus.Waiting ? reader.ReadFloat() : 0f;
        string reason = status == VoteTileStatus.NotAllowed ? VoteMenuLimits.Plain(reader.ReadString(), VoteMenuLimits.MaxText) : "";
        if (reader.BadRead || status > VoteTileStatus.Hidden || !float.IsFinite(until)) return null;
        return new VoteTileState(status, until, reason);
    }
}

/// <summary>A tile and what was picked for it (client → server): never a command.</summary>
public static class VoteMenuCallWire
{
    public static void Write(BitWriter writer, VoteMenuCall call)
    {
        writer.WriteLong(call.Revision);
        writer.WriteString(call.TileId);
        writer.WriteString(call.Value);
    }

    public static VoteMenuCall? Read(ref BitReader reader)
    {
        // The longest honest message; nothing longer is worth reading.
        if (reader.Remaining > 4 + 2 + VoteMenuLimits.MaxId + 2 + VoteMenuLimits.MaxValue * 4) return null;
        var call = new VoteMenuCall(reader.ReadLong(), reader.ReadString(), reader.ReadString());
        if (reader.BadRead || reader.Remaining != 0 || !VoteMenuLimits.IsId(call.TileId) || call.Value.Length > VoteMenuLimits.MaxValue)
            return null;
        foreach (char c in call.Value)
            if (char.IsControl(c)) return null;
        return call;
    }
}

/// <summary>The end-of-match ballot (server → client).</summary>
public static class MapVoteWire
{
    private const int MaxVoters = 64, MaxName = 64;

    public static void Write(BitWriter writer, MapVoteBallot ballot)
    {
        writer.WriteBool(ballot.Showing);
        if (!ballot.Showing) return;
        writer.WriteBool(ballot.Gametype);
        writer.WriteBool(ballot.Detail);
        writer.WriteByte((byte)ballot.Style);
        writer.WriteByte((byte)ballot.Phase);
        writer.WriteByte((byte)ballot.Turn);
        writer.WriteFloat(ballot.ServerTime);
        writer.WriteFloat(ballot.EndTime);
        writer.WriteFloat(ballot.ReduceTime);
        writer.WriteByte((byte)Math.Clamp(ballot.ReduceCount, 0, 255));
        writer.WriteUShort(WireText.Count(ballot.Voted));
        writer.WriteUShort(WireText.Count(ballot.Voters));
        writer.WriteSByte(ballot.Own);
        writer.WriteBool(ballot.CanChoose);
        writer.WriteSByte(ballot.Winner);
        int choices = Math.Min(ballot.Choices.Count, MapVoteBallot.MaxChoices);
        writer.WriteByte((byte)choices);
        for (int i = 0; i < choices; i++)
        {
            MapVoteChoice choice = ballot.Choices[i];
            writer.WriteString(WireText.Clip(choice.Name, MaxName));
            writer.WriteString(WireText.Clip(choice.Mode, MaxName));
            writer.WriteByte((byte)choice.Kind);
            writer.WriteByte((byte)choice.State);
            writer.WriteUShort(WireText.Count(choice.Votes));
            writer.WriteFloat(choice.Weight);
            writer.WriteString(WireText.Clip(choice.Suggester, MaxName));
            int voters = Math.Min(choice.Voters.Count, MaxVoters);
            writer.WriteByte((byte)voters);
            for (int v = 0; v < voters; v++) writer.WriteUShort((ushort)choice.Voters[v]);
        }
    }

    public static MapVoteBallot? Read(ref BitReader reader)
    {
        bool showing = reader.ReadBool();
        if (reader.BadRead) return null;
        if (!showing) return MapVoteBallot.None;
        var ballot = new MapVoteBallot
        {
            Showing = true,
            Gametype = reader.ReadBool(),
            Detail = reader.ReadBool(),
            Style = (MapVoteStyle)reader.ReadByte(),
            Phase = (MapVotePhase)reader.ReadByte(),
            Turn = reader.ReadByte(),
            ServerTime = reader.ReadFloat(),
            EndTime = reader.ReadFloat(),
            ReduceTime = reader.ReadFloat(),
            ReduceCount = reader.ReadByte(),
            Voted = reader.ReadUShort(),
            Voters = reader.ReadUShort(),
            Own = reader.ReadSByte(),
            CanChoose = reader.ReadBool(),
            Winner = reader.ReadSByte(),
        };
        int count = reader.ReadByte();
        if (reader.BadRead || count > MapVoteBallot.MaxChoices || ballot.Style > MapVoteStyle.Veto || ballot.Phase > MapVotePhase.Decided
            || ballot.Own < -1 || ballot.Own >= count || ballot.Winner < -1 || ballot.Winner >= count
            || !float.IsFinite(ballot.ServerTime) || !float.IsFinite(ballot.EndTime) || !float.IsFinite(ballot.ReduceTime))
            return null;
        var choices = new List<MapVoteChoice>(count);
        for (int i = 0; i < count; i++)
        {
            var choice = new MapVoteChoice
            {
                Name = WireText.Clip(reader.ReadString(), MaxName),
                Mode = WireText.Clip(reader.ReadString(), MaxName),
                Kind = (MapVoteKind)reader.ReadByte(),
                State = (MapVoteChoiceState)reader.ReadByte(),
                Votes = reader.ReadUShort(),
                Weight = reader.ReadFloat(),
                Suggester = WireText.Clip(reader.ReadString(), MaxName),
            };
            int voterCount = reader.ReadByte();
            if (reader.BadRead || voterCount > MaxVoters || choice.Kind > MapVoteKind.Abstain
                || choice.State > MapVoteChoiceState.Removed || !float.IsFinite(choice.Weight))
                return null;
            var voters = new int[voterCount];
            for (int v = 0; v < voterCount; v++) voters[v] = reader.ReadUShort();
            choices.Add(choice with { Voters = voters });
        }
        return reader.BadRead ? null : ballot with { Choices = choices };
    }
}

internal static class WireText
{
    /// <summary>The start of a text, never cut inside a surrogate pair.</summary>
    public static string Clip(string? text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? "";
        return text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
    }

    public static ushort Count(int count) => (ushort)Math.Clamp(count, 0, ushort.MaxValue);
}

using System;
using System.Collections.Generic;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net;

/// <summary>Which panels a <see cref="ModeHud"/> block drives.</summary>
public enum ModeHudKind : byte
{
    /// <summary>No mode panel: what takes the panels down.</summary>
    None = 0,
    Race = 1,
    Cts = 2,
    Assault = 3,
}

/// <summary>
/// One player's mode panels for the modes whose state belongs to a player rather than to the match: the Race / CTS lap
/// timer, checkpoint splits, records and medal (QC's <c>TE_CSQC_RACE</c> family, sent to the racer and to whoever
/// spectates them), and the player's Assault role. A live server sends it to the player and to the spectators following
/// them (<c>NetControl.ModeHud</c>); the demo recorder stores the same bytes per player
/// (<see cref="Demo.DemoStateChannel.PlayerModeHud"/>), so a replay or relay viewer who follows someone sees the same
/// panels.
///
/// <para>Every value changes only at an event (a crossing, a penalty, a filed record, a role swap): running clocks are
/// sent as their absolute start time and counted up by the client, so a sender that compares bytes is quiet between
/// events. A message of its own rather than a <see cref="GametypeStatusBlock"/> kind: that block is spliced into the
/// snapshot, where an older client cannot skip a kind it does not know.</para>
/// </summary>
public sealed class ModeHud
{
    /// <summary>Mirror of <c>NetControl.ModeHud</c> (checked against the real enum when a replay opens).</summary>
    public const byte Control = 44;

    /// <summary>The panels' "no checkpoint" (QC <c>race_checkpoint == 254</c>).</summary>
    public const int NoCheckpoint = 254;

    /// <summary>Most splits one block carries (checkpoint indices are 0..253).</summary>
    public const int MaxSplits = 254;

    private const int MaxText = 512;

    public ModeHudKind Kind;

    /// <summary>Assault: 1 defending, 2 attacking (<c>ModIconsPanel.AssaultStatus</c>).</summary>
    public int AssaultRole;

    // ---- Race / CTS. Times marked "absolute" are on the sender's clock, 0 = none; the rest are durations (seconds).

    /// <summary>The personal and server bests show (a mode ranked by time, not a team race).</summary>
    public bool ShowRecords;
    /// <summary>Absolute start of the running lap.</summary>
    public float LapStart;
    public int NextCheckpoint = NoCheckpoint;
    public float NextBestTime;
    public string NextBestName = "";
    public float MyNextBestTime;
    /// <summary>The last crossed checkpoint, its absolute crossing time, and that crossing's split and speed.</summary>
    public int LastCheckpoint = NoCheckpoint;
    public float LastCheckpointTime;
    public float LastSplit;
    public float LastSpeed;
    public float LastBestTime;
    public string LastBestName = "";
    public float LastBestSpeed;
    public float MyLastBestTime;
    public float PenaltyAccumulator;
    public float PenaltySeconds;
    /// <summary>Absolute time the last penalty was imposed.</summary>
    public float PenaltyTime;
    public string PenaltyReason = "";
    public float PersonalBest;
    public float ServerRecord;
    /// <summary>QC <c>race_status</c>: -1 none, 0 fail, 1 new time, 2 new rank, 3 server record.</summary>
    public int MedalStatus = -1;
    public int MedalRank;
    /// <summary>Absolute time the record attempt was filed (the medal shows for five seconds from it).</summary>
    public float MedalTime;
    public string MedalName = "";
    /// <summary>The checkpoint list: (checkpoint, delta against the match record at the crossing).</summary>
    public readonly List<(int Checkpoint, float Delta)> Splits = new();

    /// <summary>Append the block, its absolute times moved by <paramref name="offset"/> seconds.</summary>
    public void Write(BitWriter w, double offset = 0.0)
    {
        w.WriteByte((byte)Kind);
        if (Kind == ModeHudKind.Assault)
            w.WriteByte(AssaultRole);
        if (Kind is not (ModeHudKind.Race or ModeHudKind.Cts))
            return;
        w.WriteBool(ShowRecords);
        w.WriteFloat(Move(LapStart, offset));
        w.WriteByte(ClampCheckpoint(NextCheckpoint));
        w.WriteFloat(NextBestTime);
        w.WriteString(NextBestName);
        w.WriteFloat(MyNextBestTime);
        w.WriteByte(ClampCheckpoint(LastCheckpoint));
        w.WriteFloat(Move(LastCheckpointTime, offset));
        w.WriteFloat(LastSplit);
        w.WriteFloat(LastSpeed);
        w.WriteFloat(LastBestTime);
        w.WriteString(LastBestName);
        w.WriteFloat(LastBestSpeed);
        w.WriteFloat(MyLastBestTime);
        w.WriteFloat(PenaltyAccumulator);
        w.WriteFloat(PenaltySeconds);
        w.WriteFloat(Move(PenaltyTime, offset));
        w.WriteString(PenaltyReason);
        w.WriteFloat(PersonalBest);
        w.WriteFloat(ServerRecord);
        w.WriteSByte(MedalStatus);
        w.WriteByte(Math.Clamp(MedalRank, 0, 255));
        w.WriteFloat(Move(MedalTime, offset));
        w.WriteString(MedalName);
        int n = Math.Min(Splits.Count, MaxSplits);
        w.WriteByte(n);
        for (int i = 0; i < n; i++)
        {
            w.WriteByte(ClampCheckpoint(Splits[i].Checkpoint));
            w.WriteFloat(Splits[i].Delta);
        }
    }

    /// <summary>Read a block that must end the packet. Null for anything else: an unknown kind, a wrong length, a
    /// non-finite number (a demo is an untrusted file, and these values reach HUD math).</summary>
    public static ModeHud? Read(ref BitReader r)
    {
        var h = new ModeHud { Kind = (ModeHudKind)r.ReadByte() };
        switch (h.Kind)
        {
            case ModeHudKind.None:
                break;
            case ModeHudKind.Assault:
                h.AssaultRole = r.ReadByte();
                if (h.AssaultRole is not (1 or 2))
                    return null;
                break;
            case ModeHudKind.Race:
            case ModeHudKind.Cts:
                if (!h.ReadRace(ref r))
                    return null;
                break;
            default:
                return null;
        }
        return r.BadRead || r.Remaining != 0 ? null : h;
    }

    private bool ReadRace(ref BitReader r)
    {
        bool ok = true;
        ShowRecords = r.ReadBool();
        LapStart = Finite(ref r, ref ok);
        NextCheckpoint = r.ReadByte();
        NextBestTime = Finite(ref r, ref ok);
        NextBestName = Text(ref r, ref ok);
        MyNextBestTime = Finite(ref r, ref ok);
        LastCheckpoint = r.ReadByte();
        LastCheckpointTime = Finite(ref r, ref ok);
        LastSplit = Finite(ref r, ref ok);
        LastSpeed = Finite(ref r, ref ok);
        LastBestTime = Finite(ref r, ref ok);
        LastBestName = Text(ref r, ref ok);
        LastBestSpeed = Finite(ref r, ref ok);
        MyLastBestTime = Finite(ref r, ref ok);
        PenaltyAccumulator = Finite(ref r, ref ok);
        PenaltySeconds = Finite(ref r, ref ok);
        PenaltyTime = Finite(ref r, ref ok);
        PenaltyReason = Text(ref r, ref ok);
        PersonalBest = Finite(ref r, ref ok);
        ServerRecord = Finite(ref r, ref ok);
        MedalStatus = (sbyte)r.ReadSByte();
        MedalRank = r.ReadByte();
        MedalTime = Finite(ref r, ref ok);
        MedalName = Text(ref r, ref ok);
        int n = r.ReadByte();
        for (int i = 0; i < n && !r.BadRead; i++)
            Splits.Add((r.ReadByte(), Finite(ref r, ref ok)));
        return ok && !r.BadRead && MedalStatus is >= -1 and <= 3 && n <= MaxSplits
               && NextCheckpoint <= NoCheckpoint && LastCheckpoint <= NoCheckpoint;
    }

    private static float Finite(ref BitReader r, ref bool ok)
    {
        float v = r.ReadFloat();
        ok &= float.IsFinite(v);
        return v;
    }

    private static string Text(ref BitReader r, ref bool ok)
    {
        string s = r.ReadString();
        ok &= s.Length <= MaxText;
        return s;
    }

    private static int ClampCheckpoint(int cp) => cp is < 0 or > NoCheckpoint ? NoCheckpoint : cp;

    // A seek can put the beginning of a lap before the viewer's clock origin. Only
    // zero means absent; keep a real crossing at exactly the origin distinguishable.
    private static float Move(float time, double offset)
    {
        if (time == 0f)
            return 0f;
        float moved = (float)(time + offset);
        return moved == 0f ? 0.000001f : moved;
    }
}

/// <summary>
/// Builds a player's <see cref="ModeHud"/> from the running gametype, on the server. Holds only the personal and server
/// bests it looked up, because that lookup walks the ranking table and the HUD is built every tick.
/// </summary>
public sealed class ModeHudSource
{
    private readonly Dictionary<string, float> _personalBest = new(StringComparer.Ordinal);
    private float _serverRecord;
    private int _recordsVersion = -1;
    private string _recordsMap = "";
    private string _recordsType = "";

    /// <summary>Whether <paramref name="gametype"/> has panels this block drives.</summary>
    public static bool Tracks(object? gametype) => gametype is Race or Cts or Assault;

    /// <summary>The panels of <paramref name="p"/>, or null (another mode, an observer, an Assault player on no team).</summary>
    public ModeHud? Capture(object? gametype, Player p)
    {
        if (p.IsObserver)
            return null;
        return gametype switch
        {
            Race race => CaptureRace(race, p),
            Cts cts => CaptureCts(cts, p),
            Assault assault when (int)p.Team == assault.AttackerTeam
                => new ModeHud { Kind = ModeHudKind.Assault, AssaultRole = 2 },
            Assault assault when (int)p.Team == assault.DefenderTeam
                => new ModeHud { Kind = ModeHudKind.Assault, AssaultRole = 1 },
            _ => null,
        };
    }

    private ModeHud CaptureRace(Race race, Player p)
    {
        Race.RaceState st = race.GetState(p);
        int next = Math.Max(0, st.NextCheckpoint);
        int last = st.LastCrossedCheckpoint;
        var h = new ModeHud
        {
            Kind = ModeHudKind.Race,
            ShowRecords = race.RaceTeams < 2,
            LapStart = st.LapStartTime,
            NextCheckpoint = next,
            NextBestTime = race.CheckpointRecord(next),
            NextBestName = race.CheckpointRecordHolder(next),
            MyNextBestTime = st.PersonalCheckpointRecords.GetValueOrDefault(next),
            PenaltyAccumulator = st.PenaltyAccumulator,
            PenaltySeconds = st.LastPenaltySeconds,
            PenaltyTime = st.LastPenaltyEventTime,
            PenaltyReason = st.LastPenaltyReason,
        };
        if (last >= 0)
        {
            h.LastCheckpoint = last;
            h.LastCheckpointTime = st.LastCheckpointTime;
            h.LastSplit = st.LastSplit;
            h.LastSpeed = st.LastCheckpointSpeed;
            h.LastBestTime = race.CheckpointRecord(last);
            h.LastBestName = race.CheckpointRecordHolder(last);
            h.LastBestSpeed = race.CheckpointRecordSpeed(last);
            h.MyLastBestTime = st.PersonalCheckpointRecords.GetValueOrDefault(last);
            foreach (KeyValuePair<int, float> s in st.SplitDeltas)
                h.Splits.Add((s.Key, s.Value));
        }
        AddRecords(h, p, race.MapName, race.RecordType, st.LastRecord, st.LastRecordTime);
        return h;
    }

    private ModeHud CaptureCts(Cts cts, Player p)
    {
        Cts.CtsState st = cts.GetState(p);
        var h = new ModeHud { Kind = ModeHudKind.Cts, ShowRecords = true, LapStart = st.RunStartTime };
        AddRecords(h, p, cts.MapName, cts.RecordType, st.LastRecord, st.LastRecordTime);
        return h;
    }

    private void AddRecords(ModeHud h, Player p, string map, string type, in RaceRecordResult result, float at)
    {
        if (_recordsVersion != RaceRecords.Version || _recordsMap != map || _recordsType != type)
        {
            (_recordsVersion, _recordsMap, _recordsType) = (RaceRecords.Version, map, type);
            _personalBest.Clear();
            _serverRecord = RaceRecords.ServerRecord(map, type);
        }
        if (!_personalBest.TryGetValue(p.PersistentId, out float best))
            _personalBest[p.PersistentId] = best = RaceRecords.ReadPersonalBest(map, type, p.PersistentId);
        h.PersonalBest = best;
        h.ServerRecord = _serverRecord;
        if (at <= 0f)
            return;
        h.MedalTime = at;
        h.MedalName = p.NetName;
        h.MedalRank = result.NewPos;
        h.MedalStatus = result.Kind switch
        {
            RaceRecordKind.Fail => 0,
            _ when result.IsServerRecord => 3,
            RaceRecordKind.NewImproved => 1,
            _ => 2,
        };
    }
}

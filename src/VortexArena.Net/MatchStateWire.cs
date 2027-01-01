namespace VortexArena.Net;

/// <summary>
/// The body of the S2C match-clock packet (<c>NetControl.MatchState</c>; QC STAT(GAMESTARTTIME)/TIMELIMIT/WARMUP and
/// the fields that rode along since), written by <c>ServerNet.SendMatchState</c> and read by
/// <c>ClientNet.HandleMatchState</c>. One definition for both ends, and for the demo ([T78]): a v3 recording stores the
/// packet verbatim and a replay patches its game-start time in place
/// (<see cref="Demo.DemoStateIndex.RebaseMatchState"/>), which only works while game start is the first field. The
/// layout lives here so that offset is a property of this type a test can check, not a comment two files apart.
///
/// <para>Field order is wire order. New fields go at the END and are read as an optional suffix (an older peer
/// stops before them), like the map stats and weapon bits below.</para>
/// </summary>
public struct MatchStateWire
{
    /// <summary>Byte offset of <see cref="GameStart"/> in the whole packet (after the one control byte). Kept first:
    /// the demo rebase patches it there.</summary>
    public const int GameStartPacketOffset = 1;

    public float GameStart;
    public float TimeLimitSeconds;
    public bool Warmup;
    public float WarmupLimit;
    public bool Intermission;
    public string NextMap;
    /// <summary>32-bit: OVERTIME_SUDDENDEATH (1&lt;&lt;24) exceeds the 24-bit range.</summary>
    public int Overtimes;
    /// <summary>[W14a] QC randomseed.cnt (0..65535).</summary>
    public int RandomSeed;
    /// <summary>Optional suffix (absent from older native builds).</summary>
    public bool HasMapStats;
    public int MonstersTotal, MonstersKilled, SecretsTotal, SecretsFound;
    /// <summary>Optional suffix.</summary>
    public bool HasMapWeapons;
    public ulong MapWeaponBits;
    /// <summary>Optional suffix: authoritative server slowmo / host_timescale factor.</summary>
    public bool HasTimeScale;
    public float TimeScale;
    /// <summary>Optional suffix (an older server leaves it false): players move although <see cref="GameStart"/> is
    /// still ahead, as in the countdown from Race qualifying to the race.</summary>
    public bool MovesBeforeStart;

    /// <summary>Write the body (everything after the control byte). Game start first — see
    /// <see cref="GameStartPacketOffset"/>.</summary>
    public readonly void Write(BitWriter w)
    {
        w.WriteFloat(GameStart);
        w.WriteFloat(TimeLimitSeconds);
        w.WriteBool(Warmup);
        w.WriteFloat(WarmupLimit);
        w.WriteBool(Intermission);
        w.WriteString(NextMap ?? "");
        w.WriteLong(Overtimes);
        w.WriteUShort(RandomSeed);
        w.WriteLong(MonstersTotal);
        w.WriteLong(MonstersKilled);
        w.WriteLong(SecretsTotal);
        w.WriteLong(SecretsFound);
        w.WriteULong((uint)MapWeaponBits);
        w.WriteULong((uint)(MapWeaponBits >> 32));
        w.WriteFloat(HasTimeScale ? TimeScale : (TimeScale > 0f ? TimeScale : 1f));
        w.WriteBool(MovesBeforeStart);
    }

    /// <summary>Read a body (the reader positioned after the control byte). False when the mandatory part (through
    /// the random seed) is truncated; the map stats and weapon bits are an optional suffix.</summary>
    public static bool TryRead(ref BitReader r, out MatchStateWire m)
    {
        m = default;
        m.GameStart = r.ReadFloat();
        m.TimeLimitSeconds = r.ReadFloat();
        m.Warmup = r.ReadBool();
        m.WarmupLimit = r.ReadFloat();
        m.Intermission = r.ReadBool();
        m.NextMap = r.ReadString() ?? "";
        m.Overtimes = r.ReadLong();
        m.RandomSeed = r.ReadUShort();
        if (r.BadRead)
            return false;
        if (r.Remaining >= 4 * sizeof(int))
        {
            m.HasMapStats = true;
            m.MonstersTotal = r.ReadLong();
            m.MonstersKilled = r.ReadLong();
            m.SecretsTotal = r.ReadLong();
            m.SecretsFound = r.ReadLong();
        }
        if (r.Remaining >= 2 * sizeof(uint))
        {
            m.HasMapWeapons = true;
            m.MapWeaponBits = r.ReadULong() | ((ulong)r.ReadULong() << 32);
        }
        if (r.Remaining >= sizeof(float))
        {
            float ts = r.ReadFloat();
            if (!r.BadRead && float.IsFinite(ts) && ts >= 0f)
            {
                m.HasTimeScale = true;
                m.TimeScale = ts;
            }
        }
        if (r.Remaining >= 1)
            m.MovesBeforeStart = r.ReadBool();
        return true;
    }
}

using System;
using System.Collections.Generic;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net;

/// <summary>
/// Remembers what the client has already shown for its own predicted shots, so that the server's copy of the
/// same thing is left out and everything else the server reports still plays.
///
/// The server names the input command behind each effect and sound it sends to the shooter
/// (<see cref="ShotTag"/>), so a shot is normally found by that alone. When the client got the timing wrong
/// the server fires the shot on a neighbouring command. Its events are then paired with the client's shot
/// closest to that command, as long as that shot is near enough in time and showed the same thing.
/// </summary>
public sealed class PredictedShotLedger
{
    /// <summary>How far apart, in seconds, a shot of the client's and one of the server's may be and still be one shot.</summary>
    public const double PairWindow = 0.15;

    /// <summary>
    /// A projectile may still do something long after its command: a rocket flies for up to 9 seconds, which is
    /// 9000 commands at 1000 frames per second.
    /// </summary>
    private const int CommandCount = 16384;
    private const int ShotCount = 64;

    private readonly (uint Seq, double Time)[] _commands = new (uint, double)[CommandCount];
    private readonly Shot[] _shots = new Shot[ShotCount];
    private int _nextShot;

    private sealed class Shot
    {
        public uint Seq;
        public double Time;
        /// <summary>The server's command this shot turned out to be, 0 while unknown.</summary>
        public uint ServerSeq;
        public readonly List<long> Shown = new();
    }

    public PredictedShotLedger()
    {
        for (int i = 0; i < _shots.Length; i++)
            _shots[i] = new Shot();
    }

    /// <summary>Counts for the trace: effects and sounds shown ahead, server copies left out, and tagged ones played on arrival.</summary>
    public int ShownCount { get; private set; }
    public int CoveredCount { get; private set; }
    public int ArrivedCount { get; private set; }

    // --- what a shot can show ---

    /// <summary>Identifies an effect: a registered one by its id, any other by its name.</summary>
    public static long EffectKey(Effect? effect, string name)
        => effect is not null ? effect.RegistryId : 1L << 32 | (uint)name.GetHashCode(StringComparison.Ordinal);

    /// <summary>
    /// Identifies a sound by its channel. The sample is no use: the ricochets pick one of several at random.
    /// <paramref name="fromPlayer"/> tells the player's own gun from a sound at a place, such as an impact.
    /// </summary>
    public static long SoundKey(int channel, bool fromPlayer)
        => (fromPlayer ? 3L : 2L) << 32 | (uint)channel;

    /// <summary>Identifies the mark a weapon leaves on somebody it hit.</summary>
    public static long HitKey(int target, int weapon) => 4L << 32 | (uint)(target << 8 | (weapon & 0xFF));

    // --- the client's side ---

    /// <summary>The client ran command <paramref name="seq"/> for the first time, at <paramref name="time"/> on its own clock.</summary>
    public void CommandRan(uint seq, double time) => _commands[seq % CommandCount] = (seq, time);

    /// <summary>When the client ran command <paramref name="seq"/>, or null when it did not or it is too long ago.</summary>
    public double? TimeOf(uint seq) => seq != 0 && TimeOf(seq, out double time) ? time : null;

    /// <summary>The client showed <paramref name="key"/> for command <paramref name="seq"/>.</summary>
    public void Showed(uint seq, long key)
    {
        if (seq == 0 || !TimeOf(seq, out double time))
            return;
        Shot? shot = Find(seq);
        if (shot is null)
        {
            shot = _shots[_nextShot];
            _nextShot = (_nextShot + 1) % ShotCount;
            shot.Seq = seq;
            shot.Time = time;
            shot.ServerSeq = 0;
            shot.Shown.Clear();
        }
        if (!shot.Shown.Contains(key))
            shot.Shown.Add(key);
        ShownCount++;
    }

    // --- the server's side ---

    /// <summary>
    /// The server reports <paramref name="key"/> for command <paramref name="seq"/> (0 = no command). True when
    /// the client has shown it already and the server's copy must be left out.
    /// </summary>
    public bool Covers(uint seq, long key)
    {
        bool covered = Pairs(seq, key);
        if (covered)
            CoveredCount++;
        else if (seq != 0)
            ArrivedCount++;
        return covered;
    }

    private bool Pairs(uint seq, long key)
    {
        if (seq == 0 || !TimeOf(seq, out double time))
            return false;

        // Each of the client's shots stands for one of the server's: when the server fired one more, that is shown.
        if (Find(seq) is { } own && (own.ServerSeq == 0 || own.ServerSeq == seq))
        {
            own.ServerSeq = seq;
            return own.Shown.Contains(key);
        }

        Shot? nearest = null;
        double distance = PairWindow;
        foreach (Shot shot in _shots)
        {
            if (shot.Seq == 0)
                continue;
            if (shot.ServerSeq == seq)
                return shot.Shown.Contains(key);
            double apart = System.Math.Abs(shot.Time - time);
            if (shot.ServerSeq == 0 && apart <= distance && shot.Shown.Contains(key))
            {
                nearest = shot;
                distance = apart;
            }
        }
        if (nearest is null)
            return false;
        nearest.ServerSeq = seq;
        return true;
    }

    /// <summary>Forget everything: another map, another connection.</summary>
    public void Clear()
    {
        Array.Clear(_commands);
        foreach (Shot shot in _shots)
        {
            shot.Seq = 0;
            shot.ServerSeq = 0;
            shot.Shown.Clear();
        }
        _nextShot = 0;
    }

    private bool TimeOf(uint seq, out double time)
    {
        (uint Seq, double Time) command = _commands[seq % CommandCount];
        time = command.Time;
        return command.Seq == seq;
    }

    private Shot? Find(uint seq)
    {
        foreach (Shot shot in _shots)
            if (shot.Seq == seq)
                return shot;
        return null;
    }
}

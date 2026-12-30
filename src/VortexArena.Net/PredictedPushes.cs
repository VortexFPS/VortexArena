using System.Collections.Generic;
using System.Numerics;

namespace VortexArena.Net;

/// <summary>
/// The pushes the player's own predicted explosions gave them, such as blaster and rocket jumps
/// (planning/specs/predicted-weapons.md, section 6).
///
/// <para>A push takes effect at once. The movement is worked out again from every state the server sends, and the
/// push is added each time after the command it followed, until the server lists it: from then on it is part of the
/// server's state. One that the server never lists did not happen, and is left out again.</para>
/// </summary>
public sealed class PredictedPushes
{
    /// <summary>How long after its command the server may still come up with a push, in seconds of the player's
    /// commands. The server's projectile explodes on a tick, and its commands arrive unevenly.</summary>
    private const double Grace = 0.1;

    private const int ListedCapacity = 64;

    private struct Push
    {
        public uint After, Seq;
        public int Index;
        public double Time, Fired;
        public Vector3 Delta;
    }

    private readonly PredictedShotLedger _shots;
    private readonly List<Push> _pushes = new();
    // What the server listed and no push here has answered for yet: the server's explosion came first.
    private readonly (uint Seq, int Index, int Repeat, bool Answered)[] _listed = new (uint, int, int, bool)[ListedCapacity];
    private int _nextListed;
    private Vector3 _fresh;
    private bool _isFresh;

    public PredictedPushes(PredictedShotLedger shots) => _shots = shots;

    /// <summary>Counts for the trace: worked out here, listed by the server too, and left out again.</summary>
    public int PredictedCount { get; private set; }
    public int ConfirmedCount { get; private set; }
    public int TakenBackCount { get; private set; }

    /// <summary>The command that moved the player last. Pushes take effect after it.</summary>
    public uint Command { get; set; }

    public void Clear()
    {
        _pushes.Clear();
        System.Array.Clear(_listed);
        _fresh = Vector3.Zero;
        _isFresh = false;
    }

    /// <summary>
    /// An explosion of projectile <paramref name="index"/> of command <paramref name="seq"/> pushed the player.
    /// False when the server's state contains it already.
    /// </summary>
    public bool Add(uint seq, int index, Vector3 delta)
    {
        uint after = Command;
        double time = _shots.TimeOf(after) ?? 0, fired = _shots.TimeOf(seq) ?? time;
        int answer = -1;
        double nearest = PredictedShotLedger.PairWindow;
        for (int i = 0; i < _listed.Length; i++)
            if (_listed[i].Seq != 0 && !_listed[i].Answered && _listed[i].Index == index
                && DistanceInTime(_listed[i].Seq, seq, fired) is var distance && distance <= nearest)
                (answer, nearest) = (i, distance);
        if (answer >= 0)
        {
            _listed[answer].Answered = true;
            return false;
        }
        _pushes.Add(new Push { After = after, Seq = seq, Index = index, Time = time, Fired = fired, Delta = delta });
        PredictedCount++;
        _fresh += delta;
        _isFresh = true;
        return true;
    }

    /// <summary>What the newest command's explosions add to the player's velocity. Only returned once.</summary>
    public bool TakeFresh(out Vector3 delta)
    {
        delta = _fresh;
        bool any = _isFresh;
        _fresh = Vector3.Zero;
        _isFresh = false;
        return any;
    }

    /// <summary>
    /// The server's state after command <paramref name="ackedSeq"/> has arrived. Call this before the movement is
    /// worked out again from it. <paramref name="newest"/> is the client's newest command.
    /// </summary>
    public void OnServer(OwnerWeaponState state, uint ackedSeq, uint newest)
    {
        for (int i = 0; i < state.PushCount; i++)
        {
            (ushort tag, int index, int repeat) = state.PushAt(i);
            uint seq = ShotTag.Resolve(tag, newest);
            if (seq == 0 || IsListed(seq, index, repeat))
                continue;
            int found = Find(seq, index);
            _listed[_nextListed] = (seq, index, repeat, found >= 0);
            _nextListed = (_nextListed + 1) % ListedCapacity;
            if (found < 0)
                continue;
            _pushes.RemoveAt(found);
            ConfirmedCount++;
        }

        double? acked = _shots.TimeOf(ackedSeq);
        for (int i = _pushes.Count - 1; i >= 0; i--)
            if (_pushes[i].After <= ackedSeq && (acked is not { } time || time - _pushes[i].Time > Grace))
            {
                _pushes.RemoveAt(i);
                TakenBackCount++;
            }
    }

    /// <summary>Add the pushes the server had not come to yet to its state after <paramref name="ackedSeq"/>.</summary>
    public void Begin(ref PredictedState state, uint ackedSeq)
    {
        foreach (Push push in _pushes)
            if (push.After <= ackedSeq)
                Apply(ref state, push.Delta);
    }

    /// <summary>Add the pushes that followed command <paramref name="seq"/>, which has just moved the player.</summary>
    public void After(ref PredictedState state, uint seq)
    {
        foreach (Push push in _pushes)
            if (push.After == seq)
                Apply(ref state, push.Delta);
    }

    /// <summary>What a push does to a player (the end of <c>DamageSystem.ApplyKnockback</c>).</summary>
    public static void Apply(ref PredictedState state, Vector3 delta)
    {
        state.Velocity += delta;
        state.OnGround = false;
    }

    private bool IsListed(uint seq, int index, int repeat)
    {
        foreach (var entry in _listed)
            if (entry.Seq == seq && entry.Index == index && entry.Repeat == repeat)
                return true;
        return false;
    }

    /// <summary>
    /// The first push of this projectile, or of the nearest shot's: the server may have fired it on another command.
    /// </summary>
    private int Find(uint seq, int index)
    {
        int found = -1;
        double nearest = PredictedShotLedger.PairWindow;
        for (int i = 0; i < _pushes.Count; i++)
            if (_pushes[i].Index == index && DistanceInTime(seq, _pushes[i].Seq, _pushes[i].Fired) is var distance
                && (found < 0 ? distance <= nearest : distance < nearest))
                (found, nearest) = (i, distance);
        return found;
    }

    private double DistanceInTime(uint seq, uint own, double fired)
        => seq == own ? -1 : _shots.TimeOf(seq) is { } time ? System.Math.Abs(time - fired) : double.MaxValue;
}

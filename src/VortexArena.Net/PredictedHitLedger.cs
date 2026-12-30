using System;
using System.Collections.Generic;
using System.Numerics;

namespace VortexArena.Net;

/// <summary>
/// Turns the client's own predicted hits and the server's later answer into one stream of feedback, so that a hit
/// is heard and seen once (planning/specs/predicted-weapons.md, section 5.2).
///
/// <para><b>Sound and crosshair.</b> The server reports a running total of the damage the player has dealt, and the
/// time of their last hit and kill. The client's hit sound plays when that total grows. This class hands it the
/// same numbers with the predicted damage already added: the total grows at the moment of the shot, and when the
/// server's own total catches up with it nothing grows a second time. Damage the client did not predict still makes
/// it grow when the server reports it. Without predictions the numbers are exactly the server's.</para>
///
/// <para><b>Damage numbers.</b> Every predicted hit puts a number on the screen, listed in <see cref="Numbers"/>.
/// The server's number for the same hit replaces the amount (<see cref="Confirm"/>). A number the server never
/// confirms is taken back.</para>
/// </summary>
public sealed class PredictedHitLedger
{
    /// <summary>What to do with a predicted damage number.</summary>
    public enum NumberChange
    {
        /// <summary>Show it, or add the amount to it when it is there already (the pellets of one shot).</summary>
        Add,
        /// <summary>The server did not agree: fade it out quietly.</summary>
        TakeBack,
    }

    /// <summary>One change to the predicted damage numbers. <see cref="Position"/> is the target's, in map units.</summary>
    public readonly record struct Number(NumberChange Change, int Id, int Target, int Weapon, float Amount, Vector3 Position);

    private const int HitCount = 64;
    /// <summary>
    /// How long after its command was answered a number waits for the server's. The server's comes as a reliable
    /// message, which takes longer than a snapshot when the network loses it the first time.
    /// </summary>
    private const double NumberWait = 0.4;
    /// <summary>How far a predicted hit moves the hit time on. Any change will do: the sound only looks for one.</summary>
    private const float HitTimeStep = 1f / 64f;
    /// <summary>How far a predicted kill moves the kill time on, which has to be more than the sound's repeat limit.</summary>
    private const float KillTimeStep = 1f;

    private sealed class Hit
    {
        public int Id;          // 0 = unused
        public uint Seq;
        public double Time;
        public int Target;
        public int Weapon;
        public float Damage;
        public float Unpaid;    // the part of Damage the server's total has not caught up with
        public float Latest;    // the part of Damage that was done at LatestTime
        public double LatestTime;
        public bool Numbered;   // its damage number is waiting for the server's
    }

    private readonly Hit[] _hits = new Hit[HitCount];
    private int _next;
    private int _lastId;
    private readonly List<(double Time, int Target)> _kills = new(); // predicted, and the server has not answered yet

    private bool _seeded;
    private double _ackedTime = double.NegativeInfinity;
    private float _hitTime, _total, _typeHitTime, _killTime;     // the server's last word
    private float _hitTimeAhead, _totalAhead, _killTimeAhead;    // what the predictions add to it

    public PredictedHitLedger()
    {
        for (int i = 0; i < _hits.Length; i++)
            _hits[i] = new Hit();
    }

    /// <summary>The server has reported at least once, so the values below mean something.</summary>
    public bool Seeded => _seeded;

    /// <summary>The feedback values with the predictions added; see <see cref="HitSoundLogic"/> for their use.</summary>
    public float HitTime => _hitTime + _hitTimeAhead;
    public float DamageTotal => _total + _totalAhead;
    public float TypeHitTime => _typeHitTime;
    public float KillTime => _killTime + _killTimeAhead;

    /// <summary>Changes to the damage numbers, oldest first. The screen's side takes them and clears the list.</summary>
    public List<Number> Numbers { get; } = new();

    /// <summary>Counts for the trace: hits predicted, numbers the server confirmed, and numbers it did not.</summary>
    public int PredictedCount { get; private set; }
    public int ConfirmedCount { get; private set; }
    public int TakenBackCount { get; private set; }

    /// <summary>
    /// The client's shot of command <paramref name="seq"/> hit someone. <paramref name="damage"/> is what the hit
    /// sound counts, 0 for none; <paramref name="number"/> what the damage number shows, 0 for none.
    /// </summary>
    public void Add(uint seq, double time, int target, int weapon, float damage, float number, Vector3 position)
    {
        if (seq == 0)
            return;
        Hit? hit = Find(seq, target, weapon);
        if (hit is null)
        {
            hit = _hits[_next];
            _next = (_next + 1) % HitCount;
            Close(hit);
            hit.Id = ++_lastId;
            hit.Seq = seq;
            hit.Time = time;
            hit.Target = target;
            hit.Weapon = weapon;
            hit.Damage = 0f;
            hit.Latest = 0f;
            PredictedCount++;
        }
        hit.Damage += MathF.Max(damage, number);
        if (damage > 0f)
        {
            hit.Latest = hit.LatestTime == time ? hit.Latest + damage : damage;
            hit.LatestTime = time;
            hit.Unpaid += damage;
            _totalAhead += damage;
            _hitTimeAhead += HitTimeStep;
        }
        if (number > 0f)
        {
            hit.Numbered = true;
            Numbers.Add(new Number(NumberChange.Add, hit.Id, target, weapon, number, position));
        }
    }

    /// <summary>
    /// The shot of command <paramref name="seq"/> is predicted to kill. As on the server, the kill sound plays
    /// instead of the sound of what the shot hit at that moment. What it hit earlier has been heard and stays.
    /// </summary>
    public void AddKill(uint seq, double time, int target)
    {
        foreach (Hit hit in _hits)
            if (hit.Id != 0 && hit.Seq == seq && hit.LatestTime == time)
            {
                float unheard = MathF.Min(hit.Latest, hit.Unpaid);
                _totalAhead -= unheard;
                hit.Unpaid -= unheard;
                hit.Latest = 0f;
            }
        _kills.Add((time, target));
        _killTimeAhead += KillTimeStep;
    }

    /// <summary>Whether <paramref name="target"/> is dead as far as the client knows, but the server has not said so yet.</summary>
    public bool IsKilled(int target)
    {
        foreach (var kill in _kills)
            if (kill.Target == target)
                return true;
        return false;
    }

    /// <summary>The predicted damage to <paramref name="target"/> that the last snapshot does not include yet.</summary>
    public float Unanswered(int target)
    {
        float sum = 0f;
        foreach (Hit hit in _hits)
            if (hit.Id != 0 && hit.Target == target && hit.Time > _ackedTime)
                sum += hit.Damage;
        return sum;
    }

    /// <summary>
    /// The server's feedback values after it ran command <paramref name="ackedSeq"/>. <paramref name="ackedTime"/>
    /// is when the client ran that command, or null when it did not predict it.
    /// </summary>
    public void OnServer(uint ackedSeq, double? ackedTime, float hitTime, float total, float typeHitTime, float killTime)
    {
        if (!_seeded || total < _total || killTime < _killTime || hitTime < _hitTime)
        {
            // The first report, or the numbers started over. What was predicted before has nothing to compare with.
            Forget();
            _seeded = true;
        }
        else
        {
            if (total > _total)
                Pay(total - _total, ackedSeq, ackedTime);
            if (killTime > _killTime)
                Killed(killTime - _killTime, ackedSeq, ackedTime);
        }
        _hitTime = hitTime;
        _total = total;
        _typeHitTime = typeHitTime;
        _killTime = killTime;
        _ackedTime = ackedTime ?? _ackedTime;

        foreach (Hit hit in _hits)
        {
            if (hit.Id == 0)
                continue;
            if (ackedTime is { } time ? hit.Time + PredictedShotLedger.PairWindow < time : hit.Seq <= ackedSeq)
                hit.Unpaid = 0f;
            if (ackedTime is { } at ? hit.Time + NumberWait < at : hit.Seq <= ackedSeq)
                Close(hit);
        }
        if (ackedTime is { } now)
            _kills.RemoveAll(kill => kill.Time + PredictedShotLedger.PairWindow < now);
    }

    /// <summary>
    /// The server shows a damage number for command <paramref name="seq"/>, which the client ran at
    /// <paramref name="time"/> (null = unknown). Returns the id of the predicted number it replaces, or 0.
    /// </summary>
    public int Confirm(uint seq, double? time, int target, int weapon)
    {
        Hit? found = null;
        double distance = PredictedShotLedger.PairWindow;
        if (seq != 0)
            foreach (Hit hit in _hits)
            {
                if (hit.Id == 0 || !hit.Numbered || hit.Target != target || hit.Weapon != weapon)
                    continue;
                if (hit.Seq == seq)
                {
                    found = hit;
                    break;
                }
                if (time is { } at && System.Math.Abs(hit.Time - at) is var apart && apart <= distance)
                {
                    found = hit;
                    distance = apart;
                }
            }
        if (found is null)
            return 0;
        found.Numbered = false;
        ConfirmedCount++;
        return found.Id;
    }

    /// <summary>Forget everything: another connection, or the player stopped playing.</summary>
    public void Clear()
    {
        Forget();
        _seeded = false;
        _ackedTime = double.NegativeInfinity;
    }

    private void Forget()
    {
        foreach (Hit hit in _hits)
            Close(hit);
        _kills.Clear();
        _totalAhead = _hitTimeAhead = _killTimeAhead = 0f;
    }

    /// <summary>The server's total grew. Set that off against the predicted hits it can stand for, oldest first.</summary>
    private void Pay(float grown, uint ackedSeq, double? ackedTime)
    {
        float paid = 0f;
        for (int i = 0; i < HitCount && paid < grown; i++)
        {
            Hit hit = _hits[(_next + i) % HitCount];
            if (hit.Id == 0 || hit.Unpaid <= 0f || !Due(hit.Seq, hit.Time, ackedSeq, ackedTime, PredictedShotLedger.PairWindow))
                continue;
            float part = MathF.Min(hit.Unpaid, grown - paid);
            hit.Unpaid -= part;
            paid += part;
        }
        // The rest is a hit of its own only when it is the larger part, for example a rocket that landed in the
        // same moment. A few more pellets than predicted, or the server rounding up, is still the same hit.
        float rest = grown - paid;
        _totalAhead -= paid > 0f && rest <= paid ? grown : paid;
    }

    private void Killed(float later, uint ackedSeq, double? ackedTime)
    {
        // The killing blow is not in the server's total, so the hits up to it must not be set off against later ones.
        foreach (Hit hit in _hits)
            if (hit.Id != 0 && Due(hit.Seq, hit.Time, ackedSeq, ackedTime, 0.0))
                hit.Unpaid = 0f;

        double until = (ackedTime ?? double.PositiveInfinity) + PredictedShotLedger.PairWindow;
        if (_kills.RemoveAll(kill => kill.Time <= until) > 0)
            _killTimeAhead -= later; // it sounded already
    }

    private static bool Due(uint seq, double time, uint ackedSeq, double? ackedTime, double window)
        => ackedTime is { } acked ? time <= acked + window : seq <= ackedSeq;

    private void Close(Hit hit)
    {
        if (hit.Id == 0)
            return;
        if (hit.Numbered)
        {
            TakenBackCount++;
            Numbers.Add(new Number(NumberChange.TakeBack, hit.Id, hit.Target, hit.Weapon, 0f, default));
        }
        hit.Id = 0;
        hit.Unpaid = 0f;
        hit.Numbered = false;
    }

    private Hit? Find(uint seq, int target, int weapon)
    {
        foreach (Hit hit in _hits)
            if (hit.Id != 0 && hit.Seq == seq && hit.Target == target && hit.Weapon == weapon)
                return hit;
        return null;
    }
}

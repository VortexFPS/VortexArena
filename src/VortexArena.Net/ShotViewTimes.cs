using System.Collections.Generic;

namespace VortexArena.Net;

/// <summary>
/// One player's record of when their recent commands arrived and at which server time they were drawing the
/// other players (planning/specs/predicted-weapons.md, section 7). The server asks it how far to rewind the
/// world for a shot.
///
/// <para>The server's own estimate covers the round trip but not the time between the newest snapshot and the
/// moment being drawn, nor that a command may have waited for the next datagram. The player's report fills
/// that in. It only counts while it stays close to the estimate, so it cannot be used to pick a moment.</para>
/// </summary>
public sealed class ShotViewTimes
{
    /// <summary>The most that measured jitter may widen the default limit. The player's connection feeds the measurement.</summary>
    public const float MaxJitter = 0.03f;

    /// <summary>Rounding in the measurements, so that a report exactly on the limit is not refused.</summary>
    private const float Slack = 0.001f;

    /// <summary>How long a report stands in for the ones missing after the fire button was let go.</summary>
    private const float OffsetMemory = 1f;

    /// <summary>
    /// The longest a command may have waited for its datagram. The client sends one at least this often, unless
    /// the player sets a very low send rate or the connection loses several in a row; their shots are then judged
    /// from the server's own estimate.
    /// </summary>
    public const float MaxAge = 0.1f;

    private const int Capacity = 128;

    private struct Entry
    {
        public uint Seq;
        public float Received, Age, ViewTime;
    }

    private readonly Entry[] _entries = new Entry[Capacity];
    private float _offset;
    private float _offsetUntil = float.NegativeInfinity;
    private float _lastArrival = float.NegativeInfinity;

    /// <summary>
    /// Remember the commands of a datagram that the server has not had before, oldest first. The newest was made
    /// as the datagram left and each one before it is older by the time those after it cover. That time is only
    /// what the client says, so it counts no further than to the datagram before: a command made earlier would
    /// have been in that one.
    /// </summary>
    /// <param name="fresh">The commands, their time steps already held to what the server accepts.</param>
    /// <param name="received">The server time the datagram arrived.</param>
    /// <param name="tick">The length of a server tick, the grain of <paramref name="received"/>.</param>
    public void Record(List<InputCommand> fresh, float received, float tick)
    {
        float oldest = System.Math.Clamp(received - _lastArrival + tick, 0f, MaxAge), age = 0f;
        _lastArrival = received;
        for (int i = fresh.Count - 1; i >= 0; i--)
        {
            Record(fresh[i].Seq, received, System.MathF.Min(age, oldest), fresh[i].ViewTime);
            age += fresh[i].DeltaTime;
        }
    }

    /// <summary>
    /// Remember command <paramref name="seq"/>. <paramref name="received"/> is the server time it arrived,
    /// <paramref name="age"/> how long before its datagram left it was made, and <paramref name="viewTime"/> the
    /// player's report, 0 for none.
    /// </summary>
    public void Record(uint seq, float received, float age, float viewTime)
        => _entries[seq % Capacity] = new Entry { Seq = seq, Received = received, Age = age, ViewTime = viewTime };

    /// <summary>
    /// The time to sample the antilag history at for a shot fired in command <paramref name="seq"/>.
    /// </summary>
    /// <param name="now">The server time.</param>
    /// <param name="roundTrip">The measured round trip, in seconds.</param>
    /// <param name="jitter">The mean deviation of the round trip, in seconds.</param>
    /// <param name="snapshotInterval">The time between two snapshots.</param>
    /// <param name="recordShift">How far <see cref="LagCompensation.RecordTime"/> moves a sample's time.</param>
    /// <param name="limit"><c>sv_antilag_viewtime_max</c>: 0 ignores the report, below 0 is the automatic limit.</param>
    public float Resolve(uint seq, float now, float roundTrip, float jitter, float snapshotInterval,
        float recordShift, float limit)
    {
        float own = LagCompensation.ComputeTakebackTime(now, roundTrip, 0f);
        Entry entry = _entries[seq % Capacity];
        if (limit == 0f || entry.Seq != seq || seq == 0)
            return own;

        float estimate = entry.Received - roundTrip - entry.Age;
        float viewTime = entry.ViewTime;
        bool reported = viewTime > 0f;
        if (!reported)
        {
            if (now > _offsetUntil)
                return own;
            viewTime = estimate + _offset;
        }
        float allowed = (limit < 0f ? snapshotInterval + System.MathF.Min(jitter, MaxJitter) : limit) + Slack;
        // Written so that a report that is not a number is refused too.
        if (!(System.MathF.Abs(viewTime - estimate) <= allowed))
            return own;
        if (reported)
        {
            _offset = viewTime - estimate;
            _offsetUntil = now + OffsetMemory;
        }
        return System.Math.Clamp(viewTime + recordShift, now - LagCompensation.MaxDelay, now);
    }
}

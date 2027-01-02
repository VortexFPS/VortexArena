using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;

namespace VortexArena.Common.Framework
{
    public partial class Entity
    {
        /// <summary>
        /// This player's weapon clock in seconds: the sum of the time their processed input commands covered.
        /// The server and the client that predicts its own weapons add up the same command lengths, so both
        /// reach the same value for the same command, which a server tick counter cannot offer. A double, and
        /// sent as one, because the two sides must agree to the last bit after thousands of small additions.
        /// Only read through <see cref="WeaponTime"/>, and only while <see cref="HasWeaponClock"/> is set.
        /// </summary>
        public double WeaponClock;

        /// <summary>
        /// Whether <see cref="WeaponClock"/> drives this actor's weapons. False for bots, turrets, tests and
        /// players whose weapons run once per server tick: their weapon time is the simulation time.
        /// </summary>
        public bool HasWeaponClock;

        /// <summary>
        /// Length in seconds of the weapon step now running: the command's, less any time the clock covers for
        /// the second time after it was set back.
        /// </summary>
        public float WeaponFrameDt;

        /// <summary>
        /// The furthest <see cref="WeaponClock"/> has been, on the server. Time below it has been counted in a
        /// <see cref="WeaponFrameDt"/> already.
        /// </summary>
        public double WeaponClockPeak;
    }
}

namespace VortexArena.Common.Gameplay
{
    using VortexArena.Common.Framework;

    /// <summary>
    /// The clock behind every per-slot weapon timer: refire, animation, reload, switch, burst spacing and charge.
    ///
    /// <para>A shot is gated by how much time the player's own input covered, not by when the packets carrying
    /// it reached the server. That is what lets a client run the same gate ahead of the server and get the same
    /// answer. Projectile lifetimes, effects and everything else that lives in the world stay on
    /// <c>Api.Clock</c>.</para>
    /// </summary>
    public static class WeaponTime
    {
        /// <summary>
        /// How far a player's weapon clock may run ahead of the server's time (<see cref="Advance"/>). A player whose computer counts
        /// time too fast, by accident or on purpose, gains this much once and nothing after it.
        /// </summary>
        public const double MaxLead = 0.25;

        /// <summary>
        /// Where a clock that ran past <see cref="MaxLead"/> is put. A clock left right at the limit would be cut,
        /// and the client corrected, with nearly every packet.
        /// </summary>
        public const double LeadAfterCut = 0.15;

        /// <summary>
        /// How far a weapon clock may fall behind before it is set to the server's time. Commands lost for good,
        /// time spent dead and the countdown before a match all leave it behind. It is moved all the way, since a
        /// clock held at the edge would be moved again by every hiccup, and the client corrected each time.
        /// </summary>
        public const double MaxLag = 0.5;

        /// <summary>The time to compare with, or add to, one of <paramref name="actor"/>'s weapon timers.</summary>
        public static float Now(Entity actor)
            => actor.HasWeaponClock ? (float)actor.WeaponClock
             : Api.Services is null ? 0f : Api.Clock.Time;

        /// <summary>The length of the weapon step now running (QC <c>weapon_frametime</c>).</summary>
        public static float Frame(Entity actor)
            => actor.HasWeaponClock ? actor.WeaponFrameDt : WeaponFireDriver.WeaponFrameTime();

        /// <summary>
        /// Add one command's length to <paramref name="actor"/>'s weapon clock. The server passes its own time,
        /// which bounds the result on both sides; the client passes null and takes corrections from the server.
        /// That time must include what an overloaded server left out of its world
        /// (<c>GameWorld.ClientTime</c>): the clients lived through it, so without it every one of them would seem
        /// to count too fast and would be corrected again and again.
        /// What a weapon does over time (<see cref="Frame"/>: charging, a swing) is bounded with it, or a client
        /// could send any number of commands and have them all count.
        /// </summary>
        public static void Advance(Entity actor, float dt, double? serverTime)
        {
            if (!actor.HasWeaponClock)
            {
                actor.HasWeaponClock = true;
                double world = Api.Services is null ? 0.0 : Api.Clock.Time;
                actor.WeaponClock = serverTime ?? world;
                if (Api.Services is not null)
                    MoveTimers(actor, actor.WeaponClock - world);
            }
            double before = actor.WeaponClock, clock = before + dt;
            if (serverTime is { } now)
            {
                double peak = actor.WeaponClockPeak;
                if (before < peak && peak < now + 2 * MaxLead) // further ahead: the server's time began anew
                    dt = System.Math.Clamp((float)(clock - peak), 0f, dt);
                else
                    peak = before;
                actor.WeaponClockPeak = System.Math.Max(peak, clock);
                clock = clock < now - MaxLag ? now : clock > now + MaxLead ? now + LeadAfterCut : clock;
            }
            actor.WeaponClock = clock;
            actor.WeaponFrameDt = dt;
        }

        /// <summary>Put <paramref name="actor"/>'s weapons back on the simulation clock.</summary>
        public static void Release(Entity actor)
        {
            if (actor.HasWeaponClock && Api.Services is not null)
                MoveTimers(actor, Api.Clock.Time - actor.WeaponClock);
            actor.HasWeaponClock = false;
            actor.WeaponFrameDt = 0f;
        }

        /// <summary>
        /// Move the running timers to another clock. On a server that has left time out, the weapon clock can be far
        /// ahead of the world's, and a refire left on the wrong one would block the weapon for that long.
        /// </summary>
        private static void MoveTimers(Entity actor, double by)
        {
            if (by == 0.0)
                return;
            float d = (float)by;
            actor.ForEachWeaponSlot(st =>
            {
                Move(ref st.AttackFinished);
                foreach (ref float stowed in System.MemoryExtensions.AsSpan(st.StowedAttackFinished))
                    Move(ref stowed);
                Move(ref st.WeaponNextThink);
                Move(ref st.ElectroSecondaryTime);
                Move(ref st.ShotgunPrimaryTime);
                Move(ref st.HagarLoadStep);
                Move(ref st.JumpInterval);
                Move(ref st.JumpInterval2);
                Move(ref st.VortexChargeRotTime);
                Move(ref st.SpreadUpdateTime);
                Move(ref st.PrevDryFire);
            });
            Move(ref actor.VortexChargepoolPauseRegenFinished);

            void Move(ref float timer)
            {
                if (timer != 0f) // 0 is a timer that never ran
                    timer += d;
            }
        }
    }

    /// <summary>
    /// Names the step a weapon slot has scheduled, so the state can be sent and taken up on another machine. A
    /// delegate cannot be sent; this can, and <see cref="Weapon.ResolveThink"/> turns it back into the delegate.
    /// Values from <see cref="WeaponFirst"/> on belong to the weapon in the slot.
    /// </summary>
    public static class WeaponThinkTag
    {
        /// <summary>Nothing scheduled, or a step of a weapon that cannot be predicted yet.</summary>
        public const byte None = 0;
        /// <summary>The firing animation is over: InUse becomes Ready.</summary>
        public const byte FireDone = 1;
        /// <summary>The raise is over: the slot becomes Ready.</summary>
        public const byte RaiseDone = 2;
        /// <summary>The drop is over: the slot becomes Clear and the next weapon can be raised.</summary>
        public const byte DropDone = 3;
        /// <summary>The reload is over: the clip is filled.</summary>
        public const byte ReloadDone = 4;
        /// <summary>The first value a weapon may use for its own steps.</summary>
        public const byte WeaponFirst = 10;
    }
}

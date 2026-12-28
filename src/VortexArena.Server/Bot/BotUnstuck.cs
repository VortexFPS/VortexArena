using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Server.Bot.Neural;

namespace VortexArena.Server.Bot;

/// <summary>A failed pass leases one bounded probe. No bot waits on a peer across frames.</summary>
public sealed class BotUnstuck(BotBrain brain)
{
    public const float SearchRadius = 1000f;
    private float _expires;
    public bool IsStuck => _expires != 0f && _expires > Api.Clock.Time;
    private int _cursor;

    public void NoteRatingProducedNothing()
    {
        brain.ForceGoalRating();
        _expires = Cvars.Bool("bot_wander_enable") ? Api.Clock.Time + 0.5f : 0f;
    }

    public void Clear() => _expires = 0f;

    public bool Think(Player bot, WaypointNetwork? net, BotNavigation nav)
    {
        if (!IsStuck) return false;
        Clear();
        brain.ForceGoalRating();
        if (!Cvars.Bool("bot_wander_enable") || nav.HasGoal) return false;
        if (brain.TryRecoveryGoal()) return true;
        if (net is null || net.Count == 0 || !brain.TryOwnUnstuckQueue()) return false;
        try
        {
            var travel = brain.Neural?.Field is { } field
                ? NavDistanceField.TravelCosts.Begin(field, bot.Origin, !bot.OnGround, brain.Neural.Features) : null;
            for (int i = 0; i < net.Count; ++i)
            {
                _cursor %= net.Count;
                Waypoint wp = net.Nodes[_cursor++];
                Vector3 point = wp.Center;
                float d = Vector3.DistanceSquared(bot.Origin, point);
                if (d < 64 * 64 || d > SearchRadius * SearchRadius || brain.IsRejected(null, point)) continue;
                if (travel != null && travel.Distance(point, SearchRadius) >= NavDistanceField.Unreachable) continue;
                if (!BotTracewalk.CanWalk(bot.Origin, point, nav.Mins, nav.Maxs,
                        maxWalkDistance: SearchRadius, consumeTickBudget: false)) return false;
                nav.SetDestination(point, null);
                return true;
            }
            return false;
        }
        finally { brain.ReleaseUnstuckQueue(); }
    }
}

using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;

namespace VortexArena.Server.Bot;

/// <summary>
/// Per-bot Duel (1v1) and Arena item-timing + stack-aware map-control tracker.
/// Zero heap allocations on the hot path (fixed 16-slot major-item table owned by <see cref="BotBrain"/>).
/// Controlled by the Tactics axis (<see cref="BotTacticsGrade"/>: Low / Medium / High):
/// <list type="bullet">
///   <item><b>Low:</b> Reactive only — does not time taken items or adapt engagement to stack differential.</item>
///   <item><b>Medium:</b> Coarser respawn timing (2.5 s lead, ±2.5 s jitter) on major pickups observed directly.</item>
///   <item><b>High:</b> Precision timing (±0.4 s) for both self and heard/observed enemy pickups of Mega Health,
///     Mega/Big Armor, and Powerups, early pre-positioning (travel time + 5.0 s), and stack-aware Duel engagement
///     (rebuild stack when low/trailing; press advantage when stacked).</item>
/// </list>
/// </summary>
public sealed class BotDuelTactics
{
    public const int MaxTrackedMajors = 16;

    private struct TrackedMajor
    {
        public Entity? Item;
        public Vector3 Origin;
        public bool LastAvailable;
        public float EstimatedRespawnTime;
        public float JitterOffset;
        public bool KnownTaken;
    }

    private readonly TrackedMajor[] _slots = new TrackedMajor[MaxTrackedMajors];
    private int _count;

    /// <summary>True for high-value map-control items worth timing in Duel/DM (Mega Health, Big/Mega Armor, Powerups).</summary>
    public static bool IsMajorControlItem(Entity item)
    {
        if (item.IsFreed || item.Owner is not null || item.ItemIsLoot)
            return false;
        if (item.GetResource(ResourceType.Health) >= 50f || item.GetResource(ResourceType.Armor) >= 50f)
            return true;
        string name = string.IsNullOrEmpty(item.NetName) ? item.ClassName : item.NetName;
        return name.Contains("powerup", StringComparison.OrdinalIgnoreCase)
            || name.Contains("strength", StringComparison.OrdinalIgnoreCase)
            || name.Contains("shield", StringComparison.OrdinalIgnoreCase)
            || name.Contains("invincible", StringComparison.OrdinalIgnoreCase)
            || name.Contains("mega", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for top-tier Duel control items (Mega Health 100, Mega Armor 100, Powerups).</summary>
    public static bool IsTierOneMajor(Entity item)
    {
        if (item.GetResource(ResourceType.Health) >= 100f || item.GetResource(ResourceType.Armor) >= 100f)
            return true;
        string name = string.IsNullOrEmpty(item.NetName) ? item.ClassName : item.NetName;
        return name.Contains("powerup", StringComparison.OrdinalIgnoreCase)
            || name.Contains("strength", StringComparison.OrdinalIgnoreCase)
            || name.Contains("shield", StringComparison.OrdinalIgnoreCase)
            || name.Contains("invincible", StringComparison.OrdinalIgnoreCase)
            || name.Contains("mega", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reset tracked item timers (e.g. map restart or bot reset).</summary>
    public void Clear()
    {
        Array.Clear(_slots, 0, _count);
        _count = 0;
    }

    /// <summary>
    /// Observe a major item during goal-rating and update its tracked respawn timer when taken.
    /// Zero allocations.
    /// </summary>
    public void ObserveMajorItem(BotBrain brain, Entity item, in BotTacticsTuning tactics, float now)
    {
        if (!tactics.DuelItemTiming || !IsMajorControlItem(item))
            return;

        int idx = FindOrAllocateSlot(item);
        if (idx < 0)
            return;

        ref TrackedMajor slot = ref _slots[idx];
        Vector3 pos = (item.AbsMin != item.AbsMax) ? (item.AbsMin + item.AbsMax) * 0.5f : item.Origin;
        slot.Origin = pos;

        bool available = item.Solid != Solid.Not;
        if (available)
        {
            slot.LastAvailable = true;
            slot.KnownTaken = false;
            slot.EstimatedRespawnTime = 0f;
            return;
        }

        // Item is currently taken (Solid.Not).
        bool canObserve = tactics.DuelHearEnemyPickups;
        if (!canObserve)
        {
            // Medium tactics: only know timers for pickups we were reasonably close to when taken.
            float distSq = Vector3.DistanceSquared(brain.Bot.Origin, pos);
            canObserve = slot.KnownTaken || distSq <= 900f * 900f;
        }

        if (!canObserve)
        {
            slot.LastAvailable = false;
            return;
        }

        float exactRespawn = item.ScheduledRespawnTime > now
            ? item.ScheduledRespawnTime
            : (slot.LastAvailable ? now + MathF.Max(item.RespawnTime > 0f ? item.RespawnTime : 30f, 15f) : slot.EstimatedRespawnTime);

        if (exactRespawn > now && (!slot.KnownTaken || MathF.Abs(exactRespawn - (slot.EstimatedRespawnTime - slot.JitterOffset)) > 1.0f))
        {
            float jitter = tactics.DuelTimerJitterSec > 0f
                ? ((brain.NextRandom() * 2f) - 1f) * tactics.DuelTimerJitterSec
                : 0f;
            slot.JitterOffset = jitter;
            slot.EstimatedRespawnTime = exactRespawn + jitter;
            slot.KnownTaken = true;
        }

        slot.LastAvailable = false;
    }

    /// <summary>
    /// Query whether this bot knows an active respawn estimate for a taken major item.
    /// </summary>
    public bool TryGetEstimatedRespawn(Entity item, float now, in BotTacticsTuning tactics, out float estRespawnTime)
    {
        estRespawnTime = 0f;
        if (!tactics.DuelItemTiming)
            return false;

        for (int i = 0; i < _count; i++)
        {
            if (ReferenceEquals(_slots[i].Item, item))
            {
                if (_slots[i].KnownTaken && _slots[i].EstimatedRespawnTime > now - 1.5f)
                {
                    estRespawnTime = MathF.Max(now, _slots[i].EstimatedRespawnTime);
                    return true;
                }
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Compute Duel stack-aware goal weighting factors for High tactics:
    /// when low on health+armor or significantly behind the opponent, prioritize rebuilding stack over chasing;
    /// when heavily stacked or significantly ahead, press the advantage and punish the opponent.
    /// </summary>
    public static void ComputeStackFactors(
        BotBrain brain, in BotTacticsTuning tactics, out float itemScale, out float enemyScale)
    {
        itemScale = 1f;
        enemyScale = 1f;
        if (!tactics.DuelStackAwareEngagement)
            return;

        bool isDuel = brain.GameType is Duel
            || string.Equals(brain.GameTypeNetName, "duel", StringComparison.OrdinalIgnoreCase);
        if (!isDuel)
            return;

        Player bot = brain.Bot;
        float myStack = MathF.Max(0f, bot.Health) + MathF.Max(0f, bot.GetResource(ResourceType.Armor));

        float enemyStack = 100f;
        bool sawEnemy = false;
        foreach (Player p in brain.Players())
        {
            if (ReferenceEquals(p, bot) || p.IsDead || p.IsFreed)
                continue;
            if (!BotBrain.ShouldAttack(bot, p))
                continue;
            enemyStack = MathF.Max(0f, p.Health) + MathF.Max(0f, p.GetResource(ResourceType.Armor));
            sawEnemy = true;
            break;
        }

        if (myStack < 95f || (sawEnemy && myStack + 40f < enemyStack))
        {
            // Out of control / weak stack: strongly prefer health, armor, and major items over dry chasing.
            itemScale = 1.65f;
            enemyScale = 0.45f;
        }
        else if (myStack >= 165f || (sawEnemy && myStack >= enemyStack + 45f))
        {
            // In control / strong stack: press the opponent aggressively while still timing/denying majors.
            itemScale = 1.15f;
            enemyScale = 1.55f;
        }
        else
        {
            itemScale = 1.15f;
            enemyScale = 1.00f;
        }
    }

    private int FindOrAllocateSlot(Entity item)
    {
        int freeIdx = -1;
        for (int i = 0; i < _count; i++)
        {
            if (ReferenceEquals(_slots[i].Item, item))
                return i;
            if (freeIdx < 0 && (_slots[i].Item is null || _slots[i].Item!.IsFreed))
                freeIdx = i;
        }
        if (freeIdx >= 0)
        {
            _slots[freeIdx] = new TrackedMajor { Item = item, LastAvailable = item.Solid != Solid.Not };
            return freeIdx;
        }
        if (_count < MaxTrackedMajors)
        {
            int idx = _count++;
            _slots[idx] = new TrackedMajor { Item = item, LastAvailable = item.Solid != Solid.Not };
            return idx;
        }
        return -1;
    }
}

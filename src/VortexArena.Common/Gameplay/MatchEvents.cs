using System;
using VortexArena.Common.Framework;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// A moment of a match worth finding again in a replay: a frag, a flag taken, a mega picked up. The numeric values
/// are recorded in demos (<c>DemoFrameType.MatchEvent</c>): append only, never renumber.
/// </summary>
public enum MatchEventKind : byte
{
    None = 0,
    /// <summary>Actor killed Other. Detail: the weapon net name ("" for a non-weapon kill).</summary>
    Frag = 1,
    /// <summary>Actor died with no killer to credit (suicide, world, fall). Detail: the death type.</summary>
    Death = 2,
    /// <summary>Actor killed Other, who carried an objective (flag, key, ball).</summary>
    CarrierKill = 3,
    /// <summary>Actor picked up an item that matters (mega health/armor, a powerup, a superweapon, a buff). Detail
    /// names it: see <see cref="MatchEvents.ItemDetail"/>.</summary>
    Item = 4,
    // 5 is unused: a Freeze Tag freeze arrives through the kill path and is recorded as the Frag/Death it is.
    /// <summary>Freeze Tag: Actor was revived, by Other or by Detail ("nade", "fall", "auto").</summary>
    Revive = 6,
    /// <summary>Last Man Standing: Actor is out of lives.</summary>
    Eliminated = 7,
    /// <summary>Race/CTS: Actor finished a run. Detail: the time in seconds ("12.345").</summary>
    RaceFinish = 8,
    /// <summary>Race/CTS: Actor set a record. Detail: the time, then the position ("12.345 1").</summary>
    RaceRecord = 9,
    /// <summary>Actor took an objective (flag, key, ball) of team ObjectTeam.</summary>
    ObjectivePickup = 10,
    /// <summary>Actor lost or threw an objective (Actor null: it fell from no one).</summary>
    ObjectiveDrop = 11,
    /// <summary>An objective went home: returned by Actor, or by itself (Actor null).</summary>
    ObjectiveReturn = 12,
    /// <summary>Actor scored with an objective (flag capture, keys capture, goal). ObjectTeam: the scoring team.</summary>
    ObjectiveScore = 13,
    /// <summary>Actor took a control point (Domination, Onslaught) for their team.</summary>
    PointCaptured = 14,
    /// <summary>A point, generator or Assault objective of team ObjectTeam was destroyed (by Actor if known).</summary>
    PointDestroyed = 15,
    /// <summary>Nexball: an own goal, a fault, or the ball out of play. Detail says which.</summary>
    Foul = 16,
    /// <summary>A round ended. ObjectTeam: the winning team (0 = a tie or no team). Detail: "tied" for a tie.</summary>
    RoundEnd = 17,
    /// <summary>The match began (warmup over).</summary>
    MatchStart = 18,
    /// <summary>A player entered the game: Actor; ObjectTeam = the team joined (0 in FFA); Detail = "name", or
    /// "switch name" for a team change. The name is recorded because a leaver drops off the scoreboard.</summary>
    PlayerJoin = 19,
    /// <summary>A player (or bot) left the server: Actor (may be 0 once unmapped); ObjectTeam = their team; Detail = name.</summary>
    PlayerLeave = 20,
}

/// <summary>What an objective event is about. Recorded in demos: append only.</summary>
public enum ObjectiveType : byte
{
    None = 0,
    Flag = 1,
    Key = 2,
    Ball = 3,
    Point = 4,
    Generator = 5,
    /// <summary>An Assault objective (a breakable target).</summary>
    Target = 6,
}

/// <summary>One match moment, still in gameplay terms (entities, not net ids).</summary>
public readonly record struct MatchEvent(
    MatchEventKind Kind,
    Entity? Actor,
    Entity? Other = null,
    ObjectiveType Object = ObjectiveType.None,
    int ObjectTeam = 0,
    string Detail = "");

/// <summary>
/// Where gameplay reports match moments. Nothing listens unless a demo is recording (the server's demo sink
/// subscribes while it is attached), so a raise with no listener costs one null check and allocates nothing.
/// </summary>
public static class MatchEvents
{
    /// <summary>Raised on the gameplay thread, at the moment the event happens.</summary>
    public static event Action<MatchEvent>? Raised;

    /// <summary>True while anyone listens: lets a raise site skip building a detail string.</summary>
    public static bool Listening => Raised is not null;

    public static void Raise(in MatchEvent e) => Raised?.Invoke(e);

    public static void Raise(MatchEventKind kind, Entity? actor, Entity? other = null,
        ObjectiveType obj = ObjectiveType.None, int objectTeam = 0, string detail = "")
    {
        if (Raised is { } h)
            h(new MatchEvent(kind, actor, other, obj, objectTeam, detail));
    }

    /// <summary>The item detail names <see cref="MatchEventKind.Item"/> uses: "health_mega", "armor_mega",
    /// "strength", "shield", "superweapon:&lt;weapon&gt;", "buff:&lt;buff&gt;". Null for an item that is not an
    /// event (ordinary health, ammo, weapons).</summary>
    public static string? ItemDetail(string? classname) => classname switch
    {
        "item_health_mega" => "health_mega",
        // The same aliases the item timers use (ItemstimeMutator.TimedItemClasses).
        "item_armor_mega" or "item_armor_large" or "item_armor25" => "armor_mega",
        "item_strength" => "strength",
        "item_shield" or "item_invincible" => "shield",
        _ => null,
    };

    /// <summary>The detail for a world item: a named item above, else "superweapon:&lt;weapon&gt;" for an item
    /// that carries a superweapon, else null.</summary>
    public static string? ItemDetail(Entity item)
    {
        if (ItemDetail(item.ClassName) is { } d)
            return d;
        foreach (var w in item.OwnedWeaponSet.Weapons())
            if (w.IsSuperWeapon)
                return "superweapon:" + w.NetName;
        return null;
    }

    /// <summary>Report an item pickup if it is one worth finding again.</summary>
    public static void RaiseItem(Entity item, Entity toucher)
    {
        if (Raised is null || ItemDetail(item) is not { } d)
            return;
        Raise(MatchEventKind.Item, toucher, detail: d);
    }

    /// <summary>Report a death: a frag when another player (or a monster) was the killer, else a death.</summary>
    public static void RaiseDeath(Entity victim, Entity? attacker, string? deathType)
    {
        if (Raised is null)
            return;
        if (attacker is not null && !ReferenceEquals(attacker, victim) && (attacker is Player || attacker.ClassName == "monster"))
            Raise(MatchEventKind.Frag, attacker, victim,
                detail: Damage.DeathTypes.WeaponNetNameOf(deathType));
        else
            Raise(MatchEventKind.Death, victim, detail: Damage.DeathTypes.BaseOf(deathType));
    }
}

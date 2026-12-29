using System.Numerics;
using VortexArena.Server.Bot.Neural;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;

namespace VortexArena.Server.Bot;

/// <summary>
/// Per-gametype objective bot roles — the C# port of the havocbot_role_* / havocbot_goalrating_* objective
/// functions that live in each gametype's sv_*.qc (ctf/keyhunt/domination/onslaught/keepaway). Each role
/// rates the gametype's objective targets (the enemy flag, a dropped key, an unclaimed control point, the
/// enemy generator, the keepaway ball) alongside items and roam waypoints, then the brain routes to the best.
///
/// The objective <em>positions</em> come from two sources: the gametype singleton's own state (e.g. CTF's
/// <see cref="Ctf.Flags"/> for carriers/drops) and the spawned map-marker entities found by classname through
/// the (player-visible) entity table — control points (<c>dom_controlpoint</c>), generators
/// (<c>onslaught_generator</c>), flag bases (<c>item_flag_team*</c>) etc. A role with no resolvable objective
/// state gracefully falls back to <see cref="BotRoles.RoleGeneric"/> so the bot still plays.
/// </summary>
public static class BotObjectiveRoles
{
    // QC BOT_RATING_* (roles.qh) — objective goals weigh much higher than loose items.
    private const float RatingControlPoint = 10000f;
    private const float RatingBall = 8000f;
    // QC havocbot_goalrating_tkaball ratingscale_sameteam: chasing your OWN team's carrier rates lower (TKA only).
    private const float RatingBallSameTeam = 4000f;
    private const float RatingGenerator = 20000f;
    private const float RatingKey = 10000f;
    // QC havocbot_role_cts: navigation_routerating(this, it, 1000000, 5000) — the next race checkpoint dwarfs every
    // other goal (value 1000000, rangebias 5000) so a CTS bot single-mindedly runs the course start→finish.
    private const float RatingRaceCheckpoint = 1000000f;

    /// <summary>Scratch buffer reused across the objective FindByClass scans (alloc-free, replaces a per-call
    /// iterator). Bot roles run single-threaded under the strategy token and never re-enter, and every scan here
    /// is fully consumed (return-on-match / accumulate into the rater) before the next reuses it — so one shared
    /// static list is safe. Do NOT hold a reference to it across a second find.</summary>
    private static readonly List<Entity> _scratch = new();

    // ============================================================================================
    // Capture the Flag (QC havocbot_role_ctf_* + havocbot_goalrating_ctf_* — sv_ctf.qc:1572-2217)
    // Enhanced with 3-grade Tactics: human-teammate role detection, guaranteed EFC hunter,
    // dual interceptor cutoff on High, and occluded carrier shelter when home flag is taken.
    // ============================================================================================

    /// <summary>
    /// Infer what CTF role a live human teammate is currently playing from their position and flag state,
    /// so Medium/High-tactics bots complement human teammates instead of duplicating their role.
    /// Zero heap allocations.
    /// </summary>
    public static CtfBotRole InferHumanCtfRole(
        Player human, Ctf ctf, FlagState home, FlagState away, NavDistanceField? homeRoute = null)
    {
        if (ctf.CarriedBy(human) != null)
            return CtfBotRole.Carrier;

        if (home.Status == FlagStatus.Dropped
            && Vector3.DistanceSquared(human.Origin, home.DropOrigin) <= 512f * 512f)
            return CtfBotRole.Returner;

        if (home.Carrier is { } thief
            && Vector3.DistanceSquared(human.Origin, thief.Origin) <= 512f * 512f)
            return CtfBotRole.Interceptor;

        if (away.Carrier is { } friend && friend.Team == human.Team && !ReferenceEquals(friend, human)
            && Vector3.DistanceSquared(human.Origin, friend.Origin) <= 448f * 448f)
            return CtfBotRole.Escort;

        float dHome = homeRoute is not null
            ? MathF.Min(homeRoute.DistanceAt(human.Origin), Vector3.Distance(human.Origin, home.HomeOrigin))
            : Vector3.Distance(human.Origin, home.HomeOrigin);
        float dAway = Vector3.Distance(human.Origin, away.HomeOrigin);

        if (home.Status == FlagStatus.AtBase && dHome <= 768f && dHome < dAway * 0.75f)
            return CtfBotRole.Defender;

        if (dAway <= 1024f || dAway < dHome * 0.75f)
            return CtfBotRole.Attacker;

        return CtfBotRole.Middle;
    }

    // Rank available teammates against the same urgent destination, breaking ties by
    // roster order. Exclude a carrier from the draft. Slots are exclusive even when
    // both flags change hands in the same tick.
    private static CtfBotRole AssignCtf(
        BotBrain brain, Ctf ctf, FlagState home, FlagState away, in BotTacticsTuning tactics,
        out int rank, out int count)
    {
        rank = 0;
        count = 1;
        Player self = brain.Bot;
        if (ctf.CarriedBy(self) != null) return CtfBotRole.Carrier;
        bool escort = away.Carrier is { } friend && friend.Team == self.Team;
        bool taken = home.Carrier != null;
        bool dropped = home.Status == FlagStatus.Dropped;
        Vector3 anchor = taken || dropped ? FlagPosition(home) : home.HomeOrigin;
        NavDistanceField? route = brain.Neural?.Field is { } field
            ? NavDistanceField.Request(field, anchor, null)?.Route : null;
        NavDistanceField? homeRoute = brain.Neural?.Field is { } hf
            ? NavDistanceField.Request(hf, home.HomeOrigin, null)?.Route : null;
        float Cost(Player p) => route?.DistanceAt(p.Origin) ?? Vector3.Distance(p.Origin, anchor);
        bool before = true;
        float mine = Cost(self);

        bool humanDefender = false;
        bool humanReturner = false;
        bool humanEscort = false;
        int humanCount = 0;

        foreach (Entity e in brain.LivePlayers())
        {
            if (e == self) { before = false; continue; }
            if (e is not Player p || p.IsDead || p.Team != self.Team || ctf.CarriedBy(p) != null) continue;
            if (self.IsBot && !p.IsBot)
            {
                if (tactics.DetectHumanTeammateRoles)
                {
                    humanCount++;
                    CtfBotRole hr = InferHumanCtfRole(p, ctf, home, away, homeRoute);
                    if (hr == CtfBotRole.Defender) humanDefender = true;
                    else if (hr == CtfBotRole.Returner) humanReturner = true;
                    else if (hr == CtfBotRole.Escort) humanEscort = true;
                }
                continue;
            }
            ++count;
            float other = Cost(p);
            if (other < mine || (other == mine && before)) ++rank;
        }

        int slot = rank;
        // Dropped home flag: let a human already right on top of it grab it on Medium/High when other jobs exist.
        if (dropped && (!humanReturner || count == 1) && slot-- == 0)
            return CtfBotRole.Returner;

        // Guaranteed EFC Hunter: whenever the enemy holds our flag, at least 1 non-carrier bot MUST hunt them!
        if (taken && slot-- == 0)
            return CtfBotRole.Interceptor;

        // High tactics dual cut-off: assign a 2nd interceptor to cut off the EFC's escape route on 3+ bots.
        if (taken && tactics.DualInterceptorCutoff && count >= 3 && slot-- == 0)
            return CtfBotRole.Interceptor;

        // Escort friendly carrier (human or bot) unless a human teammate is already escorting closely.
        if (escort && !humanEscort && slot-- == 0)
            return count == 1 && humanCount == 0 && Vector3.DistanceSquared(self.Origin, home.HomeOrigin) < 512 * 512
                ? CtfBotRole.Middle : CtfBotRole.Escort;

        // Legacy 5+ bot 2nd interceptor fallback when not already covered by DualInterceptorCutoff.
        if (taken && !tactics.DualInterceptorCutoff && count >= 5 && slot-- == 0)
            return CtfBotRole.Interceptor;

        // Defender: skip assigning a redundant bot Defender if a human teammate is already defending home base!
        if (!humanDefender && count >= 2 && slot == 0 && rank < count - 1)
            return CtfBotRole.Defender;

        if (escort || (count >= 5 && slot % 3 == 1))
            return CtfBotRole.Middle;

        return CtfBotRole.Attacker;
    }

    public static void RoleCtf(BotBrain brain, GoalRater rater)
    {
        var bot = brain.Bot;
        if (brain.GameType is not Ctf ctf || FindFlag(ctf, (int)bot.Team, true) is not { } home
            || FindFlag(ctf, (int)bot.Team, false) is not { } away)
        {
            BotRoles.RoleGeneric(brain, rater);
            return;
        }
        BotTacticsTuning tactics = BotDifficultyProfile.Resolve(brain.Skill).TacticsTuning;

        if (ctf.CarriedBy(bot) != null && brain.Skill >= 3 && bot.Health + bot.GetResource(ResourceType.Armor) < 40
            && Vector3.DistanceSquared(bot.Origin, home.HomeOrigin) > 384 * 384)
            TryCarrierPass(brain, ctf);

        var role = AssignCtf(brain, ctf, home, away, in tactics, out int rank, out int count);
        var state = (home.Status, away.Status, home.Carrier, away.Carrier);
        if (role != brain.CtfRole || brain.CtfState != state)
        {
            brain.CtfState = state;
            brain.CtfPreviousRole = brain.CtfRole;
            brain.CtfRole = role;
            brain.CtfRoleTimeout = Api.Clock.Time + 1f;
            if (home.Status == FlagStatus.AtBase || role != CtfBotRole.Carrier)
            {
                brain.CtfCarrierSheltering = false;
                brain.CtfCarrierShelterUntil = 0f;
            }
            brain.ForceGoalRating();
        }
        if (role == CtfBotRole.Carrier && home.Status != FlagStatus.AtBase
            && tactics.CarrierDynamicEvade && brain.CtfCarrierSheltering
            && IsCarrierShelterCompromised(brain, bot, brain.CtfCarrierShelterPos))
        {
            brain.CtfCarrierShelterCompromised = true;
            brain.CtfCarrierShelterUntil = 0f;
            brain.ForceGoalRating();
        }
        if (!brain.GoalRatingTimedOut) return;
        brain.BeginGoalRating(rater);
        Vector3 from = bot.Origin;
        if (role == CtfBotRole.Carrier)
        {
            // When home flag is at base (or far from home base on the return run, or Low tactics), rush home.
            // Once near home base while our home flag is taken/dropped (Medium/High tactics), take occluded
            // cover nearby instead of standing exposed on the empty pedestal — ready to cap the instant it returns!
            bool shouldShelter = home.Status != FlagStatus.AtBase
                && tactics.CarrierCoverShelter
                && Vector3.DistanceSquared(from, home.HomeOrigin) <= 768f * 768f;
            if (shouldShelter && TryPickCarrierShelterSpot(brain, rater, home, away, in tactics, out Vector3 shelterPos))
            {
                brain.CtfCarrierSheltering = true;
                rater.Rate(from, null, shelterPos, 10000, 10000, 2);
            }
            else
            {
                brain.CtfCarrierSheltering = false;
                brain.CtfCarrierShelterCompromised = false;
                rater.Rate(from, home.Status == FlagStatus.AtBase ? home.Entity : null, home.HomeOrigin, 10000, 10000, 2);
            }
            if (bot.Health <= 25 && brain.Neural?.Field is { } field
                && NavDistanceField.Request(field, home.HomeOrigin, null)?.Route is { } path)
            {
                float homeDist = path.DistanceAt(from);
                Api.Entities.FindInRadius(from, 192, rater.Scratch);
                for (int i = 0; i < rater.Scratch.Count; i++)
                {
                    var item = rater.Scratch[i];
                    if (item.IsFreed || item.Owner != null || item.Solid != Solid.Trigger
                        || (item.Flags & EntFlags.Item) == 0 || item.GetResource(ResourceType.Health) < 25) continue;
                    float via = rater.TravelTime(item.Origin) * Cvars.MaxSpeed + path.DistanceAt(item.Origin);
                    if (homeDist > 256 && homeDist < NavDistanceField.Unreachable && via <= homeDist + 32)
                        rater.Rate(from, item, item.Origin, 10000, 640, 3);
                }
            }
            rater.End();
            return;
        }

        switch (role)
        {
            case CtfBotRole.Interceptor when home.Carrier is { } thief:
                // One direct pursuer, one cut-off along the thief's verified capture route.
                if (rank > 0 && brain.Neural?.Field is { } nav
                    && NavDistanceField.Request(nav, away.HomeOrigin, null)?.Route is { } escape
                    && escape.DistanceAt(thief.Origin) < NavDistanceField.Unreachable)
                    rater.Rate(from, null, escape.PointAlongRoute(thief.Origin, 384), 10000, 2000, 3);
                rater.Rate(from, thief, thief.Origin, 10000, 2000, 2);
                break;
            case CtfBotRole.Returner:
                rater.Rate(from, home.Entity, home.DropOrigin, 10000, 2000, 2);
                break;
            case CtfBotRole.Escort when away.Carrier is { } carrier:
                rater.Rate(from, carrier, carrier.Origin, 10000, 2000, 2);
                break;
            case CtfBotRole.Defender:
                BotRoles.GoalrateEnemyPlayers(brain, rater, home.HomeOrigin, 900, 25000);
                if (Vector3.DistanceSquared(from, home.HomeOrigin) > 512 * 512)
                    rater.Rate(from, null, home.HomeOrigin, 10000, 2000, 2);
                else BotRoles.GoalrateItems(brain, rater, home.HomeOrigin, 640);
                break;
            case CtfBotRole.Middle:
                Vector3 front = away.Carrier?.Origin ?? away.HomeOrigin;
                if (brain.Neural?.Field is { } f && NavDistanceField.Request(f, home.HomeOrigin, null)?.Route is { } line
                    && line.DistanceAt(front) < NavDistanceField.Unreachable)
                    rater.Rate(from, null, line.PointAlongRoute(front, 192 + rank * 128), 10000, 2000, 2);
                else rater.Rate(from, null, Vector3.Lerp(front, home.HomeOrigin, 0.5f), 10000, 2000, 2);
                break;
            default:
                // Keep the leading attacker on the direct line. Send supporting
                // attackers wide only when both legs are short and traversable.
                Vector3 flag = FlagPosition(away);
                if (tactics.CoordinateTeamRoles && count >= 4 && rank < count - 1 && away.Status == FlagStatus.AtBase
                    && brain.Neural?.Field is { } attackField
                    && NavDistanceField.Request(attackField, flag, null)?.Route is { } push)
                {
                    float remaining = push.DistanceAt(from);
                    if (remaining > 512 && remaining < NavDistanceField.Unreachable)
                    {
                        Vector3 centre = push.PointAlongRoute(from, 320);
                        Vector3 lateral = Vector3.Cross(Vector3.UnitZ, centre - from);
                        if (lateral.LengthSquared() > 1)
                        {
                            float side = (rank % 2 == 0 ? 1 : -1) * (128 + 32 * (rank % 3));
                            Vector3 flank = centre + side * Vector3.Normalize(lateral);
                            flank.Z -= NavDistanceField.OriginAboveFloor;
                            if (attackField.TryProjectSurfaceGoal(flank, out var approach)
                                && push.DistanceAt(approach) < remaining - 96
                                && rater.TravelTime(approach) * Cvars.MaxSpeed + push.DistanceAt(approach) <= remaining + 160)
                                rater.Rate(from, null, approach, 10000, 2000, 3);
                        }
                    }
                }
                rater.Rate(from, away.Entity, flag, 10000, 2000, 2);
                break;
        }
        if (!rater.HasGoal && role != CtfBotRole.Defender)
        {
            if (away.Carrier == null) rater.Rate(from, away.Entity, FlagPosition(away), 10000, 2000, 1);
            if (!rater.HasGoal) BotRoles.GoalrateItems(brain, rater, from, 3000);
        }
        if (!rater.HasGoal && role == CtfBotRole.Defender)
            rater.Rate(from, null, home.HomeOrigin, 10000, 2000, 1);
        BotRoles.GoalrateRoamWaypoints(brain, rater, from, 2000);
        rater.End();
    }

    private static bool IsCarrierShelterCompromised(BotBrain brain, Player bot, Vector3 shelterPos)
    {
        if (Api.Services is null)
            return false;
        Vector3 eyeOffset = bot.ViewOfs != Vector3.Zero ? bot.ViewOfs : new Vector3(0f, 0f, 22f);
        Vector3 shelterEye = shelterPos + eyeOffset;
        foreach (Entity e in brain.LivePlayers())
        {
            if (e is not Player enemy || enemy.IsDead || enemy.Team == bot.Team)
                continue;
            float dSq = Vector3.DistanceSquared(enemy.Origin, shelterPos);
            if (dSq <= 320f * 320f)
                return true;
            if (dSq <= 640f * 640f)
            {
                var tr = Api.Trace.Trace(enemy.Origin + eyeOffset, Vector3.Zero, Vector3.Zero,
                    shelterEye, MoveFilter.NoMonsters, bot);
                if (tr.Fraction >= 0.99f)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Find an occluded, cap-ready cover/shelter spot 192..620 qu from <paramref name="home"/> while our home
    /// flag is away, keeping the carrier hidden from the enemy base approach and nearby enemies.
    /// Zero heap allocations.
    /// </summary>
    private static bool TryPickCarrierShelterSpot(
        BotBrain brain, GoalRater rater, FlagState home, FlagState away, in BotTacticsTuning tactics, out Vector3 shelterPos)
    {
        float now = Api.Services is not null ? Api.Clock.Time : 0f;
        // Retain current safe shelter until compromised (never force an unthreatened hidden carrier to vacate cover).
        if (brain.CtfCarrierSheltering && !brain.CtfCarrierShelterCompromised && now < brain.CtfCarrierShelterUntil)
        {
            shelterPos = brain.CtfCarrierShelterPos;
            return true;
        }

        Player bot = brain.Bot;
        Vector3 homeOrg = home.HomeOrigin;
        Vector3 awayDir = away.HomeOrigin - homeOrg;
        awayDir.Z = 0f;
        float awayLen = awayDir.Length();
        awayDir = awayLen > 1f ? awayDir / awayLen : Vector3.UnitX;

        Vector3 eyeOffset = bot.ViewOfs != Vector3.Zero ? bot.ViewOfs : new Vector3(0f, 0f, 22f);
        Vector3 approachEye = homeOrg + awayDir * MathF.Min(600f, MathF.Max(256f, awayLen * 0.45f)) + eyeOffset;
        NavField? field = brain.Neural?.Field;
        NavDistanceField? homeRoute = field is not null
            ? NavDistanceField.Request(field, homeOrg, null)?.Route : null;

        bool forceRelocate = brain.CtfCarrierSheltering && brain.CtfCarrierShelterCompromised;
        Vector3 prevShelter = brain.CtfCarrierShelterPos;
        float bestScore = float.NegativeInfinity;
        Vector3 bestPos = default;
        bool found = false;

        ReadOnlySpan<float> radii = stackalloc float[] { 224f, 368f, 512f };
        const int AngleSteps = 12;
        const float AngleStepRad = MathF.Tau / AngleSteps;
        const NavContent UnsafeMask = NavContent.Void | NavContent.Lethal | NavContent.Harmful | NavContent.Lava | NavContent.Slime;
        const int LiquidHazards = Engine.Collision.SuperContents.Lava | Engine.Collision.SuperContents.Slime | Engine.Collision.SuperContents.Sky;

        for (int ri = 0; ri < radii.Length; ri++)
        {
            float r = radii[ri];
            for (int ai = 0; ai < AngleSteps; ai++)
            {
                float ang = ai * AngleStepRad;
                Vector3 raw = new(homeOrg.X + MathF.Cos(ang) * r, homeOrg.Y + MathF.Sin(ang) * r, homeOrg.Z);
                Vector3 cand;
                if (field is not null)
                {
                    Vector3 surfaceProbe = new(raw.X, raw.Y, raw.Z - NavDistanceField.OriginAboveFloor);
                    if (!field.TryProjectSurfaceGoal(surfaceProbe, out cand))
                        continue;
                    if (!field.TrySampleBelow(new Vector3(cand.X, cand.Y, cand.Z + 16f), out FloorSpan sp)
                        || !sp.Has(NavContent.Standable) || sp.Has(UnsafeMask)
                        || sp.Clearance < NavField.MinStandClearance)
                        continue;
                    if (homeRoute is not null)
                    {
                        float routeDist = homeRoute.DistanceAt(cand);
                        if (routeDist >= NavDistanceField.Unreachable || routeDist > 768f)
                            continue;
                    }
                    // Verify route from carrier's current position into the shelter spot as well.
                    if (!float.IsFinite(rater.TravelTime(cand)))
                        continue;
                }
                else
                {
                    if (Api.Services is not null)
                    {
                        var reach = Api.Trace.Trace(homeOrg + eyeOffset, Vector3.Zero, Vector3.Zero,
                            raw + eyeOffset, MoveFilter.NoMonsters, bot);
                        if (reach.StartSolid || reach.AllSolid)
                            continue;
                        cand = reach.Fraction < 1f
                            ? homeOrg + (raw - homeOrg) * MathF.Max(0f, reach.Fraction - 0.1f)
                            : raw;
                        // Verify solid non-hazard floor beneath the candidate (never shelter over open void!).
                        var down = Api.Trace.Trace(cand + new Vector3(0f, 0f, 16f), Vector3.Zero, Vector3.Zero,
                            cand - new Vector3(0f, 0f, 128f), MoveFilter.NoMonsters, bot);
                        if (down.StartSolid || down.Fraction >= 1f || down.PlaneNormal.Z < 0.7f)
                            continue;
                        if ((Api.Trace.PointContents(down.EndPos + new Vector3(0f, 0f, 8f)) & LiquidHazards) != 0)
                            continue;
                        cand = new Vector3(cand.X, cand.Y, down.EndPos.Z + NavDistanceField.OriginAboveFloor);
                    }
                    else
                    {
                        cand = raw;
                    }
                }

                // Never pick a spot sitting right on the exposed home pedestal.
                float distHome = Vector3.Distance(cand, homeOrg);
                if (distHome < 176f)
                    continue;

                float score = 0f;
                Vector3 candEye = cand + eyeOffset;

                // 1. Big cover bonus when occluded from the enemy base approach vector.
                if (Api.Services is not null)
                {
                    var approachTr = Api.Trace.Trace(approachEye, Vector3.Zero, Vector3.Zero,
                        candEye, MoveFilter.NoMonsters, bot);
                    if (approachTr.Fraction < 0.99f)
                        score += 1200f;
                }

                // 2. Massive cover bonus for hiding behind walls from every live enemy + distance margin.
                float nearestEnemy = 2000f;
                foreach (Entity e in brain.LivePlayers())
                {
                    if (e is not Player enemy || enemy.IsDead || enemy.Team == bot.Team)
                        continue;
                    float ed = Vector3.Distance(enemy.Origin, cand);
                    if (ed < nearestEnemy) nearestEnemy = ed;
                    if (Api.Services is not null)
                    {
                        var eTr = Api.Trace.Trace(enemy.Origin + eyeOffset, Vector3.Zero, Vector3.Zero,
                            candEye, MoveFilter.NoMonsters, bot);
                        if (eTr.Fraction < 0.99f)
                            score += 1500f;
                        else
                            score -= MathF.Max(0f, 800f - ed);
                    }
                }
                score += MathF.Min(nearestEnemy, 1200f) * 0.5f;

                // 3. Prefer sitting behind the pedestal (away from enemy base) & within quick cap-sprint range.
                Vector3 fromHome = cand - homeOrg;
                float backDot = -(fromHome.X * awayDir.X + fromHome.Y * awayDir.Y) / MathF.Max(1f, distHome);
                score += backDot * 350f;
                score -= MathF.Abs(distHome - 320f) * 0.6f;

                // 4. On High dynamic evade, rotate away from a compromised previous shelter spot ONLY when threatened.
                if (forceRelocate && tactics.CarrierDynamicEvade
                    && Vector3.DistanceSquared(cand, prevShelter) < 192f * 192f)
                    score -= 900f;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestPos = cand;
                    found = true;
                }
            }
        }

        if (!found)
        {
            shelterPos = default;
            return false;
        }

        brain.CtfCarrierShelterPos = bestPos;
        brain.CtfCarrierShelterUntil = now + 2.5f;
        brain.CtfCarrierShelterCompromised = false;
        shelterPos = bestPos;
        return true;
    }

    /// <summary>
    /// QC havocbot_ctf_find_flag / _find_enemy_flag: our team's flag, or the flag to take. In one-flag mode
    /// the "enemy" flag is the NEUTRAL flag (Teams.None) — the thing bots steal and run home. (QC's oneflag
    /// find_enemy_flag returns an enemy TEAM flag while carrying, but its own capture rule fires at the
    /// carrier's OWN base — sv_ctf.qc:1186, pinned by the port's OneFlag tests — so the port routes carriers
    /// via <c>mf</c> (the capture base) and always tracks the neutral flag here.)
    /// </summary>
    private static FlagState? FindFlag(Ctf ctf, int myTeam, bool ours)
    {
        if (!ours && ctf.OneFlag)
            return ctf.NeutralFlag;
        foreach (var (team, flag) in ctf.Flags)
        {
            if (team == Teams.None) continue; // the neutral flag is nobody's team flag
            if ((team == myTeam) == ours)
                return flag;
        }
        return null;
    }

    /// <summary>Where the flag currently IS (QC the flag edict origin: carrier while carried, drop spot
    /// while dropped, home base otherwise).</summary>
    private static Vector3 FlagPosition(FlagState flag)
    {
        if (flag.Status == FlagStatus.Carried && flag.Carrier is not null)
            return flag.Carrier.Origin;
        if (flag.Status == FlagStatus.Dropped)
            return flag.DropOrigin;
        return flag.HomeOrigin;
    }

    /// <summary>
    /// [PORT IMPROVEMENT] Pass the carried flag to the best same-team receiver: alive, empty-handed, inside
    /// g_ctf_pass_radius, with a clear straight line (the port's pass flies straight — no arc trace). Nearest
    /// wins. Returns true when a pass actually launched (<see cref="Ctf.PassFlag"/> applies the full rule set:
    /// pass enabled, antispam, receiver validity).
    /// </summary>
    private static bool TryCarrierPass(BotBrain brain, Ctf ctf)
    {
        if (brain.Bot is not Player self || Api.Services is null) return false;
        float radius = Cvars.FloatOr("g_ctf_pass_radius", 500f);
        Player? best = null;
        float bestD = radius;
        Vector3 eye = self.Origin + self.ViewOfs;
        foreach (Entity e in brain.LivePlayers())
        {
            if (e is not Player p || ReferenceEquals(p, self) || p.IsDead) continue;
            if ((int)p.Team != (int)self.Team) continue;
            if (ctf.CarriedBy(p) is not null) continue; // QC: can't pass to another carrier
            float d = (p.Origin - self.Origin).Length();
            if (d > bestD) continue;
            var tr = Api.Trace.Trace(eye, Vector3.Zero, Vector3.Zero, p.Origin + p.ViewOfs,
                MoveFilter.Normal, self);
            if (tr.Fraction < 1f && !ReferenceEquals(tr.Ent, p)) continue; // wall in the way
            best = p;
            bestD = d;
        }
        return best is not null && ctf.PassFlag(self, best);
    }

    // ============================================================================================
    // Domination (QC havocbot_role_dom + havocbot_goalrating_controlpoints)
    // ============================================================================================

    /// <summary>
    /// Domination role (QC havocbot_role_dom): rate control points that are unclaimed, contested, or held by
    /// another team (the ones worth capturing), plus items + roaming. Control points are the spawned
    /// <c>dom_controlpoint</c> map entities, found by classname.
    /// </summary>
    public static void RoleDomination(BotBrain brain, GoalRater rater)
    {
        var bot = brain.Bot;
        // QC havocbot_role_dom: dead → return; rate only on the goal-rating clock.
        if (!brain.GoalRatingTimedOut) return;
        brain.BeginGoalRating(rater);
        GoalrateControlPoints(brain, rater, bot.Origin, 15000f);
        BotRoles.GoalrateItems(brain, rater, bot.Origin, 8000f, 20000f); // QC items(20000, org, 8000)
        BotRoles.GoalrateRoamWaypoints(brain, rater, bot.Origin, 3000f);
        rater.End();
    }

    private static void GoalrateControlPoints(BotBrain brain, GoalRater rater, Vector3 org, float radius)
    {
        if (Api.Services is null) return;
        var bot = brain.Bot;
        float radius2 = radius * radius;
        if (brain.GameType is Domination dom && dom.Points.Count > 0)
        {
            foreach (var point in dom.Points)
            {
                bool threatened = false;
                foreach (var p in brain.LivePlayers())
                    if (p is Player { IsDead: false } && p.Team != bot.Team
                        && Vector3.DistanceSquared(p.Origin, point.Origin) < 256 * 256)
                    { threatened = true; break; }
                if (point.OwnerTeam == bot.Team && !threatened) continue;
                rater.Rate(org, point.Entity, point.Origin, RatingControlPoint, 5000, threatened ? 2 : 1);
            }
            return;
        }
        Api.Entities.FindByClass("dom_controlpoint", _scratch);
        for (int i = 0; i < _scratch.Count; i++)
        {
            Entity cp = _scratch[i];
            if (cp.IsFreed) continue;
            Vector3 pos = (cp.AbsMin != cp.AbsMax) ? (cp.AbsMin + cp.AbsMax) * 0.5f : cp.Origin;
            if ((pos - org).LengthSquared() > radius2) continue;
            // QC: rate if contested (cnt > -1), unclaimed, or held by another team. We approximate "not mine"
            // via the point's Team field (0 = unclaimed); a point already on our team is skipped.
            if (cp.Team != 0f && (int)cp.Team == (int)bot.Team) continue;
            rater.Rate(org, cp, pos, RatingControlPoint, 5000f, tier: 1);
        }
    }

    // ============================================================================================
    // Onslaught (QC havocbot_role_ons_* — attack the enemy generator / defend ours)
    // ============================================================================================

    /// <summary>
    /// Onslaught role (QC havocbot_role_ons_offense — sv_onslaught.qc:1451). The QC defense/assistant roles are
    /// legacy no-ops that immediately reset back to offense, so offense is effectively the only role; this single
    /// function reproduces it faithfully:
    ///   - QC havocbot_goalrating_ons_generator_attack FIRST — rate every ENEMY generator that is NOT shielded
    ///     (an attackable, exposed generator). If at least one is rated, the control-point pass is SKIPPED
    ///     (QC: <c>if(!generator_attack(…)) controlpoints_attack(…)</c>).
    ///   - QC havocbot_goalrating_ons_controlpoints_attack otherwise — rate only control points that are NOT
    ///     shielded AND neighbor the bot's team (QC the <c>aregensneighbor|arecpsneighbor &amp; BIT(team)</c>
    ///     filter): a shielded / unreachable point is never a goal. A free (no-icon) point is worth DOUBLE
    ///     (QC <c>ratingscale * 2</c> for a touchable point vs an icon to attack).
    /// The shield/neighbor state comes from the live <see cref="Onslaught"/> power graph (<see cref="Onslaught.OnsNode"/>),
    /// matching what the QC reads off <c>.isshielded</c> / the neighbor bitmasks. Falls back to the coarse
    /// classname scan only when the gametype singleton isn't an Onslaught (headless/edge).
    /// </summary>
    public static void RoleOnslaught(BotBrain brain, GoalRater rater)
    {
        var bot = brain.Bot;
        int myTeam = (int)bot.Team;
        float now = Api.Clock.Time;

        // QC havocbot_role_ons_offense (sv_onslaught.qc:1451): dead → clear attack_time + reset role.
        if (bot.IsDead)
        {
            brain.OnslaughtAttackTime = 0f;
            brain.OnslaughtRoleTimeout = 0f;
            bot.GtOnsTarget = null;
            return;
        }

        // QC: stamp the 120s role timeout if unset; reset (re-evaluate) when it expires.
        if (brain.OnslaughtRoleTimeout == 0f)
            brain.OnslaughtRoleTimeout = now + 120f;
        if (now > brain.OnslaughtRoleTimeout)
        {
            brain.OnslaughtRoleTimeout = 0f;
            bot.GtOnsTarget = null; // QC havocbot_ons_reset_role: this.havocbot_ons_target = NULL
            return;
        }

        // QC: if(this.havocbot_attack_time > time) return — committed to the current push (skip re-rating).
        if (brain.Nav.HasGoal && now < brain.OnslaughtAttackTime)
            return;

        // QC: rating gated on the strategy clock (navigation_goalrating_timeout).
        if (!brain.GoalRatingTimedOut) return;
        brain.BeginGoalRating(rater);

        // QC havocbot_goalrating_enemyplayers(this, 20000, this.origin, 650) — runs every offense re-rate.
        BotRoles.GoalrateEnemyPlayers(brain, rater, bot.Origin, 650f, 20000f);

        var ons = brain.GameType as Onslaught;
        if (ons is not null && Api.Services is not null)
        {
            // QC: if(!generator_attack(this, 10000)) controlpoints_attack(this, 10000).
            if (!GoalrateOnsGeneratorAttack(brain, rater, ons, myTeam, now))
                GoalrateOnsControlPointsAttack(brain, rater, ons, myTeam, now);
        }
        else if (Api.Services is not null)
        {
            // Headless/edge fallback (no live Onslaught graph): the coarse classname scan.
            Api.Entities.FindByClass("onslaught_generator", _scratch);
            for (int i = 0; i < _scratch.Count; i++)
            {
                Entity gen = _scratch[i];
                if (gen.IsFreed) continue;
                if (gen.Team != 0f && (int)gen.Team == myTeam) continue;
                rater.Rate(bot.Origin, gen, gen.Origin, RatingGenerator, 100000f, tier: 1);
            }
            Api.Entities.FindByClass("onslaught_controlpoint", _scratch);
            for (int i = 0; i < _scratch.Count; i++)
            {
                Entity cp = _scratch[i];
                if (cp.IsFreed) continue;
                if (cp.Team != 0f && (int)cp.Team == myTeam) continue;
                rater.Rate(bot.Origin, cp, cp.Origin, RatingControlPoint, 30000f, tier: 1);
            }
        }

        // QC havocbot_goalrating_items(this, 25000, this.origin, 10000).
        BotRoles.GoalrateItems(brain, rater, bot.Origin, 10000f, 25000f);
        BotRoles.GoalrateRoamWaypoints(brain, rater, bot.Origin, 3000f);
        rater.End();
    }

    /// <summary>
    /// QC havocbot_goalrating_ons_generator_attack (sv_onslaught.qc:1396): rate every ENEMY, UN-shielded
    /// generator. For each, find the least-visited non-generated waypoint within 400 qu that has PVS to the
    /// generator and route to it (++cnt to spread bots); if the bot then has PVS to both the generator and that
    /// waypoint, commit for 5 s (havocbot_attack_time = time + 5). With no waypoints near the generator, route
    /// straight to it. Returns true if at least one attackable generator was rated (so the CP pass is skipped).
    /// </summary>
    private static bool GoalrateOnsGeneratorAttack(BotBrain brain, GoalRater rater, Onslaught ons, int myTeam, float now)
    {
        var bot = brain.Bot;

        Api.Entities.FindByClass("onslaught_generator", _scratch);
        foreach (Entity gen in _scratch)
        {
            if (gen.IsFreed) continue;
            int genTeam = gen.GtHomeTeam != 0 ? gen.GtHomeTeam : (int)gen.Team;
            if (genTeam == myTeam) continue;                       // QC SAME_TEAM(g, this): skip ours
            Onslaught.OnsNode? node = ons.GeneratorNode(genTeam);
            if (node is null || node.Shielded) continue;           // QC g.isshielded: skip shielded

            // QC: IL_EACH(g_waypoints, vdist(g.origin - it.origin, <, 400)) — least-visited PVS waypoint.
            Waypoint? bestWp = PickApproachWaypoint(brain, rater, gen.Origin, 400f, 400f);
            if (bestWp is not null)
            {
                // QC: navigation_routerating(this, bestwp, ratingscale, 10000); ++bestwp.cnt.
                rater.Rate(bot.Origin, null, bestWp.Origin, RatingGenerator, 10000f, tier: 1);
                bestWp.VisitCount++;

                // QC: havocbot_attack_time = 0; then = time+5 if PVS to both generator and waypoint.
                brain.OnslaughtAttackTime = 0f;
                Vector3 botEye = bot.Origin + bot.ViewOfs;
                if (Api.Trace.CheckPvs(botEye, gen.Origin) && Api.Trace.CheckPvs(botEye, bestWp.Origin))
                    brain.OnslaughtAttackTime = now + 5f;
            }
            else
            {
                // QC: no waypoints near the generator → go straight to it; havocbot_attack_time = 0.
                rater.Rate(bot.Origin, gen, gen.Origin, RatingGenerator, 10000f, tier: 1);
                brain.OnslaughtAttackTime = 0f;
            }

        }
        return rater.HasObjective;
    }

    /// <summary>
    /// QC havocbot_goalrating_ons_controlpoints_attack (sv_onslaught.qc:1294): consider only UN-shielded control
    /// points that neighbor the bot's team, then pick the one fewest teammates are already targeting (teammate-
    /// interest cost balancing, QC <c>.wpcost</c> = count of same-team players whose havocbot_ons_target is this
    /// CP). For an attackable point (has a build icon) route to the least-visited PVS waypoint within 500/1000 qu
    /// and commit 2 s on PVS; for a free/touchable point route straight to it at DOUBLE ratingscale.
    /// </summary>
    private static void GoalrateOnsControlPointsAttack(BotBrain brain, GoalRater rater, Onslaught ons, int myTeam, float now)
    {
        var bot = brain.Bot;

        // QC phase 1: filter to attackable, team-neighbouring CPs and compute each one's teammate-interest cost
        // (how many same-team players already target it — lower is more desirable), picking the cheapest.
        Onslaught.OnsNode? best = null;
        Entity? bestEnt = null;
        float bestValue = float.MaxValue;
        Api.Entities.FindByClass("onslaught_controlpoint", _scratch);
        foreach (Entity cp in _scratch)
        {
            if (cp.IsFreed) continue;
            Onslaught.OnsNode? node = ons.ControlPointNode(cp.GtPointId);
            if (node is null || node.Shielded) continue;            // QC cp2.isshielded
            if (node.Team == myTeam) continue;                      // already ours
            if (!NeighborsTeam(node, myTeam)) continue;             // QC aregensneighbor|arecpsneighbor & BIT(team)

            // QC: count teammates already interested in this CP (cp2.wpcost).
            if (brain.IsRejected(cp, cp.Origin)) continue;
            float interest = 3 * CountTeamInterest(brain, node, myTeam) + rater.TravelTime(cp.Origin);
            if (interest < bestValue)
            {
                bestValue = interest;
                best = node;
                bestEnt = cp;
                bot.GtOnsTarget = node; // QC: this.havocbot_ons_target = cp1
            }
        }

        if (best is null || bestEnt is null)
            return;

        // QC: a point WITH a build icon should be ATTACKED; one without should be TOUCHED (captured).
        bool touchable = ons.CpCombat.IconFor(best.Id) is null;
        if (!touchable)
        {
            // Attackable icon: route to the least-visited PVS waypoint within 500→1000 qu (QC waypoint search).
            Waypoint? bestWp = PickApproachWaypoint(brain, rater, bestEnt.Origin, 500f, 1000f);
            if (bestWp is not null)
            {
                rater.Rate(bot.Origin, null, bestWp.Origin, RatingControlPoint, 10000f, tier: 1);
                bestWp.VisitCount++;
                brain.OnslaughtAttackTime = 0f;
                Vector3 botEye = bot.Origin + bot.ViewOfs;
                if (Api.Trace.CheckPvs(botEye, bestEnt.Origin) && Api.Trace.CheckPvs(botEye, bestWp.Origin))
                    brain.OnslaughtAttackTime = now + 2f;
            }
            else
            {
                rater.Rate(bot.Origin, bestEnt, bestEnt.Origin, RatingControlPoint, 10000f, tier: 1);
            }
        }
        else
        {
            // QC: navigation_routerating(this, cp, ratingscale * 2, 10000) — a touchable point is worth DOUBLE.
            rater.Rate(bot.Origin, bestEnt, bestEnt.Origin, RatingControlPoint * 2f, 10000f, tier: 1);
        }
    }

    /// <summary>
    /// QC the inner waypoint search shared by ons_generator_attack / ons_controlpoints_attack: expand the radius
    /// shell from <paramref name="minRadius"/> to <paramref name="maxRadius"/> in 500-qu steps until at least one
    /// non-generated waypoint with PVS to <paramref name="target"/> is found, then return the least-visited one
    /// (QC <c>.cnt</c> = <see cref="Waypoint.VisitCount"/>). Null if the bot has no waypoint network / none qualify.
    /// </summary>
    private static Waypoint? PickApproachWaypoint(BotBrain brain, GoalRater rater, Vector3 target, float minRadius, float maxRadius)
    {
        int visits = int.MaxValue;
        Waypoint? best = null;
        if (brain.Network is null)
            return null;
        for (float radius = minRadius; radius <= maxRadius; radius += 500f)
        {
            bool foundAny = false;
            float r2 = radius * radius;
            for (int i = 0; i < brain.Network.Count; i++)
            {
                var wp = brain.Network.Nodes[i];
                if (wp.HasFlag(WaypointFlags.Generated)) continue;          // QC: !(wpflags & WAYPOINTFLAG_GENERATED)
                if ((wp.Origin - target).LengthSquared() > r2) continue;
                if (!Api.Trace.CheckPvs(wp.Origin, target)) continue;        // QC: checkpvs(it.origin, target)
                if (brain.IsRejected(null, wp.Center) || !float.IsFinite(rater.TravelTime(wp.Center))) continue;
                foundAny = true;
                if (wp.VisitCount < visits) { best = wp; visits = wp.VisitCount; }
            }
            if (foundAny) break; // QC: stop at the first shell that has a PVS-visible waypoint
        }
        return best;
    }

    /// <summary>
    /// QC the teammate-interest count in havocbot_goalrating_ons_controlpoints_attack (sv_onslaught.qc:1316): how
    /// many OTHER same-team players currently have <see cref="Entity.GtOnsTarget"/> set to this control-point node
    /// — used so bots spread across the attackable points instead of all swarming one.
    /// </summary>
    private static int CountTeamInterest(BotBrain brain, Onslaught.OnsNode node, int myTeam)
    {
        int c = 0;
        foreach (Entity e in brain.LivePlayers())
        {
            if (ReferenceEquals(e, brain.Bot)) continue;            // QC: it != this
            if ((int)e.Team != myTeam) continue;                   // QC SAME_TEAM(it, this)
            if (ReferenceEquals(e.GtOnsTarget, node)) ++c;         // QC: it.havocbot_ons_target == cp2
        }
        return c;
    }

    /// <summary>
    /// QC the <c>aregensneighbor|arecpsneighbor &amp; BIT(team)</c> filter (sv_onslaught.qc:1311): true if the
    /// node is adjacent to a powered (linked) node owned by <paramref name="team"/> — i.e. the team can actually
    /// reach/attack it. Derived from the live power graph (the same data onslaught_updatelinks would set the bits from).
    /// </summary>
    private static bool NeighborsTeam(Onslaught.OnsNode node, int team)
    {
        foreach (Onslaught.OnsNode m in node.Neighbors)
            if (m.Linked && m.Captured && m.Team == team)
                return true;
        return false;
    }

    // ============================================================================================
    // KeyHunt (QC havocbot_role_kh_* + havocbot_goalrating_kh)
    // ============================================================================================

    /// <summary>
    /// KeyHunt role (QC havocbot_role_kh_carrier / _defense / _offense / _freelancer + HavocBot_ChooseRole).
    /// Implements the FULL four-role QC behavior tree with per-bot role timeouts and stochastic role transitions,
    /// stored in <see cref="BotBrain.KhRole"/> / <see cref="BotBrain.KhRoleTimeout"/>:
    ///
    /// <list type="bullet">
    ///   <item><see cref="KhBotRole.None"/> (initial): QC <c>HavocBot_ChooseRole</c> random()*3 → offense/defense/
    ///     freelancer (equal thirds), matching Base sv_keyhunt.qc:1322-1335.</item>
    ///   <item><see cref="KhBotRole.Carrier"/>: no role_timeout. If the bot loses its key → freelancer. Ratings:
    ///     my-team-owns-all (10,0.1,0.05) else (4,4,0.5). QC havocbot_role_kh_carrier.</item>
    ///   <item><see cref="KhBotRole.Defense"/>: role_timeout = time + random()*10+20 (20-30 s). If bot picks up a
    ///     key → carrier. On timeout → freelancer. Neutral triple (4,1,0.05). QC havocbot_role_kh_defense.</item>
    ///   <item><see cref="KhBotRole.Offense"/>: role_timeout = time + random()*10+20 (20-30 s). If bot picks up a
    ///     key → carrier. On timeout → freelancer. Neutral triple (0.1,1,2). QC havocbot_role_kh_offense.</item>
    ///   <item><see cref="KhBotRole.Freelancer"/>: role_timeout = time + random()*10+10 (10-20 s). If bot picks up
    ///     a key → carrier. On timeout → random(0.5) offense|defense. Neutral triple (1,10,2). QC havocbot_role_kh_freelancer.</item>
    /// </list>
    ///
    /// The two non-neutral branches (my-team-owns-all → (10,0.1,0.05); enemy-owns-all → (0.1,0.1,5)) are the
    /// same for ALL three non-carrier roles and override the per-role neutral triple. Keys are the spawned
    /// <c>item_kh_key</c> entities; a carried key's carrier is <see cref="Entity.GtCarrier"/>.
    /// </summary>
    public static void RoleKeyHunt(BotBrain brain, GoalRater rater)
    {
        var bot = brain.Bot;
        int myTeam = (int)bot.Team;
        if (bot.IsDead || brain.GameType is not KeyHunt kh)
            return;
        float now = Api.Clock.Time;
        bool botCarries = kh.IsCarrier(bot); // QC this.kh_next: at least one held key

        if (botCarries != (brain.KhRole == KhBotRole.Carrier)) brain.ForceGoalRating();

        // ---- Role state machine (QC havocbot_role_kh_* + HavocBot_ChooseRole) ----

        // Stagger the initial key roles by roster slot.
        if (brain.KhRole == KhBotRole.None)
        {
            int r = (bot.Index & int.MaxValue) % 3;
            brain.KhRole = r < 1f ? KhBotRole.Offense : r < 2f ? KhBotRole.Defense : KhBotRole.Freelancer;
            brain.KhRoleTimeout = 0f;
        }

        // QC all non-carrier roles: if the bot picks up a key → become carrier (no timeout).
        if (brain.KhRole != KhBotRole.Carrier && botCarries)
        {
            brain.KhRole = KhBotRole.Carrier;
            brain.KhRoleTimeout = 0f;
        }
        // QC havocbot_role_kh_carrier: if the bot loses its key → become freelancer.
        else if (brain.KhRole == KhBotRole.Carrier && !botCarries)
        {
            brain.KhRole = KhBotRole.Freelancer;
            brain.KhRoleTimeout = 0f;
        }

        // Per-role timeout handling.
        switch (brain.KhRole)
        {
            case KhBotRole.Defense:
            case KhBotRole.Offense:
                // QC defense/offense: role_timeout = time + random()*10+20 (20-30 s); on timeout → freelancer.
                if (brain.KhRoleTimeout == 0f)
                    brain.KhRoleTimeout = now + (float)Prandom.Float() * 10f + 20f;
                if (now > brain.KhRoleTimeout)
                {
                    brain.KhRole = KhBotRole.Freelancer;
                    brain.KhRoleTimeout = 0f;
                }
                break;

            case KhBotRole.Freelancer:
                // QC freelancer: role_timeout = time + random()*10+10 (10-20 s); on timeout → offense|defense.
                if (brain.KhRoleTimeout == 0f)
                    brain.KhRoleTimeout = now + (float)Prandom.Float() * 10f + 10f;
                if (now > brain.KhRoleTimeout)
                {
                    brain.KhRole = (float)Prandom.Float() < 0.5f ? KhBotRole.Offense : KhBotRole.Defense;
                    brain.KhRoleTimeout = 0f;
                }
                break;

            // Carrier: no timeout.
            default:
                break;
        }

        // ---- Rating triple selection (QC havocbot_goalrating_kh(team_scale, dropped_scale, enemy_scale)) ----
        int allOwned = kh.AllOwnedByWhichTeam();

        float rsTeam, rsDropped, rsEnemy;
        if (brain.KhRole == KhBotRole.Carrier)
        {
            // QC havocbot_role_kh_carrier ratings.
            if (allOwned == myTeam) { rsTeam = 10f; rsDropped = 0.1f;  rsEnemy = 0.05f; } // bring home
            else                    { rsTeam = 4f;  rsDropped = 4f;    rsEnemy = 0.5f;  } // play defensively
        }
        else if (allOwned == myTeam)
        {
            // All roles agree: defend the gathered carriers.
            rsTeam = 10f; rsDropped = 0.1f; rsEnemy = 0.05f;
        }
        else if (allOwned != Teams.None)
        {
            // All roles agree: enemy owns all → emergency attack.
            rsTeam = 0.1f; rsDropped = 0.1f; rsEnemy = 5f;
        }
        else
        {
            // Nobody owns all yet → the per-role neutral triple:
            //   defense (4,1,0.05) leans home; offense (0.1,1,2) leans attack; freelancer (1,10,2) prefers dropped.
            switch (brain.KhRole)
            {
                case KhBotRole.Defense:    rsTeam = 4f;   rsDropped = 1f;  rsEnemy = 0.05f; break;
                case KhBotRole.Offense:    rsTeam = 0.1f; rsDropped = 1f;  rsEnemy = 2f;    break;
                default: /* Freelancer */  rsTeam = 1f;   rsDropped = 10f; rsEnemy = 2f;    break;
            }
        }

        if (!brain.GoalRatingTimedOut) return;
        brain.BeginGoalRating(rater);
        RateKeyHuntTargets(kh, rater, bot, rsTeam, rsDropped, rsEnemy);
        // QC havocbot_goalrating_kh tail: items at 80000 (keys apart, KH bots stay stocked); QC's KH roles
        // rate NO enemy players — the key triple already routes toward enemy carriers when appropriate.
        BotRoles.GoalrateItems(brain, rater, bot.Origin, 10000f, 80000f);
        BotRoles.GoalrateRoamWaypoints(brain, rater, bot.Origin, 3000f);
        rater.End();
    }

    private static void RateKeyHuntTargets(KeyHunt kh, GoalRater rater, Entity bot, float rsTeam, float rsDropped, float rsEnemy)
    {
        // Stock's nested ifs in kh_waypointsprite_visible_for_bot bypass the visibility/PVS branch
        // when there is an attached waypoint. A live dropped key or carrier always has that waypoint.
        // GoalRater still requires a reachable route and keeps the first key on a rating tie.
        for (int i = 0; i < kh.WorldKeys.Count; ++i)
        {
            KeyState state = kh.WorldKeys[i];
            if (state.Entity is not { IsFreed: false } key || ReferenceEquals(state.Carrier, bot))
                continue;
            Entity target = state.Carrier is { } carrier ? carrier : key;
            float scale = state.Carrier is null ? rsDropped : Teams.SameTeam(target, bot) ? rsTeam : rsEnemy;
            rater.Rate(bot.Origin, target, target.Origin, RatingKey * scale, 100000f, tier: 1);
        }
    }

    // ============================================================================================
    // Keepaway (QC havocbot_role_ka_* + havocbot_goalrating_ball)
    // ============================================================================================

    /// <summary>
    /// Keepaway role (QC havocbot_role_ka_collector/carrier): if carrying the ball, fight enemies for points;
    /// otherwise chase the loose ball (or the enemy carrier to take it). The ball is the spawned
    /// <c>keepawayball</c> entity; its <see cref="Entity.GtCarrier"/> marks the carrier while held
    /// (== Base ka_TouchEvent's <c>ball.owner = toucher</c>; the port reserves <see cref="Entity.Owner"/>
    /// for the previous-owner self-recapture lockout, set only on drop).
    /// </summary>
    public static void RoleKeepaway(BotBrain brain, GoalRater rater)
    {
        var bot = brain.Bot;
        Entity? ball = FindBall();
        if (brain.LastBallOwner != ball?.GtCarrier)
        {
            brain.LastBallOwner = ball?.GtCarrier;
            brain.ForceGoalRating();
        }
        if (!brain.GoalRatingTimedOut) return;
        brain.BeginGoalRating(rater);
        bool carryingBall = ball is not null && ReferenceEquals(ball.GtCarrier, bot);

        if (carryingBall)
        {
            // Carrier (QC havocbot_role_ka_carrier / havocbot_role_tka_carrier, identical values): bank points by
            // surviving + fighting — items 10000, enemyplayers 10000, then roam waypoints (added below at 3000).
            BotRoles.GoalrateItems(brain, rater, bot.Origin, 10000f);
            BotRoles.GoalrateEnemyPlayers(brain, rater, bot.Origin, 10000f);
        }
        else if (ball is not null)
        {
            // Collector (QC havocbot_role_ka_collector / havocbot_role_tka_collector, identical values): items
            // 10000, enemyplayers 500 (don't get distracted fragging — go get the ball), then the ball rating.
            BotRoles.GoalrateItems(brain, rater, bot.Origin, 10000f);
            BotRoles.GoalrateEnemyPlayers(brain, rater, bot.Origin, 500f);
            // Go to the ball (or its carrier to take it). Base havocbot_goalrating_ball / _tkaball prefer a loose
            // ball, else the carrier (it.owner) — here GtCarrier when held.
            Entity? carrier = ball.GtCarrier;
            Entity target = carrier ?? ball;
            // Team Keepaway (havocbot_goalrating_tkaball): a loose ball or an ENEMY carrier rates 8000; a SAME-TEAM
            // carrier rates 4000 (chase your own carrier less). Plain (FFA) Keepaway has no teams, so always 8000.
            float scale = RatingBall;
            if (carrier is not null && (brain.GameType?.TeamGame ?? false) && (int)carrier.Team == (int)bot.Team)
                scale = RatingBallSameTeam;
            rater.Rate(bot.Origin, target, target.Origin, scale, 2000f, tier: 1);
        }
        else
        {
            // No ball found: play like DM.
            BotRoles.GoalrateItems(brain, rater, bot.Origin, 8000f);
            BotRoles.GoalrateEnemyPlayers(brain, rater, bot.Origin, 7000f);
        }
        BotRoles.GoalrateRoamWaypoints(brain, rater, bot.Origin, 3000f);
        rater.End();
    }

    // ============================================================================================
    // Freeze Tag (QC havocbot_role_ft_offense / havocbot_role_ft_freeing + havocbot_goalrating_freeplayers)
    // ============================================================================================

    /// <summary>
    /// Freeze Tag role (QC havocbot_role_ft_offense / havocbot_role_ft_freeing, sv_freezetag.qc:298-397): the
    /// FULL two-role QC machine, not a collapse. The roles alternate on 20-30s timeouts (offense also flips to
    /// freeing when its whole team is frozen); offense fights (items 12000 / enemies 10000 / frozen mates 9000)
    /// while freeing prioritises thawing (frozen mates 20000 / items 10000 / enemies 5000). The frozen set is
    /// read live from the gametype's <see cref="FreezeTag.Frozen"/> map. Falls back to DM goals otherwise.
    /// </summary>
    public static void RoleFreezeTag(BotBrain brain, GoalRater rater)
    {
        var bot = brain.Bot;
        if (brain.GameType is not FreezeTag ft || bot is not Player self)
        {
            BotRoles.RoleGeneric(brain, rater);
            return;
        }

        float now = Api.Clock.Time;

        // QC HavocBot_ChooseRole ft (sv_freezetag.qc:965-974): initial random 50/50 pick + a 10-20s shakeout
        // timeout so a team that spawned all at once staggers its first re-evaluation.
        if (brain.FtRole == FtBotRole.None)
        {
            brain.FtRole = Prandom.Float() < 0.5 ? FtBotRole.Freeing : FtBotRole.Offense;
            brain.FtRoleTimeout = now + 10f + (float)Prandom.Float() * 10f;
        }

        if (brain.FtRoleTimeout == 0f)
            brain.FtRoleTimeout = now + (float)Prandom.Float() * 10f + 20f;

        if (brain.FtRole == FtBotRole.Offense)
        {
            // QC: count unfrozen players on the team (self included).
            int unfrozen = 0;
            foreach (Entity e in brain.LivePlayers())
                if (e is Player p && Teams.SameTeam(self, p) && !ft.IsFrozen(p))
                    ++unfrozen;

            // QC: last one standing (or role timed out) → start freeing teammates.
            if ((unfrozen <= 1 && !ft.IsFrozen(self)) || now > brain.FtRoleTimeout)
            {
                brain.FtRole = FtBotRole.Freeing;
                brain.FtRoleTimeout = now + 20f;
                brain.ForceGoalRating();
            }

            if (!brain.GoalRatingTimedOut) return;
            brain.BeginGoalRating(rater);
            BotRoles.GoalrateItems(brain, rater, bot.Origin, 10000f, 12000f);
            BotRoles.GoalrateEnemyPlayers(brain, rater, bot.Origin, 10000f, 10000f);
            FtRateFreePlayers(brain, rater, ft, self, 9000f, bot.Origin, 10000f);
            BotRoles.GoalrateRoamWaypoints(brain, rater, bot.Origin, 3000f);
            rater.End();
            return;
        }

        // Freeing role.
        if (now > brain.FtRoleTimeout)
        {
            brain.FtRole = FtBotRole.Offense;
            brain.FtRoleTimeout = 0f;
            return;
        }

        if (!brain.GoalRatingTimedOut) return;
        brain.BeginGoalRating(rater);
        BotRoles.GoalrateItems(brain, rater, bot.Origin, 10000f, 10000f);
        BotRoles.GoalrateEnemyPlayers(brain, rater, bot.Origin, 10000f, 5000f);
        FtRateFreePlayers(brain, rater, ft, self, 20000f, bot.Origin, 10000f);
        BotRoles.GoalrateRoamWaypoints(brain, rater, bot.Origin, 3000f);
        rater.End();
    }

    /// <summary>
    /// QC havocbot_goalrating_ft_freeplayers (sv_freezetag.qc:303): rate every frozen same-team player within
    /// <paramref name="sradius"/> at full scale, and — buddy grouping — the nearest healthy UNFROZEN teammate
    /// beyond 700qu at half scale (fighting in a group beats roaming solo). A teammate already within 700qu
    /// cancels the buddy pull entirely.
    /// </summary>
    private static void FtRateFreePlayers(BotBrain brain, GoalRater rater, FreezeTag ft, Player self,
        float ratingscale, Vector3 org, float sradius)
    {
        var bot = brain.Bot;
        Player? bestPl = null;
        float bestDist2 = float.MaxValue;
        float sradius2 = sradius * sradius;
        foreach (var e in brain.LivePlayers())
        {
            if (e is not Player mate || ReferenceEquals(mate, self) || mate.IsDead) continue;
            if (!Teams.SameTeam(self, mate)) continue;
            if (ft.IsFrozen(mate))
            {
                if ((mate.Origin - org).LengthSquared() > sradius2) continue;
                rater.Rate(bot.Origin, mate, mate.Origin, ratingscale, 2000f, tier: 2);
            }
            else if (bestDist2 > 0f
                && mate.Health < self.Health + 30f
                && (mate.Origin - org).LengthSquared() < bestDist2)
            {
                float d2 = (mate.Origin - org).LengthSquared();
                if (d2 < 700f * 700f)
                {
                    bestPl = null;
                    bestDist2 = 0f; // already close to a teammate — no buddy pull needed
                }
                else
                {
                    bestPl = mate;
                    bestDist2 = d2;
                }
            }
        }
        if (bestPl is not null)
            rater.Rate(bot.Origin, bestPl, bestPl.Origin, ratingscale / 2f, 2000f, tier: 1);
    }

    private static Entity? FindBall()
    {
        if (Api.Services is null) return null;
        // The live ball is spawned with classname "keepawayball" (BallEntity.WithKindDefaults, no underscore) for
        // both Keepaway and Team Keepaway — querying the wrong class made the role inert (bots fell back to DM).
        Api.Entities.FindByClass("keepawayball", _scratch);
        for (int i = 0; i < _scratch.Count; i++)
            if (!_scratch[i].IsFreed) return _scratch[i];
        return null;
    }

    // ----------------------------------------------------------------------------------------
    // Nexball (QC havocbot_role_nexball) — carry/shoot the ball into the ENEMY goal
    // ----------------------------------------------------------------------------------------

    /// <summary>
    /// Nexball role (QC havocbot_role_nexball): if carrying the ball, route to the enemy goal to score;
    /// otherwise chase the loose ball (or its carrier). Always also wants items/enemies/roam (a behavioural
    /// collapse of the QC carrier/support roles). Falls back to generic if no ball is on the map.
    /// </summary>
    public static void RoleNexball(BotBrain brain, GoalRater rater)
    {
        var bot = brain.Bot;
        // (Base ships NO nexball bot role at all — QC nexball bots play generic. This role is a port
        // improvement; it still honors the standard goal-rating clock.)
        if (!brain.GoalRatingTimedOut) return;
        brain.BeginGoalRating(rater);

        if (brain.GameType is Nexball nb && nb.BallEntity is Entity ball && !ball.IsFreed)
        {
            if (ReferenceEquals(ball.Owner, bot))
            {
                Entity? goal = FindEnemyNexballGoal(bot);          // carrying → drive to the enemy goal
                if (goal is not null)
                    rater.Rate(bot.Origin, goal, goal.Origin, RatingControlPoint, 100000f, tier: 1);
            }
            else
            {
                Entity target = ball.Owner ?? ball;                // loose / enemy-carried → go get it
                rater.Rate(bot.Origin, target, target.Origin, RatingBall, 100000f, tier: 1);
            }
        }

        BotRoles.GoalrateItems(brain, rater, bot.Origin, 8000f);
        BotRoles.GoalrateEnemyPlayers(brain, rater, bot.Origin, 6000f);
        BotRoles.GoalrateRoamWaypoints(brain, rater, bot.Origin, 3000f);
        rater.End();
    }

    private static Entity? FindEnemyNexballGoal(Player bot)
    {
        if (Api.Services is null) return null;
        Api.Entities.FindByClass("nexball_goal", _scratch);
        for (int i = 0; i < _scratch.Count; i++)
        {
            Entity g = _scratch[i];
            if (!g.IsFreed && g.GtHomeTeam != (int)bot.Team) return g; // score in the enemy team's goal
        }
        return null;
    }

    // ----------------------------------------------------------------------------------------
    // Assault (QC havocbot_role_ass) — attack / defend the objective destructible walls
    // ----------------------------------------------------------------------------------------

    /// <summary>
    /// Assault role (QC havocbot_role_ast_offense / havocbot_role_ast_defense + havocbot_goalrating_ast_targets):
    /// route to the objective destructible walls whose linked objective is currently ACTIVE (QC filters
    /// <c>0 &lt; hlth &lt; ASSAULT_VALUE_INACTIVE</c> — a not-yet-active or already-fallen wall isn't a goal), with
    /// the QC ast-targets ratingscale (20000). The attack/defend split only differs in the enemy-player radius (QC
    /// 650 offense vs 3000 defense). Both rate items + enemies + the targets.
    ///
    /// Three QC behaviours implemented here:
    /// <list type="bullet">
    ///   <item>120s role timeout (QC <c>havocbot_role_timeout</c>): after 120s the role resets so the bot
    ///     re-evaluates its strategy rather than being stuck on a single dead path forever.</item>
    ///   <item>2s attack-time commitment (QC <c>havocbot_attack_time</c>): once the bot has PVS to both the
    ///     approach waypoint and the objective wall, it commits to the approach for 2s without re-rating goals.</item>
    ///   <item>PVS-best-waypoint pick (QC <c>havocbot_goalrating_ast_targets</c> inner waypoint search): instead
    ///     of routing directly to the wall, the role finds the best non-generated waypoint within 500/1000/1500u of
    ///     the wall that has PVS to it, picks the least-visited one (QC <c>.cnt</c> = <see cref="Waypoint.VisitCount"/>),
    ///     and routes to that waypoint — matching QC's PVS-approach-path selection for bots attacking objectives.</item>
    /// </list>
    /// The active-objective filter is read back through the Assault POJO chain (DestructibleFor → DecreaserRef →
    /// ObjectiveRef.Active), which is the port's authoritative objective health.
    /// </summary>
    public static void RoleAssault(BotBrain brain, GoalRater rater)
    {
        var bot = brain.Bot;
        float now = Api.Clock.Time;

        // QC havocbot_role_ast_offense/defense: dead → clear attack_time + reset role. In the port the dead
        // early-return in ThinkProduce clears AssaultAttackTime and never calls the role, so this is defensive.
        if (bot.IsDead)
        {
            brain.AssaultAttackTime = 0f;
            brain.AssaultRoleTimeout = 0f;
            return;
        }

        // QC: Set the role timeout if not yet stamped; reset + bail if it expired.
        if (brain.AssaultRoleTimeout == 0f)
            brain.AssaultRoleTimeout = now + 120f;
        if (now > brain.AssaultRoleTimeout)
        {
            brain.AssaultRoleTimeout = 0f;
            return;
        }

        // QC: if(this.havocbot_attack_time > time) return — bot is committed to the current push.
        if (brain.Nav.HasGoal && now < brain.AssaultAttackTime)
            return;

        // QC: rating gated on the strategy clock (navigation_goalrating_timeout).
        if (!brain.GoalRatingTimedOut) return;
        brain.BeginGoalRating(rater);

        var asl = brain.GameType as Assault;
        bool attacker = asl is not null && (int)bot.Team == asl.AttackerTeam;

        // QC havocbot_goalrating_ast_targets: for each active-objective destructible, find the best nearby
        // PVS-visible non-generated waypoint and route to it rather than directly to the wall. This gives the
        // bot an approach path the nav-graph can actually resolve, and the PVS check ensures the bot can see
        // (and thus shoot) the objective from that waypoint. ratingscale = 20000 (RatingGenerator).
        if (asl is not null && Api.Services is not null && brain.Network is not null)
        {
            Api.Entities.FindByClass("func_assault_destructible", _scratch);
            for (int i = 0; i < _scratch.Count; i++)
            {
                Entity wall = _scratch[i];
                if (wall.IsFreed) continue;
                Assault.Destructible? d = asl.DestructibleFor(wall);
                // QC IL_EACH(g_assault_destructibles, it.bot_attack): only a still-alive, shootable wall is a
                // bot target — Destructible.Active is the port's bot_attack mirror (cleared the instant the wall
                // is destroyed in DamageDestructible). PLUS the QC inner-loop active-objective filter
                // (0 < hlth < ASSAULT_VALUE_INACTIVE): a wall whose objective is inactive/destroyed isn't a goal.
                if (d is null || !d.Active || d.Destroyed
                    || d.DecreaserRef?.ObjectiveRef is not { Active: true })
                    continue;

                // QC: center of the wall's bbox (0.5 * (absmin + absmax)).
                Vector3 wallCenter = wall.AbsMin != wall.AbsMax
                    ? (wall.AbsMin + wall.AbsMax) * 0.5f
                    : wall.Origin;

                var bestWp = PickApproachWaypoint(brain, rater, wallCenter, 500, 1500);
                if (bestWp is not null)
                {
                    // QC: navigation_routerating(this, best, ratingscale, 4000) — route to the waypoint.
                    rater.Rate(bot.Origin, null, bestWp.Origin, RatingGenerator, 4000f, tier: 1);
                    // QC: ++best.cnt — load-balance bots across waypoints near the same objective.
                    bestWp.VisitCount++;

                    // QC: havocbot_attack_time = 0; then set to time+2 if bot has PVS to both wall and waypoint.
                    brain.AssaultAttackTime = 0f;
                    Vector3 botEye = bot.Origin + bot.ViewOfs;
                    if (Api.Trace.CheckPvs(botEye, wallCenter)
                        && Api.Trace.CheckPvs(botEye, bestWp.Origin))
                    {
                        brain.AssaultAttackTime = now + 2f;
                    }
                }
                else
                {
                    // No waypoints near this destructible — fall back to rating the wall directly (so bots still
                    // converge on the objective even on unwaypointed maps).
                    rater.Rate(bot.Origin, wall, wallCenter, RatingGenerator, 100000f, tier: 1);
                }
            }
        }
        else if (asl is not null && Api.Services is not null)
        {
            // Network absent (headless/no-waypoints): rate walls directly so bots still push.
            Api.Entities.FindByClass("func_assault_destructible", _scratch);
            for (int i = 0; i < _scratch.Count; i++)
            {
                Entity wall = _scratch[i];
                if (wall.IsFreed) continue;
                Assault.Destructible? d = asl.DestructibleFor(wall);
                // QC it.bot_attack (alive shootable wall) + the active-objective filter (see the network branch).
                if (d is null || !d.Active || d.Destroyed
                    || d.DecreaserRef?.ObjectiveRef is not { Active: true })
                    continue;
                rater.Rate(bot.Origin, wall, wall.Origin, RatingGenerator, 100000f, tier: 1);
            }
        }
        else
        {
            // No POJO chain (headless/edge): fall back to the nearest wall so bots still converge on the objective.
            Entity? wall = NearestByClass(bot.Origin, "func_assault_destructible");
            if (wall is not null)
                rater.Rate(bot.Origin, wall, wall.Origin, RatingGenerator, 100000f, tier: 1);
        }

        // QC havocbot_goalrating_items(this, 30000, org, 10000); enemyplayers(this, 10000, org, 650|3000).
        BotRoles.GoalrateItems(brain, rater, bot.Origin, 10000f, 30000f);
        BotRoles.GoalrateEnemyPlayers(brain, rater, bot.Origin, attacker ? 650f : 3000f);
        BotRoles.GoalrateRoamWaypoints(brain, rater, bot.Origin, 3000f);
        rater.End();
    }

    // ----------------------------------------------------------------------------------------
    // CTS (QC sv_cts.qc havocbot_role_cts) — run the course: route to the next race checkpoint waypoint
    // ----------------------------------------------------------------------------------------

    /// <summary>
    /// CTS bot role (QC <c>havocbot_role_cts</c>): route the bot to its next expected race checkpoint. QC walks
    /// <c>g_racecheckpoints</c> and route-rates every checkpoint whose <c>.cnt</c> matches the bot's
    /// <c>.race_checkpoint</c>, so the bot heads to the next touchable gate.
    /// </summary>
    public static void RoleCts(BotBrain brain, GoalRater rater)
    {
        var bot = brain.Bot;
        if (brain.GameType is not Cts cts || bot is not Player p)
        {
            BotRoles.RoleGeneric(brain, rater);
            return;
        }

        if (!brain.GoalRatingTimedOut) return;
        brain.BeginGoalRating(rater);

        Cts.CtsState st = cts.GetState(p);
        foreach (Entity gate in cts.Timers)
        {
            if (cts.IsNextCheckpoint(gate, st))
                rater.Rate(bot.Origin, gate, gate.Origin + (gate.Mins + gate.Maxs) * 0.5f, RatingRaceCheckpoint, 5000f, tier: 1);
        }
        foreach (Entity gate in cts.Checkpoints)
        {
            if (cts.IsNextCheckpoint(gate, st))
                rater.Rate(bot.Origin, gate, gate.Origin + (gate.Mins + gate.Maxs) * 0.5f, RatingRaceCheckpoint, 5000f, tier: 1);
        }

        rater.End();
    }

    // ----------------------------------------------------------------------------------------
    // Race (QC sv_race.qc havocbot_role_race) — run the track: route to the next race checkpoint
    // ----------------------------------------------------------------------------------------

    /// <summary>
    /// Race bot role (QC <c>havocbot_role_race</c>, sv_race.qc:18): route the bot to its next expected race
    /// checkpoint. QC walks <c>g_racecheckpoints</c> and route-rates every checkpoint whose <c>.cnt</c> matches the
    /// bot's <c>.race_checkpoint</c> (with -1 → ANY checkpoint), so the bot heads to the next gate in sequence; each
    /// is rated with QC's enormous 1000000/5000 routerating so the track goal dwarfs items/enemies. Unlike CTS,
    /// Race has real intermediate <c>trigger_race_checkpoint</c> entities (<see cref="Race.Checkpoints"/>), so the
    /// bot's <see cref="Race.RaceState.NextCheckpoint"/> selects exactly which gate(s) to head for. Falls back to the
    /// generic role if the Race gametype isn't resolvable.
    /// </summary>
    public static void RoleRace(BotBrain brain, GoalRater rater)
    {
        var bot = brain.Bot;
        if (brain.GameType is not Race race || bot is not Player p)
        {
            BotRoles.RoleGeneric(brain, rater);
            return;
        }

        if (!brain.GoalRatingTimedOut) return;
        brain.BeginGoalRating(rater);

        // QC: int cp = this.race_checkpoint; (the bot's expected next checkpoint, -1 = none yet → match ANY).
        Race.RaceState st = race.GetState(p);
        int cp = st.NextCheckpoint; // -1 = expect the start line / any; >=0 = that specific gate

        Entity? goal = null;
        for (int i = 0; i < race.Checkpoints.Count; i++)
        {
            Entity it = race.Checkpoints[i];
            if (it.IsFreed) continue;
            // QC: if(it.cnt == cp || cp == -1) — rate the gate matching the bot's next checkpoint (or any if -1).
            if (cp == -1 || it.GtCheckpointIndex == cp)
            {
                rater.Rate(bot.Origin, it, it.Origin + (it.Mins + it.Maxs) * 0.5f, RatingRaceCheckpoint, 5000f, tier: 1);
                goal = it;
            }
        }

        // If the expected gate isn't resolvable (e.g. a bot expecting a checkpoint index the map doesn't carry), fall
        // back to rating ALL checkpoints so the bot still moves toward the track rather than freezing.
        if (goal is null)
            for (int i = 0; i < race.Checkpoints.Count; i++)
            {
                Entity it = race.Checkpoints[i];
                if (!it.IsFreed)
                    rater.Rate(bot.Origin, it, it.Origin + (it.Mins + it.Maxs) * 0.5f, RatingRaceCheckpoint, 5000f, tier: 1);
            }

        rater.End();
    }

    // ----------------------------------------------------------------------------------------
    // Invasion — hunt the monster waves
    // ----------------------------------------------------------------------------------------

    /// <summary>QC BOT_RATING_ENEMY-adjacent scale for a live monster as a route goal. Modest — a wave that
    /// spawned across the map is worth walking to, but health/armor between the bot and the monsters still
    /// win when needed.</summary>
    private const float RatingMonster = 2500f;

    /// <summary>
    /// Invasion role (PORT IMPROVEMENT — Base's Invasion bots run havocbot_role_generic and only fight
    /// monsters that wander into view, since QC's goal rating covers players only): rate every LIVE monster
    /// as a route goal so bots actively hunt the wave down instead of roaming until one finds them. Target
    /// acquisition itself is the shared ChooseEnemy monster sweep (QC g_bot_targets); the gametype's
    /// Bot_ForbidAttack hook (players vetoed, QC sv_invasion.qc:426) keeps the fire discipline faithful.
    /// </summary>
    public static void RoleInvasion(BotBrain brain, GoalRater rater)
    {
        var bot = brain.Bot;
        if (!brain.GoalRatingTimedOut) return;
        brain.BeginGoalRating(rater);

        if (Api.Services is not null)
        {
            Api.Entities.FindInRadius(bot.Origin, 15000f, _scratch);
            for (int i = 0; i < _scratch.Count; i++)
            {
                Entity m = _scratch[i];
                if (m.IsFreed || (m.Flags & EntFlags.Monster) == 0) continue;
                if (m.DeadState != DeadFlag.No || m.Health <= 0f) continue;
                Vector3 pos = (m.AbsMin != m.AbsMax) ? (m.AbsMin + m.AbsMax) * 0.5f : m.Origin;
                rater.Rate(bot.Origin, m, pos, RatingMonster, 2000f, tier: 1);
            }
        }

        BotRoles.GoalrateItems(brain, rater, bot.Origin, 10000f);
        BotRoles.GoalrateRoamWaypoints(brain, rater, bot.Origin, 3000f);
        rater.End();
    }

    private static Entity? NearestByClass(Vector3 from, string className)
    {
        if (Api.Services is null) return null;
        Entity? best = null; float bestD2 = float.MaxValue;
        Api.Entities.FindByClass(className, _scratch);
        for (int i = 0; i < _scratch.Count; i++)
        {
            Entity e = _scratch[i];
            if (e.IsFreed) continue;
            float d2 = (e.Origin - from).LengthSquared();
            if (d2 < bestD2) { bestD2 = d2; best = e; }
        }
        return best;
    }
}

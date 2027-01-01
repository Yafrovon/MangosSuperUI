using MangosSuperUI.BotLogic.Core;
using MangosSuperUI.BotLogic.Data;
using MangosSuperUI.BotLogic.Tracking;
using Microsoft.Extensions.Logging;

namespace MangosSuperUI.BotLogic.Planners;

// ============================================================================
// GoalSelector — picks the high-level goal each tick (§6 / § P3).
//
// Arbitration: "quest if there's a pickable quest, else grind." Records WHY on
// ctx.GoalReason every tick so FleetReport can explain the decision — the
// arbitration is observable state, not a throwaway log. The reason carries the
// decisive counts: `q av=N pick=M` (av = quests available to this bot at its
// level; pick = those that pass the pick filter). av=0 ⇒ a gate (race/class/
// level/prereqs/done); av>0,pick=0 ⇒ the pick filter (kill-only — most content
// is item/GO, the later layer); pick>0 ⇒ questing.
//
// One graph scan: GetAvailableQuests once, pick derived via QuestPlanner.IsPickable.
// Fine for a small fleet; throttle/cache per bot if the roster grows.
// ============================================================================
public sealed class GoalSelector
{
    private readonly QuestGraphLoader _quests;
    private readonly ILogger<GoalSelector> _log;

    // [GRIND-LOCK RELEASE] (FINDING_003) A grind-lock that lands no real kills for this long is
    // unproductive — the bot is committed to grinding a spot with no valid targets (216 bots were
    // idling at 100% HP in cities). If questing has become viable again (deferrals expired) we release
    // the lock early rather than idle out the full 20-min window. A genuinely PRODUCTIVE grind-lock
    // kills well inside this, so its LastKillUtc stays fresh and it is never released.
    private const double UnproductiveGrindLockSec = 240;   // 4 min with zero real kills = the lock isn't working

    // [GRIND-LOCK RELEASE] retry spacing. The release check (IsPickable + InReach) models LESS than
    // what BuildBatch needs to actually dispatch (path-safety, objective rails, giver resolution…), so
    // a quest can read "workable" forever while the batch instantly exhausts and re-locks. Without
    // spacing, that closes a release⇄re-lock livelock at tick speed — and each re-entry fires a
    // SET_TASK whose ack MarkProgress()es, so the wedge breaker never sees it (observed 2026-08-08:
    // ~68k releases/20min fleet-wide, dozens of bots at ~1.3Hz). One attempt per window; a release
    // that leads to REAL questing clears the lock and never comes back here.
    private const double GrindLockReleaseRetrySec = 300;   // one early-release attempt per 5 min per bot

    // Crater this and the bot breaks for a vendor (mirrors MaintenancePlanner's gate).
    private const int DurabilityVendorThreshold = 30;

    // Minimum copper before a training trip. The REAL affordability gate is in C++ (TRAIN_AT_NPC
    // only buys ranks the bot can pay for), and what it can't afford waits for the next LEVEL_UP's
    // gold — so this only needs to avoid a pointless trek for a stone-broke bot far from a trainer.
    // Kept at 0 for now: low-level bots run single-digit copper, the starting trainer is steps away,
    // and untrained is why they can't kill — so always attempt when flagged. Raise it later only if
    // far-from-trainer high-level bots start making wasted trips.
    private const long TrainGoldFloor = 0;

    public GoalSelector(QuestGraphLoader quests, ILogger<GoalSelector> log)
    {
        _quests = quests;
        _log = log;
    }

    /// <summary>How long the hunt has brought nothing. A lock counts from its own beginning: Haldbeard's was released after 14 seconds because the last kill
    /// lay before the death, and the walk to another ground ended 45 yards from the body, where the same murlocs killed twice more (Dec 28, 2026,
    /// 23:17, FAULTS 172).</summary>
    internal static double LockIdleSeconds(BotContext ctx, DateTime now)
        => (now - (ctx.NormalRules && ctx.Identity is { } id && id.GrindLockSince > ctx.LastKillUtc ? id.GrindLockSince : ctx.LastKillUtc)).TotalSeconds;

    /// <summary>Is it time to ask whether a quest is worth more than this hunt? Not on the way to the hunting ground: nobody kills much there, and the walk has an end of its own (FAULTS 273).</summary>
    internal static bool MayBreakOff(BotContext ctx, DateTime now)
        => ctx.Identity is { } id && !(id.GrindLockReleaseCooldownUntil is DateTime until && now < until) && LockIdleSeconds(ctx, now) > UnproductiveGrindLockSec
           && !(ctx.NormalRules && id.GrindRelocateMoveIssued && ctx.Pending is { CommandType: "MOVE_TO" });

    /// <summary>The party was on its way to a merchant a moment ago and only had to gather first. In that very gap Aeramar, bags full, set out alone for other merchants 1,200 and 1,500 yards off,
    /// three times in ten minutes, and the four went after (main world, Dec 30, 2026, 23:02 to 23:15, FAULTS 319).</summary>
    /// <remarks>And before it has set out as well: risen with worn gear, the own rule sent each to a smith in the same moment, and the shared trip never came about, because now one was busy. 45 trips
    /// alone over 500 yards in 24 hours; without its only healer party H had eleven deaths in 25 minutes (main world, Dec 31, 2026, 02:52 to 03:17, FAULTS 323). So: together, unless the
    /// party has given it up, knows no merchant, or nothing has come of it for eight minutes.</remarks>
    internal static bool PartyShops(BotContext ctx, DateTime now)
    {
        if (!ctx.NormalRules || ctx.Identity is not { IsGrouped: true }) return false;   // cb:fold pure judgement, the caller names the outcome
        if (ctx.PartyShopsUtc is DateTime last && now - last < TimeSpan.FromMinutes(4)) return true;   // cb:fold as above
        if (ctx.MayShopAloneUtc is DateTime alone && now - alone < TimeSpan.FromMinutes(5)) return false;   // cb:fold as above
        return ctx.NeedsShopSinceUtc is not DateTime since || now - since < TimeSpan.FromMinutes(8);
    }

    public Goal Select(BotContext ctx, BotStateSnapshot snap)
    {
        // Dead preempts everything → Maintenance (death recovery) until alive again.
        // MUST be first: a bot can die mid-quest with ctx.Quest still live, which the
        // "stay the course" line below would otherwise hold (→ stuck-dead, the bug
        // this fixes). MaintenancePlanner drives RESURRECT; the bot leaves Maintenance
        // automatically when STATE next reports isDead=false.
        if (ctx.Dead)
        {
            // [HUB-ERRAND] Death clears the errand run (§3 guard): consume the run token so the
            // post-rez tick resumes FOLLOW beside the party, not a half-finished round. The stamp
            // itself lives on the bridge connection and lapses on its own clock — consuming here
            // only retires THIS run; a fresh "do your rounds" re-arms with a new timestamp.
            if (ctx.InPlayerParty && snap.HubErrandUntil is DateTime deadHu)
            {
                CircuitTrace.Hit(ctx.Guid, "goal: death consumed hub-errand token");
                ctx.HubErrandDone = deadHu;
            }
            ctx.GoalReason = "dead";
            CircuitTrace.Hit(ctx.Guid, "goal: dead -> maintenance");
            return Goal.Maintenance;
        }

        // Post-rez heal hold: the bot is ALIVE again but MaintenancePlanner has not yet
        // healed it to full. Stay in Maintenance so it does NOT resume questing/grinding
        // at 50% HP — re-engaging low is the death spiral the heal phase exists to break.
        // Cleared the moment the planner marks HealDone and returns Complete() (→ Idle →
        // normal reselect next tick, now at ~full HP). Reads the carried scratch, which is
        // still present because the goal hasn't changed off Maintenance through the rez.
        if (ctx.Goal == Goal.Maintenance && ctx.Maintenance is { RezSent: true, HealDone: false })
        {
            ctx.GoalReason = "healing";
            CircuitTrace.Hit(ctx.Guid, "goal: post-rez heal hold");
            return Goal.Maintenance;
        }

        // Teleport-assist round-trip in flight — hold the CURRENT goal so nothing preempts the short
        // hop-in / do-business / hop-back. Set by a planner (Training / Maintenance) when a final
        // approach to a service NPC no_paths in the vicinity. Sits AFTER dead/heal (which null
        // ctx.Teleport on their preempting goal change) and AHEAD of every trigger below, so a
        // durability emergency / grind-lock can't yank the bot mid-warp — it fires next tick once the
        // round-trip releases. ctx.Teleport is only ever set while ctx.Goal is the planner's goal.
        if (ctx.Teleport != null)
        {
            ctx.GoalReason = $"teleport:{ctx.Teleport.Phase}";
            CircuitTrace.HitNote(ctx.Guid, "goal: teleport round-trip hold", ctx.GoalReason);
            return ctx.Goal;
        }

        // [PLAYERPARTY] Escort hold (2026-07-07) — a REAL player invited this bot to their
        // party (C++ pparty on STATE). The human is the coordinator and C++ owns the whole
        // behaviour (PlayerParty doctrine: follow the boss, assist his targets, defend him,
        // healers heal); C# goes hands-off. Goal.Idle has no planner, and the goal CHANGE
        // fires SET_TASK IDLE via EnterGoalAsync — the one command that parks C++'s task
        // machinery cleanly. The held objective is cleared so the reconcile can never try
        // to re-issue a pre-invite quest/grind leg into the escort. Sits AFTER dead/healing
        // (a dead companion still gets the plain in-place rez — right when the party is
        // standing there) and the teleport hold (let a committed hop land), and BEFORE the
        // vendor/training/group/quest machinery — none of that runs while a human leads.
        // Leaving the party clears the flag on the next STATE and normal selection resumes.
        if (ctx.InPlayerParty)
        {
            ctx.ClearObjective();

            // [HUB-ERRAND] "do your rounds" (2026-07-08 §3): the boss armed a run token in party
            // chat (BotBridgeService CHAT_RECV recognizer -> conn.State.HubErrandUntil -> this
            // snapshot). Run the hub errand under Goal.Vendoring — verified unclaimed by any
            // planner — while the stamp is LIVE and UNCONSUMED. The timestamp IS the run token:
            // HubErrandPlanner stamps ctx.HubErrandDone = the stamp on completion/abort (and the
            // dead branch above does the same on a death), so each command runs exactly once;
            // expiry ("lets move" nulls the stamp, or the 4-min window lapses) auto-reverts to
            // the Idle follow hold below, whose goal change SET_TASK IDLEs C++ back into
            // formation. Sits INSIDE the player-party branch by construction: no human party,
            // no errand. The teleport hold above still pins a committed assist round-trip.
            if (snap.HubErrandUntil is DateTime hubUntil
                && DateTime.UtcNow < hubUntil
                && ctx.HubErrandDone != hubUntil)
            {
                ctx.GoalReason = "hub-errand";
                CircuitTrace.Hit(ctx.Guid, "goal: hub-errand run under player party");
                return Goal.Vendoring;
            }

            ctx.GoalReason = "player-party";
            CircuitTrace.Hit(ctx.Guid, "goal: player-party escort hold -> idle");
            return Goal.Idle;
        }

        // Vendor/repair errand hold — keep the bot in Maintenance while a vendor trip is
        // in flight (ctx.Service), exactly as the heal-hold pins it post-rez. Without this
        // the goal would flip on the next Select mid-trip and ResetScratch would wipe the
        // errand. Cleared when MaintenancePlanner nulls ctx.Service (done / give-up).
        if (ctx.Goal == Goal.Maintenance && ctx.Service is { Phase: not VendorPhase.None })
        {
            ctx.GoalReason = "vendor";
            CircuitTrace.Hit(ctx.Guid, "goal: vendor errand hold");
            return Goal.Maintenance;
        }

        // Training errand hold — keep the bot in Training while a trainer trip is in flight
        // (ctx.Train), exactly as the vendor hold pins it. Without this the goal would flip on the
        // next Select mid-trip and ResetScratch would wipe the errand. Cleared when TrainingPlanner
        // nulls ctx.Train (done / give-up).
        if (ctx.Goal == Goal.Training && ctx.Train != null)
        {
            ctx.GoalReason = "training";
            CircuitTrace.Hit(ctx.Guid, "goal: training errand hold");
            return Goal.Training;
        }

        // Self-maintenance trigger — cratered durability (gear about to break) or no free
        // bag slots (can't loot) routes the bot to a vendor via MaintenancePlanner's vendor
        // branch. Cooldown-gated (set on give-up / completion) so a borderline reading can't
        // thrash; a repair restores durability to full and selling frees slots, so it self-
        // clears. Sits ahead of "stay the course" so a low-durability emergency preempts a
        // quest (its leg is resumed from the log afterward).
        //
        // GROUP SUPPRESSION (GAP G, 2026-07-02): "maintenance is NEVER a solo peel" (only training splits
        // the group). When the coordinator stamped a GroupVendor errand this tick (its Update runs BEFORE
        // this selector, so ctx.GroupOrder.Phase already reflects the decision), the member must FOLLOW
        // the group to the shared vendor via the group branch below -- NOT peel solo here. So skip the
        // solo peel while GroupVendor is stamped. Deliberately NOT suppressed when the member is grouped
        // but GroupVendor was NOT stamped this tick (e.g. no vendor reachable from the anchor, so the
        // coordinator fell through to questing): there the solo peel is the intended backstop the
        // coordinator's own fall-through promises, so a genuinely broke-gear member is never stranded.
        ctx.NeedsShopSinceUtc = ctx.RepairDueBelow(DurabilityVendorThreshold) || ctx.FreeSlots <= 0 ? ctx.NeedsShopSinceUtc ?? DateTime.UtcNow : null;
        bool groupHandlingVendor = ctx.GroupOrder.Phase == GroupPhase.GroupVendor || PartyShops(ctx, DateTime.UtcNow);
        if (!groupHandlingVendor
            && !(ctx.Identity?.VendorCooldownUntil is DateTime vc && DateTime.UtcNow < vc)
            && (ctx.RepairDueBelow(DurabilityVendorThreshold) || ctx.FreeSlots <= 0 || ctx.SupplyTripDue(DateTime.UtcNow)))
        {
            ctx.GoalReason = ctx.RepairDueBelow(DurabilityVendorThreshold) ? "repair" : ctx.FreeSlots <= 0 ? "bags-full" : "supplies";
            CircuitTrace.HitNote(ctx.Guid, "goal: self-maintenance trigger", ctx.GoalReason);
            return Goal.Maintenance;
        }

        // Group execution directive (grouping §3) — the god bot stamped this bot's group a phase this
        // tick (travel / accept / shared objective / turn-in / hold / group-train). Work it as a TEAM
        // (Questing → QuestPlanner.DriveGroup executes the stamped phase for this bot; the combat
        // directive focus-fires the shared mob). Sits AFTER the survival hard-needs (dead / heal /
        // teleport / vendor) so a dying or broke-gear member still peels, and BEFORE solo training /
        // grind-lock / questing so a GROUPED bot never wanders off to train or grind ALONE while the
        // team has work.
        //
        // ONE exception: GroupPhase.GroupTrain (§4). That phase means the coordinator has ALREADY
        // authorized a group-gated training round (every present member cleared TrainBaselineLevel+2)
        // — so a member that itself still owes a trainer visit (HasUnlearnedSpells) is let PAST this
        // gate to reach the training trigger below, instead of being held on Questing. A member with
        // nothing new to learn is NOT exempted — it falls into the group branch same as any other
        // phase and stays with the team (grinding the latched objective if one's embedded) until every
        // trainee returns. This is also why a grouped bot no longer solo-trains at spawn or mid-fight:
        // outside GroupTrain, the group phase preempts the training trigger unconditionally.
        // Under normal rules the leave holds for a moment longer: the first one to set out ends the phase for all others.
        bool groupTrainWindow = (ctx.GroupOrder.Phase == GroupPhase.GroupTrain && !ctx.NormalRules || DateTime.UtcNow < ctx.TrainLeaveUntil)
                                 && ctx.Identity is { HasUnlearnedSpells: true };
        if (ctx.GroupOrder.IsActive && !groupTrainWindow)
        {
            ctx.GoalReason = $"group:{ctx.GroupOrder.Phase}";
            CircuitTrace.HitNote(ctx.Guid, "goal: group directive -> team questing", ctx.GoalReason);
            return Goal.Questing;
        }

        // Training trigger — the bot has unlearned class spells AND enough gold to buy something.
        // A broke bot does NOT trek (it'd learn nothing): it keeps questing/grinding to earn, and
        // trains once it can afford it / after the next LEVEL_UP re-flags new spells. Cooldown-gated
        // so an unreachable-trainer / TRAIN_FAIL trip doesn't immediately re-fire. Sits AFTER survival
        // (dead/heal/vendor) and BEFORE grind-lock + questing, so spells are learned before the bot
        // commits to more fighting (the whole point — spell-starved bots can't kill). For a GROUPED
        // bot this only fires when groupTrainWindow just let it through — a solo bot is unrestricted.
        if (ctx.Identity is { HasUnlearnedSpells: true } tid
            && !(tid.TrainCooldownUntil is DateTime tcd && DateTime.UtcNow < tcd)
            && ctx.Copper >= TrainGoldFloor
            && (groupTrainWindow || !ctx.AwaitsTheParty(DateTime.UtcNow)))
        {
            ctx.GoalReason = "train";
            CircuitTrace.Hit(ctx.Guid, "goal: training trigger (unlearned spells)");
            return Goal.Training;
        }

        // Wedge backoff: the no-progress breaker parked this bot (no real progress / fast fail-loop /
        // off-mesh). Sit Idle until it lapses, then resume — it relocates to a fresh cell. Sits AFTER the
        // dead/heal/vendor recovery holds above (recovery still preempts a parked bot) and ahead of the
        // rest. Expires by clock.
        if (ctx.Identity?.WedgeBackoffUntil is DateTime wb && DateTime.UtcNow < wb)
        {
            ctx.GoalReason = $"wedge-backoff {(int)Math.Ceiling((wb - DateTime.UtcNow).TotalSeconds)}s";
            CircuitTrace.HitNote(ctx.Guid, "goal: wedge backoff park", ctx.GoalReason);
            return Goal.Idle;
        }

        // Over the sea to another land: nothing here is worth turning back for (FAULTS 198). Repairs, lessons and the dead come first, as above.
        if (ctx.NormalRules && ctx.Identity?.Overseas is { } sea && DateTime.UtcNow < sea.Until)
        {
            ctx.GoalReason = $"over the sea to map {sea.To.Map}";
            CircuitTrace.HitNote(ctx.Guid, "goal: over the sea", ctx.GoalReason);
            return Goal.Grinding;
        }

        // Grind-lock: questing has shelved its way out of all in-reach content (everything
        // currently deferred), so the bot COMMITS to grinding for a window to gain levels rather
        // than oscillating quest⇄grind at tick speed. Sits AFTER the dead/heal/vendor holds above
        // (recovery still preempts a locked grind) and AHEAD of "stay the course" so it overrides
        // a stale live quest. Set by QuestPlanner on a deferral-driven batch exhaust; expires by
        // clock (level-ups do NOT cut it short — the bot earns its hour of XP).
        if (ctx.Identity?.GrindLockUntil is DateTime gl && DateTime.UtcNow < gl)
        {
            // [GRIND-LOCK RELEASE] (FINDING_003) The lock otherwise pins the bot to Grinding for the
            // WHOLE window. If it's UNPRODUCTIVE (no real kill in UnproductiveGrindLockSec — a spot with
            // no valid targets, e.g. a city: 216 bots were idling at 100% HP) AND questing is viable
            // again (a deferral has expired into a pickable, in-reach quest), release the lock and quest
            // instead of idling out the clock. A productive lock keeps LastKillUtc fresh → never released.
            CircuitTrace.Hit(ctx.Guid, "goal: grind-lock window active");
            var glId = ctx.Identity;
            bool released = false;
            if (ctx.NormalRules && glId.NearNow(new Vec4(ctx.Pos.X, ctx.Pos.Y, ctx.Pos.Z, ctx.MapId)) is { Count: > 0 } near)
            {
                // Refused again from here it is aside for good, so this happens once for each (FAULTS 288).
                CircuitTrace.Hit(ctx.Guid, "goal: the hunt ends, what was put aside for its way is near", near[0]);
                glId.GrindLockUntil = null;
                _log.LogInformation("[GOAL] {Name} hunts no longer, the place of [{Ids}] is near now", ctx.Name, string.Join(",", near));
                released = true;
            }
            else if (glId != null && _quests.IsLoaded && MayBreakOff(ctx, DateTime.UtcNow))
            {
                CircuitTrace.Hit(ctx.Guid, "goal: unproductive grind-lock, release check", (DateTime.UtcNow - ctx.LastKillUtc).TotalSeconds);
                glId.PruneExpiredDeferrals();
                var glPick = _quests.GetAvailableQuests(
                        QuestGraphLoader.RaceToBitmask(glId.Race),
                        QuestGraphLoader.ClassToBitmask(glId.ClassId),
                        glId.Level, glId.CompletedQuestIds, at: glId.At)
                    .Where(q => QuestPlanner.IsPickable(q, glId)).ToList();
                int glTier = QuestPlanner.ReachTier(glPick, glId, ctx.Pos.X, ctx.Pos.Y, ctx.MapId, ctx.ZoneId);
                if (glTier >= 0 && glPick.Any(q => QuestPlanner.InReach(q, ctx.Pos.X, ctx.Pos.Y, ctx.MapId,
                        ZoneSafetyMap.GetMaxTravelDistance(glId.Level, ctx.ZoneId, glTier))))
                {
                    CircuitTrace.Hit(ctx.Guid, "goal: grind-lock released early (quest workable)", glTier);
                    glId.GrindLockUntil = null;
                    glId.GrindLockFreedUtc = DateTime.UtcNow;
                    glId.GrindLockReleaseCooldownUntil = DateTime.UtcNow.AddSeconds(GrindLockReleaseRetrySec);
                    _log.LogInformation("[GOAL] {Name} grind-lock released early — unproductive ({S:F0}s no kill) and a quest is workable again (reach t{T})",
                        ctx.Name, (DateTime.UtcNow - ctx.LastKillUtc).TotalSeconds, glTier);
                    released = true;
                }
            }
            if (!released)
            {
                ctx.GoalReason = $"grind-lock {(int)Math.Ceiling((gl - DateTime.UtcNow).TotalMinutes)}m";
                CircuitTrace.HitNote(ctx.Guid, "goal: grind-lock holds -> grinding", ctx.GoalReason);
                return Goal.Grinding;
            }
            // released → fall through to normal quest/grind selection below
        }

        // Stay the course on a live quest.
        if (ctx.Goal == Goal.Questing && ctx.Quest?.Node != null)
        {
            ctx.GoalReason = "in-quest";
            CircuitTrace.Hit(ctx.Guid, "goal: stay the course on live quest");
            return Goal.Questing;
        }

        var id = ctx.Identity;
        if (id == null) { ctx.GoalReason = "no-identity"; CircuitTrace.Hit(ctx.Guid, "goal: no identity -> grind"); return Goal.Grinding; }
        if (!_quests.IsLoaded) { ctx.GoalReason = "graph-loading"; CircuitTrace.Hit(ctx.Guid, "goal: quest graph not loaded -> grind"); return Goal.Grinding; }

        id.PruneExpiredDeferrals();

        int raceBit = QuestGraphLoader.RaceToBitmask(id.Race);
        int classBit = QuestGraphLoader.ClassToBitmask(id.ClassId);
        var avail = _quests.GetAvailableQuests(raceBit, classBit, id.Level, id.CompletedQuestIds, at: id.At);

        // Range gate (OPEN #1) — same map + within the level/zone cap, with a WIDENING scan:
        // if nothing is pickable at the baseline radius, escalate the reach tier so a bot that
        // has drained the local hub heads for the next level-appropriate hub instead of grinding
        // in place. Computed off the SAME QuestPlanner.ReachTier PickFor seeds from, so the goal
        // and the pick never disagree (shared-filter invariant). Tier 0 keeps the old
        // `q av=N pick=M` reason byte-identical; a widened pick appends `reach=tN`. pick=0 with
        // no reach tag = nothing kill-only pickable even widened (the item/GO content ceiling).
        var pickable = avail.Where(q => QuestPlanner.IsPickable(q, id)).ToList();
        int tier = QuestPlanner.ReachTier(pickable, id, ctx.Pos.X, ctx.Pos.Y, ctx.MapId, ctx.ZoneId);
        float cap = ZoneSafetyMap.GetMaxTravelDistance(id.Level, ctx.ZoneId, tier < 0 ? 0 : tier);
        int pick = tier < 0 ? 0
                            : pickable.Count(q => QuestPlanner.InReach(q, ctx.Pos.X, ctx.Pos.Y, ctx.MapId, cap));

        ctx.GoalReason = tier > 0 ? $"q av={avail.Count} pick={pick} reach=t{tier}"
                                  : $"q av={avail.Count} pick={pick}";
        CircuitTrace.HitNote(ctx.Guid, "goal: quest/grind arbitration", ctx.GoalReason);
        return pick > 0 ? Goal.Questing : Goal.Grinding;
    }
}
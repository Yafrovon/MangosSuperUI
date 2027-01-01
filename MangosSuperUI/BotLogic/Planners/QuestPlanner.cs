using MangosSuperUI.BotLogic.Core;
using MangosSuperUI.BotLogic.Data;
using MangosSuperUI.BotLogic.Tracking;

namespace MangosSuperUI.BotLogic.Planners;

// ============================================================================
// QuestPlanner — Goal.Questing (§ P3, the regression-killer) + BATCHING.
//
// Drives the whole BATCH the bot accepted this sweep, not one quest at a time:
//
//   gather -> accept-all -> objective-sweep -> turn-in-all -> reprocess -> (loop)
//
//   * gather: seed on the nearest in-reach giver (zone cap), travel there, then
//     fold in every Pickable quest within BatchRadius of the bot (the hub cluster).
//   * accept-all: visit each unaccepted giver nearest-first, accept its quests.
//   * objective-sweep: work the nearest unmet kill objective across the batch as a
//     section-4 ENRICHED MOVE_TO (creature_entry+grind_radius+kill_count -> C++
//     grinds at the mouth). After each, wait for the next authoritative STATE and recompute -- the
//     server credits a kill to EVERY accepted quest that needs it, so overlapping
//     objectives fall for free. Distance orders PHASES only (near sweep <= BatchRadius,
//     then turn-ins, then the phase-4b lone-far trek) -- it never drops a quest. The one
//     distance HARD gate is the drift rail (2026-07-06): an objective farther than
//     ObjectiveGiverRailYards from its OWN GIVER is anomalous graph data (usedGlobal-tier
//     kill cluster / far BestDropSource) and is never scored or dispatched -- it rides
//     the log like a cross-map leg until it greys (see WithinObjectiveRail).
//   * turn-in-all: only after the close objectives drain, turn in every COMPLETE
//     quest nearest-first (objectives BEFORE turn-ins; turn-ins BEFORE any far trek).
//   * reprocess: re-gather (follow-ups now eligible + locals passed en route) and
//     clear the sweep's deferrals so the far quest competes fresh. It becomes the
//     active target only when a reprocess yields nothing closer.
//
// Carry/drop policy (batching): a shelved quest stays ACCEPTED in the C++ log with
// its progress -- distance NEVER drops a quest, danger NEVER drops a quest
// (path_unsafe blacklists the route and shelves the sweep). The ONLY drop is a
// quest going GREY (out-leveled), via ABANDON_QUEST + BotIdentity.AbandonGrey.
//
// The carried set's durable truth is the C++ log pushed on STATE; the batch
// scratch is rebuilt from it on (re)entry, so shelving survives goal bounces.
//
// Scope: kill, no-objective, and creature-sourced item quests (incl. kill+item). An item
// objective is driven as a grind leg on its best drop creature (auto-loot credits the drop).
// GO-interact and GO-sourced items are phase 2 (a USE_GAMEOBJECT leg); escort needs C++ FOLLOW.
// ============================================================================
public sealed class QuestPlanner : IBotPlanner
{
    private readonly QuestGraphLoader _quests;
    // _spawns / CreatureSpawnLoader: UNUSED on the solo path as of 2026-06-30 (was Scatter() — see below).
    // Kept as a constructor parameter rather than removed: changing the constructor signature risks
    // breaking DI wiring this file can't see (Program.cs registration). Harmless to leave; if grouping
    // ever wants per-bot dispersal again, the injected loader is right here.
    private readonly CreatureSpawnLoader _spawns;
    private readonly ILogger<QuestPlanner> _logger;
    // (removed) ZoneSafetyMap _zones + Random _rng — were used ONLY by RelocateGrindCenter, which is
    // deleted (its sole caller, the overpull relocate, was replaced by the unstick detour 2026-06-29).

    private static readonly TimeSpan TravelDeadline = TimeSpan.FromMinutes(8);    // continuation travel can be long (section 4.11); also the enriched-objective WAIT bound (travel + first kill) — the KILL-push then tightens it to 120s no-kill
    private static readonly TimeSpan InteractDeadline = TimeSpan.FromSeconds(35); // near-instant, unless the giver walks a round and is met or awaited first (Core: 26 s)
    private static readonly TimeSpan DetourDeadline = TimeSpan.FromSeconds(60);   // unstick "kill 1 of whatever" — guard-bypassed pull lands fast; if it can't (truly empty area) the deadline escalates to a normal accepted-quest defer

    private const float GrindRadius = 60f;
    private const float ForceRadius = 150f;     // bot within this of a failed giver/turn-in => WMO last leg -> force_*
    private const int SafetyMargin = 3;         // level-gate = danger_level - margin
    private const int DeferMinutes = 15;
    private const int AbandonAfterDefers = 3;
    private const int QuestStatusComplete = 1;  // VMaNGOS QUEST_STATUS_COMPLETE
    private const double StateFreshCapSec = 6;   // obj_sync: wait up to this long for a post-kill STATE before re-deriving (one 5s heartbeat + margin). Must exceed the STATE interval so we never re-derive off pre-kill counts.
    private const int GroupGrindSentinel = 9999;// group consult: kill_count for the shared-objective grind -- a ceiling never reached (no-WAIT), so C++ grinds the mob indefinitely until the god bot moves the objective. NOT 0 (0 can insta-complete the enriched leg)

    // -- Group-vendor errand (GAP G, 2026-07-02) -- mirror MaintenancePlanner's solo vendor values so a
    // grouped member's sell/repair behaves byte-for-byte like a solo trip; only the ROUTING (one shared
    // NPC the coordinator picked, vs the member picking its own) differs.
    private const int GroupVendorSellKeepQuality = 2;      // == MaintenancePlanner.SellKeepQuality — sell grey+white, keep green+
    private const float GroupVendorArriveYards = 15f;      // == MaintenancePlanner.VendorArriveYards — C++ finds the NPC within 15yd

    // ── GroupGrind (Axiom 1, 2026-07-04) ──
    private const float GroupGrindRadius = 50f;            // the shared grind leash (C++ DoGrindPatrol hops within it)
    private const float GroupGrindConvergeYards = 70f;     // farther than this ON A NEW ORDER -> converge first (radius + slack, so a
                                                           // patrolling member at the leash edge is never yanked into a re-converge)
    private const float GroupGrindArriveYards = 15f;       // converge is done -> arm the grind
    internal const float GroupStrayYards = 25f;
    internal static readonly TimeSpan ConvergeAgain = TimeSpan.FromSeconds(8);
    private const float GroupDefendArriveYards = 12f;      // stand tight on the corpse / rez / healer
    private const float GroupVendorCounterYards = 5f;
    private const int GroupVendorRepairBelowDurability = 70;   // == MaintenancePlanner.RepairRequiredBelowDurability — below this a member still owes a repair even after selling
    private static readonly TimeSpan GroupVendorAckDeadline = TimeSpan.FromSeconds(30);   // == MaintenancePlanner.VendorAckDeadlineSec — SELL_ACK / REPAIR_ACK wait

    // -- Overflow grind (server-authoritative completion) --
    // When the SERVER still reports a kill quest INCOMPLETE (status != 3) but our local
    // QuestNode counts are all met, our requirement is stale/under (a quest_template patch
    // override the graph loaded at patch=0 doesn't have) or the quest has an objective our
    // graph doesn't model. Keep killing past our count so the server's credit can catch up,
    // BOUNDED — after MaxOverflowGrinds with no completion, durably defer it.
    private const int OverflowChunk = 3;        // extra kills per overflow attempt
    private const int MaxOverflowGrinds = 4;     // give-up cap → durable defer (can't finish with this data)
    private const int OverflowDeferMinutes = 60;

    // -- Batching knobs (BotTuning candidates) --
    private const float BatchRadius = 100f;     // cluster radius around a hub: fold these givers into the batch
    private const float OrderSlackYards = 175f; // "within reason" band: legs within this many yards of each other count as equidistant — progress/level decide inside the band, a nearer band still wins outright. The hub-vs-chain knob (BotTuning candidate).
    // A pending hand-in does NOT jump the queue ahead of an unfinished objective that is closer by more than
    // this. 0 = the objective wins whenever it is strictly closer than the ender (ties favor the hand-in, which
    // drains a log slot + unlocks follow-ups). Raise it to bias toward handing in on near-ties. (BotTuning candidate.)
    private const float TurnInYieldSlackYards = 0f;
    private const int BatchCap = 8;             // max quests carried at once (well under the 20-slot log cap)
    private const float GatherRescanYards = 50f;// re-gather for new local givers once moved this far mid-sweep
    private const float NpcReachYards = 10f;    // close enough to interact without a fresh MOVE_TO (C++ searches 15yd)
    private const int MaxReachTier = 3;         // widening scan: 0 = local hub (baseline cap); each tier adds ~900yd (one hub-hop), bounded by ZoneSafetyMap's level-aware ceiling. A bot that has drained the local hub scans OUTWARD for the next level-appropriate hub instead of grinding in place.

    // -- Macro-loop exit (durable shelve + commit-to-grind) --
    // A hard MOVE failure on an accepted quest's objective bumps the SAME unified per-quest fail
    // streak as an attributed death (BotIdentity.QuestFailStreak, also written by MaintenancePlanner).
    // At QuestFailCap the quest is durably deferred for DurableDeferMinutes (the bot stops re-resuming
    // → re-failing it); below the cap it takes the shorter escalating sweep-defer (transient blips).
    // When the batch then exhausts WITH active deferrals, GrindLock the bot for GrindLockMinutes so it
    // grinds for levels instead of oscillating quest⇄grind at tick speed (the spin backoff).
    // Under normal rules every death costs minutes and money: after the second one the quest rests (Dec 28, 2026).
    internal static int FailCap(BotContext ctx) => ctx.NormalRules ? 2 : QuestFailCap;
    private const int QuestFailCap = 3;          // death + no_path share this cap (mirror MaintenancePlanner) -- was 1; one death over-shelved bots into grind-lock
    private const int DurableDeferMinutes = 20;  // the at-cap durable shelve window
    private const int GrindLockMinutes = 20;     // commit-to-grind window on a deferral-driven batch exhaust
    private const int RequirementsRetryMinutes = 2; // requirements_not_met on accept = server-gated eligibility mismatch, not failed work -> transient skip only (never durable grind-lock ammo)

    // -- Red gate (acquisition ceiling; mirrors the grey FLOOR) --
    // A quest whose level is more than RedMargin above the bot is "red" (too hard) and must NOT be
    // NEWLY ACQUIRED. This is the missing upper bound: IsGrey drops out-leveled quests, but nothing
    // stopped an L9 bot from SEEDING an L12 Westfall quest (givers open well below quest level), so a
    // storm-emptied batch got refilled with next-zone, over-level work while in-progress local quests
    // sat shelved. Applied at ACQUISITION only (IsPickable) -- a red quest already in the C++ log is
    // still resumed (step 1 of BuildBatch) so we never abandon committed progress; we just stop GRABBING
    // new reds. Vanilla "red" begins at +5 (GetRedLevel); +4 keeps a one-level safety cushion for a bot
    // that is actively leveling and will reach the quest band within a kill or two.
    // 2026-12-27, vanilla leveling campaign: +4 is far more at level 1 than at level 20. A party of five at level 1 took
    // a level 4 quest (imps of level 3 and 4) and was wiped out, the level 2 quest of the same camp not yet fetched.
    // The same evening, solo at 4 and 5: single opponents three levels above were five of 14 deaths. +2 below ten, +3 after.
    private const int TooStrongMinutes = 15;
    // No way there on foot: over the sea or behind the mountains. A quarter of an hour changes nothing about that (FAULTS 135).
    // Those at the place itself are still there in a quarter of an hour: a party of 19 walked twenty minutes to a statue among shadowhides of 26 (main world, Dec 30,
    // 2026, 00:16, FAULTS 261). In two hours we are a level or two further.
    internal static int ShelfMinutes(string reason) => reason == "no_way" ? 60 : reason == "too_strong_there" ? 120 : TooStrongMinutes;
    internal static int RedMarginAt(int botLevel) => botLevel <= 9 ? 2 : 3;   // newly-acquire only quests whose level <= botLevel + this

    // -- Drift rail (2026-07-06, the continental-drift governor's C# half) --
    // An objective leg farther than this from ITS OWN GIVER is anomalous graph data, not a
    // quest the fleet should walk: the loader's kill resolution is giver-scoped but keeps a
    // usedGlobal tier (nearest cluster >2000yd), and the item BestDropSource pick had NO
    // distance term at all (fixed loader-side the same day) -- both produced legs 3,500-9,000yd
    // out that phase 4b treks to with no cap (PriorityLeg's only exclusion was cross-MAP, and
    // every drift zone in the 2026-07-06 run is map 0). Vanilla 1-15 giver->objective spans
    // measure <=~2,000yd (Hogger ~1,350 from the Goldshire poster is the worst common case), so
    // 2,500 splits legit from pathological cleanly; it also matches the d>2500 trail-B filter.
    // Enforced at SCORING (PriorityLeg) + WORKABILITY (WorkableInLog, so the phase-5 exhaust
    // suppression can't livelock on a railed-only log) + ACQUISITION (IsPickable, shared with
    // GoalSelector) -- deliberately NOT at UnmetLegs emission: suppressing the leg there flips
    // HasUnmet false and reroutes the quest through the phase-2b overflow path, which dispatches
    // NearestCreatureSlot coords with no rail. A railed leg rides the log (carry policy, same as
    // cross-map) until the bot out-levels it and it greys. Turn-ins are deliberately NOT railed:
    // a COMPLETE quest must hand in wherever its ender is (one bounded trip, reward kept).
    private const float ObjectiveGiverRailYards = 2500f;   // BotTuning candidate

    public QuestPlanner(QuestGraphLoader quests, CreatureSpawnLoader spawns, ILogger<QuestPlanner> logger,
        ZoneSafetyMap safety)
    {
        _quests = quests;
        _spawns = spawns;
        _logger = logger;
        _safety = safety;
    }

    private readonly ZoneSafetyMap _safety;

    public Goal Handles => Goal.Questing;

    // ========================================================================
    // PlanNext -- apply the leg whose WAIT just cleared (read from ctx.Step),
    //            then derive the next action from the batch + quest-log state.
    // ========================================================================
    public StepResult PlanNext(BotContext ctx, BotStateSnapshot snap)
    {
        // Group execution directive (grouping §3.2): the god bot stamped ONE shared objective for the
        // whole team this tick. Drive THAT objective instead of this bot's own batch -- every member
        // runs the same coords and the combat directive focus-fires the same mob. The god bot keeps
        // the objective stamped until every eligible holder is done (its server-count gate), so no
        // member runs ahead. None => fall through to the normal solo batch (accept / turn in / pick).
        // We deliberately leave ctx.Quest untouched: when the stamp clears, the solo path resumes the
        // SAME batch from the live log (turning in anything the team just completed).
        if (ctx.GroupOrder.IsActive)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group order active -> drive group");
            return DriveGroup(ctx);
        }

        // A negated/expired WAIT surfaced a failure -> recover (batch-aware).
        if (ctx.Failure != null)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: failure surfaced -> recover");
            return Recover(ctx);
        }

        var q = ctx.Quest;

        // First entry -> new batch scratch, built straight off ctx.QuestLog. That log is fed by the 5s STATE
        // push (the QUERY_QUEST_STATUS pull is retired), so it is already complete C++ ground truth — no
        // per-entry handshake, no re-query throttle, no flood. A reselect that re-enters Questing just rebuilds
        // off the same live log.
        if (q == null)
        {
            // STATE keeps ctx.QuestLog continuously current (the QUERY_QUEST_STATUS pull is retired), and the
            // host only ticks a bot once its first STATE has landed (HasReceivedState), so the log is ground
            // truth right now — build straight off it. No sync handshake, no stale/empty-cache window: a goal
            // bounce (Training / level-up) returns here, BuildBatch resumes EVERY quest still in the C++ log,
            // and the collapse-to-one-quest is structurally impossible.
            CircuitTrace.Hit(ctx.Guid, "quest: first entry, building batch");
            ctx.Quest = q = new QuestScratch();
            BuildBatch(ctx, q);
            RefreshActiveIds(q);
            return Derive(ctx, q);
        }

        // Apply the completed leg (ctx.Step encodes which WAIT just cleared).
        switch (ctx.Step)
        {
            case "obj_sync":
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: obj_sync tick");
                    // After an objective grind completes, wait for the NEXT STATE so ctx.QuestLog reflects the
                    // kills the server just credited before we re-derive — otherwise we'd re-pick a now-satisfied
                    // leg off pre-kill counts. Synced = a STATE landed since we entered this step (stamp is the
                    // STATE arrival time, set in Sense); StateFreshCapSec (one heartbeat + margin) is the
                    // fallback if the heartbeat stalls. This replaces the old QUERY round-trip with the same
                    // freshness guarantee and no pull.
                    if (!Synced(ctx) && ctx.TimeInStepSec < StateFreshCapSec)
                    {
                        CircuitTrace.Hit(ctx.Guid, "quest: obj_sync awaiting fresh STATE", ctx.TimeInStepSec);
                        return StepResult.Wait();
                    }
                    if (StaysAWhile(ctx, q) is { } stay) return stay;   // cb:fold probed inside
                    q.Active = null;      // fresh counts -> derive the next objective
                    break;
                }
            case "to_giver":
                CircuitTrace.Hit(ctx.Guid, "quest: to_giver travel ack");
                // Gate the accept on ACTUAL proximity. The travel leg's TASK_COMPLETE can be a stale or
                // duplicate ack (matches by type, no corr) that lands while the bot is still en route —
                // firing the accept from far away returns npc_not_found. Not actually at the giver →
                // re-issue the travel instead of a doomed interact. The executor's ArrivalGate normally
                // absorbs this; this is the planner-side backstop.
                //
                // In-log abort (re-accept march fix): a QUERY may have landed mid-trip and the log now
                // shows we already hold this quest (it was always in the C++ log; the giver leg was issued
                // off a stale snapshot). Don't finish the walk just to fire a redundant accept -- mark it
                // accepted, drop the leg, and re-derive straight to its objective/turn-in this same tick.
                if (q.Active != null && ctx.QuestLog.ContainsKey(q.Active.QuestId))
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: to_giver aborted - already in log", q.Active.QuestId);
                    q.Active.Accepted = true;
                    _logger.LogDebug("[QUEST] {Name} to_giver aborted -- [{Id}] already in log, resuming (no re-accept walk)",
                        ctx.Name, q.Active.QuestId);
                    q.Active = null;
                    ctx.SetStep("plan");
                    break;
                }
                if (q.Active?.Node.Giver is { } gv)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: to_giver leg live", q.Active.QuestId);
                    if (AtNpc(ctx, gv)) { CircuitTrace.Hit(ctx.Guid, "quest: at giver, accepting"); ctx.SetStep("accept"); return Interact(q.Active, accept: true); }
                    return MoveTo(gv);
                }
                break;
            case "accept":
                CircuitTrace.Hit(ctx.Guid, "quest: accept ack");
                if (q.Active != null)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: accepted, gathering co-located quests", q.Active.QuestId);
                    q.Active.Accepted = true;
                    q.Active = null;
                    // We just accepted AT a giver, so any OTHER quest this giver (or
                    // one within BatchRadius) offers should be folded in and accepted now, before we leave --
                    // otherwise the seed/accept arrives from outside the cluster, grabs only the one quest, and
                    // the 10s en-route Rescan discovers the rest after we have walked off, marching us back (the
                    // accept-then-backtrack waste). Bounded (BatchCap/BatchRadius) and idempotent (adds only new);
                    // resets LastGatherPos so Derive's gated en-route gather this tick no-ops.
                    GatherLocals(ctx, q);
                }
                break;
            case "to_objective":
                CircuitTrace.Hit(ctx.Guid, "quest: enriched objective leg complete, syncing");
                // §4 enriched objective: the MOVE_TO carried creature_entry/grind_radius/kill_count,
                // so C++ engaged the mob on approach (ScanApproachTarget) and ground in place — its
                // single TASK_COMPLETE ("GRIND finished" at kill_count) = THIS objective done. There
                // is NO separate SET_TASK GRIND leg now. Re-sync so opportunistic credit on the OTHER
                // batched quests is seen, then derive the next objective / turn-in. The enriched
                // MOVE_TO never emits "arrived (seam crossed)" (the C++ seam-divert grinds at the
                // mouth), and its one WAIT is the backpressure — the brain can't re-issue under it,
                // so the June-16 seam-cross flood cannot recur.
                ctx.ClearObjective();   // grind leg done — drop Held so the obj_sync tick can't spuriously reconcile
                ctx.SetStep("obj_sync");
                return StepResult.Wait();   // wait for the next STATE (obj_sync re-derives on fresh counts) — pull retired
            case "grind_obj":
                CircuitTrace.Hit(ctx.Guid, "quest: grind leg complete, syncing");
                // TASK_COMPLETE = kill_count reached. Re-sync so opportunistic credit on the
                // OTHER batched quests is seen, then derive the next objective / turn-in.
                ctx.ClearObjective();   // grind leg done — drop Held so the obj_sync tick can't spuriously reconcile
                ctx.SetStep("obj_sync");
                return StepResult.Wait();   // wait for the next STATE (obj_sync re-derives on fresh counts) — pull retired
            case "detour":
                CircuitTrace.Hit(ctx.Guid, "quest: detour kill done, snapping back to objective");
                // The unstick detour's single kill just completed (TASK_COMPLETE "GRIND finished"). The freeze
                // is broken (+1 kill, +XP, and the nearest mob was usually the quest mob itself → often quest
                // credit too). Snap back to the objective: re-sync the log (so any credit the detour kill
                // earned is seen) and re-derive — the still-unmet blocked leg is the nearest, so the bot
                // returns to it; if the kill COMPLETED it, derive advances to turn-in. Same tail as
                // to_objective. Held was cleared at detour-issue (the detour was the commitment); derive
                // re-stamps it. The premature-arrival guard exempts this (it's a grind TASK_COMPLETE, not travel).
                ctx.ClearObjective();
                ctx.SetStep("obj_sync");
                return StepResult.Wait();   // wait for the next STATE (obj_sync re-derives on fresh counts) — pull retired
            case "staying":
                CircuitTrace.Hit(ctx.Guid, "quest: stayed long enough, on to the next");
                ctx.ClearObjective();
                ctx.SetStep("obj_sync");
                return StepResult.Wait();
            case "to_turnin":
                CircuitTrace.Hit(ctx.Guid, "quest: to_turnin travel ack");
                // Same proximity gate as to_giver: a stale/duplicate travel ack must not fire the turn-in
                // from far away (npc_not_found). Re-travel if we're not actually at the ender.
                if (q.Active != null)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: to_turnin leg live", q.Active.QuestId);
                    var npc = TurnInNpc(q.Active);
                    if (AtNpc(ctx, npc)) { CircuitTrace.Hit(ctx.Guid, "quest: at ender, turning in"); ctx.SetStep("turnin"); return Interact(q.Active, accept: false); }
                    return MoveTo(npc);
                }
                break;
            case "turnin":
                CircuitTrace.Hit(ctx.Guid, "quest: turn-in ack");
                if (q.Active != null)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: quest completed", q.Active.QuestId);
                    ctx.Identity?.CompletedQuestIds.Add(q.Active.QuestId);
                    ctx.Identity?.QuestDeferralCounts.Remove(q.Active.QuestId);
                    ctx.Identity?.QuestOverflowGrinds.Remove(q.Active.QuestId);
                    ctx.Identity?.QuestFailStreak.Remove(q.Active.QuestId);   // beat the quest → forget its fail history
                    _logger.LogInformation("[QUEST] {Name} completed [{Id}] \"{Title}\"",
                        ctx.Name, q.Active.QuestId, q.Active.Node.Title);
                    q.Batch.Remove(q.Active);
                    q.Active = null;
                    // Drain follow-ups in place. A turn-in just added this quest to CompletedQuestIds, so any
                    // follow-up gated on it -- frequently offered by the VERY NPC we are standing on (the ender
                    // is often also the next giver) -- is now Pickable. Re-gather HERE so it enters the batch and
                    // the accept phase grabs it in place this same derive, instead of deriving a far objective,
                    // leaving, and having the 10s en-route Rescan walk us all the way back to this NPC to accept
                    // it (the turn-in-then-backtrack waste seen live: complete 5261 at npc 196 -> leave -> rescan
                    // -> return to 196 for follow-up 33). Bounded + idempotent; resets LastGatherPos so Derive's
                    // gated en-route gather this tick no-ops.
                    GatherLocals(ctx, q);
                }
                break;
            case "to_place":
            case "using":
                CircuitTrace.HitNote(ctx.Guid, "quest: deed done, waiting for the log", ctx.Step ?? "");
                // The place itself, or the use, credits on the server. A streak ends a deed that never does (the reward clears it).
                if (q.Active != null && ctx.Identity is { } doer)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: deed tried", q.Active.QuestId);
                    int tried = doer.QuestFailStreak.GetValueOrDefault(q.Active.QuestId, 0) + 1;
                    doer.QuestFailStreak[q.Active.QuestId] = tried;
                    if (tried > DeedTries) { CircuitTrace.Hit(ctx.Guid, "quest: deed brings nothing, shelved", tried); DeferAcceptedQuest(ctx, q.Active, "deed_without_credit"); }
                }
                ctx.SetStep("obj_sync");
                return StepResult.Wait();
            case "to_open":
                CircuitTrace.Hit(ctx.Guid, "quest: where the object should be");
                if (q.Active != null && q.Deed is { ObjectEntry: > 0 } box) return OpenObject(ctx, q.Active, box);   // cb:fold named by the line above
                break;
            case "opening":
                // Emptied: the next one. What came out of it shows in the log.
                CircuitTrace.Hit(ctx.Guid, "quest: object opened, waiting for the log");
                q.DeedSeen.Add(SeenKey(q.Deed, q.DeedPlace.X, q.DeedPlace.Y));
                ctx.SetStep("obj_sync");
                return StepResult.Wait();
            case "to_use":
                CircuitTrace.Hit(ctx.Guid, "quest: where the creature should be");
                if (q.Active != null && q.Deed is { ItemId: > 0 } tool)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: using what the giver handed out", tool.ItemId);
                    return UseThing(ctx, q.Active, tool);
                }
                break;
            case "to_cast":
                CircuitTrace.Hit(ctx.Guid, "quest: to_cast travel ack");
                // Arrived (or a stale/duplicate travel ack) at a cast objective's target. Gate on ACTUAL
                // proximity like to_giver/to_turnin: not truly there -> re-travel; there -> start casting the
                // resolved spell list on the target creature (QUEST_CAST).
                if (q.Active != null)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: cast leg live", q.Active.QuestId);
                    var castObj = ObjectiveAt(q.Active, q.ActiveSlot);
                    if (castObj != null)
                    {
                        CircuitTrace.Hit(ctx.Guid, "quest: cast objective resolved");
                        var spells = CastSpellsFor(q.Active.Node, castObj, q.Active.QuestId);
                        var cp = CastSpot(ctx, castObj);
                        var target = CastTarget(castObj.CreatureEntry, cp.X, cp.Y, cp.Z, castObj.GrindMap);
                        if (!AtNpc(ctx, target)) { CircuitTrace.Hit(ctx.Guid, "quest: not at cast target, re-travel"); return MoveTo(target); }
                        if (spells.Length > 0)
                        {
                            CircuitTrace.Hit(ctx.Guid, "quest: casting quest spell", q.CastIndex);
                            ctx.SetStep("casting");
                            return CastSpell(castObj.CreatureEntry, spells[q.CastIndex], castObj.Count);
                        }
                    }
                }
                break;
            case "casting":
                CircuitTrace.Hit(ctx.Guid, "quest: cast fired (ack)");
                // A QUEST_CAST_ACK cleared this WAIT -> the previous spell FIRED (an expired cast WAIT routes
                // to Recover with Failure.CommandType=="QUEST_CAST" instead, so we only advance on a real ack).
                // Fire the next spell in the kit, or -- once every required spell has landed -- wait for the
                // objective counter to tick on the next STATE (script/column credit), then re-derive (turn-in
                // when the server flips the quest COMPLETE). Same tail as to_objective.
                if (q.Active != null)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: advancing cast kit", q.CastIndex);
                    var castObj = ObjectiveAt(q.Active, q.ActiveSlot);
                    var spells = castObj != null
                        ? CastSpellsFor(q.Active.Node, castObj, q.Active.QuestId)
                        : Array.Empty<int>();
                    q.CastIndex++;
                    if (castObj != null && q.CastIndex < spells.Length)
                    {
                        CircuitTrace.Hit(ctx.Guid, "quest: next kit spell", q.CastIndex);
                        ctx.SetStep("casting");
                        return CastSpell(castObj.CreatureEntry, spells[q.CastIndex], castObj.Count);
                    }
                    ctx.ClearObjective();
                    ctx.SetStep("obj_sync");
                    return StepResult.Wait();   // wait for the next STATE (obj_sync re-derives on fresh counts)
                }
                break;
        }

        RefreshActiveIds(q);
        return Derive(ctx, q);
    }

    // ------------------------------------------------------------------------
    // IsProgressing -- lenient backstop (the real liveness is per-leg WAITs).
    // ------------------------------------------------------------------------
    public bool IsProgressing(BotContext ctx, BotStateSnapshot snap)
    {
        if (ctx.TimeInGoalSec < 30) return true;                 // arm grace on entering Questing   // cb:fold arm grace, no routing information
        return ctx.TimeSinceProgressSec < 300;                   // 5 min no progress + no WAIT => reselect
    }

    public StallAction OnStall(BotContext ctx)
        => StallAction.Of(StallActionKind.ReselectGoal, "quest:no_progress");

    // ------------------------------------------------------------------------
    // Rescan -- en-route interrupt for an objective trek (the BotBrain §3c hook).
    // Called WHILE an enriched-objective MOVE_TO is still in flight (its WAIT carries
    // RescanAtUtc). Re-gather around the bot's CURRENT position, throttled by the same
    // moved->=GatherRescanYards gate so a near-stationary grind no-ops cheaply. If new
    // local givers fold in, drop the in-flight far leg and re-derive -- the closer work
    // wins now; the far quest stays CARRIED (in the batch + the C++ log) and re-competes
    // on the next sweep. Otherwise keep trekking (Wait -> the brain rides the journey out,
    // no re-path). This is the piece that stops a single long trek from monopolizing.
    // ------------------------------------------------------------------------
    public StepResult Rescan(BotContext ctx, BotStateSnapshot snap)
    {
        var q = ctx.Quest;
        if (q == null) { CircuitTrace.Hit(ctx.Guid, "quest: rescan - no scratch, wait"); return StepResult.Wait(); }

        // Throttle: only re-scan once the bot has crossed a gather boundary.
        if (ctx.Pos.Dist2D(q.LastGatherPos) <= GatherRescanYards)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: rescan throttled (no gather boundary)");
            return StepResult.Wait();
        }

        bool added = GatherLocals(ctx, q);
        if (!added)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: rescan - nothing new, ride trek out");
            return StepResult.Wait();          // nothing new on the way -> ride the trek out
        }
        CircuitTrace.Hit(ctx.Guid, "quest: rescan preempts trek (new locals)");

        _logger.LogInformation("[QUEST] {Name} en-route rescan folded in new local quest(s) -- preempting trek",
            ctx.Name);
        q.Active = null;                        // release the in-flight far leg (still carried in the batch)
        return Derive(ctx, q);                  // closer work preempts; far quest re-competes next sweep
    }

    // ========================================================================
    // Derive -- the four-phase priority machine. One action per call.
    // ITERATIVE (bounded for-loop, hard pass cap) so a runaway re-derive can NEVER grow the stack:
    // the cap-outlier that was re-deferred every pass (StackOverflow that took the host down) now
    // degrades to a bounded loop that exits to grind. Logic fix is in phase 4 -- reprocess only on
    // genuinely-new locals (added), never on TagOutliers' STABLE cap-deferrals.
    // ========================================================================
    private StepResult Derive(BotContext ctx, QuestScratch q)
    {
        var next = DeriveNext(ctx, q);
        return HuntsOn(ctx, q, next) ?? next;
    }

    private StepResult DeriveNext(BotContext ctx, QuestScratch q)
    {
        const int MaxDerivePasses = 16;   // legit reprocess is <= BatchCap overflow give-ups + 1 gather; 16 = headroom
        // Solo held-objective hygiene (Held-Objective build §2, solo extension): every fresh derive starts
        // with NO held objective; only an objective leg issued below (re)stamps it. So Held mirrors exactly
        // "the reconcilable solo leg currently in flight" — it survives the in-flight WAIT + a goal bounce
        // (the strand fix), but a turn-in / accept / grind-lock derive leaves it clear, so a stale Grind can
        // not drive a spurious re-issue. Group Held is coordinator-owned and stamped elsewhere (untouched).
        ctx.ClearObjective();
        for (int pass = 0; pass < MaxDerivePasses; pass++)
        {
            // -- 0. grey drop (the ONLY drop) -- one ABANDON per tick for accepted greys --
            var greyAccepted = q.Batch.FirstOrDefault(b => b.Accepted && !b.TurnedIn && IsGrey(b.Node, ctx.Level));
            if (greyAccepted != null)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: grey drop (abandon)", greyAccepted.QuestId);
                _logger.LogInformation("[QUEST] {Name} grey-drop [{Id}] \"{Title}\" (qlvl {Lvl}, bot {Bot})",
                    ctx.Name, greyAccepted.QuestId, greyAccepted.Node.Title,
                    QuestLevelOf(greyAccepted.Node), ctx.Level);
                ctx.Identity?.AbandonGrey(greyAccepted.QuestId);
                q.Batch.Remove(greyAccepted);
                return StepResult.Fire(new BridgeCommand("ABANDON_QUEST", new { quest_id = greyAccepted.QuestId }));
            }
            // Un-accepted greys never enter the batch (filtered in GatherLocals); drop any that slipped in.
            q.Batch.RemoveAll(b => !b.Accepted && IsGrey(b.Node, ctx.Level));

            // En-route discovery: fold in new local givers once the bot has moved enough.
            if (ctx.Pos.Dist2D(q.LastGatherPos) > GatherRescanYards)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: derive - gather boundary crossed");
                GatherLocals(ctx, q);
            }

            // In-log reconcile (re-accept march fix): flip any batch quest the C++ log already shows we
            // hold to Accepted=true so the accept phase never walks the bot to its giver for a redundant
            // accept (the idempotent C++ ack just rubber-stamps it -- the trip is pure wasted travel, hit
            // on every level-up / Training bounce when BuildBatch resumed off a pre-QUERY snapshot).
            ReconcileAcceptedFromLog(ctx, q);

            DropLeftBehind(ctx, q);

            // -- 1. ACCEPT phase -- visit unaccepted givers nearest-first --
            var toAccept = q.Batch.Where(b => !b.Accepted && !b.Failed && b.Node.Giver != null).ToList();
            if (toAccept.Count > 0)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: accept phase", toAccept.Count);
                var bq = Nearest(ctx, toAccept, b => (b.Node.Giver!.X, b.Node.Giver!.Y, b.Node.Giver!.Map));
                if (bq != null)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: giver chosen", bq.QuestId);
                    q.Active = bq;
                    if (AtNpc(ctx, bq.Node.Giver!)) { CircuitTrace.Hit(ctx.Guid, "quest: already at giver, accepting"); ctx.SetStep("accept"); return Interact(bq, accept: true); }
                    ctx.SetStep("to_giver");
                    return MoveTo(bq.Node.Giver!);
                }
            }

            // -- 1b. LOCAL TURN-IN -- hand in any complete quest whose ender is within the immediate
            //      cluster (BatchRadius, the same radius as the gather/accept hub) BEFORE leaving for an
            //      objective. The hub is now drained fully on both sides: accept everything nearby (phase 1),
            //      turn in everything nearby (here). This closes the starvation where a ready hand-in at an
            //      adjacent giver (e.g. an immediate follow-up hub) — and the chain it unlocks — sat behind a
            //      freshly-accepted FAR objective: turn-in was phase 3 (after the objective sweep), so the bot
            //      grabbed a new quest, ground its objective, and never reached the nearby hand-in. DISTANT
            //      enders are deliberately NOT caught here — they fall through to the phase-3 turn-in AFTER the
            //      objective sweep, preserving the "kill in the field, then hand in" no-yo-yo optimization. The
            //      bot is between legs when Derive runs (an in-flight objective leg holds its WAIT), so this is
            //      drain-between-legs, never a mid-travel divert.
            var localComplete = q.Batch.Where(b => b.Accepted && !b.TurnedIn && !b.Failed
                                                   && (IsComplete(ctx, b) || b.Node.TalkOnly(ctx.NormalRules))
                                                   && WithinTurnInCluster(ctx, b)).ToList();
            if (localComplete.Count > 0)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: local turn-in phase", localComplete.Count);
                var bq = Nearest(ctx, localComplete, b => { var l = TurnInNpc(b); return (l.X, l.Y, l.Map); });
                if (bq != null)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: local ender chosen", bq.QuestId);
                    q.Active = bq;
                    var npc = TurnInNpc(bq);
                    if (AtNpc(ctx, npc)) { CircuitTrace.Hit(ctx.Guid, "quest: at local ender, handing in"); ctx.SetStep("turnin"); return Interact(bq, accept: false); }
                    ctx.SetStep("to_turnin");
                    return MoveTo(npc);
                }
            }

            // -- 1c. CAST objective -- a spellcast-credited class quest (priest "Garments of the Light"
            //      5624/5625, mage "Curing the Sick" 6124/6129, etc.). NEVER a grind: travel to the target
            //      creature (often a FRIENDLY NPC you heal) and cast the required spell(s) on it via
            //      QUEST_CAST. Credit lands the standard way -- the objective's MobCounts slot ticks on the
            //      next STATE (script- or column-credited by the core cast path). Worked BEFORE the grind
            //      phases so the enriched MOVE_TO / overflow grind can never target a cast objective's
            //      creature (UnmetLegs / NearestCreatureSlot exclude cast-drivable objectives). Nearest cast
            //      leg on THIS map; a cross-map cast target rides the log (carry policy) like any cross-map leg.
            var withCast = q.Batch.Where(b => b.Accepted && !b.TurnedIn && !b.Failed && !b.Deferred
                                              && HasUnmetCast(ctx, b)).ToList();
            if (withCast.Count > 0)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: cast phase", withCast.Count);
                (BatchQuest Q, CastLeg Leg)? bestCast = null;
                float bestCastD = float.MaxValue;
                foreach (var b in withCast)
                    foreach (var leg in UnmetCastLegs(ctx, b))
                    {
                        if (leg.Map != ctx.MapId) continue;   // cross-map cast target rides the log   // cb:fold per-leg scan, chosen cast leg probed below
                        float d = Dist2(ctx.Pos.X, ctx.Pos.Y, leg.X, leg.Y);
                        if (d < bestCastD) { bestCastD = d; bestCast = (b, leg); }   // cb:fold min-tracking detail, chosen cast leg probed below
                    }
                if (bestCast != null)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: cast leg chosen, dispatching", bestCast.Value.Q.QuestId);
                    return DispatchCastLeg(ctx, q, bestCast.Value.Q, bestCast.Value.Leg);
                }
            }

            // -- 1d. A DEED close by -- a place to reach or a thing to use (normal rules; the counts of such a quest come first).
            var deed = NearestDeed(ctx, q);
            // Every object emptied or taken by others: later again, they come back.
            if (deed == null && q.DeedSeen.Count > 0 && q.Batch.FirstOrDefault(b => b.Accepted && !b.TurnedIn && !b.Failed && !b.Deferred && !IsComplete(ctx, b)
                && b.Node.ItemObjectives.Any(it => Objects(ctx, b.Node, it).Any(d => NearestPlace(ctx, d, null) != null && NearestPlace(ctx, d, q.DeedSeen) == null))) is { } dry)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: no object left, later again", dry.QuestId);
                _logger.LogInformation("[QUEST] {Name} no object left for [{Id}], later again", ctx.Name, dry.QuestId);
                q.DeedSeen.Clear();
                ctx.Identity?.DeferQuest(dry.QuestId, TimeSpan.FromMinutes(6));
                dry.Failed = true;
                return StepResult.Wait();
            }
            if (deed is { } nd && nd.Dist <= LocalYards(nd.Quest.Node, ctx.NormalRules))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: deed close by, dispatching", nd.Quest.QuestId);
                return DispatchDeed(ctx, q, nd);
            }

            // -- 2. NEAR OBJECTIVE -- nearest unmet GRIND LEG, taken ONLY if within the immediate cluster
            //      (BatchRadius). A farther-but-reachable leg is NOT parked here: distance no longer changes
            //      batch membership, only PHASE ORDER. The far leg stays a live candidate and is taken as the
            //      phase-4b lone-far trek, AFTER local turn-ins (phase 1b/3) and a reprocess have had their
            //      shot — so the bot chains the near cluster, turns in for XP, grabs follow-ups, and only
            //      treks to the far one when nothing nearer remains. (This is "deprioritize, don't defer" —
            //      the old reach>cap shelve pulled far quests from the batch and could strand the bot into
            //      grind-lock; that shelve is removed in TagOutliers.)
            var withObj = q.Batch.Where(b => b.Accepted && !b.TurnedIn && !b.Failed && HasUnmet(ctx, b)).ToList();
            var candidates = withObj.Where(b => !b.Deferred).ToList();
            // Carries a near-pick that PriorityLeg chose but the BatchRadius gate below rejected —
            // phase 3 (TURN-IN) consults this so a turn-in can't silently jump the queue ahead of an
            // unmet objective that lost only because it sat just past the cluster radius (see the
            // yield check in phase 3 for the bug this closes). Null unless phase 2 actually computed
            // a candidate and rejected it for distance.
            (BatchQuest Quest, GrindLeg Leg)? nearMiss = null;
            if (candidates.Count > 0)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: near objective phase", candidates.Count);
                TagOutliers(ctx, candidates);                       // red-deprioritize only now (no distance park)
                var live = candidates.Where(b => !b.Deferred).ToList();
                var pick = PriorityLeg(ctx, live, startedGlobal: false);   // near pick: within-band (band -> started -> level -> dist)
                if (pick != null
                    && Dist2(ctx.Pos.X, ctx.Pos.Y, pick.Value.Leg.X, pick.Value.Leg.Y) <= BatchRadius)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: near leg in cluster, dispatching", pick.Value.Quest.QuestId);
                    return DispatchObjectiveLeg(ctx, q, pick.Value);   // near → work it now
                }
                nearMiss = pick;   // null, or FAR → carried into phase 3's yield check; fall through (turn-ins, reprocess, then the phase-4b far trek)
            }

            // -- 2b. OVERFLOW grind -- the SERVER still reports this kill quest INCOMPLETE even
            //      though our local counts are all met. Our QuestNode.Count is stale/under (a
            //      quest_template patch override the graph loaded at patch=0 doesn't carry) or the
            //      quest has an objective our graph doesn't model. Keep killing past our count so
            //      the server can credit it -- BOUNDED by MaxOverflowGrinds, then durably defer
            //      (we can't finish it with this data; back off instead of looping forever). This
            //      is the server-authoritative completion the cannot_reward flood was missing.
            var stuck = q.Batch.Where(b => b.Accepted && !b.TurnedIn && !b.Failed
                                           && b.Node.HasKillObjectives
                                           && !IsComplete(ctx, b)
                                           && !HasUnmet(ctx, b)
                                           && !PlaceMissing(ctx, b)
                                           && !HasUnmetCast(ctx, b)).ToList();   // a pending cast is NOT a stale-count grind -- the CAST phase owns it (never overflow-grind a heal target)
            if (stuck.Count > 0)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: overflow phase (server incomplete past counts)", stuck.Count);
                var oPick = NearestCreatureSlot(ctx, stuck);
                if (oPick != null)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: overflow slot picked", oPick.Value.Quest.QuestId);
                    var bq = oPick.Value.Quest;
                    var o = oPick.Value.Obj;
                    var id = ctx.Identity;
                    int tries = id?.QuestOverflowGrinds.GetValueOrDefault(bq.QuestId, 0) ?? 0;

                    if (tries >= MaxOverflowGrinds)
                    {
                        CircuitTrace.Hit(ctx.Guid, "quest: overflow give-up, durable defer", tries);
                        id?.QuestOverflowGrinds.Remove(bq.QuestId);
                        id?.DeferQuest(bq.QuestId, TimeSpan.FromMinutes(OverflowDeferMinutes));
                        bq.Failed = true;   // carried in the log; resume skips it while deferred
                        _logger.LogInformation("[QUEST] {Name} can't complete [{Id}] \"{Title}\" — server INCOMPLETE after {N} overflow grinds (stale count / unmodeled objective); deferring {Min}min",
                            ctx.Name, bq.QuestId, bq.Node.Title, tries, OverflowDeferMinutes);
                        q.Active = null;
                        continue;
                    }

                    if (id != null) { CircuitTrace.Hit(ctx.Guid, "quest: overflow attempt recorded", tries + 1); id.QuestOverflowGrinds[bq.QuestId] = tries + 1; }
                    q.Active = bq;
                    q.ActiveSlot = oPick.Value.Slot;
                    ctx.SetStep("to_objective");
                    _logger.LogInformation("[QUEST] {Name} overflow grind [{Id}] slot {Slot} (server still INCOMPLETE past our count, try {N}/{Max})",
                        ctx.Name, bq.QuestId, o.Slot, tries + 1, MaxOverflowGrinds);
                    // Real-spawn coord selected by NearestCreatureSlot: the nearest spawn in the
                    // giver-scoped cluster that is not in fleet-wide no-path memory. Carrying that exact
                    // point out of selection keeps scoring and dispatch on one verdict. Routed through
                    // MoveToObjectiveLeg (a GrindLeg with Count=OverflowChunk → kill_count=OverflowChunk,
                    // identical to the retired MoveToObjective).
                    var oleg = new GrindLeg(
                        o.CreatureEntry, oPick.Value.X, oPick.Value.Y, oPick.Value.Z,
                        o.GrindMap, OverflowChunk);
                    ctx.SetObjective(Objective.Grind(ObjectiveSource.SelfSolo,
                        oleg.CreatureEntry, oleg.X, oleg.Y, oleg.Z, oleg.Map,
                        OverflowChunk, bq.QuestId, o.Slot));   // SelfSolo overflow grind — same self-heal anchor
                    return MoveToObjectiveLeg(oleg);
                }

                // A fleet-known no-path destination is not an overflow attempt. If every eligible
                // creature cluster is currently blacklisted, issue nothing and do not consume an
                // attempt; the normal exhaust/reselect path below can choose other work, and these
                // candidates become eligible again when their no-path memory expires.
                CircuitTrace.Hit(ctx.Guid,
                    "quest: overflow blocked, all candidate spawns fleet-known no_path", stuck.Count);
            }

            // -- 3. TURN-IN -- every quest the server says is done, nearest-first (after
            //      objectives, before any far trek). Ready = server COMPLETE (status 3) OR the
            //      quest has NO kill/item objectives at all. The second clause is for a
            //      NO-OBJECTIVE quest (783): it sits at status INCOMPLETE until you hand it in,
            //      so we walk to the ender and the turn-in interaction completes+rewards it.
            //      CRITICAL: the no-objective clause is gated to !HasObjectives, NOT !HasUnmet.
            //      A kill quest must reach server status==3 — turning in on a local "all kills
            //      met" tally is the cannot_reward flood (quest 21: our count says 12/12 done,
            //      server still says INCOMPLETE → reward refused forever). Server is authoritative;
            //      overflow grind (2b) drives a stale-count quest to real completion. !Failed
            //      avoids retrying a turn-in that already bounced this sweep.
            var complete = q.Batch.Where(b => b.Accepted && !b.TurnedIn && !b.Failed
                                              && (IsComplete(ctx, b) || b.Node.TalkOnly(ctx.NormalRules))).ToList();
            if (complete.Count > 0)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: turn-in phase", complete.Count);
                // A goal still in this neighbourhood is finished first; one further off does not hold up a reward that pays for its way.
                var paying = HandInThatPays(ctx, complete);
                if (paying != null && nearMiss is { } close && GoalFirst(ctx, close.Quest.QuestId, Dist2(ctx.Pos.X, ctx.Pos.Y, close.Leg.X, close.Leg.Y),
                        Dist2(ctx.Pos.X, ctx.Pos.Y, TurnInNpc(paying).X, TurnInNpc(paying).Y))) paying = null;   // cb:fold the goal goes first
                var bq = paying ?? Nearest(ctx, complete, b => { var l = TurnInNpc(b); return (l.X, l.Y, l.Map); });
                if (bq != null)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: turn-in target chosen", bq.QuestId);
                    var npc = TurnInNpc(bq);
                    float toEnder = Dist2(ctx.Pos.X, ctx.Pos.Y, npc.X, npc.Y);
                    if (deed is { } sooner && DeedFirst(ctx, sooner.Quest.QuestId, sooner.Dist, toEnder, paying != null, nearMiss is { } goal ? Dist2(ctx.Pos.X, ctx.Pos.Y, goal.Leg.X, goal.Leg.Y) : null))
                    {
                        CircuitTrace.Hit(ctx.Guid, "quest: hand-in yields to a deed near by", sooner.Quest.QuestId);
                        _logger.LogInformation("[QUEST] {Name} hand-in [{TurnId}] {D:F0} yd off waits for the deed of [{Id}], {O:F0} yd", ctx.Name, bq.QuestId, toEnder, sooner.Quest.QuestId, sooner.Dist);
                        return DispatchDeed(ctx, q, sooner);
                    }

                    // YIELD CHECK: a turn-in does not jump the queue ahead of an unfinished objective
                    // that is genuinely closer. Phase 2 only dispatches an unmet leg within BatchRadius
                    // (100yd) — a leg just past that cliff falls through to here UNWORKED even when it
                    // is closer than the turn-in we're about to walk to. Observed live: quest 33's wolves
                    // at d=113 lost the BatchRadius gate by 13yd, so quest 7's turn-in at d=139 went
                    // first — backwards, since 113 < 139. nearMiss is the exact candidate phase 2
                    // rejected for distance this pass; if it's still meaningfully closer than this
                    // turn-in (by more than TurnInYieldSlackYards), work it now instead — this is a
                    // direct distance comparison between two real options, not a hub-radius gate, so no
                    // cap applies here.
                    if (paying != null)
                    {
                        CircuitTrace.Hit(ctx.Guid, "quest: a hand-in that pays for its way", bq.QuestId);
                        if (nearMiss is { } later)
                            _logger.LogInformation("[QUEST] {Name} hands in [{TurnId}] first, {D:F0} yd, before the goal of [{ObjId}] {O:F0} yd off",
                                ctx.Name, bq.QuestId, Dist2(ctx.Pos.X, ctx.Pos.Y, npc.X, npc.Y), later.Quest.QuestId, Dist2(ctx.Pos.X, ctx.Pos.Y, later.Leg.X, later.Leg.Y));
                    }
                    else if (nearMiss != null)
                    {
                        CircuitTrace.Hit(ctx.Guid, "quest: yield check vs near-miss objective");
                        float turnInD = Dist2(ctx.Pos.X, ctx.Pos.Y, npc.X, npc.Y);
                        float objD = Dist2(ctx.Pos.X, ctx.Pos.Y, nearMiss.Value.Leg.X, nearMiss.Value.Leg.Y);
                        if (objD + TurnInYieldSlackYards < turnInD)
                        {
                            CircuitTrace.Hit(ctx.Guid, "quest: turn-in yields to closer objective", objD);
                            _logger.LogInformation(
                                "[QUEST] {Name} turn-in [{TurnId}] yields to closer unmet objective [{ObjId}] (obj d={ObjD:F0} < turnin d={TiD:F0})",
                                ctx.Name, bq.QuestId, nearMiss.Value.Quest.QuestId, objD, turnInD);
                            return DispatchObjectiveLeg(ctx, q, nearMiss.Value);
                        }
                    }

                    q.Active = bq;
                    if (AtNpc(ctx, npc)) { CircuitTrace.Hit(ctx.Guid, "quest: at ender, handing in"); ctx.SetStep("turnin"); return Interact(bq, accept: false); }
                    ctx.SetStep("to_turnin");
                    return MoveTo(npc);
                }
            }

            // -- 4. REPROCESS -- re-gather (follow-ups + new locals) and clear the sweep's
            //      deferrals so the far quest competes fresh. If anything changes, re-derive
            //      once: with closer locals the far one re-defers; with nothing closer it is
            //      no longer an outlier and gets worked (the lone-far trek). Terminates.
            bool added = GatherLocals(ctx, q);
            if (added)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: reprocess - new locals, re-derive");
                foreach (var b in q.Batch) b.Deferred = false;
                continue;
            }

            // -- 4b. FAR OBJECTIVE (the lone-far trek) -- nothing near to grind, no local turn-in pending,
            //      nothing new to gather. NOW take the nearest unmet leg with NO distance cap: a deliberate
            //      trek to a reachable-but-far objective the near sweep (phase 2) skipped. Taken only as a
            //      last resort, so the bot never idles or grind-locks while real in-zone work remains.
            //      Cross-map legs are excluded by PriorityLeg, so a cross-continent objective is never walked
            //      to here — it rides in the log until the bot out-levels it and it greys out (the only drop).
            //      Path-safety (C++ IsPathSafe + the path_unsafe blacklist) still guards the trek itself.
            var farObj = q.Batch.Where(b => b.Accepted && !b.TurnedIn && !b.Failed && !b.Deferred && HasUnmet(ctx, b)).ToList();
            var farPick = PriorityLeg(ctx, farObj, startedGlobal: true);    // far trek: started-global — finish a started quest before starting fresh far work
            if (deed is { } far && far.Dist <= ZoneSafetyMap.GetMaxTravelDistance(ctx.Level, ctx.ZoneId, MaxReachTier)
                && (farPick == null || far.Dist < Dist2(ctx.Pos.X, ctx.Pos.Y, farPick.Value.Leg.X, farPick.Value.Leg.Y)))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: far deed, dispatching", far.Quest.QuestId);
                return DispatchDeed(ctx, q, far);
            }
            if (farPick != null)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: far trek candidate", farPick.Value.Quest.QuestId);
                // TREK DISTANCE CEILING (Tankftw, Dalaran-ish, 2026-08-21). PriorityLeg's only distance guard
                // is the giver->leg RAIL, which is a property of the QUEST (leg-near-its-own-giver), NOT of
                // where the bot stands -- so an accepted quest whose objective sits near its giver but
                // ~10,000yd from the BOT sailed through uncapped. The bot then MOVE_TO'd 10,389yd across the
                // map in pure travel mode (paths AROUND mobs, never engages), ran through hostile camps,
                // bled 100%->0% without fighting back, died, rez'd in place, and re-trekked to die again --
                // exactly the "he just kept running away until he died" the operator watched. Level 17's
                // reach ceiling is ~6000yd; 10,389 is a cross-map suicide march. Cap the trek at the widest
                // sane reach tier: a leg past it is durably shelved (KEPT in the log) so the bot does LOCAL
                // content -- the killable mobs right where it stands -- instead. It re-competes when the bot
                // is closer / higher-level, or when the deferral expires.
                float legDist = Dist2(ctx.Pos.X, ctx.Pos.Y, farPick.Value.Leg.X, farPick.Value.Leg.Y);
                float trekCeiling = ZoneSafetyMap.GetMaxTravelDistance(ctx.Level, ctx.ZoneId, MaxReachTier);
                if (legDist <= trekCeiling)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: far trek within ceiling, dispatching", legDist);
                    return DispatchObjectiveLeg(ctx, q, farPick.Value);
                }
                CircuitTrace.Hit(ctx.Guid, "quest: far trek past ceiling, shelving", legDist);
                _logger.LogWarning("[QUEST] {Name} far trek [{Id}] leg {D:F0}yd exceeds reach ceiling {Cap:F0}yd -- shelving (local content, not a cross-map death march)",
                    ctx.Name, farPick.Value.Quest.QuestId, legDist, trekCeiling);
                DeferAcceptedQuest(ctx, farPick.Value.Quest, "too_far");
                continue;   // re-derive with the far quest shelved -> local seed (above) / grind-lock
            }

            // -- 5. nothing to accept / work / turn in / discover -> batch exhausted --
            // The carried set (incl. any Failed-this-sweep quests still in the C++ log) is resumed on
            // the next entry to Questing. If we got here BY SHELVING (there are active deferrals), the
            // in-reach content is all death/no_path-shelved — commit to grinding for a window so the bot
            // gains levels instead of oscillating quest⇄grind at tick speed (the spin backoff). A
            // genuinely quest-less bot (nothing deferred) skips the lock and grinds via normal
            // arbitration, so it still folds in a quest as it wanders into a fresh hub.
            // GRIND-LOCK INVARIANT (the owed guard). Before stamping a 20-min lock, two gates so the bot
            // can NEVER lock while it still has real work -- the failure seen live (locked at L4 with #33
            // mid-grind 5/8 and #15 unstarted, decided one tick BEFORE the old pull reply landed):
            //   (a) FRESHNESS -- historical pull-era rule, now retired because the complete log rides STATE.
            //   (b) WORKABILITY -- never grind-lock while ANY in-log quest is workable on this map, read
            //       straight off ctx.QuestLog (WorkableInLog), INDEPENDENT of the batch. A quest the batch
            //       dropped (resume filter) or a stale-snapshot race cannot strand the bot. Workable-in-log
            //       but no batch leg = batch starvation, not a real exhaust: reselect (rebuild off the fresh
            //       log), do not lock.
            // (FRESHNESS gate retired.) ctx.QuestLog is fed continuously by STATE (≤ one 5s heartbeat old) and
            // is the complete C++ log, so there is no stale/in-flight snapshot to re-QUERY for before deciding
            // an exhaust — the verdict is always made on current server truth. WORKABILITY still guards the
            // lock: never grind-lock while any in-log quest is workable on this map (read straight off
            // ctx.QuestLog, independent of the batch), so a batch the resume filter dropped or a transient
            // race cannot strand the bot — it reselects and rebuilds off the live log instead.
            int workableId = WorkableInLog(ctx);
            if (workableId != 0)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: exhaust suppressed - workable in log", workableId);
                // LIVELOCK BREAK (Orincat, Darkshore 2026-08-21): the carried set reads "workable in the
                // log" (WorkableInLog has no reach cap) but produced NO dispatchable leg THIS sweep -- every
                // carried objective is past the near-sweep radius and the far trek rejected it (too far /
                // path-shelved from here). Plain reselect just rebuilds the IDENTICAL dead batch: BuildBatch
                // resumes the same in-log quests, none dispatch, WorkableInLog suppresses again -> SET_TASK
                // IDLE at ~3Hz forever while the bot stands in a hub full of pickable quests (GoalSelector
                // read pick>0 the whole time). The empty-batch seed (PickFor, widening reach) that would
                // travel him to a reachable hub NEVER fires because the batch isn't empty -- it's full of
                // unworkable carried quests. So seed it HERE: grab the nearest reachable FRESH pick and let
                // phase-1 accept walk him there to pick up new work. The carried quests stay in the log and
                // re-compete once he's closer; this only ADDS forward motion, it never abandons them.
                var seedId = ctx.Identity;
                if (seedId != null && !q.Batch.Any(b => !b.Accepted && !b.Failed))   // no fresh pick already pending accept
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: carried set unworkable, trying fresh seed");
                    var seed = PickFor(ctx);
                    if (seed != null && !IsGrey(seed, seedId.Level) && !q.Batch.Any(b => b.QuestId == seed.QuestId))
                    {
                        CircuitTrace.Hit(ctx.Guid, "quest: fresh reachable seed added, re-derive", seed.QuestId);
                        q.Batch.Add(new BatchQuest { QuestId = seed.QuestId, Node = seed, Accepted = false });
                        _logger.LogInformation("[QUEST] {Name} carried set unworkable here ([{Id}] workable-in-log but no dispatchable leg) -- seeding fresh reachable pick [{Seed}] \"{Title}\" to travel for new quests",
                            ctx.Name, workableId, seed.QuestId, seed.Title);
                        continue;   // re-derive: phase-1 accept dispatches the walk to the seed's giver
                    }
                }
                CircuitTrace.Hit(ctx.Guid, "quest: batch starvation, reselecting (no grind-lock)", workableId);
                _logger.LogWarning("[QUEST] {Name} exhaust suppressed -- quest [{Id}] still workable in the log (batch starvation, not a real exhaust); reselecting instead of grind-lock",
                    ctx.Name, workableId);
                ctx.Quest = null;
                return StepResult.Block("no_quests");   // reselect -> re-enter -> rebuild off the fresh log
            }
            var lockId = ctx.Identity;
            if (lockId != null && lockId.DeferredQuestIds.Count > 0
                && !(lockId.GrindLockUntil is DateTime gl && DateTime.UtcNow < gl))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: exhausted with deferrals, grind-lock stamped", lockId.DeferredQuestIds.Count);
                lockId.GrindLockUntil = DateTime.UtcNow.AddMinutes(GrindLockMinutes);
                if (lockId.FreedForNothing(DateTime.UtcNow)) CircuitTrace.Hit(ctx.Guid, "quest: the hunt was broken off for nothing, not again in this lock");   // cb:fold as before otherwise
                _logger.LogInformation("[QUEST] {Name} batch exhausted with {N} deferred — grind-lock {Min}min (commit to leveling)",
                    ctx.Name, lockId.DeferredQuestIds.Count, GrindLockMinutes);
            }
            CircuitTrace.Hit(ctx.Guid, "quest: batch exhausted, blocking to reselect");
            ctx.Quest = null;
            return StepResult.Block("no_quests");
        }

        // Pass cap hit -- a re-derive ran away (should not happen with the phase-4 gate). Exit to grind
        // rather than spin: any future loop-class regression becomes a logged no-op, never an SOE.
        CircuitTrace.Hit(ctx.Guid, "quest: derive pass cap hit, exhaust to grind");
        _logger.LogWarning("[QUEST] {Name} derive exceeded {Max} passes -- exhausting to grind (recursion guard)",
            ctx.Name, MaxDerivePasses);
        ctx.Quest = null;
        return StepResult.Block("no_quests");
    }

    private StepResult Recover(BotContext ctx)
    {
        var f = ctx.Failure!;
        ctx.Failure = null;
        var q = ctx.Quest;
        var active = q?.Active;
        if (ctx.Step == "staying") ctx.NoStayBefore = DateTime.UtcNow + TimeSpan.FromMinutes(5);   // cb:fold nothing left here, the next line carries on
        if (q == null || active == null) { CircuitTrace.Hit(ctx.Guid, "quest: recover - no active leg, re-derive"); return StepResult.Wait(); }   // unknown leg -> re-derive next tick

        // The giver walks a round, and the Core has just said where: we go there, three times at most (FAULTS 327).
        if (ctx.NormalRules && f is { CommandType: "QUEST_INTERACT", NpcAt: { } seen } && (ctx.Step == "turnin" ? TurnInNpc(active) : active.Node.Giver) is { } gone && ctx.GoesAfter(gone.NpcEntry, DateTime.UtcNow))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: recover - the giver walks a round, after them", gone.NpcEntry);
            _logger.LogInformation("[QUEST] {Name} goes after {Npc} for [{Id}], at ({X:F0},{Y:F0})", ctx.Name, gone.NpcEntry, active.QuestId, seen.X, seen.Y);
            ctx.SetStep(ctx.Step == "turnin" ? "to_turnin" : "to_giver");
            return MoveTo(gone);
        }

        bool lastLeg = ctx.DistToTarget >= 0 && ctx.DistToTarget < ForceRadius;

        // Eight minutes were the end of every walk, of 1,200 yards as of 6,000: of 169 trips to hand something in 36 broke off like that, and half an hour later the same
        // way began anew (main world, Dec 29, 2026, 20:29 to 00:22, FAULTS 260). Whoever comes nearer goes on, as on the way to a merchant.
        if (ctx.NormalRules && f is { CommandType: "MOVE_TO", Reason: "deadline" } && ctx.WalkCameNearer())
        {
            _logger.LogInformation("[QUEST] {Name} walk of [{Id}] took long but came nearer, {Left:F0} yd left, goes on ({Step})", ctx.Name, active.QuestId, ctx.DistToTarget, ctx.Step);
            if (ctx.Step == "to_turnin") { CircuitTrace.Hit(ctx.Guid, "quest: recover - on to the ender", active.QuestId); return MoveTo(TurnInNpc(active)); }
            if (ctx.Step == "to_giver" && active.Node.Giver is { } giver) { CircuitTrace.Hit(ctx.Guid, "quest: recover - on to the giver", active.QuestId); return MoveTo(giver); }
            q.Active = null;            // an objective or a deed: chosen anew from here, nothing is put aside
            ctx.ClearObjective();
            ctx.SetStep("plan");
            return StepResult.Wait();
        }

        // [FINDING_017 follow-up] fleet-wide no-path memory: one bot's honest no_path
        // teaches every other bot to skip the same pocket for a while (TTL'd; consumed
        // by the grind relocate + DispatchObjectiveLeg). Per-bot defers below unchanged.
        // [FINDING_020] …but ONLY when the failure is about the DEST. A bot whose own start is a
        // navmesh island / WMO pocket / water fails toward EVERY dest instantly; recording those
        // poisoned the shared memory with reachable quest cells (76% of the inflow measured
        // 2026-08-21) and re-armed them in lockstep at every TTL expiry. The core tags such
        // failures start_isolated=1 (probe of the bot's own surroundings); skip them here.
        if (f.Reason is "no_path" or "empty_path" && f.Dest is { } npDest)
        {
            CircuitTrace.HitNote(ctx.Guid, "quest: recover - no_path dest handling", f.Reason);
            if (f.StartIsolated)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: recover - isolated start, not recorded");
                _logger.LogInformation("[QUEST] {Name} no_path to ({X:F0},{Y:F0}) from an ISOLATED start — not recorded to the fleet no-path memory",
                    ctx.Name, npDest.X, npDest.Y);
            }
            else
            {
                CircuitTrace.Hit(ctx.Guid, "quest: recover - no_path recorded to fleet memory");
                _safety.RecordNoPathDest(npDest.Map, npDest.X, npDest.Y);
            }
        }

        // The place is shut off, not the quest: eight of the ten where the ectoplasms of 1491 live lie behind a hole in the ground of that cave, and party H was sent to one of the eight
        // each time, the quest put aside for an hour after each (main world, Dec 30, 2026, FAULTS 271). That place is out for all, the next one is asked at once.
        if (ctx.NormalRules && ctx.Step == "to_objective" && f is { CommandType: "MOVE_TO", Reason: "no_way", Shut: true, Dest: { } shut })
        {
            _safety.RecordNoPathDest(shut.Map, shut.X, shut.Y);
            if (ctx.Target is { } asked && asked.Map == shut.Map && asked.Pos.Dist2D(shut.Pos) < 40f) _safety.RecordNoPathDest(asked.Map, asked.X, asked.Y);   // cb:fold the place as we know it, beside the one walked to
            if (UnmetLegs(ctx, active).Any())
            {
                CircuitTrace.Hit(ctx.Guid, "quest: recover - that place is shut off, another one of the same quest", active.QuestId);
                _logger.LogInformation("[QUEST] {Name} [{Id}] ({X:F0},{Y:F0}) is shut off, looks for another place", ctx.Name, active.QuestId, shut.X, shut.Y);
                q.Active = null;
                ctx.ClearObjective();
                ctx.SetStep("plan");
                return StepResult.Wait();
            }
        }

        // no_path on the LAST LEG to a giver/turn-in = a WMO-interior NPC the navmesh
        // can't reach. force_* bypasses proximity (300 yd, all eligibility gates intact).
        if (f.Reason == "no_path" && lastLeg && !active.ForceMode
            && (ctx.Step == "to_giver" || ctx.Step == "to_turnin"))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: recover - no_path last-leg, force interact", active.QuestId);
            active.ForceMode = true;
            _logger.LogInformation("[QUEST] {Name} no_path last-leg -> force {Step} [{Id}]",
                ctx.Name, ctx.Step, active.QuestId);
            if (ctx.Step == "to_giver") { CircuitTrace.Hit(ctx.Guid, "quest: recover - force accept"); ctx.SetStep("accept"); return Interact(active, accept: true); }
            ctx.SetStep("turnin"); return Interact(active, accept: false);
        }

        // PATH_UNSAFE: blacklist the route. Not yet accepted -> level-defer the pick and
        // drop it. Already accepted (committed) -> keep it in the log, shelve this sweep.
        if (f.Reason == "path_unsafe")
        {
            CircuitTrace.Hit(ctx.Guid, "quest: recover - path_unsafe route", active.QuestId);
            if (f.Dest.HasValue && !ctx.NormalRules)   // the danger stands beside the road, not where the road leads: Goldshire was "blocked until level 22" (FAULTS 252)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: recover - blacklist unsafe dest");
                ctx.Identity?.AddPathBlacklist(f.Dest.Value.X, f.Dest.Value.Y, f.DangerLevel);
            }
            if (!active.Accepted)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: recover - unsafe pick level-deferred", active.QuestId);
                ctx.Identity?.DeferQuestUntilLevel(active.QuestId, f.DangerLevel, SafetyMargin);
                q.Batch.Remove(active);
                _logger.LogInformation("[QUEST] {Name} deferring pick [{Id}] (path_unsafe, until lvl {Lvl})",
                    ctx.Name, active.QuestId, Math.Max(1, f.DangerLevel - SafetyMargin));
            }
            else
            {
                CircuitTrace.Hit(ctx.Guid, "quest: recover - unsafe accepted quest shelved", active.QuestId);
                // R21: durably level-defer too, so the BuildBatch resume loop skips it until
                // the bot out-levels the danger. Without this the quest re-resumes every entry,
                // re-walks the blacklisted route, re-fails — the path_unsafe churn flood.
                ctx.Identity?.DeferQuestUntilLevel(active.QuestId, f.DangerLevel, SafetyMargin);
                active.Failed = true;   // carried in the log; resume skips it while deferred
                _logger.LogInformation("[QUEST] {Name} shelving [{Id}] (path_unsafe, {Rest}, kept accepted)", ctx.Name, active.QuestId,
                    ctx.NormalRules ? $"{(int)BotIdentity.RefusedWayFor.TotalMinutes}min" : $"deferred to lvl {Math.Max(1, f.DangerLevel - SafetyMargin)}");
            }
            q.Active = null;
            ctx.SetStep("plan");      // clear the stale leg so next tick derives, never re-fires a sync QUERY
            return StepResult.Wait();
        }

        // GRIND FREEZE (no_target): C++ froze on this objective's field — the quest mobs are all
        // dead/tapped/absent right now (a genuinely empty field). The quest is NOT at fault and the
        // field is NOT unsafe: do NOT shelve, blacklist, or defer. Break the freeze with a guaranteed
        // single kill — an in-place SET_TASK GRIND entry=0 kill_count=1 at the bot's spot. C++
        // treats (entry==0 && killGoal==1) as an UNSTICK pull and bypasses the overpull veto once (the
        // in-combat retreat stays armed), so it ALWAYS lands a kill — and the nearest valid mob is usually
        // the very mob we were frozen beside, so this often credits the blocked quest directly. On its
        // TASK_COMPLETE (step "detour") we re-sync + re-derive, snapping back to the objective.
        //
        // HISTORY: C++ also handed back reason "overpull_dwell" when a DENSE field vetoed every pull;
        // that handback was retired 2026-06-30 when C++ began self-unsticking a dense field IN PLACE
        // (AttackStart bypassing the cap — see AiBotAIMain.cpp UpdateAI), so "no_target" (empty field)
        // is the only GRIND_BLOCKED reason that reaches C# now. If a future C++ change reintroduces an
        // overpull-style handback, add its reason to the check below (and to DriveGroup's group mirror).
        //
        // Held is CLEARED here on purpose: during the detour the bot's committed task is the detour, not the
        // objective — leaving Held set would make the reconcile (BotBrain 1c) fight the detour (Held=Grind
        // entry=K vs C++ echo entry=0 → spurious re-issue). Derive re-stamps Held when the objective resumes.
        // Not where it fell lately: that one kill passes the guard against crowds. Discadin (15) was sent at the same Scarlet monks a third time after its
        // quest there had been shelved for two deaths (Dec 28, 2026, 21:18, FAULTS 166). Something else first, as below.
        // Hunted out: the next place where they live, not the same one again (FAULTS 320).
        if (f.Reason == "no_target" && ctx.NormalRules && f is { Prey: > 0, Dest: { } emptied } && ctx.Identity is { } hunter)
        {
            hunter.NoteHuntedOut(f.Prey, emptied.Map, emptied.X, emptied.Y, DateTime.UtcNow);
            if (AnotherSpot(hunter, active.Node, ctx.MapId, ctx.Pos.X, ctx.Pos.Y, f.Prey))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: recover - hunted out here, on to the next place", f.Prey);
                _logger.LogInformation("[QUEST] {Name} finds nobody of {Prey} left at ({X:F0},{Y:F0}) for [{Id}], on to the next place", ctx.Name, f.Prey, emptied.X, emptied.Y, active.QuestId);
                ctx.ClearObjective();
                q.Active = null;
                ctx.SetStep("plan");
                return StepResult.Wait();
            }
        }
        bool fellHere = ctx.Identity?.FellHere(ctx.MapId, ctx.Pos.X, ctx.Pos.Y, 1) == true;
        if (f.Reason == "no_target" && !fellHere && !NobodyHere(f))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: recover - grind freeze, unstick detour", active.QuestId);
            ctx.ClearObjective();
            ctx.SetStep("detour");

            _logger.LogInformation("[QUEST] {Name} grind freeze ({Reason}) [{Id}] — unstick: kill 1 in place, then resume",
                ctx.Name, f.Reason, active.QuestId);

            return StepResult.Send(
                new BridgeCommand("SET_TASK", new
                {
                    task = "GRIND",
                    x = ctx.Pos.X,
                    y = ctx.Pos.Y,
                    z = ctx.Pos.Z,
                    radius = GrindRadius,
                    creature_entry = 0,
                    kill_count = 1
                }),
                "TASK_COMPLETE", DetourDeadline);
        }

        // Normal rules (Dec 28, 2026): the prey is there, but more than this one or this party can take now. Something else
        // first; in a quarter of an hour there is a level more, a companion nearer or the crowd gone. No fault of the quest,
        // so the fail streak stays as it is.
        if (f.Reason == "no_target" && !NobodyHere(f) || f is { CommandType: "GRIND" or "MOVE_TO", Reason: "too_strong" or "too_strong_there" or "no_way" })
        {
            CircuitTrace.HitNote(ctx.Guid, "quest: recover - prey too strong for now, or no way there", f.Reason);
            ctx.ClearObjective();
            bool here = f.Reason == "too_strong" && ctx.NormalRules && ctx.TheSpotIsAtFault(active.QuestId, DateTime.UtcNow);
            if (!here && f is { CommandType: "MOVE_TO", Reason: "too_strong", Dest: { } barred } && ctx.Identity is { } walker && walker.CountRefusal(barred))
            {
                // Whatever else is carried to the same place rests with it: it would only be refused in its turn.
                var there = q.Batch.Where(b => b == active || b.Accepted && !b.TurnedIn && IsComplete(ctx, b) && TurnInNpc(b) is var ender && ender.Map == barred.Map
                    && Dist2(ender.X, ender.Y, barred.X, barred.Y) < BotIdentity.SamePlaceYards).ToList();
                CircuitTrace.Hit(ctx.Guid, "quest: recover - the way there refused again, rests until the next level", there.Count);
                foreach (var one in there)
                {   // cb:fold each of those named above
                    walker.RestsUntil(one.QuestId, walker.Level + 1);
                    if (one.Accepted) one.Failed = true; else q.Batch.Remove(one);   // cb:fold as for any other put aside
                }
                _logger.LogInformation("[QUEST] {Name} was refused the way to ({X:F0},{Y:F0}) again, [{Ids}] rests until level {L}", ctx.Name, barred.X, barred.Y,
                    string.Join(",", there.Select(b => b.QuestId)), walker.Level + 1);
                q.Active = null;
                ctx.SetStep("plan");
                return StepResult.Wait();
            }
            var rest = here
                ? TimeSpan.FromMinutes(5) : Rest(ctx, active, ShelfMinutes(f.Reason));   // cb:fold both arms named in the log line below
            ctx.Identity?.DeferQuest(active.QuestId, rest);
            if (ctx.NormalRules && f is { CommandType: "MOVE_TO", Reason: "no_way" or "too_strong", Dest: { } closed } && ctx.Identity?.DeferredQuestIds.GetValueOrDefault(active.QuestId) is { } aside)
                aside.Way = (new Vec4(ctx.Pos.X, ctx.Pos.Y, ctx.Pos.Z, ctx.MapId), closed);   // cb:fold remembered for LiftWhatIsNearNow
            if (active.Accepted) active.Failed = true;   // cb:fold carried or not, the probe above names it
            else q.Batch.Remove(active);
            _logger.LogInformation("[QUEST] {Name} shelving [{Id}] ({Why}, {Min}min, kept accepted)", ctx.Name, active.QuestId, f.Reason, (int)rest.TotalMinutes);
            q.Active = null;
            ctx.SetStep("plan");
            return StepResult.Wait();
        }

        // A lock above our skill: with the next level again. Xanwolf tried one 54 times in a day (main world, Dec 30, 2026, FAULTS 313).
        if (f.CommandType == "OPEN_OBJECT" && f.Reason.Contains("locked") && q.Active is { } lockedOne && ctx.Identity is { } opener)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: recover - the lock is above our skill, next level", lockedOne.QuestId);
            _logger.LogInformation("[QUEST] {Name} cannot open the lock for [{Id}] yet, again at level {L}", ctx.Name, lockedOne.QuestId, opener.Level + 1);
            opener.RestsUntil(lockedOne.QuestId, opener.Level + 1);
            lockedOne.Failed = true;
            q.Active = null;
            ctx.SetStep("plan");
            return StepResult.Wait();
        }

        // Nothing there, or no way up to it: the next object. Anything else counts like any failure below.
        if (f.CommandType == "OPEN_OBJECT" && (f.Reason.Contains("not_found") || f.Reason.Contains("no_way")))
        {
            CircuitTrace.HitNote(ctx.Guid, "quest: recover - no object here, next one", f.Reason);
            q.DeedSeen.Add(SeenKey(q.Deed, q.DeedPlace.X, q.DeedPlace.Y));
            q.Active = null;
            ctx.SetStep("plan");
            return StepResult.Wait();
        }

        // Using the giver's thing did not work out. Nobody there: the next place. The thing used up or lost: give the quest back and take
        // it again, as a player does. Anything else counts like any failure below.
        if (f.CommandType == "QUEST_USE")
        {
            CircuitTrace.HitNote(ctx.Guid, "quest: recover - use failed", f.Reason);
            if (f.Reason.Contains("no_target"))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: recover - nobody there, next place", q.DeedSeen.Count);
                q.DeedSeen.Add(Cell(q.DeedPlace.X, q.DeedPlace.Y));   // the place we meant, not where we stand: that one would be tried forever
                if (q.DeedSeen.Count < 8 && q.Deed != null && NearestPlace(ctx, q.Deed, q.DeedSeen) != null) { q.Active = null; ctx.SetStep("plan"); return StepResult.Wait(); }   // cb:fold bounded search, the probe above carries the count
                q.DeedSeen.Clear();
            }
            if (f.Reason.Contains("no_item") || f.Reason.Contains("failed"))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: recover - thing used up, giving the quest back", active.QuestId);
                _logger.LogInformation("[QUEST] {Name} gives [{Id}] back ({Reason}) to take it again", ctx.Name, active.QuestId, f.Reason);
                ctx.Identity?.DeferQuest(active.QuestId, TimeSpan.FromMinutes(3));
                q.Batch.Remove(active);
                q.Active = null;
                ctx.SetStep("plan");
                return StepResult.Fire(new BridgeCommand("ABANDON_QUEST", new { quest_id = active.QuestId }));
            }
        }

        // A NO-OBJECTIVE quest whose TURN-IN the server refused: it needs an action this
        // planner can't perform (use-item / explore / talk-to-roamer), and there is no kill
        // progress to preserve. Abandon it so it can't wedge the batch (the June-16 spin's
        // worst case). Gated hard to !HasObjectives, so a kill quest with real progress is
        // NEVER abandoned here — those only ever shelve.
        if (f.CommandType == "QUEST_INTERACT" && ctx.Step == "turnin"
            && active.Accepted && active.Node.TalkOnly(ctx.NormalRules))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: recover - abandon un-completable no-objective quest", active.QuestId);
            _logger.LogInformation("[QUEST] {Name} abandoning un-completable no-objective quest [{Id}] (turn-in refused: {Reason})",
                ctx.Name, active.QuestId, f.Reason);
            ctx.Identity?.AbandonGrey(active.QuestId);   // permanent skip set (also excludes from resume)
            q.Batch.Remove(active);
            q.Active = null;
            ctx.SetStep("plan");
            return StepResult.Fire(new BridgeCommand("ABANDON_QUEST", new { quest_id = active.QuestId }));
        }

        // Everything else (no_path far / no_progress / empty_path / cross_map / deadline /
        // interact requirements_not_met). Not accepted -> time-defer + drop. Accepted ->
        // shelve this sweep (keep accepted, carried).
        // requirements_not_met on an UN-accepted pick = the graph offered a quest the server gates (a
        // prereq/condition the graph doesn't model, or a negative-exclusive-group sibling still owed). This
        // is an eligibility mismatch, NOT failed work, so it must NOT durably defer (that made it grind-lock
        // ammo). Drop it with a short transient skip: out of this sweep, eligible again the moment its real
        // gate clears. (The QuestGraphLoader negative-group fix narrows most of these at the source.)
        if (f.Reason == "requirements_not_met" && !active.Accepted)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: recover - ineligible pick dropped (server-gated)", active.QuestId);
            var again = ctx.NormalRules && ctx.Identity is { } asked ? asked.AskAgainIn(active.QuestId) : TimeSpan.FromMinutes(RequirementsRetryMinutes);
            ctx.Identity?.DeferQuest(active.QuestId, again);
            ctx.Quest!.Batch.Remove(active);
            _logger.LogInformation("[QUEST] {Name} dropping ineligible pick [{Id}] (requirements_not_met -- server-gated; transient {Min}min, not a durable defer)",
                ctx.Name, active.QuestId, (int)again.TotalMinutes);
            q.Active = null;
            ctx.SetStep("plan");
            return StepResult.Wait();
        }

        // Nobody to cast it on where we looked: the next place, as with a quest's thing.
        if (f.CommandType == "QUEST_CAST" && f.Reason.Contains("target_not_found") && ctx.NormalRules && active.Accepted)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: recover - nobody to cast on here, next place", q.DeedSeen.Count);
            q.DeedSeen.Add(Cell(q.DeedPlace.X, q.DeedPlace.Y));
            if (q.DeedSeen.Count < 12 && ObjectiveAt(active, q.ActiveSlot) is { } whom && whom.SpawnPositions.Any(p => !q.DeedSeen.Contains(Cell(p.X, p.Y))))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: recover - there is a next place", active.QuestId);
                q.Active = null;
                ctx.SetStep("plan");
                return StepResult.Wait();
            }
            q.DeedSeen.Clear();
        }

        // QUEST_CAST timed out (no ACK within the deadline -- e.g. a QUEST_CAST_FAIL target_not_found /
        // too_far we don't negate yet, or the heal target wandered out of 30yd/LOS this pass). Transient:
        // re-travel and re-cast from the first spell. Bounded by the shared per-quest fail streak so a
        // genuinely unreachable cast target still escalates to a normal accepted-quest defer at QuestFailCap
        // instead of looping. (The happy path acks near-instantly, so this is a rare backstop; a fast
        // QUEST_CAST_FAIL -> Recover path is a follow-up -- see the handover.)
        if (f.CommandType == "QUEST_CAST" && active.Accepted && !NotLearnedYet(f))   // what is not learned does not come by trying
        {
            CircuitTrace.Hit(ctx.Guid, "quest: recover - cast timed out", active.QuestId);
            var cid = ctx.Identity;
            int castStreak = cid?.QuestFailStreak.GetValueOrDefault(active.QuestId, 0) ?? 0;
            if (castStreak < QuestFailCap)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: recover - cast retry", castStreak + 1);
                if (cid != null) cid.QuestFailStreak[active.QuestId] = castStreak + 1;   // cb:fold identity null-guard, retry probed above
                q.CastIndex = 0;
                _logger.LogInformation("[QUEST] {Name} cast retry [{Id}] (QUEST_CAST timed out, try {N}/{Cap})",
                    ctx.Name, active.QuestId, castStreak + 1, QuestFailCap);
                q.Active = null;
                ctx.SetStep("plan");   // re-derive -> the cast phase re-picks, re-travels, re-casts
                return StepResult.Wait();
            }
            // retries exhausted -> fall through to the durable accepted-quest defer below
        }

        if (!active.Accepted)
        {
            CircuitTrace.HitNote(ctx.Guid, "quest: recover - defer unaccepted pick", f.Reason);
            DeferPick(ctx, active, f.Reason);
        }
        else
        {
            CircuitTrace.HitNote(ctx.Guid, "quest: recover - defer accepted quest", f.Reason);
            DeferAcceptedQuest(ctx, active, f.Reason);   // R21: durable escalating defer + Failed (carried)
        }
        q.Active = null;
        ctx.SetStep("plan");          // clear the stale leg so next tick derives, never re-fires a sync QUERY
        return StepResult.Wait();
    }

    // Time-defer an UN-accepted pick and drop it from the batch (the deferral keeps it
    // out of the next gather; it becomes eligible again when the gate clears).
    private void DeferPick(BotContext ctx, BatchQuest bq, string reason)
    {
        var id = ctx.Identity;
        if (id != null)
        {
            CircuitTrace.HitNote(ctx.Guid, "quest: pick deferred", reason);
            int prior = id.QuestDeferralCounts.GetValueOrDefault(bq.QuestId, 0);
            bool valuable = bq.Node.IsPartOfChain || bq.Node.HasItemReward;
            bool frustrated = !valuable && prior + 1 >= AbandonAfterDefers;
            id.DeferQuest(bq.QuestId, TimeSpan.FromMinutes(frustrated ? 60 : DeferMinutes));
            _logger.LogInformation("[QUEST] {Name} deferring pick [{Id}] ({Reason}){Frus}",
                ctx.Name, bq.QuestId, reason, frustrated ? " [frustrated 60min]" : "");
        }
        ctx.Quest!.Batch.Remove(bq);
    }

    private TimeSpan Rest(BotContext ctx, BatchQuest bq, int minutes) => ctx.Identity?.RestAfter(bq.QuestId, TimeSpan.FromMinutes(minutes),
        ctx.QuestLog.GetValueOrDefault(bq.QuestId)?.Gained ?? 0, bq.Accepted && (IsComplete(ctx, bq) || bq.Node.TalkOnly(ctx.NormalRules))) ?? TimeSpan.FromMinutes(minutes);

    // R21: durably defer an ACCEPTED quest (escalating) while KEEPING it in the C++ log.
    // Unlike DeferPick it does NOT drop the quest from the log — the kill progress is real
    // and worth preserving — it only shelves it (Failed=true) and stamps a durable deferral
    // so the BuildBatch resume loop skips it for the window instead of re-resuming → re-failing
    // every tick (the no_progress / cannot_reward churn). Becomes eligible again on expiry.
    private void DeferAcceptedQuest(BotContext ctx, BatchQuest bq, string reason)
    {
        var id = ctx.Identity;
        if (id != null)
        {
            CircuitTrace.HitNote(ctx.Guid, "quest: shelving accepted quest", reason);
            // Unified fail streak: a hard MOVE failure on this quest's objective counts toward the
            // SAME durable shelve as an attributed death (MaintenancePlanner bumps the same map). At
            // the cap the quest is shelved for the long window so the bot stops re-resuming →
            // re-failing it (the no_path churn); below the cap it takes the shorter escalating
            // sweep-defer for transient reachability blips. With QuestFailCap=1 the first hard
            // failure goes straight to the durable shelve.
            int fails = id.QuestFailStreak.GetValueOrDefault(bq.QuestId, 0) + 1;
            id.QuestFailStreak[bq.QuestId] = fails;

            if (fails >= FailCap(ctx))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: fail cap hit, durable shelve", fails);
                var rest = Rest(ctx, bq, DurableDeferMinutes);
                id.DeferQuest(bq.QuestId, rest);
                id.QuestFailStreak.Remove(bq.QuestId);
                _logger.LogInformation("[QUEST] {Name} shelving [{Id}] ({Reason}, durable {Min}min, kept accepted) — {N} fail(s)",
                    ctx.Name, bq.QuestId, reason, (int)rest.TotalMinutes, fails);
            }
            else
            {
                CircuitTrace.Hit(ctx.Guid, "quest: below fail cap, sweep defer", fails);
                int prior = id.QuestDeferralCounts.GetValueOrDefault(bq.QuestId, 0);
                bool valuable = bq.Node.IsPartOfChain || bq.Node.HasItemReward;
                bool frustrated = !valuable && prior + 1 >= AbandonAfterDefers;
                id.DeferQuest(bq.QuestId, TimeSpan.FromMinutes(frustrated ? 60 : DeferMinutes));
                _logger.LogInformation("[QUEST] {Name} shelving [{Id}] ({Reason}, deferred, kept accepted)",
                    ctx.Name, bq.QuestId, reason);
            }
        }
        else
        {
            CircuitTrace.HitNote(ctx.Guid, "quest: shelve without identity", reason);
            _logger.LogInformation("[QUEST] {Name} shelving [{Id}] ({Reason}, deferred, kept accepted)",
                ctx.Name, bq.QuestId, reason);
        }
        bq.Failed = true;   // carried in the log; resume skips it while the deferral holds
    }

    // ========================================================================
    // Batch construction
    // ========================================================================
    private void BuildBatch(BotContext ctx, QuestScratch q)
    {
        q.Batch.Clear();
        q.LastGatherPos = ctx.Pos;
        var id = ctx.Identity;
        if (id == null || !_quests.IsLoaded) { CircuitTrace.Hit(ctx.Guid, "quest: build - no identity or graph"); return; }
        id.PruneExpiredDeferrals();
        if (ctx.NormalRules && id.LiftWhatIsNearNow(new Vec4(ctx.Pos.X, ctx.Pos.Y, ctx.Pos.Z, ctx.MapId)) is { Count: > 0 } lifted)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: put aside for its way, and now we are near", lifted[0]);
            _logger.LogInformation("[QUEST] {Name} is near the place of [{Ids}] now, put aside for the way there, counts again", ctx.Name, string.Join(",", lifted));
        }
        id.PrunePathBlacklist();

        // 1. Resume every in-log accepted quest (the carried set -- durable truth).
        //    INSTRUMENTED: ctx.QuestLog is ground truth (the C++ player log). If a quest is in the cache
        //    but does NOT make it into the batch, the bot has "lost" a live quest -- so every skip is
        //    recorded with its exact reason and the carried-vs-skipped split is logged. This is the line
        //    that names WHICH continue drops an in-progress quest (the collapse-to-one-quest bug).
        var carried = new List<int>();
        var skipped = new List<string>();
        foreach (var kv in ctx.QuestLog)
        {
            var node = _quests.GetQuest(kv.Key);
            if (node?.Giver == null) { CircuitTrace.Hit(ctx.Guid, "quest: resume skip - giver null", kv.Key); skipped.Add($"{kv.Key}:giver-null"); continue; }
            if (id.CompletedQuestIds.Contains(node.QuestId)) { CircuitTrace.Hit(ctx.Guid, "quest: resume skip - already completed", kv.Key); skipped.Add($"{kv.Key}:completed"); continue; }     // already rewarded
            if (id.AbandonedGreyQuestIds.Contains(node.QuestId)) { CircuitTrace.Hit(ctx.Guid, "quest: resume skip - abandoned grey", kv.Key); skipped.Add($"{kv.Key}:grey"); continue; }      // greyed out
            if (id.DeferredQuestIds.ContainsKey(node.QuestId)) { CircuitTrace.Hit(ctx.Guid, "quest: resume skip - deferred", kv.Key); skipped.Add($"{kv.Key}:deferred"); continue; }    // R21: backing off (level/time defer)
            // A server-COMPLETE or no-objective quest needs only a turn-in (no objective driving) -- carry
            // it regardless of objective drivability so it can be handed in. Otherwise it vanishes from the
            // planner's view and the batch reads "exhausted" while a ready quest sits in the log (the
            // grind-lock-at-L4 trap). An INCOMPLETE quest we can't drive (GO / unresolved item) is still
            // phase-2 deferred as before -- and is now RECORDED so a wrongly-dropped in-progress quest is visible.
            bool actionableOnTurnIn = kv.Value.Status == QuestStatusComplete || node.TalkOnly(ctx.NormalRules);
            if (!actionableOnTurnIn)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: resume - incomplete, drivability check", kv.Key);
                if (!node.CanBeDone(ctx.NormalRules)) { CircuitTrace.Hit(ctx.Guid, "quest: resume skip - event nobody knows how to do", kv.Key); skipped.Add($"{kv.Key}:event"); continue; }
                if (node.TooMuchAlone(id.Level, !id.IsGrouped, ctx.NormalRules)) { CircuitTrace.Hit(ctx.Guid, "quest: resume skip - an elite, too much for one alone", kv.Key); skipped.Add($"{kv.Key}:elite-alone"); continue; }
                if (node.Objectives.Any(o => o.TargetFriendly && !IsCastDrivable(o, node.QuestId))) { CircuitTrace.Hit(ctx.Guid, "quest: resume skip - undrivable friendly objective", kv.Key); skipped.Add($"{kv.Key}:unworkable-obj"); continue; }   // Fix 5: kill objective on a FRIENDLY NPC -- undrivable UNLESS cast-drivable (column ReqSpellCast or a QuestCastKit heal), which the CAST phase completes
                if (ctx.NormalRules && node.Objectives.Any(o => Nowhere(o, node))) { CircuitTrace.Hit(ctx.Guid, "quest: resume skip - creature stands nowhere", kv.Key); skipped.Add($"{kv.Key}:nowhere"); continue; }
                if (!node.Objectives.All(o => o.IsCreature)) { CircuitTrace.Hit(ctx.Guid, "quest: resume skip - noncreature objective", kv.Key); skipped.Add($"{kv.Key}:noncreature-obj"); continue; }          // GO-interact objectives: phase 2
                if (!node.ItemObjectives.All(it => ToBeHad(node, it, id))) { CircuitTrace.Hit(ctx.Guid, "quest: resume skip - unresolved item source", kv.Key); skipped.Add($"{kv.Key}:item-unresolved"); continue; }  // GO-sourced/unresolved items: phase 2
            }
            if (q.Batch.Any(b => b.QuestId == node.QuestId)) { CircuitTrace.Hit(ctx.Guid, "quest: resume skip - duplicate", kv.Key); skipped.Add($"{kv.Key}:dup"); continue; }
            q.Batch.Add(new BatchQuest { QuestId = node.QuestId, Node = node, Accepted = true });
            carried.Add(node.QuestId);
        }
        if (ctx.QuestLog.Count > 0)
            _logger.LogInformation("[QUEST] {Name} resume: cache=[{Cache}] carried=[{Carried}] skipped=[{Skipped}]",   // cb:fold logging-only resume summary
                ctx.Name, string.Join(",", ctx.QuestLog.Keys), string.Join(",", carried),
                skipped.Count == 0 ? "none" : string.Join(" ", skipped));
        // 2. Fold in the local cluster around the bot; if nothing's accepted yet and no
        //    cluster exists here, seed on the nearest in-reach giver (zone cap) to travel to.
        GatherLocals(ctx, q);
        if (q.Batch.Count == 0)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: empty batch, seeding far pick");
            // [QUEST-DIAG] GatherLocals came up empty -> we are about to SEED a single far pick. Log
            // every available quest whose giver is near the bot and WHY it did or didn't make the
            // pickable cut, so a "bot skipped its starter quests" report can be read straight off the
            // brain log instead of guessed (e.g. a L1 dwarf getting only [182] The Troll Cave because
            // the boar/collect/talk openers are excluded as GO/unresolved-item "phase 2").
            LogSeedDiagnostics(ctx);

            var seed = PickFor(ctx);
            if (seed != null && !IsGrey(seed, id.Level))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: batch seeded", seed.QuestId);
                q.Batch.Add(new BatchQuest { QuestId = seed.QuestId, Node = seed, Accepted = false });
                _logger.LogInformation("[QUEST] {Name} seeding batch on [{Id}] \"{Title}\"",
                    ctx.Name, seed.QuestId, seed.Title);
            }
        }

        _logger.LogInformation("[QUEST] {Name} batch built -- {N} quests", ctx.Name, q.Batch.Count);
    }

    /// <summary>Eight quests are enough, but not when the trainer has the one that teaches the stance: a warrior with eight stood five yards from him and
    /// walked on (Dec 28, 2026, FAULTS 111). The log itself holds twenty.</summary>
    internal static bool RoomForOurClass(QuestNode node, bool normalRules, int inLog) => normalRules && node.ClassMask != 0 && inLog < 17;

    // Add every Pickable quest whose giver is within BatchRadius of the bot (the hub
    // cluster) that isn't already batched. Returns true if anything new was added.
    private bool GatherLocals(BotContext ctx, QuestScratch q)
    {
        var id = ctx.Identity;
        if (id == null || !_quests.IsLoaded) { CircuitTrace.Hit(ctx.Guid, "quest: gather - no identity or graph"); return false; }
        id.PruneExpiredDeferrals();
        q.LastGatherPos = ctx.Pos;

        var have = q.Batch.Select(b => b.QuestId).ToHashSet();
        bool added = false;

        foreach (var node in Pickable(_quests, id)
                     .Where(n => !have.Contains(n.QuestId))
                     .Where(n => !ctx.QuestLog.ContainsKey(n.QuestId))   // already in the C++ log => not a fresh pick (resumed by BuildBatch step 1). Pickable uses the no-active GetAvailableQuests overload, which returns in-log quests, so without this an already-held quest gets re-seeded Accepted=false and the bot marches to its giver to re-accept (the re-accept walk).
                     .Where(n => WithinBatch(ctx, n))
                     .OrderBy(n => id.NormalRules && n.ClassMask != 0 ? 0 : 1)
                     .ThenBy(n => Dist2(ctx.Pos.X, ctx.Pos.Y, n.Giver!.X, n.Giver!.Y)))
        {
            if (q.Batch.Count >= BatchCap && !RoomForOurClass(node, id.NormalRules, ctx.QuestLog.Count)) { CircuitTrace.Hit(ctx.Guid, "quest: gather - batch cap, stop", q.Batch.Count); break; }
            if (IsGrey(node, id.Level)) { CircuitTrace.Hit(ctx.Guid, "quest: gather - grey pick auto-abandoned", node.QuestId); id.AbandonGrey(node.QuestId); continue; }
            q.Batch.Add(new BatchQuest { QuestId = node.QuestId, Node = node, Accepted = false });
            added = true;
        }
        return added;
    }

    // In-log accept reconcile (re-accept march fix). The C++ log (ctx.QuestLog, refreshed by
    // STATE) is the durable truth for what is accepted. A batch quest can read Accepted=false
    // yet ALREADY be in the log -- BuildBatch step-1 resume ran off an older snapshot (a Questing
    // re-entry right after a level-up / Training bounce), so it missed the quest, and GatherLocals then
    // re-seeded it as a fresh pick (Pickable uses the no-active GetAvailableQuests overload, which does
    // NOT exclude in-log quests). The accept phase would then march the bot ALL THE WAY to the giver to
    // fire an accept the C++ idempotent-ack just rubber-stamps -- pure wasted travel, on every level-up.
    // Flip any such quest to Accepted=true so it skips straight to objective/turn-in. No per-quest
    // seeding is needed: the objective/turn-in phases read ctx.QuestLog by id+slot (HasUnmet / IsComplete
    // / RawRemaining), exactly like the BuildBatch step-1 resume shape.
    private void ReconcileAcceptedFromLog(BotContext ctx, QuestScratch q)
    {
        foreach (var b in q.Batch)
        {
            if (b.Accepted || b.TurnedIn) continue;   // cb:fold per-item guard in per-pass reconcile, flip probed below
            if (!ctx.QuestLog.ContainsKey(b.QuestId)) continue;   // cb:fold per-item guard in per-pass reconcile, flip probed below
            CircuitTrace.Hit(ctx.Guid, "quest: reconcile - in-log quest marked accepted", b.QuestId);
            b.Accepted = true;
            _logger.LogDebug("[QUEST] {Name} already-in-log [{Id}] \"{Title}\" -- skip giver, resume from log (no re-accept walk)",
                ctx.Name, b.QuestId, b.Node.Title);
        }
    }

    // The nearest in-reach pickable -- used only to SEED an empty batch so the bot travels to
    // a hub it isn't standing on yet. Reach escalates by tier (ReachTier): a bot that has drained
    // the local hub scans OUTWARD for the next level-appropriate hub rather than grinding in place.
    // GoalSelector arbitrates on the SAME ReachTier, so the goal and this seed never disagree.
    private QuestNode? PickFor(BotContext ctx)
    {
        var id = ctx.Identity;
        if (id == null || !_quests.IsLoaded) { CircuitTrace.Hit(ctx.Guid, "quest: pick - no identity or graph"); return null; }
        id.PruneExpiredDeferrals();
        var pickable = Pickable(_quests, id).ToList();
        int tier = ReachTier(pickable, id, ctx.Pos.X, ctx.Pos.Y, ctx.MapId, ctx.ZoneId);
        if (tier < 0) { CircuitTrace.Hit(ctx.Guid, "quest: pick - nothing in reach at any tier"); return null; }
        float cap = ZoneSafetyMap.GetMaxTravelDistance(id.Level, ctx.ZoneId, tier);
        // Within the minimal reach tier: LOWEST quest level first, distance as the tiebreak
        // (2026-08-21). Pure nearest-giver seeded every fresh dwarf onto the L4 "Troll Cave" over
        // the L3 "Boar Hunter" / L1 openers purely on yards; a newbie should open on the easiest
        // work in reach and climb. The tier stays minimal, so this never widens the walk.
        return pickable
            .Where(n => InReach(n, ctx.Pos.X, ctx.Pos.Y, ctx.MapId, cap))
            // What only our class is asked to do comes first: such quests teach stances, forms, totems, companions (2026-12-27).
            .OrderBy(n => id.NormalRules && n.ClassMask != 0 ? 0 : 1)
            .ThenBy(n => QuestLevelOf(n) > 0 ? QuestLevelOf(n) : int.MaxValue)
            .ThenBy(n => Dist2(ctx.Pos.X, ctx.Pos.Y, n.Giver!.X, n.Giver!.Y))
            .FirstOrDefault();
    }

    /// <summary>
    /// Quests this planner can take + complete now: known giver, kill-only (or no)
    /// objectives, not deferred, giver not blacklisted, not greyed out. Shared with
    /// GoalSelector so arbitration matches what the planner can pick.
    /// </summary>
    public static IEnumerable<QuestNode> Pickable(QuestGraphLoader graph, BotIdentity id)
    {
        int raceBit = QuestGraphLoader.RaceToBitmask(id.Race);
        int classBit = QuestGraphLoader.ClassToBitmask(id.ClassId);
        return graph.GetAvailableQuests(raceBit, classBit, id.Level, id.CompletedQuestIds, at: id.At)
                    .Where(q => IsPickable(q, id));
    }

    public static bool IsPickable(QuestNode q, BotIdentity id)
         => q.Giver != null
            && !(id.NormalRules && (q.Giver.HostileMask & BotIdentity.PlayerGroupMask(id.Race)) != 0)      // an enemy gives us no quest (FAULTS 199)
            && q.CanBeDone(id.NormalRules)                                // an event we know no way to bring about (escorts, scenes)
            && !q.TooMuchAlone(id.Level, !id.IsGrouped, id.NormalRules)   // an elite and nobody with us
            && q.Objectives.All(o => o.IsCreature)                       // GO-interact objectives: phase 2
            && !(id.NormalRules && q.Objectives.Any(o => Nowhere(o, q)))
            && !q.OnlyAReplacement                                        // whoever still has the thing is refused
            && q.Objectives.All(o => !o.TargetFriendly || IsCastDrivable(o, q.QuestId))   // Fix 5: never PICK a kill-a-friendly quest -- EXCEPT a cast-drivable one (column ReqSpellCast or a QuestCastKit heal, e.g. 5624 Garments), which the CAST phase completes
            && q.ItemObjectives.All(it => ToBeHad(q, it, id))            // a creature drops it, or it lies in something we may open
            && !id.CompletedQuestIds.Contains(q.QuestId)                 // 2026-06-30 fix: GatherLocals/GoalSelector's only chokepoint that did NOT
                                                                         // re-check completion — GetAvailableQuests was trusted blindly here while
                                                                         // BuildBatch's resume loop and WorkableInLog both double-check explicitly.
                                                                         // A goal bounce (Training/level-up) rebuilds the batch fresh; if the loader
                                                                         // ever hands back an already-rewarded quest, this was the one place nothing
                                                                         // caught it — re-offering a just-turned-in quest as a brand-new pick, walking
                                                                         // the bot back to re-"accept" it (idempotent ACK, no real accept), and
                                                                         // dispatching a second full objective grind for a quest that can never be
                                                                         // turned in again. Mirrors the existing defensive check at BuildBatch's
                                                                         // resume loop and WorkableInLog — this was the one gap.
            && !id.DeferredQuestIds.ContainsKey(q.QuestId)
            && !id.AbandonedGreyQuestIds.Contains(q.QuestId)
            && !IsGrey(q, id.Level)                                       // grey-filter hole: GoalSelector's pick must agree with BuildBatch's grey-reject, else pick>0 / batch=0 → the quest⇄grind tick-spin
            && !IsRed(q, id.Level)                                        // acquisition ceiling: don't NEWLY grab an over-level (red) quest -- e.g. an L9 bot seeding an L12 Westfall quest. Already-accepted reds resume via BuildBatch step 1 (this filters NEW picks only, and GoalSelector shares it so goal==pick).
            && !id.IsPathBlacklisted(q.Giver.X, q.Giver.Y)
            && q.Objectives.All(o => !id.IsPathBlacklisted(o.GrindX, o.GrindY))    // back off a death pocket as an AREA: a kill objective in a blacklisted cell is unpickable, not just its giver
            && q.Objectives.All(o => !id.FellHere(o.GrindMap, o.GrindX, o.GrindY, 2))
            && q.Objectives.All(o => WithinObjectiveRail(q.Giver, o.GrindMap, o.GrindX, o.GrindY))   // drift rail at ACQUISITION: don't grab a quest whose kill leg resolves anomalously far from its own giver (usedGlobal-tier cluster / cross-map objective) -- it could never be dispatched (PriorityLeg rails it) and would ride as dead weight until grey. GoalSelector shares this filter, so goal == pick stays true.
            && q.ItemObjectives.All(it => it.BestDropSource is not { } s
                                          || WithinObjectiveRail(q.Giver, s.GrindMap, s.GrindX, s.GrindY));   // same rail on the item leg's resolved drop source (null already fails the BestDropSource!=null clause above)


    // [QUEST-DIAG] Distance (yards) within which the seed diagnostic reports nearby available quests.
    private const float SeedDiagRadius = 500f;

    /// <summary>[QUEST-DIAG] The FIRST reason quest <paramref name="q"/> fails IsPickable for this bot,
    /// or null if it IS pickable. Mirrors IsPickable clause-for-clause (kept adjacent so they can't
    /// drift) — purely for logging why a starter quest was skipped.</summary>
    private static string? PickableReject(QuestNode q, BotIdentity id)
    {
        if (q.Giver == null) return "giver-null";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (id.NormalRules && (q.Giver.HostileMask & BotIdentity.PlayerGroupMask(id.Race)) != 0) return "giver-hostile";   // cb:fold as the line above
        if (!q.CanBeDone(id.NormalRules)) return "event";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (q.TooMuchAlone(id.Level, !id.IsGrouped, id.NormalRules)) return "elite-alone";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (id.NormalRules && q.Objectives.Any(o => Nowhere(o, q))) return "creature-nowhere";   // cb:fold as the line below
        if (!q.Objectives.All(o => o.IsCreature)) return "noncreature-obj(GO/talk/use)";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (!q.Objectives.All(o => !o.TargetFriendly || IsCastDrivable(o, q.QuestId))) return "friendly-target";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (!q.ItemObjectives.All(it => ToBeHad(q, it, id)))
        {   // cb:fold pure predicate mirror of IsPickable, logging-only
            var missing = q.ItemObjectives.First(it => !ToBeHad(q, it, id));
            return $"item-no-creature-dropsource(item {missing.ItemId}, {missing.DropSources.Count} loot rows, {missing.GoSources.Count} GO rows)";
        }
        if (id.CompletedQuestIds.Contains(q.QuestId)) return "completed";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (id.DeferredQuestIds.ContainsKey(q.QuestId)) return "deferred";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (id.AbandonedGreyQuestIds.Contains(q.QuestId)) return "abandoned-grey";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (IsGrey(q, id.Level)) return "grey";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (IsRed(q, id.Level)) return "red(over-level)";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (id.IsPathBlacklisted(q.Giver.X, q.Giver.Y)) return "giver-blacklisted";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (!q.Objectives.All(o => !id.IsPathBlacklisted(o.GrindX, o.GrindY))) return "obj-blacklisted";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (!q.Objectives.All(o => !id.FellHere(o.GrindMap, o.GrindX, o.GrindY, 2))) return "fell-there-twice";   // cb:fold pure predicate mirror of IsPickable, logging-only
        if (!q.Objectives.All(o => WithinObjectiveRail(q.Giver, o.GrindMap, o.GrindX, o.GrindY))) return "obj-drift-rail";   // cb:fold pure predicate mirror of IsPickable, logging-only
        foreach (var it in q.ItemObjectives)
        {
            if (it.BestDropSource is not { } s || WithinObjectiveRail(q.Giver, s.GrindMap, s.GrindX, s.GrindY)) continue;   // cb:fold pure predicate mirror of IsPickable, logging-only
            return $"item-drift-rail(item {it.ItemId} via {s.CreatureEntry} {s.CreatureName} @ ({s.GrindX:F0},{s.GrindY:F0}) map{s.GrindMap}, {Dist2(q.Giver.X, q.Giver.Y, s.GrindX, s.GrindY):F0}yd from giver)";
        }
        return null;   // pickable
    }

    /// <summary>[QUEST-DIAG] Log every available quest whose giver is within SeedDiagRadius of the bot,
    /// each tagged PICKABLE or with its first reject reason. Fires only on the seed path (empty batch),
    /// so it costs nothing in steady state and directly explains a "skipped its starter quests" report.</summary>
    private void LogSeedDiagnostics(BotContext ctx)
    {
        var id = ctx.Identity;
        if (id == null || !_quests.IsLoaded) { CircuitTrace.Hit(ctx.Guid, "quest: seed diag - no identity or graph"); return; }
        int raceBit = QuestGraphLoader.RaceToBitmask(id.Race);
        int classBit = QuestGraphLoader.ClassToBitmask(id.ClassId);
        // Dist2 returns REAL yards (it sqrt's), so compare to the radius directly — the first cut
        // of this diagnostic compared against radius² and printed sqrt(yards), which read "16yd"
        // for a giver 256yd away and let a Redridge quest 2,000yd off show as "45yd".
        var near = _quests.GetAvailableQuests(raceBit, classBit, id.Level, id.CompletedQuestIds, at: id.At)
            .Where(n => n.Giver != null && n.Giver.Map == ctx.MapId
                        && Dist2(ctx.Pos.X, ctx.Pos.Y, n.Giver.X, n.Giver.Y) <= SeedDiagRadius)
            .OrderBy(n => Dist2(ctx.Pos.X, ctx.Pos.Y, n.Giver!.X, n.Giver!.Y))
            .Take(15)
            .ToList();
        if (near.Count == 0)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: seed diag - no available giver nearby");
            _logger.LogInformation("[QUEST-DIAG] {Name} seed @ {Pos} L{Lvl} zone={Z}: NO available quest giver within {R:F0}yd",
                ctx.Name, ctx.Pos, id.Level, ctx.ZoneId, SeedDiagRadius);
            return;
        }
        _logger.LogInformation("[QUEST-DIAG] {Name} seed @ {Pos} L{Lvl} zone={Z}: {N} available giver(s) within {R:F0}yd --",
            ctx.Name, ctx.Pos, id.Level, ctx.ZoneId, near.Count, SeedDiagRadius);
        foreach (var n in near)
        {
            string why = PickableReject(n, id) ?? "PICKABLE";
            _logger.LogInformation("[QUEST-DIAG]   [{Id}] \"{Title}\" q{Q} d={D:F0}yd -> {Why}",
                n.QuestId, n.Title, QuestLevelOf(n),
                Dist2(ctx.Pos.X, ctx.Pos.Y, n.Giver!.X, n.Giver!.Y), why);
        }
    }

    /// <summary>
    /// Range gate (OPEN #1): giver on the bot's map within the level/zone travel cap.
    /// Applied alongside IsPickable by both PickFor and GoalSelector (shared-filter invariant).
    /// </summary>
    public static bool InReach(QuestNode q, float botX, float botY, int botMap, float cap)
    {
        if (q.Giver == null || q.Giver.Map != botMap) return false;   // cb:fold pure predicate, outcome visible in caller's counts
        float dx = botX - q.Giver.X, dy = botY - q.Giver.Y;
        return dx * dx + dy * dy <= cap * cap;
    }

    internal const int LandWantsQuests = 6;
    internal static float WidestReach(BotContext ctx) => ZoneSafetyMap.GetMaxTravelDistance(ctx.Level, ctx.ZoneId, MaxReachTier);
    /// <summary>The other continent, when this one has next to nothing left for our level: the place there with the most work for it, and how much that is.
    /// Null while there is still enough here, or nothing better there (FAULTS 198).</summary>
    internal static (Vec4 Place, int Quests)? LandOverTheSea(IEnumerable<QuestNode> pickable, int map, int level, Func<int, float, float, bool> bad) =>
        LandOverTheSea(pickable, map, level, bad, _ => true, out _);
    internal static (Vec4 Place, int Quests)? LandOverTheSea(IEnumerable<QuestNode> pickable, int map, int level, Func<int, float, float, bool> bad, Func<QuestNode, bool> withinReach, out string why)
    {
        why = "between the continents only";
        if (map is not (0 or 1)) return null;
        var ours = pickable.Where(q => q.Giver != null && QuestLevelOf(q) >= level - 4 && QuestLevelOf(q) <= level + 1).ToList();
        var left = ours.Where(q => q.Giver!.Map == map && withinReach(q) && !bad(map, q.Giver.X, q.Giver.Y)).ToList();
        why = $"still {left.Count} here: {string.Join(", ", left.OrderBy(q => QuestLevelOf(q)).Take(8).Select(q => $"{q.QuestId}/{QuestLevelOf(q)}@{q.Giver!.X:F0},{q.Giver.Y:F0}"))}";
        if (left.Count >= 3) return null;
        var there = ours.Where(q => q.Giver!.Map == 1 - map && ZoneSafetyMap.SameLandmass(1 - map, q.Giver.X, q.Giver.Y, 1 - map, 0, 0)
            && !bad(1 - map, q.Giver.X, q.Giver.Y)).ToList();
        var best = there.Select(q => (Quest: q, Around: there.Count(o => Dist2(q.Giver!.X, q.Giver.Y, o.Giver!.X, o.Giver.Y) < 900f)))
            .OrderByDescending(c => c.Around).ThenBy(c => c.Quest.QuestId).FirstOrDefault();
        why = $"{left.Count} here, {there.Count} there, at most {best.Around} around one place";
        return best.Around < LandWantsQuests ? null : (new Vec4(best.Quest.Giver!.X, best.Quest.Giver.Y, best.Quest.Giver.Z, 1 - map), best.Around);
    }

    /// <summary>
    /// Lowest escalation tier (0..MaxReachTier) at which at least one of <paramref name="pickable"/>
    /// is in reach of the bot, or -1 if none even at the widest tier. Tier 0 is the baseline cap;
    /// each higher tier widens the radius (ZoneSafetyMap.GetMaxTravelDistance, level-bounded ceiling)
    /// so a bot that has drained the local hub scans OUTWARD for the next level-appropriate hub
    /// instead of grinding in place. Shared by GoalSelector (arbitration) and PickFor (seed) so the
    /// goal and the pick are computed off the IDENTICAL reach -- no quest/grind bounce. The hard
    /// path-safety guardrail (C++ IsPathSafe + the C# PathBlacklist) is independent and still applies,
    /// so a widened pick on an unsafe route still path_unsafe-defers (R21) rather than thrashing.
    /// </summary>
    public static int ReachTier(IReadOnlyList<QuestNode> pickable, BotIdentity id,
        float botX, float botY, int botMap, int zoneId)
    {
        for (int tier = 0; tier <= MaxReachTier; tier++)
        {
            float cap = ZoneSafetyMap.GetMaxTravelDistance(id.Level, zoneId, tier);
            for (int i = 0; i < pickable.Count; i++)
                if (InReach(pickable[i], botX, botY, botMap, cap))
                    return tier;   // cb:fold pure predicate, outcome visible in caller's counts
        }
        return -1;
    }

    // Giver within the batch CLUSTER radius of the bot (same map).
    private static bool WithinBatch(BotContext ctx, QuestNode n)
    {
        if (n.Giver == null || n.Giver.Map != ctx.MapId) return false;   // cb:fold per-quest filter predicate, outcome visible in gather adds
        return Dist2(ctx.Pos.X, ctx.Pos.Y, n.Giver.X, n.Giver.Y) <= LocalYards(n, ctx.NormalRules);
    }

    private const float LeftBehindYards = 600f;

    /// <summary>A giver we passed on the way to something else is behind us: not back for it while there is other work. It is taken when we come by again (FAULTS 316).</summary>
    internal void DropLeftBehind(BotContext ctx, QuestScratch q)
    {
        if (!ctx.NormalRules) return;   // cb:fold everybody else as before
        List<BatchQuest>? behind = null;
        foreach (var b in q.Batch)
        {
            if (b.Accepted || b.Failed || b.Node.Giver is not { } giver || giver.Map != ctx.MapId) continue;   // cb:fold per-quest scan, what is dropped is probed below
            float far = Dist2(ctx.Pos.X, ctx.Pos.Y, giver.X, giver.Y);
            b.NearestToGiver = MathF.Min(b.NearestToGiver, far);
            if (far > b.NearestToGiver + LeftBehindYards) (behind ??= new()).Add(b);
        }
        if (behind == null || !q.Batch.Any(b => b.Accepted && !b.TurnedIn && !b.Failed && !b.Deferred && (IsComplete(ctx, b) || HasUnmet(ctx, b) || HasUnmetCast(ctx, b)))) return;   // cb:fold nothing behind, or nothing else to do
        CircuitTrace.Hit(ctx.Guid, "quest: giver left behind, not back for it", behind[0].QuestId);
        _logger.LogInformation("[QUEST] {Name} does not go back for [{Ids}], the giver is {D:F0} yd behind", ctx.Name, string.Join(",", behind.Select(b => b.QuestId)),
            Dist2(ctx.Pos.X, ctx.Pos.Y, behind[0].Node.Giver!.X, behind[0].Node.Giver!.Y));
        foreach (var b in behind) q.Batch.Remove(b);
    }

    /// <summary>For what our own class is asked we cross the town: the warriors' trainer of Razor Hill stands 160 yards from its
    /// merchants, the one of Orgrimmar 640: a party shopped there and left without its tank's Taunt (Dec 28, 2026; FAULTS 111).</summary>
    internal static float LocalYards(QuestNode n, bool normalRules) => normalRules && n.ClassMask != 0 ? 1000f : BatchRadius;

    // The TURN-IN ender is within the immediate hub cluster (BatchRadius — the same radius the gather
    // and accept use), i.e. a hand-in to drain locally before leaving for an objective rather than a far
    // trek. Same-map only; a cross-map ender is never "local". Mirrors WithinBatch but keys on the ender.
    private static bool WithinTurnInCluster(BotContext ctx, BatchQuest b)
    {
        var npc = TurnInNpc(b);
        if (npc.Map != ctx.MapId) return false;   // cb:fold per-quest filter predicate, outcome visible in phase-1b counts
        return Dist2(ctx.Pos.X, ctx.Pos.Y, npc.X, npc.Y) <= BatchRadius;
    }

    // ========================================================================
    // Objective selection
    // ========================================================================

    // STALE-DOC FIX (2026-07-06): this method does NOT distance-shelve anymore and has not since
    // 2026-06-29 -- the old docstring here still described the removed GetMaxTravelDistance park
    // and hid the fact that a same-map objective at ANY distance was a legal phase-4b trek (the
    // continental-drift transport). What this method actually does today is the RED deprioritize
    // below, and nothing else. Distance is handled elsewhere: phase ORDER (near sweep <=
    // BatchRadius, then turn-ins, then the far trek) plus the ObjectiveGiverRailYards drift rail
    // in PriorityLeg / WorkableInLog / IsPickable (the anomalous-data hard gate).
    private void TagOutliers(BotContext ctx, List<BatchQuest> candidates)
    {
        var id = ctx.Identity;
        if (id == null) { CircuitTrace.Hit(ctx.Guid, "quest: outliers - no identity"); return; }

        // (2026-06-29) The out-of-range DISTANCE PARK was REMOVED here. Distance no longer DEFERS an
        // objective — it only changes PHASE ORDER (near sweep = phase 2 ≤ BatchRadius; farther-but-reachable
        // = the phase-4b lone-far trek, after local turn-ins + reprocess). A far quest is therefore never
        // pulled from the batch — the pull is what used to strand a bot into grind-lock — it just sorts last
        // and, if the bot out-levels it first, greys out and drops. Cross-map legs are auto-excluded by
        // PriorityLeg. Only the red deprioritize below still sweep-defers: an over-level quest is a QUALITY
        // problem (don't pull the bot into red content while in-level work remains), not a distance one.

        // Red-deprioritize: an already-ACCEPTED over-level (red) quest -- e.g. an L9 bot that grabbed an
        // L12 Westfall quest before the IsRed acquisition gate, then got death-ported INTO Westfall so its
        // red objective is now the NEAREST leg -- otherwise keeps pulling the bot deeper into over-level
        // content ahead of its in-range Elwynn work. We never ABANDON it (carry policy: only grey drops),
        // so it stays in the log and resumes once the bot levels into its band. We only SWEEP-DEFER it here,
        // and ONLY while at least one non-red in-range quest remains to work this sweep -- so a bot that has
        // nothing BUT a red still works the red rather than idling.
        var nonRedLive = candidates.Any(b => !b.Deferred && !IsRed(b.Node, id.Level));
        if (nonRedLive)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: red-deprioritize sweep (in-level work remains)");
            foreach (var b in candidates)
            {
                if (b.Deferred) continue;   // cb:fold per-item guard, red deprioritize probed below
                if (IsRed(b.Node, id.Level))
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: red quest deprioritized", b.QuestId);
                    b.Deferred = true;
                    _logger.LogInformation("[QUEST] {Name} deprioritizing accepted red quest [{Id}] \"{Title}\" (qlvl {Lvl}, bot {Bot}) — working in-level quests first",
                        ctx.Name, b.QuestId, b.Node.Title, QuestLevelOf(b.Node), id.Level);
                }
            }
        }
    }

    // A drivable grind leg: kill CreatureEntry at (X,Y,Z) until Count is owed. Count is
    // kills-owed for a kill objective, or items-owed for a creature-sourced item objective
    // (routed to the item's best drop creature). The §4 enriched MOVE_TO is identical for
    // both — C++ grinds the entry and auto-loots; the server credits kills AND drops.
    //
    // AltEntries (2026-06-30, wolf-meat fix): OTHER creature entries that satisfy the SAME
    // item-drop objective as CreatureEntry — set ONLY for item-drop legs whose
    // ItemDropSource ties on drop chance with one or more local same-map siblings
    // (QuestGraphLoader.AltDropEntries). Null/default for every kill-objective leg — a kill
    // quest names one specific creature and the server only credits that exact entry, so
    // widening match there would be wrong, not just unnecessary. CreatureEntry alone still
    // drives the dispatch coordinate (X/Y/Z); AltEntries only widens what C++ treats as a
    // valid hit once it's out there (the approach scan / grind target picker / kill-credit).
    private readonly record struct GrindLeg(int CreatureEntry, float X, float Y, float Z, int Map, int Count,
        IReadOnlyList<int>? AltEntries = null);

    // The unmet grind legs of a quest THIS tick: one per still-short kill objective + one per
    // still-short creature-sourced item objective. GO-interact objectives and GO-sourced items
    // are phase 2 (not emitted → not driven here).
    //
    // COORDINATE SOURCE (fixed 2026-06-30): GrindX/GrindY is ONE representative point for the
    // whole objective — the spawn nearest the cluster centroid, snapped by QuestGraphLoader at
    // load time (giver-scoped: nearest cluster of real spawns to the quest giver, see
    // ResolveKillTargetsPerQuest). That single point is what PriorityLeg used to score against —
    // so "is this quest close right now" was measured to one fixed anchor, not to whichever real
    // mob the bot is actually standing next to. The loader ALSO keeps the full cluster
    // (obj.SpawnPositions / src.SpawnPositions) for exactly this reason (Session 31: Spawn
    // Fan-Out). We now score AND dispatch off the spawn in that cluster nearest the bot's CURRENT
    // position — still giver-scoped (never reaches outside the curated cluster into an unrelated
    // pack of the same creature elsewhere on the map), but reflects where the bot actually is.
    // Falls back to the canonical GrindX/Y/Z when SpawnPositions is empty (unresolved objective).
    private IEnumerable<GrindLeg> UnmetLegs(BotContext ctx, BatchQuest b)
    {
        foreach (var o in b.Node.Objectives)
        {
            if (!o.IsCreature || o.Count <= 0) continue;   // cb:fold per-objective hot filter (HasUnmet/PriorityLeg), legs surface via dispatch probes
            if (ToBeCalled(o, b.Node)) continue;   // the deed calls it, no walk to a place that does not exist   // cb:fold per-objective hot filter
            if (IsCastDrivable(o, b.QuestId)) continue;   // cast objective -- driven by the CAST phase (QUEST_CAST), never a grind leg   // cb:fold per-objective hot filter, legs surface via dispatch probes
            int rem = RawRemaining(ctx, b.QuestId, o);
            if (rem <= 0) continue;   // cb:fold per-objective hot filter, legs surface via dispatch probes
            // [FINDING_020] nearest spawn whose cell is NOT fleet-known no_path (null = every spawn of this
            // objective is blacklisted → no leg this tick; the quest re-competes when a cell lapses).
            var pp = NearestPathableSpawnPoint(o.GrindMap, o.SpawnPositions, ctx.Pos.X, ctx.Pos.Y, o.GrindX, o.GrindY, o.GrindZ, ctx.Identity, o.CreatureEntry);
            if (pp is not { } p) continue;   // cb:fold per-objective hot filter, legs surface via dispatch probes
            yield return new GrindLeg(o.CreatureEntry, p.X, p.Y, p.Z, o.GrindMap, rem);   // kill objective — no alt entries, ever
        }
        foreach (var it in b.Node.ItemObjectives)
        {
            if (it.Count <= 0) continue;   // cb:fold per-objective hot filter, legs surface via dispatch probes
            int rem = RawItemRemaining(ctx, b.QuestId, it);
            if (rem <= 0) continue;   // cb:fold per-objective hot filter, legs surface via dispatch probes
            var src = it.BestDropSource;                       // creature-sourced only (GO-sourced = phase 2)
            if (src == null || src.SpawnCount <= 0) continue;   // cb:fold per-objective hot filter, legs surface via dispatch probes
            var pp = NearestPathableSpawnPoint(src.GrindMap, src.SpawnPositions, ctx.Pos.X, ctx.Pos.Y, src.GrindX, src.GrindY, src.GrindZ, ctx.Identity, src.CreatureEntry);   // [FINDING_020]
            if (pp is not { } p) continue;   // cb:fold per-objective hot filter, legs surface via dispatch probes
            yield return new GrindLeg(src.CreatureEntry, p.X, p.Y, p.Z, src.GrindMap, rem, it.AltDropEntries);
        }
    }

    // [FINDING_020] NearestSpawnPoint, fleet-no-path-aware: the nearest spawn of the objective whose
    // 12-yd cell is NOT currently in ZoneSafetyMap's fleet no-path memory. Before this, one spawn that
    // sits in an unpathable pocket (a hilltop, a lake, a cave island) was re-picked by every bot for
    // which it was the nearest, failed, got blacklisted, and then DispatchObjectiveLeg SKIPPED THE
    // WHOLE QUEST while the objective's other spawns were perfectly reachable — the skip→reselect
    // churn measured at 24k lines / 5 min even after the WorkableInLog mirror. Null = every spawn
    // (and the canonical fallback) is blacklisted → the caller yields no leg for this objective.
    // UnmetLegs and WorkableInLog both go through here, so "what dispatch would walk to" and "is it
    // workable" stay one verdict.
    private (float X, float Y, float Z)? NearestPathableSpawnPoint(
        int mapId, IReadOnlyList<(float X, float Y, float Z)> spawns, float fromX, float fromY,
        float fallbackX, float fallbackY, float fallbackZ, BotIdentity? who = null, int prey = 0)
    {
        if (spawns == null || spawns.Count == 0)
            return _safety.IsNoPathDest(mapId, fallbackX, fallbackY) || who?.FellHere(mapId, fallbackX, fallbackY, 2) == true ? null : (fallbackX, fallbackY, fallbackZ);   // cb:fold spawn helper without bot ctx, outcome visible at dispatch/workability probes
        (float X, float Y, float Z)? best = null, full = null;
        float bestD = float.MaxValue, fullD = float.MaxValue;
        bool some = who is { HuntedOut.Count: > 0 };
        for (int i = 0; i < spawns.Count; i++)
        {
            float d = Dist2(fromX, fromY, spawns[i].X, spawns[i].Y);
            if (d >= bestD && (!some || d >= fullD)) continue;   // cb:fold min-tracking detail without bot ctx
            if (_safety.IsNoPathDest(mapId, spawns[i].X, spawns[i].Y)) continue;   // cb:fold spawn helper without bot ctx, outcome visible at dispatch/workability probes
            if (who?.FellHere(mapId, spawns[i].X, spawns[i].Y, 2) == true) continue;   // twice dead there: another place, or later   // cb:fold as the line above
            if (some && d < fullD && !who!.IsHuntedOut(prey, mapId, spawns[i].X, spawns[i].Y, DateTime.UtcNow)) { fullD = d; full = spawns[i]; }   // cb:fold as above, not hunted out
            if (d < bestD) { bestD = d; best = spawns[i]; }   // cb:fold as above
        }
        return full != null && fullD <= bestD + AnotherSpotYards ? full : best;
    }

    // Grown back after five minutes; whoever runs farther than this for another place could as well have waited.
    internal const float AnotherSpotYards = 600f;

    /// <summary>Is there a place for this prey that is not hunted out, near enough to go there now?</summary>
    internal bool AnotherSpot(BotIdentity? who, QuestNode node, int map, float x, float y, int prey)
    {
        if (who == null || prey <= 0) return false;   // cb:fold pure question, the callers name the outcome
        bool Fresh(IReadOnlyList<(float X, float Y, float Z)> spawns) => spawns is { Count: > 1 }
            && NearestPathableSpawnPoint(map, spawns, x, y, 0, 0, 0, who, prey) is { } p && !who.IsHuntedOut(prey, map, p.X, p.Y, DateTime.UtcNow);
        return node.Objectives.Any(o => o.IsCreature && o.CreatureEntry == prey && o.GrindMap == map && Fresh(o.SpawnPositions))
            || node.ItemObjectives.Any(i => i.BestDropSource is { } src && src.CreatureEntry == prey && src.GrindMap == map && Fresh(src.SpawnPositions));
    }


    // The real spawn within a giver-scoped cluster nearest (fromX,fromY) — 2D, Z carried along for
    // the matching point. Empty/null cluster → the canonical single point (today's pre-fix
    // behavior, the correct degrade when an objective's cluster never resolved).
    private static (float X, float Y, float Z) NearestSpawnPoint(
        IReadOnlyList<(float X, float Y, float Z)> spawns, float fromX, float fromY,
        float fallbackX, float fallbackY, float fallbackZ)
    {
        if (spawns == null || spawns.Count == 0) return (fallbackX, fallbackY, fallbackZ);   // cb:fold pure helper without bot ctx
        var best = spawns[0];
        float bestD = Dist2(fromX, fromY, best.X, best.Y);
        for (int i = 1; i < spawns.Count; i++)
        {
            float d = Dist2(fromX, fromY, spawns[i].X, spawns[i].Y);
            if (d < bestD) { bestD = d; best = spawns[i]; }   // cb:fold min-tracking detail without bot ctx
        }
        return best;
    }

    // The best same-map unmet leg across the live batch, by a priority key (replaces the old pure-nearest
    // pick). "Closest" is no longer the only axis: from a hub the bot should chain the quest it already
    // STARTED / a lower-level quest, not bolt to whatever harder objective happens to sit a few yards
    // nearer. The key is a lexicographic ValueTuple; the only real knob is OrderSlackYards (the band width).
    //
    //   within-band   (startedGlobal == false, the phase-2 NEAR pick):  (band, started, level, dist)
    //   started-global(startedGlobal == true,  the phase-4b FAR trek):  (started, band, level, dist)
    //
    // band     = floor(dist / OrderSlackYards) — legs in the same band count as equidistant ("within
    //            reason"); in within-band mode a nearer band wins outright.
    // started  = 0 if the quest has accrued ANY kill/item credit (mid-quest — finish it), else 1. Outranks
    //            mere level: completing in-progress work beats starting a slightly-lower quest.
    // level    = quest level, lower first (unknown/scaling sorts last).
    // dist     = raw distance, the final tiebreak (the old behaviour, now the LAST word not the only one).
    //
    // within-band is band-FIRST, so its pick is always in the nearest occupied band — it can never skip
    // near work for something far (keeps the phase-2 <=BatchRadius gate honest). started-global is used
    // only by the far trek, which by construction runs AFTER near work is exhausted: there, finishing a
    // started quest first is the right fallback even if it's a band or two out.
    // What lies around us comes before what lies in another land, whatever the levels say; only then started, level and the rest. By level alone a party walked
    // 6540 yards for one quest past another at 129, those alone more than four hours in sixteen for the difference (main world, Dec 29, 2026, FAULTS 236,
    // tools: measure/legs.py). A started quest counts half its way, or it would be dropped a few steps from the border; what our class teaches keeps its place.
    internal static int Reach(bool started, bool ofOurClass, float yards)
    {
        float way = started ? yards * 0.5f : yards;
        return ofOurClass || way < 1200f ? 0 : 1 + (int)((way - 1200f) / 1500f);
    }

    private (BatchQuest Quest, GrindLeg Leg)? PriorityLeg(BotContext ctx, List<BatchQuest> live, bool startedGlobal)
    {
        // Lexicographic priority: STARTED (finish what you have accrued credit on) > lower QUEST LEVEL >
        // nearest "within reason" distance BAND > true DISTANCE. started+level dominate distance, so a
        // started OR lower-level quest is NEVER abandoned for a nearer-but-harder one (the live bug: a
        // started L2 kobold quest [7] dropped for an unstarted L4 Defias quest [18] whose objective sat in
        // a nearer band). Distance only decides between equals -- the band is the "within reason" cushion at
        // equal level (equal level -> nearest band -> true distance, your rule 5). The SAME key is used near
        // and far; the near/far/turn-in sequencing is enforced by PHASE ORDER (phase-2 <=BatchRadius dispatch
        // gate, then turn-ins, then the phase-4b far fallback), not by re-ranking here. startedGlobal now
        // only labels the decision log.
        var scored = new List<((int reach, int started, int level, int band, float dist) key, BatchQuest q, GrindLeg leg, string desc)>();
        foreach (var b in live)
        {
            int started = HasProgress(ctx, b) ? 0 : 1;
            // What only our class is asked to do teaches stances, forms and companions: a party passed the warriors' quest of its own tank at 600
            // yards for another one of a lower level (Dec 28, 2026, FAULTS 110).
            if (ctx.NormalRules && b.Node.ClassMask != 0) started = -1;   // cb:fold per-quest key detail, chosen key logged below
            int level = QuestLevelOf(b.Node);
            if (level <= 0) level = int.MaxValue;                       // unknown/scaling sorts last   // cb:fold per-quest key detail, chosen key logged below
            foreach (var leg in UnmetLegs(ctx, b))
            {
                if (leg.Map != ctx.MapId) continue;                     // cross-map legs ride the log (carry policy)   // cb:fold per-leg scan, carry policy outcome visible in dispatch probes
                if (!WithinObjectiveRail(b.Node.Giver, leg.Map, leg.X, leg.Y))
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: drift rail blocks leg, rides the log", b.QuestId);
                    // Drift rail: the leg resolves anomalously far from its own giver -- never score or
                    // dispatch it (near pass AND far pass: a railed leg must not become the phase-4b trek
                    // and must not become nearMiss for the phase-3 yield check). It rides the log like a
                    // cross-map leg. Information only on the far pass -- that is the pass that would
                    // actually have walked it; the near pass could never dispatch it anyway (>BatchRadius).
                    if (startedGlobal)
                        _logger.LogInformation("[QUEST-RAIL] {Name} rail blocks far trek [{Id}] entry {Entry} at ({X:F0},{Y:F0}) -- {D:F0}yd from its giver (cap {Cap:F0}); leg rides the log",   // cb:fold logging-only branch, rail probe above carries the outcome
                            ctx.Name, b.QuestId, leg.CreatureEntry, leg.X, leg.Y,
                            b.Node.Giver == null ? -1f : Dist2(b.Node.Giver.X, b.Node.Giver.Y, leg.X, leg.Y),
                            ObjectiveGiverRailYards);
                    else
                        _logger.LogDebug("[QUEST-RAIL] {Name} rail skips [{Id}] in near scoring", ctx.Name, b.QuestId);   // cb:fold logging-only branch, rail probe above carries the outcome
                    continue;
                }
                float d = Dist2(ctx.Pos.X, ctx.Pos.Y, leg.X, leg.Y);
                int band = (int)(d / OrderSlackYards);
                int reach = ctx.NormalRules ? Reach(started == 0, started < 0, d) : 0;   // cb:fold per-leg key detail, chosen key logged below
                scored.Add(((reach, started, level, band, d), b, leg,
                    $"[{b.QuestId}] st={started} lvl={(level == int.MaxValue ? -1 : level)} band={band} d={d:F0}"));
            }
        }
        if (scored.Count == 0) { CircuitTrace.Hit(ctx.Guid, "quest: no scoreable legs"); return null; }
        scored.Sort((a, c) => a.key.CompareTo(c.key));
        // Decision log (only on real contention, >=2 competing legs): the winning key vs the runner-up, so
        // an ordering question is answered from the log instead of inferred from snapshots.
        if (scored.Count >= 2)
            _logger.LogInformation("[QUEST] {Name} PriorityLeg ({Mode}, started>level>band>dist) chose {Best} over {Next}",   // cb:fold logging-only decision log
                ctx.Name, startedGlobal ? "far" : "near", scored[0].desc, scored[1].desc);
        return (scored[0].q, scored[0].leg);
    }

    // "Started" = the quest has accrued any server-side kill or item credit on a leg, i.e. the bot is
    // mid-quest on it. Read from ctx.QuestLog (the STATE-refreshed counts), so it survives a
    // train/level round-trip — exactly the case where the old pure-nearest pick abandoned in-progress work.
    private static bool HasProgress(BotContext ctx, BatchQuest b)
    {
        if (!ctx.QuestLog.TryGetValue(b.QuestId, out var e)) return false;   // cb:fold pure per-quest predicate, outcome visible in priority key
        foreach (var c in e.MobCounts) if (c > 0) return true;   // cb:fold pure per-quest predicate, outcome visible in priority key
        foreach (var c in e.ItemCounts) if (c > 0) return true;   // cb:fold pure per-quest predicate, outcome visible in priority key
        return false;
    }

    // RETIRED 2026-06-30 (Build 2 scatter, shipped 2026-06-29). No longer called from the solo path.
    //
    // It sampled a RANDOM REAL SPAWN COORD across the creature's WHOLE per-map footprint
    // (CreatureSpawnLoader — every spawn of this entry anywhere on the map, unscoped) so co-holders
    // wouldn't dogpile the single representative GrindX/GrindY. That fixed the dogpile, but it also
    // decoupled the dispatch coordinate from whatever PriorityLeg had just scored: a leg could be
    // ranked "near" (distance to the canonical centroid) and then dispatched to a random — possibly
    // far, possibly in an unrelated patch of the same creature elsewhere on the map — spawn. That
    // mismatch is what put a bot at (-8915,-252) for a leg scored against (-8869,-163).
    //
    // UnmetLegs/NearestCreatureSlot now resolve coordinates from QuestObjective.SpawnPositions /
    // ItemDropSource.SpawnPositions — the GIVER-SCOPED cluster QuestGraphLoader already curates per
    // quest (ResolveKillTargetsPerQuest) — picking the real spawn in THAT cluster nearest the bot
    // (NearestSpawnPoint). That point is both accurate (never reaches into an unrelated pack of the
    // same creature elsewhere on the map, unlike the global per-entry table here) and walked to
    // directly, so score and dispatch can't disagree. Anti-dogpile is now incidental: bots at
    // different positions naturally resolve to different nearest spawns within the cluster.
    //
    // Left defined (not deleted) in case grouping wants global per-bot dispersal again — _spawns
    // (CreatureSpawnLoader) is still injected for that reason. Not currently called.
    private GrindLeg Scatter(GrindLeg leg)
    {
        var sp = _spawns.SampleScatterPoint(leg.CreatureEntry, leg.Map);
        if (sp == null) return leg;                                  // no footprint → canonical   // cb:fold retired helper, not called on any path
        return leg with { X = sp.X, Y = sp.Y, Z = sp.Z };           // Z is a real spawn Z; C++ ReGroundZ snaps on arrival
    }

    // Overflow target: the nearest same-map creature slot among quests the server still calls
    // INCOMPLETE despite our local counts being met. Unlike the §2 leg picker it does NOT gate on
    // RawRemaining > 0 (by definition all slots are already model-met here) — we re-grind to push
    // the server's credit past our stale count. Scored against the nearest non-blacklisted real
    // spawn in the giver-scoped cluster (NearestPathableSpawnPoint), same invariant as UnmetLegs —
    // not the single canonical GrindX/GrindY, which can read far closer or farther than where the
    // bot actually is. The selected point is returned with the slot so dispatch cannot recompute a
    // different destination.
    private (BatchQuest Quest, int Slot, QuestObjective Obj, float X, float Y, float Z)?
        NearestCreatureSlot(BotContext ctx, List<BatchQuest> set)
    {
        (BatchQuest, int, QuestObjective, float, float, float)? best = null;
        float bestD = float.MaxValue;
        foreach (var b in set)
        {
            for (int i = 0; i < b.Node.Objectives.Length; i++)
            {
                var o = b.Node.Objectives[i];
                if (!o.IsCreature || o.Count <= 0) continue;   // cb:fold per-objective scan, overflow pick probed in derive 2b
                if (IsCastDrivable(o, b.QuestId)) continue;   // never overflow-GRIND a cast objective's creature (e.g. a heal-target NPC)   // cb:fold per-objective scan, overflow pick probed in derive 2b
                if (o.GrindMap != ctx.MapId) continue;   // cb:fold per-objective scan, overflow pick probed in derive 2b
                var p = NearestPathableSpawnPoint(
                    o.GrindMap, o.SpawnPositions, ctx.Pos.X, ctx.Pos.Y,
                    o.GrindX, o.GrindY, o.GrindZ);
                if (p is not { } point)
                {
                    CircuitTrace.Hit(ctx.Guid,
                        "quest: overflow candidate has no pathable spawn", b.QuestId);
                    continue;
                }
                float d = Dist2(ctx.Pos.X, ctx.Pos.Y, point.X, point.Y);
                if (d < bestD) { bestD = d; best = (b, i, o, point.X, point.Y, point.Z); }   // cb:fold min-tracking detail, overflow pick probed in derive 2b
            }
        }
        return best;
    }

    // ========================================================================
    // Quest-log readers
    // ========================================================================
    private bool HasUnmet(BotContext ctx, BatchQuest b) => UnmetLegs(ctx, b).Any();

    // ------------------------------------------------------------------------
    // Deeds (2026-12-28): places to reach and things to use, for characters that live by a player's rules.
    private const int DeedTries = 3;
    private readonly record struct DeedLeg(BatchQuest Quest, QuestDeed Deed, float X, float Y, float Z, float Dist);
    private static (int, int) Cell(float x, float y) => ((int)MathF.Floor(x / 60f), (int)MathF.Floor(y / 60f));
    // Objects stand side by side, each one is a place of its own. Far from the numbers of Cell.
    private static (int, int) Spot(float x, float y) => ((int)MathF.Floor(x / 3f) + 1_000_000, (int)MathF.Floor(y / 3f));
    private static (int, int) SeenKey(QuestDeed? d, float x, float y) => d is { ObjectEntry: > 0 } ? Spot(x, y) : Cell(x, y);

    /// <summary>Needs a Core that knows OPEN_OBJECT (82d647d0d524 and later): never without it on the main world.</summary>
    internal static bool OpensObjects = true;
    /// <summary>A party as well, each member an object of their own (GroupCoordinator.HandOutBoxes).</summary>
    internal static bool OpensTogether = Environment.GetEnvironmentVariable("SUPERUI_OPEN") != "0";
    // Fifteen eggs for each of five are 75, out of nests that spiders guard: a nest a minute, no more experience than without (second world, Dec 30, 2026, quest 1069).
    private const int EachInAParty = 5;
    private static bool MayOpen(BotIdentity id, QuestItemReq it) => OpensObjects && id.NormalRules && (!id.IsGrouped || OpensTogether && it.Count <= EachInAParty);

    /// <summary>Can we get this thing? From a creature, or out of an object. Until Dec 30, 2026 only alone, because in a party everybody needs one of their own: party H carried six such quests,
    /// four of them for all five, and walked past them to hand in one quest at a time (main world, FAULTS 311).</summary>
    internal static bool ToBeHad(QuestNode q, QuestItemReq it, BotIdentity id) => it.BestDropSource != null
        || MayOpen(id, it) && it.OnlyInObjects && it.GoSources.Any(g => g.SpawnPositions.Any(p => WithinObjectRail(q.Giver, g.Map, p.X, p.Y)));

    /// <summary>A creature that stands nowhere until somebody calls it (the voidwalker of "The Binding"). Its place read as (0, 0), and whoever took the quest
    /// would have walked to the middle of the map (FAULTS 156).</summary>
    internal static bool Nowhere(QuestObjective o, QuestNode q) => o.IsCreature && o.Count > 0 && o.GrindX == 0 && o.GrindY == 0 && o.SpawnPositions.Count == 0
        && !IsCastDrivable(o, q.QuestId) && q.Deeds.Count == 0;

    /// <summary>What the resume loop leaves out because it cannot be finished. Here one part that could be done was enough to call the quest workable: Xanwolf
    /// stood thirty minutes with the same decision 6,500 times, and both parties did for a while (main world, Dec 29, 2026, FAULTS 239).</summary>
    internal static bool LeftOut(QuestNode node, BotIdentity id) => !node.CanBeDone(true) || node.Objectives.Any(o => !o.IsCreature || Nowhere(o, node))
        || !node.ItemObjectives.All(it => ToBeHad(node, it, id));

    internal static bool ToBeCalled(QuestObjective o, QuestNode q) => q.Deeds.Any(d => d.CreatureEntry == o.CreatureEntry && (d.Talks || d.Calls && o.GrindX == 0 && o.GrindY == 0));

    // The objects on this map that hold what is still missing.
    private static IEnumerable<QuestDeed> Objects(BotContext ctx, QuestNode node, QuestItemReq it)
        => ctx.NormalRules && ctx.Identity is { } id && MayOpen(id, it) && it.OnlyInObjects && it.Count > 0 && RawItemRemaining(ctx, node.QuestId, it) > 0
            ? it.GoSources.Where(g => g.SpawnCount > 0 && g.Map == ctx.MapId).Select(g => new QuestDeed
                { ObjectEntry = g.GoEntry, Map = g.Map, Places = g.SpawnPositions.Where(p => WithinObjectRail(node.Giver, g.Map, p.X, p.Y)).ToList() })
            : [];

    private (float X, float Y, float Z, float Dist)? NearestPlace(BotContext ctx, QuestDeed d, HashSet<(int, int)>? seen)
    {
        (float X, float Y, float Z, float Dist)? best = null;
        foreach (var (x, y, z) in d.Places)
        {
            if (seen != null && (d.ItemId > 0 || d.ObjectEntry > 0) && seen.Contains(SeenKey(d, x, y))) continue;   // cb:fold per-place scan, chosen deed probed at dispatch
            if (_safety.IsNoPathDest(d.Map, x, y) || ctx.Identity?.IsPathBlacklisted(x, y) == true) continue;   // cb:fold per-place scan, chosen deed probed at dispatch
            if (ctx.NormalRules && ctx.Identity?.FellHere(d.Map, x, y, 2) == true) continue;   // twice dead there, as with hunting grounds (FAULTS 295)   // cb:fold as the line above
            float dist = Dist2(ctx.Pos.X, ctx.Pos.Y, x, y);
            if (best == null || dist < best.Value.Dist) best = (x, y, z, dist);   // cb:fold per-place scan, chosen deed probed at dispatch
        }
        return best;
    }

    /// <summary>The counts are full and the server still waits: for a place as well. "The Algaz Gauntlet" (455) wants fourteen dragonmaws and the far end of the pass; Vorhand and Darbrook had them,
    /// killed up to four times more instead of walking there and put it aside (main world, Dec 30, 2026, 10:23 to 10:48, FAULTS 282).</summary>
    private bool PlaceMissing(BotContext ctx, BatchQuest b)
        => ctx.NormalRules && b.Node.NeedsEvent && b.Node.Deeds.Any(d => d.ItemId == 0 && d.ObjectEntry == 0 && d.Map == ctx.MapId && NearestPlace(ctx, d, null) != null);

    private DeedLeg? NearestDeed(BotContext ctx, QuestScratch q)
    {
        if (!ctx.NormalRules) return null;   // cb:fold every tick of everybody else
        DeedLeg? best = null;
        foreach (var b in q.Batch)
        {
            if (!b.Accepted || b.TurnedIn || b.Failed || b.Deferred || IsComplete(ctx, b)
                || HasUnmet(ctx, b) || HasUnmetCast(ctx, b)) continue;   // cb:fold per-quest scan, chosen deed probed at dispatch
            var todo = b.Node.ItemObjectives.SelectMany(it => Objects(ctx, b.Node, it));
            foreach (var d in todo.Concat(b.Node.Deeds.Where(d => b.Node.NeedsEvent || d.Calls)))
                if (d.Map == ctx.MapId && NearestPlace(ctx, d, q.DeedSeen) is { } p && (best == null || p.Dist < best.Value.Dist))
                    best = new DeedLeg(b, d, p.X, p.Y, p.Z, p.Dist);   // cb:fold per-quest scan, chosen deed probed at dispatch
        }
        return best;
    }

    private StepResult DispatchDeed(BotContext ctx, QuestScratch q, DeedLeg leg)
    {
        q.Active = leg.Quest;
        q.Deed = leg.Deed;
        q.DeedPlace = (leg.X, leg.Y, leg.Z, leg.Deed.Map, leg.Deed.CreatureEntry);
        ctx.ClearObjective();
        _logger.LogInformation("[QUEST] {Name} deed [{Id}] {What} at ({X:F0},{Y:F0}), {D:F0} yd", ctx.Name, leg.Quest.QuestId,
            leg.Deed.ObjectEntry > 0 ? $"open {leg.Deed.ObjectEntry}" : leg.Deed.ItemId > 0 ? $"use {leg.Deed.ItemId} on {leg.Deed.CreatureEntry}" : "reach the place", leg.X, leg.Y, leg.Dist);
        if (leg.Deed.ObjectEntry > 0)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: object to be opened", leg.Deed.ObjectEntry);
            if (leg.Dist <= 8f) return OpenObject(ctx, leg.Quest, leg.Deed);   // cb:fold named by the line above
            ctx.SetStep("to_open");
            return MoveTo(new QuestNpcLocation { NpcEntry = 0, X = leg.X, Y = leg.Y, Z = leg.Z, Map = leg.Deed.Map });
        }
        if (leg.Deed.ItemId > 0 && leg.Dist <= (leg.Deed.Calls ? 5f : 45f))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: creature should be right here, using", leg.Deed.CreatureEntry);
            return UseThing(ctx, leg.Quest, leg.Deed);
        }
        CircuitTrace.Hit(ctx.Guid, "quest: walking to a deed", leg.Quest.QuestId);
        ctx.SetStep(leg.Deed.ItemId > 0 ? "to_use" : "to_place");
        return WalkToSpared(new QuestNpcLocation { NpcEntry = 0, X = leg.X, Y = leg.Y, Z = leg.Z, Map = leg.Deed.Map }, NeededAlive(leg.Deed));
    }

    private static StepResult OpenObject(BotContext ctx, BatchQuest b, QuestDeed d)
    {
        ctx.SetStep("opening");
        return StepResult.Send(new BridgeCommand("OPEN_OBJECT", new { quest_id = b.QuestId, entry = d.ObjectEntry }),
            "OPEN_OBJECT_ACK", TimeSpan.FromSeconds(150));
    }

    private static StepResult UseThing(BotContext ctx, BatchQuest b, QuestDeed d)
    {
        ctx.SetStep("using");
        return StepResult.Send(new BridgeCommand("QUEST_USE", new { quest_id = b.QuestId, item = d.ItemId, entry = d.CreatureEntry, call = d.Calls ? 1 : 0 }),
            "QUEST_USE_ACK", TimeSpan.FromSeconds(150));
    }

    private bool IsComplete(BotContext ctx, BatchQuest b)
        => ctx.QuestLog.TryGetValue(b.QuestId, out var e) && e.Status == QuestStatusComplete;

    // Is ANY quest in the C++ log workable BY THIS PLANNER, ON THIS MAP, right now? Read straight off
    // ctx.QuestLog (server truth), INDEPENDENT of the batch, so a quest the batch dropped (resume filter)
    // or a stale-snapshot race cannot be missed. Mirrors exactly what Derive can act on this map: a
    // COMPLETE / no-objective quest whose ender is here (phase 1b/3 turn-in), or an INCOMPLETE quest with
    // a drivable creature/item leg here (phase 2/4b). A cross-map-only quest is NOT counted (it rides in
    // the log until the bot is on that map or out-levels it -- the carry policy). Deferred quests are
    // skipped (legitimately shelved). Returns the first workable quest id, else 0 -- the id is logged so a
    // batch-vs-log starvation is visible. This is the read behind the phase-5 grind-lock invariant.
    private int WorkableInLog(BotContext ctx)
    {
        var id = ctx.Identity;
        if (id == null) return 0;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
        foreach (var kv in ctx.QuestLog)
        {
            int qid = kv.Key;
            if (id.CompletedQuestIds.Contains(qid)) continue;        // already rewarded   // cb:fold per-quest workability scan, verdict probed at derive phase 5
            if (id.AbandonedGreyQuestIds.Contains(qid)) continue;    // abandoned   // cb:fold per-quest workability scan, verdict probed at derive phase 5
            if (id.DeferredQuestIds.ContainsKey(qid)) continue;      // legitimately shelved (path_unsafe / durable)   // cb:fold per-quest workability scan, verdict probed at derive phase 5
            var node = _quests.GetQuest(qid);
            if (node?.Giver == null) continue;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
            if (IsGrey(node, ctx.Level)) continue;                   // out-leveled -> will be dropped, not workable   // cb:fold per-quest workability scan, verdict probed at derive phase 5
            var e = kv.Value;

            // COMPLETE or no-objective -> a turn-in; workable iff the ender is on this map (phase 1b/3).
            if (e.Status == QuestStatusComplete || node.TalkOnly(ctx.NormalRules))
            {   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                var ender = node.TurnIn ?? node.Giver;
                if (ender != null && ender.Map == ctx.MapId) return qid;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                continue;
            }

            if (node.TooMuchAlone(id.Level, !id.IsGrouped, ctx.NormalRules)) continue;   // the resume loop leaves it out as well   // cb:fold per-quest workability scan, verdict probed at derive phase 5
            if (ctx.NormalRules && LeftOut(node, id)) continue;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
            if (ctx.NormalRules && node.Deeds.Any(d => (node.NeedsEvent || d.Calls) && d.Map == ctx.MapId && NearestPlace(ctx, d, null) != null)) return qid;   // cb:fold per-quest workability scan, verdict probed at derive phase 5

            // INCOMPLETE -> workable iff a drivable creature/item leg is unmet ON THIS MAP (phase 2/4b).
            foreach (var o in node.Objectives)
            {
                if (!o.IsCreature || o.Count <= 0 || ToBeCalled(o, node)) continue;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                if (o.TargetFriendly && !IsCastDrivable(o, node.QuestId)) continue;   // Fix 5: an unkillable friendly target is NOT workable -- UNLESS cast-drivable (the CAST phase can complete it), so it counts and the bot doesn't grind-lock while a cast is pending   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                if (o.GrindMap != ctx.MapId) continue;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                if (!WithinObjectiveRail(node.Giver, o.GrindMap, o.GrindX, o.GrindY)) continue;   // drift rail: a railed leg is NOT workable -- MUST mirror PriorityLeg, or the phase-5 exhaust suppression livelocks (rail blocks the leg, this says workable, Block->reselect->rebuild->repeat)   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                // [FINDING_020] Fleet no-path mirror — the SAME invariant as the rail line above, for the
                // SAME reason: DispatchObjectiveLeg skips a leg whose dest cell is fleet-known no_path, so
                // that leg must not count as workable here or phase 5 "exhaust suppressed" Blocks → Idle →
                // Questing → identical batch → identical skip at ~1–2 Hz forever (518 bots, 131k skips /
                // 10 min measured 2026-08-21). Resolve the SAME point the dispatch would walk to
                // (NearestSpawnPoint, as UnmetLegs does) so the two verdicts cannot disagree.
                if (NearestPathableSpawnPoint(o.GrindMap, o.SpawnPositions, ctx.Pos.X, ctx.Pos.Y, o.GrindX, o.GrindY, o.GrindZ, ctx.Identity) is null) continue;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                int got = (o.Slot >= 1 && o.Slot <= e.MobCounts.Length) ? e.MobCounts[o.Slot - 1] : 0;
                if (got < o.Count) return qid;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
            }
            foreach (var it in node.ItemObjectives)
            {
                if (it.Count <= 0) continue;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                if (Objects(ctx, node, it).Any(d => NearestPlace(ctx, d, null) != null)) return qid;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                var src = it.BestDropSource;
                if (src == null || src.GrindMap != ctx.MapId) continue;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                if (!WithinObjectiveRail(node.Giver, src.GrindMap, src.GrindX, src.GrindY)) continue;   // drift rail mirror (see kill branch)   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                if (NearestPathableSpawnPoint(src.GrindMap, src.SpawnPositions, ctx.Pos.X, ctx.Pos.Y, src.GrindX, src.GrindY, src.GrindZ, ctx.Identity) is null) continue;   // [FINDING_020] fleet no-path mirror (see kill branch)   // cb:fold per-quest workability scan, verdict probed at derive phase 5
                int got = (it.Slot >= 1 && it.Slot <= e.ItemCounts.Length) ? e.ItemCounts[it.Slot - 1] : 0;
                if (got < it.Count) return qid;   // cb:fold per-quest workability scan, verdict probed at derive phase 5
            }
        }
        return 0;
    }

    // Raw kills still owed for an objective (can be <=0 = satisfied). Full count if unknown.
    private static int RawRemaining(BotContext ctx, int questId, QuestObjective o)
    {
        if (ctx.QuestLog.TryGetValue(questId, out var e) && o.Slot >= 1 && o.Slot <= e.MobCounts.Length)
            return o.Count - e.MobCounts[o.Slot - 1];   // cb:fold pure count reader in hot filter
        return o.Count;
    }

    // Items still owed for a creature-sourced item objective (server ItemCounts authoritative).
    // Full count if unknown.
    private static int RawItemRemaining(BotContext ctx, int questId, QuestItemReq it)
    {
        if (ctx.QuestLog.TryGetValue(questId, out var e) && it.Slot >= 1 && it.Slot <= e.ItemCounts.Length)
            return it.Count - e.ItemCounts[it.Slot - 1];   // cb:fold pure count reader in hot filter
        return it.Count;
    }

    // ========================================================================
    // Grey-out (vanilla gray-level formula on quest level)
    // ========================================================================
    private static int QuestLevelOf(QuestNode n) => n.QuestLevel > 0 ? n.QuestLevel : n.MinLevel;

    private static bool IsGrey(QuestNode n, int botLevel)
    {
        if (n.MakesTheClass) return false;            // cb:fold pure predicate without bot ctx
        if (n.BringsNothing) return true;             // cb:fold not worth the way at any level
        int ql = QuestLevelOf(n);
        if (ql <= 0) return false;                    // scaling / unknown level -> never auto-drop   // cb:fold pure predicate without bot ctx
        return ql <= GrayLevel(botLevel);
    }

    /// <summary>Group-side grey check by quest id. Resolves the node via the graph and applies the
    /// EXACT SAME IsGrey/GrayLevel the solo path uses -- one grey formula, one owner, so the
    /// coordinator never carries a parallel copy that can drift (the Option A discipline). An
    /// unknown/unloaded quest returns false (never auto-drop something we can't classify).
    /// Used by GroupCoordinator's grey-drop down-union to gate at the group's (weakest-member)
    /// level; because GrayLevel is monotonic in level, grey-at-weakest implies grey for every
    /// present member, so a single check per quest id is both correct and sufficient.</summary>
    internal static bool IsQuestGreyForLevel(QuestGraphLoader quests, int questId, int level)
    {
        var node = quests.GetQuest(questId);
        return node != null && IsGrey(node, level);
    }

    // Player::GetGrayLevel (vanilla). Target/quest is gray when its level <= this.
    private static int GrayLevel(int pl)
    {
        if (pl <= 5) return 0;   // cb:fold pure formula without bot ctx
        if (pl <= 39) return pl - 5 - pl / 10;   // cb:fold pure formula without bot ctx
        if (pl <= 59) return pl - 1 - pl / 5;   // cb:fold pure formula without bot ctx
        return pl - 9;
    }

    // Red = too far ABOVE the bot to newly acquire (the acquisition ceiling, mirror of IsGrey).
    // Scaling/unknown-level quests (ql <= 0) are never red-blocked, same as the grey side. Gates
    // ACQUISITION only (IsPickable) -- a red already in the log is resumed, never abandoned for being red.
    private static bool IsRed(QuestNode n, int botLevel)
    {
        int ql = QuestLevelOf(n);
        if (ql <= 0) return false;                    // scaling / unknown level -> never block   // cb:fold pure predicate without bot ctx
        return ql > botLevel + RedMarginAt(botLevel);
    }

    /// <summary>Objects stand where the table says, nothing is guessed as with the hunting grounds: only the length of the way counts. "Deepmoss Spider Eggs" is given in Ratchet and
    /// lies in Stonetalon, 3,770 yards off (FAULTS 311).</summary>
    private static bool WithinObjectRail(QuestNpcLocation? giver, int map, float x, float y) => giver == null || map == giver.Map && Dist2(giver.X, giver.Y, x, y) <= 4500f;

    // Drift rail predicate (2026-07-06). TRUE = the leg is sane relative to its own giver and may
    // be scored / dispatched / counted workable / newly acquired. FALSE = anomalous graph data:
    // the leg resolves on a different map than its giver, or farther than ObjectiveGiverRailYards
    // from it. Measured giver->leg (NOT bot->leg) on purpose -- that makes the rail a property of
    // the QUEST, not of where the bot happens to stand, so a bot already stranded in Searing Gorge
    // still measures its Elwynn quests as sane (near THEIR givers) and gets pulled home by them;
    // a bot->leg cap would do the opposite (shelve the home work, pin the bot in the gorge).
    // (0,0) coords = unresolved objective -> unmeasurable -> pass (preserves pre-rail behavior;
    // such a leg was never dispatch-worthy anyway). Null giver -> pass (defensive: every batch /
    // pickable quest has one -- BuildBatch and IsPickable both require it).
    private static bool WithinObjectiveRail(QuestNpcLocation? giver, int legMap, float legX, float legY)
    {
        if (giver == null) return true;   // cb:fold pure shared filter predicate without bot ctx
        if (legX == 0f && legY == 0f) return true;   // cb:fold pure shared filter predicate without bot ctx
        if (legMap != giver.Map) return false;   // cb:fold pure shared filter predicate without bot ctx
        return Dist2(giver.X, giver.Y, legX, legY) <= ObjectiveGiverRailYards;
    }

    // ========================================================================
    // Geometry / batch bookkeeping
    // ========================================================================
    private static bool AtNpc(BotContext ctx, QuestNpcLocation where)
        => Strollers.Now(where) is var npc && npc.Map == ctx.MapId && Dist2(ctx.Pos.X, ctx.Pos.Y, npc.X, npc.Y) <= NpcReachYards;

    private static QuestNpcLocation TurnInNpc(BatchQuest b) => b.Node.TurnIn ?? b.Node.Giver!;

    private const float SameNeighbourhood = 400f, SameEnder = 300f;

    /// <summary>A goal in this neighbourhood goes before any hand-in. So does one three times nearer than the ender, as long as it has not failed: whoever hands in first walks the whole way back
    /// for it. Bearraven left a goal 659 yards off for an ender 2,813 yards away, Xanwolf one at 1,367 for 6,243 (main world, Dec 30, 2026, seven times in three hours, FAULTS 278).</summary>
    internal static bool GoalFirst(BotContext ctx, int questId, float goal, float ender)
        => goal <= SameNeighbourhood || goal * 3f <= ender && !(ctx.Identity?.QuestFailStreak.ContainsKey(questId) ?? false);

    /// <summary>The same for a thing to open, to use or a place to reach. Only hunting grounds were weighed against a hand-in: Darbrook came within 256 yards of the crate of 2038, sold what filled the
    /// bags, and went off to an ender 2,744 yards away, where three elites waited; twelve times in 24 hours (main world, Dec 30, 2026, 11:49, FAULTS 287).</summary>
    internal static bool DeedFirst(BotContext ctx, int questId, float deed, float ender, bool pays, float? goal)
        => deed < ender && deed <= (goal ?? float.MaxValue) && (!pays || GoalFirst(ctx, questId, deed, ender));

    /// <summary>Under normal rules, alone or as a party (each of them gets the reward): the finished quest whose reward, with all others handed in around the same place, brings most for each yard of the way;
    /// null if none brings as much as walking and fighting do anyway, about one even enemy every 900 yards. Any unfinished goal closer than the ender went first, however
    /// often it had failed: 541 times between 12:00 and 20:14, and the twenty carried 81 finished quests worth 52,600 experience (Dec 29, 2026, FAULTS 252).</summary>
    internal static BatchQuest? HandInThatPays(BotContext ctx, List<BatchQuest> complete)
    {
        if (!ctx.NormalRules || ctx.Identity is not { } id) return null;
        BatchQuest? best = null;
        float most = (5 * id.Level + 45) / 900f;
        foreach (var b in complete)
        {
            var at = TurnInNpc(b);
            if (at.Map != ctx.MapId) continue;   // cb:fold per-item scan, chosen target probed at the call site
            float worth = complete.Where(o => TurnInNpc(o) is var p && p.Map == at.Map && Dist2(p.X, p.Y, at.X, at.Y) <= SameEnder).Sum(o => o.Node.XpAt(id.Level));
            float rate = worth / Math.Max(1f, Dist2(ctx.Pos.X, ctx.Pos.Y, at.X, at.Y));
            if (rate >= most) { most = rate; best = b; }   // cb:fold max-tracking detail
        }
        return best;
    }

    private static BatchQuest? Nearest(BotContext ctx, List<BatchQuest> set,
        Func<BatchQuest, (float X, float Y, int Map)> loc)
    {
        BatchQuest? best = null;
        float bestD = float.MaxValue;
        foreach (var b in set)
        {
            var p = loc(b);
            if (p.Map != ctx.MapId) continue;   // cb:fold per-item min-scan, chosen target probed at call sites
            float d = Dist2(ctx.Pos.X, ctx.Pos.Y, p.X, p.Y);
            if (d < bestD) { bestD = d; best = b; }   // cb:fold min-tracking detail, chosen target probed at call sites
        }
        return best;
    }

    private static void RefreshActiveIds(QuestScratch q)
    {
        q.ActiveQuestIds.Clear();
        foreach (var b in q.Batch) q.ActiveQuestIds.Add(b.QuestId);
    }

    private bool Synced(BotContext ctx)
        => (DateTime.UtcNow - ctx.QuestLogStampUtc).TotalSeconds <= ctx.TimeInStepSec;

    // ========================================================================
    // Command builders
    // ========================================================================
    private static StepResult MoveTo(QuestNpcLocation where)
    {
        var loc = Strollers.Now(where);
        return StepResult.Send(
            new BridgeCommand("MOVE_TO", new { mapId = loc.Map, x = loc.X, y = loc.Y, z = loc.Z }),
            "TASK_COMPLETE", TravelDeadline);
    }

    // To a creature that is needed alive, for the giver's thing to be used on it: nobody strikes at it on the way, and whoever sees it has arrived. The party
    // killed the bear its hunter had come to tame, twice, twenty-seven minutes on foot (main world, Dec 29, 2026, 14:27 and 14:55, FAULTS 232).
    internal static StepResult WalkToSpared(QuestNpcLocation loc, int spare)
        => spare <= 0 ? MoveTo(loc) : StepResult.Send(
            new BridgeCommand("MOVE_TO", new { mapId = loc.Map, x = loc.X, y = loc.Y, z = loc.Z, spare_entry = spare }),
            "TASK_COMPLETE", TravelDeadline);

    internal static int NeededAlive(QuestDeed? d) => d is { ItemId: > 0, Calls: false, ObjectEntry: <= 0 } ? d.CreatureEntry : 0;

    // Dispatch one objective grind leg — shared by the NEAR sweep (phase 2) and the FAR lone-trek
    // (phase 4b). pick.Leg's coords come from UnmetLegs, which already resolves to the real spawn
    // in the quest's giver-scoped cluster nearest the bot (NearestSpawnPoint) — the same point
    // PriorityLeg scored this leg against. Dispatching pick.Leg AS-IS keeps the walk distance and
    // the scored distance identical by construction: no second coordinate-pick step to disagree
    // with the first. (Previously this re-randomized via Scatter() — a GLOBAL, unscoped per-entry
    // sample from CreatureSpawnLoader — which could send the bot to a different, possibly far,
    // spawn of the same creature elsewhere on the map: the score said "near", the walk wasn't.)
    // The §4 enriched MOVE_TO carries creature_entry/grind_radius/kill_count so C++ engages the
    // mob on approach and grinds in place; its single TASK_COMPLETE = this leg. Held (SelfSolo)
    // survives the goal bounce + the in-flight WAIT so the reconcile re-issues within one STATE
    // cycle if C++ drops the task.
    /// <summary>The count is full, and the place is good: fifteen more of them before the next walk, as a player does. The twenty walked for half of their time and hunted
    /// in one place for 9 % of it; an hour of that brought 7,100 experience with enemies two to five levels below, everything together 4,400; among those of the own level 9.7 deaths an hour (main world, Dec 29,
    /// 21:53 to Dec 30, 2026, 03:35, measure/stay.py, FAULTS 267). Those with an odd number first, to compare (measure/halves.py); SUPERUI_STAY = 0 nobody, 1 everybody, 2 odd numbers (default; seen at work on the second world on Dec 30 at 09:02).</summary>
    internal static bool WorthStaying(BotContext ctx, int level, DateTime now, int? who = null)
        => ctx.NormalRules && ctx.Guid > 0 && ((who ?? WhoStays) == 1 || (who ?? WhoStays) == 2 && (ctx.Guid & 1) == 1) && ctx.Identity is { IsGrouped: false } id && !ctx.Dead
           && level >= ctx.Level - 5 && level <= ctx.Level - 2 && ctx.Durability > 25 && ctx.FreeSlots >= 4
           && now - ctx.LastKillUtc < TimeSpan.FromSeconds(90) && !id.FellHere(ctx.MapId, ctx.Pos.X, ctx.Pos.Y, 2);
    private static readonly int WhoStays = int.TryParse(Environment.GetEnvironmentVariable("SUPERUI_STAY"), out int who) ? who : 2;
    private const int StayKills = 15;

    private StepResult? StaysAWhile(BotContext ctx, QuestScratch q)
    {
        if (q.Hunting is not { } hunt || q.Active is not { } done || done.QuestId != hunt.Quest) return null;   // cb:fold no hunt just ended
        q.Hunting = null;
        if (done.Node.EliteLevel > 0 || UnmetLegs(ctx, done).Any(l => l.CreatureEntry == hunt.Entry) || !WorthStaying(ctx, _safety.LevelOf(hunt.Entry), DateTime.UtcNow)) return null;   // cb:fold on as before
        CircuitTrace.Hit(ctx.Guid, "quest: count full and the place is good, stays a while", hunt.Entry);
        _logger.LogInformation("[QUEST] {Name} stays here for {N} more of {Entry} (level {Level}, we {Own}) after [{Id}]", ctx.Name, StayKills, hunt.Entry, _safety.LevelOf(hunt.Entry), ctx.Level, done.QuestId);
        q.Active = null;
        ctx.ClearObjective();
        ctx.SetStep("staying");
        return StepResult.Send(new BridgeCommand("SET_TASK", new { task = "GRIND", x = ctx.Pos.X, y = ctx.Pos.Y, z = ctx.Pos.Z, radius = GrindRadius, creature_entry = hunt.Entry, kill_count = StayKills }),
            "TASK_COMPLETE", StayDeadline);
    }
    private static readonly TimeSpan StayDeadline = TimeSpan.FromMinutes(3);      // each kill gives two more minutes

    internal const float LongWalk = 400f;
    internal static readonly TimeSpan StayAtMost = TimeSpan.FromMinutes(40), StayForgotten = TimeSpan.FromMinutes(25);
    private const int GoodKills = 4;      // sixty an hour; good hunts brought seventy, five would have spoken every other hour, four once an hour each (replayed over six hours)

    /// <summary>Is the hunt good right here: four that are worth it within four minutes and 250 yards (herds stand far apart: of five of Baldmoon's three were within 150)? What most of them were, null if not. The count of a quest that has just been filled was the only
    /// occasion before, five times in three hours for ten of them, fifteen kills each; hunting in one place brought 6,900 to 9,000 experience an hour, everything else 3,500, and half of all
    /// time went into walking (main world, Dec 30, 2026, 10:21 to 13:25, FAULTS 296).</summary>
    internal static (int Entry, int Kills)? GoodHunt(BotContext ctx, Func<int, int> levelOf, DateTime now, int? who = null)
    {
        if (now < ctx.NoStayBefore) return null;
        if (ctx.Staying is { } s && now - s.Last <= StayForgotten && now - s.Since > StayAtMost) return null;   // for a while, not for ever: the quests wait
        var here = ctx.KillsLately.Where(k => k.Map == ctx.MapId && now - k.Utc <= TimeSpan.FromMinutes(4) && Dist2(k.X, k.Y, ctx.Pos.X, ctx.Pos.Y) <= 250f
            && WorthStaying(ctx, levelOf(k.Entry), now, who)).GroupBy(k => k.Entry).OrderByDescending(g => g.Count()).ToList();
        return here.Sum(g => g.Count()) >= GoodKills ? (here[0].Key, here[0].Count()) : null;
    }

    /// <summary>Before a long walk: where the hunt is good one hunts on, as long as it stays good.</summary>
    private StepResult? HuntsOn(BotContext ctx, QuestScratch q, StepResult next)
    {
        if (!ctx.NormalRules || next is not StepResult.Issue { Command: { Type: "MOVE_TO" } go }) return null;   // cb:fold no walk
        float Of(string key) => go.Payload.TryGetValue(key, out var v) ? Convert.ToSingle(v) : 0f;
        float yards = (int)Of("mapId") == ctx.MapId ? Dist2(ctx.Pos.X, ctx.Pos.Y, Of("x"), Of("y")) : float.MaxValue;
        if (yards < LongWalk || GoodHunt(ctx, _safety.LevelOf, DateTime.UtcNow) is not { } hunt) return null;   // cb:fold on as planned
        var now = DateTime.UtcNow;
        ctx.Staying = (ctx.Staying is { } s && now - s.Last <= StayForgotten ? s.Since : now, now);
        CircuitTrace.Hit(ctx.Guid, "quest: the hunt is good here, the long walk waits", hunt.Entry);
        _logger.LogInformation("[QUEST] {Name} stays here for {N} more of {Entry} (level {Level}, we {Own}), {K} of them in four minutes, before a walk of {D:F0} yd", ctx.Name, StayKills, hunt.Entry,
            _safety.LevelOf(hunt.Entry), ctx.Level, hunt.Kills, yards);
        q.Active = null;
        q.Hunting = null;
        ctx.ClearObjective();
        ctx.SetStep("staying");
        return StepResult.Send(new BridgeCommand("SET_TASK", new { task = "GRIND", x = ctx.Pos.X, y = ctx.Pos.Y, z = ctx.Pos.Z, radius = GrindRadius, creature_entry = hunt.Entry, kill_count = StayKills }),
            "TASK_COMPLETE", StayDeadline);
    }

    private StepResult DispatchObjectiveLeg(BotContext ctx, QuestScratch q, (BatchQuest Quest, GrindLeg Leg) pick)
    {
        // [FINDING_017 follow-up] Another bot already proved this leg's dest cell unpathable
        // (fleet no-path memory, TTL'd). Skip the walk THIS sweep — transient batch removal
        // only, no durable defer: the next BuildBatch retries after the TTL has had a chance
        // to lapse. Exactly the outcome of walking there and failing, minus the walk.
        if (_safety.IsNoPathDest(pick.Leg.Map, pick.Leg.X, pick.Leg.Y))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: leg dest fleet-known no_path, skipping sweep", pick.Quest.QuestId);
            _logger.LogInformation(
                "[QUEST] {Name} skipping leg [{Id}] @ ({X:F0},{Y:F0}) — fleet-known no_path dest",
                ctx.Name, pick.Quest.QuestId, pick.Leg.X, pick.Leg.Y);
            q.Batch.Remove(pick.Quest);
            q.Active = null;
            ctx.SetStep("plan");
            return StepResult.Wait();
        }

        q.Active = pick.Quest;
        q.ActiveSlot = 0;                               // legs aren't slot-routed (item legs live in ItemObjectives)
        ctx.SetStep("to_objective");
        var leg = pick.Leg;
        q.Hunting = (leg.CreatureEntry, pick.Quest.QuestId);
        ctx.SetObjective(Objective.Grind(ObjectiveSource.SelfSolo,
            leg.CreatureEntry, leg.X, leg.Y, leg.Z,
            leg.Map, leg.Count > 0 ? leg.Count : 1,
            pick.Quest.QuestId, 0));
        return MoveToObjectiveLeg(leg);
    }

    // §4 enriched MOVE_TO for a grind leg (kill or creature-drop item). kill_count = remaining
    // (never 0 — 0 = an indefinite C++ grind that never acks). For an item leg the count is the
    // items still owed; an unlucky drop streak just re-derives another leg after the TASK_COMPLETE.
    // Both objective dispatch paths (normal sweep + overflow) route through here — UnmetLegs
    // already resolved the leg's coords to the real spawn nearest the bot (NearestSpawnPoint).
    //
    // alt_entry1/2/3 (2026-06-30, wolf-meat fix): the leg's tied item-drop siblings, if any
    // (GrindLeg.AltEntries — null/empty for every kill-objective leg). Always emitted, 0 for
    // unused slots — matches this wire's existing flat-key convention (every other optional
    // STATE/MOVE_TO field defaults to 0/absent rather than being conditionally omitted).
    // BridgeHandleMoveTo stashes them onto m_currentTask.altCreatureEntries[], which widens
    // what ScanApproachTarget / SelectGrindTarget / UpdateAI's kill-credit check treat as a
    // hit for this objective — so a tied local creature standing in the same field as the
    // dispatched one is no longer invisible to the bot.
    private static StepResult MoveToObjectiveLeg(GrindLeg leg)
    {
        int alt1 = leg.AltEntries != null && leg.AltEntries.Count > 0 ? leg.AltEntries[0] : 0;
        int alt2 = leg.AltEntries != null && leg.AltEntries.Count > 1 ? leg.AltEntries[1] : 0;
        int alt3 = leg.AltEntries != null && leg.AltEntries.Count > 2 ? leg.AltEntries[2] : 0;
        return StepResult.Send(
            new BridgeCommand("MOVE_TO", new
            {
                mapId = leg.Map,
                x = leg.X,
                y = leg.Y,
                z = leg.Z,
                creature_entry = leg.CreatureEntry,
                grind_radius = GrindRadius,
                kill_count = leg.Count > 0 ? leg.Count : 1,
                alt_entry1 = alt1,
                alt_entry2 = alt2,
                alt_entry3 = alt3
            }),
            "TASK_COMPLETE", TravelDeadline);   // IsObjectiveGrind => KILL-push tightens to 120s no-kill
    }

    // ========================================================================
    // Cast objectives (spellcast-credited class quests) -- the CAST phase
    //
    // A cast objective is a POSITIVE-creature objective completed by CASTING a spell on the target
    // rather than killing it. Two encodings:
    //   * COLUMN (quest_template ReqSpellCast != 0 -> QuestObjective.RequiredSpellId): the spell is in
    //     the DB; cast it on the target creature (mage "Curing the Sick" 19512).
    //   * SCRIPT-CREDITED (RequiredSpellId == 0, spell only in the Objectives text): the target NPC's
    //     creature script watches for specific casts and credits itself. The spell can't be read from the
    //     DB, so it comes from QuestCastKit (priest "Garments of the Light" 5624/5625 -> heal + fortify).
    //     These objectives are also flagged TargetFriendly by the loader (you HEAL a friendly), so the
    //     friendly-skip gates exempt exactly the cast-drivable ones.
    //
    // Completion is server-authoritative and observed the standard way: the objective's MobCounts slot
    // ticks on the next STATE after the core cast path credits it. QUEST_CAST_ACK only confirms the cast
    // FIRED (and sequences a multi-spell kit) -- it never advances the quest by itself.
    // ========================================================================

    // Cast-drivable = a positive-creature objective we complete by casting, NOT killing. Column casts
    // (RequiredSpellId != 0) qualify regardless of friendliness; script-credited casts qualify when the
    // objective is a FRIENDLY-target creature with a QuestCastKit entry for this quest. Shared by the three
    // friendly-skip gates (BuildBatch / IsPickable / WorkableInLog) and by UnmetLegs / NearestCreatureSlot
    // (which EXCLUDE these so a cast objective is never grind-targeted).
    private static bool IsCastDrivable(QuestObjective o, int questId)
        => o.IsCastObjective                                                          // column-encoded (any friendliness)
        || (o.CreatureOrGOId > 0 && o.TargetFriendly && QuestCastKit.Has(questId));    // script-credited friendly heal

    // The ordered spell list to cast on this objective's target: the column spell if present, else the
    // per-quest QuestCastKit (script-credited). Empty = not drivable / no known spells (defensive).
    private static int[] CastSpellsFor(QuestNode node, QuestObjective o, int questId)
    {
        if (o.RequiredSpellId != 0) return new[] { o.RequiredSpellId };   // cb:fold pure helper without bot ctx
        return QuestCastKit.For(questId) ?? Array.Empty<int>();
    }

    // The objective at a given Slot (1-4) within a batched quest, or null.
    private static QuestObjective? ObjectiveAt(BatchQuest b, int slot)
    {
        foreach (var o in b.Node.Objectives) if (o.Slot == slot) return o;   // cb:fold pure lookup without bot ctx
        return null;
    }

    // A travel/interact target for a cast objective, from a resolved (x,y,z,map) point.
    private static QuestNpcLocation CastTarget(int entry, float x, float y, float z, int map)
        => new QuestNpcLocation { NpcEntry = entry, X = x, Y = y, Z = z, Map = map };

    // A cast leg: the target creature + resolved position + the ordered spells to cast on it. Count is the
    // objective's total (mostly informational for C++, which casts once per QUEST_CAST); completion is the
    // counter tick, and a Count>1 objective simply re-derives another cast leg after each tick.
    private readonly record struct CastLeg(
        int Slot, int CreatureEntry, float X, float Y, float Z, int Map, int Count, IReadOnlyList<int> Spells);

    // The unmet cast legs of a quest THIS tick: one per cast-drivable objective still short of its count.
    // Position resolves to the real spawn in the objective's giver-scoped cluster nearest the bot
    // (NearestSpawnPoint), exactly like UnmetLegs -- the friendly/heal target (e.g. Guard Roberts) is
    // position-resolved by the loader's ResolveKillTargetsPerQuest before the friendly flag is set.
    private IEnumerable<CastLeg> UnmetCastLegs(BotContext ctx, BatchQuest b)
    {
        foreach (var o in b.Node.Objectives)
        {
            if (!IsCastDrivable(o, b.QuestId) || o.Count <= 0) continue;   // cb:fold per-objective cast scan in hot filter, chosen leg probed at dispatch
            if (RawRemaining(ctx, b.QuestId, o) <= 0) continue;   // cb:fold per-objective cast scan in hot filter, chosen leg probed at dispatch
            var spells = CastSpellsFor(b.Node, o, b.QuestId);
            if (spells.Length == 0) continue;   // no known spells -> can't drive (defensive)   // cb:fold per-objective cast scan in hot filter, chosen leg probed at dispatch
            var p = CastSpot(ctx, o);
            yield return new CastLeg(o.Slot, o.CreatureEntry, p.X, p.Y, p.Z, o.GrindMap, o.Count, spells);
        }
    }

    // Where one of them stands, without the places where we found nobody just now ("Lazy Peons" sleep in half a dozen camps).
    private (float X, float Y, float Z) CastSpot(BotContext ctx, QuestObjective o)
    {
        var seen = ctx.NormalRules ? ctx.Quest?.DeedSeen : null;
        var left = seen is { Count: > 0 } ? o.SpawnPositions.Where(p => !seen.Contains(Cell(p.X, p.Y))).ToList() : o.SpawnPositions;
        return NearestSpawnPoint(left.Count > 0 ? left : o.SpawnPositions, ctx.Pos.X, ctx.Pos.Y, o.GrindX, o.GrindY, o.GrindZ);
    }

    private bool HasUnmetCast(BotContext ctx, BatchQuest b) => UnmetCastLegs(ctx, b).Any();

    // Dispatch a cast leg: model on the accept/turn-in ARRIVAL pattern (travel, then act on arrival), NOT
    // the enriched grind MOVE_TO. Reset the cast index; if already at the target, start casting now, else
    // travel (to_cast). No Held is stamped -- a cast leg rides its own WAIT + deadline like an accept/turn-in
    // leg (the reconcile only defends grind objectives).
    private StepResult DispatchCastLeg(BotContext ctx, QuestScratch q, BatchQuest bq, CastLeg leg)
    {
        q.Active = bq;
        q.ActiveSlot = leg.Slot;
        q.CastIndex = 0;
        q.Deed = null;
        q.DeedPlace = (leg.X, leg.Y, leg.Z, leg.Map, leg.CreatureEntry);
        var target = CastTarget(leg.CreatureEntry, leg.X, leg.Y, leg.Z, leg.Map);
        if (AtNpc(ctx, target))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: at cast target, casting first spell", bq.QuestId);
            ctx.SetStep("casting");
            return CastSpell(leg.CreatureEntry, leg.Spells[0], leg.Count);
        }
        CircuitTrace.Hit(ctx.Guid, "quest: traveling to cast target", bq.QuestId);
        ctx.SetStep("to_cast");
        return MoveTo(target);
    }

    // QUEST_CAST for one spell on the target creature entry. C++ resolves the nearest alive creature of this
    // entry (<=30yd + LOS), faces it, and casts (triggered if the bot doesn't know the spell, so item-/
    // not-yet-learned quest spells still fire). ACK = cast fired; FAIL/no-ACK rides the deadline into Recover.
    // Completion is the objective counter, never this ack.
    private static StepResult CastSpell(int creatureEntry, int spellId, int count)
        => StepResult.Send(
            new BridgeCommand("QUEST_CAST", new { spell_id = spellId, entry = creatureEntry, count }),
            "QUEST_CAST_ACK", InteractDeadline);

    // ========================================================================
    // Group execution (the god bot's shared objective)
    // ========================================================================
    // Self-contained: drive the ONE objective the god bot stamped on the whole team. Every member --
    // holder or helper -- runs the SAME indefinite grind at the shared coords (the combat directive
    // focus-fires the same mob), and the member's quest log is refreshed on a cadence so the
    // coordinator's "all eligible holders done" gate sees server truth. There is NO per-member count
    // here: shared group kill-credit advances every holder together, and the god bot clears the stamp
    // (objective satisfied for the team) -> we fall back to the solo batch, which turns in whatever
    // just completed. Deliberately no counted WAIT: a holder whose credit arrived from a teammate's
    // kill would never fire its OWN TASK_COMPLETE and would lock.
    // ── The §3 phase executor: branch on the god bot's stamped GroupOrder.Phase. ───────────────
    // Thin: every leg reuses the solo planner's primitives (MoveTo / AtNpc / the enriched grind /
    // QUEST_INTERACT). The COORDINATOR owns all gating + advancement; this only EXECUTES the current
    // phase for THIS bot, reading the bot's OWN log for its eligible/owed subset. v1 drives the
    // questing phases + HoldAtAnchor + the transient Forming. GroupVendor / GroupTrain are not stamped
    // by the v1 coordinator (group-maintenance is a follow-on); if ever seen they hit the default
    // (idle refresh), never deadlocking on an unhandled phase.
    private StepResult DriveGroup(BotContext ctx)
    {
        var o = ctx.GroupOrder;

        // Fix 6 (2026-07-04): a grouped member never reaches GoalSelector's prune line (the group
        // branch returns Questing first), so member-side deferrals / blacklists were WRITE-ONLY for
        // the whole grouped lifetime — and the coordinator re-unions the RAW member dicts into the
        // virtual identity every tick, so stale member entries could re-pollute a pruned virtual.
        // Prune here, per tick, exactly as the solo path does in GoalSelector / BuildBatch.
        ctx.Identity?.PruneExpiredDeferrals();
        ctx.Identity?.PrunePathBlacklist();

        // A leg failed under the order -> drop it; the coordinator re-stamps / re-picks next tick (it
        // owns recovery). A dying member already peeled to Maintenance via the GoalSelector hard-need
        // before reaching here, so this is the benign "couldn't path / interact right now" case.
        //
        // GRIND_BLOCKED (GAP D fix, 2026-07-02) is the one exception: a frozen grind field is
        // self-healing, not a real failure, and the blanket path below just silently clears it and
        // lets the coordinator re-stamp the SAME dead camp next tick -> immediate re-freeze, forever.
        // Run the identical unstick detour solo Recover does (SET_TASK GRIND entry=0 kill_count=1, in
        // place) instead -- it ALWAYS lands a kill (C++ bypasses the overpull veto once for
        // entry==0/killGoal==1), and the detour's own TASK_COMPLETE naturally falls back to DriveGroup
        // next tick: ctx.GroupOrder is untouched throughout, so PlanNext's routing check re-enters
        // here, not Recover. Every OTHER failure reason keeps the existing blanket handling. (Reason is
        // "no_target" only -- the overpull_dwell handback was retired C++-side 2026-06-30; see solo
        // Recover for the full history. If it ever returns, add its reason here too.)
        if (ctx.Failure != null)
        {
            CircuitTrace.HitNote(ctx.Guid, "quest: group - leg failed under order", ctx.Failure.Reason);
            // A spell we have not learned: the party's planner puts the quest aside, the trainer has it.
            if ((NotLearnedYet(ctx.Failure) || NobodyHere(ctx.Failure)) && DateTime.UtcNow - ctx.Failure.Utc < TimeSpan.FromSeconds(10)) return StepResult.Wait();   // cb:fold named by the probe above
            // The own object is gone, locked or out of reach: the party's planner names another.
            if (OpensNow(o) && ctx.Box is { } box && ctx.Failure is { CommandType: "OPEN_OBJECT" or "MOVE_TO" } shut)
            {
                CircuitTrace.HitNote(ctx.Guid, "quest: group - not this object, another", shut.Reason);
                ctx.BoxDone = (box, shut.Reason);
                ctx.Box = null;
                ctx.Failure = null;
                ctx.SetStep("grp_opened");
                return StepResult.Wait();
            }
            // Using a quest's thing: nobody there is for the party's planner to read, a thing used up or lost is for us to replace.
            if (ctx.Failure is { CommandType: "QUEST_USE" } use)
            {
                CircuitTrace.HitNote(ctx.Guid, "quest: group - use failed", use.Reason);
                if (use.Reason.Contains("no_target") && DateTime.UtcNow - use.Utc < TimeSpan.FromSeconds(10)) return StepResult.Wait();   // cb:fold named by the probe above
                if ((use.Reason.Contains("no_item") || use.Reason.Contains("failed")) && o.QuestId > 0)
                {
                    CircuitTrace.Hit(ctx.Guid, "quest: group - thing used up, giving the quest back", o.QuestId);
                    ctx.Failure = null;
                    ctx.LastGroupOrder = GroupOrder.None;
                    ctx.Identity?.DeferQuest(o.QuestId, TimeSpan.FromMinutes(3));
                    return StepResult.Fire(new BridgeCommand("ABANDON_QUEST", new { quest_id = o.QuestId }));
                }
            }
            if (ctx.NormalRules && ctx.Failure is { CommandType: "QUEST_INTERACT" } no && no.Reason.Contains("cannot_reward") && ctx.Step == "grp_turnin"
                && NextCompleteAtEnder(ctx, o.TargetNpcEntry) is int refused && ctx.QuestLog[refused].Status != QuestStatusComplete)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: group - the hand-in is refused, put aside", refused);
                _logger.LogInformation("[QUEST] {Name} is refused at the hand-in of [{Id}], put aside for {Min} min", ctx.Name, refused, RefusedHandInMinutes);
                ctx.Identity?.DeferQuest(refused, TimeSpan.FromMinutes(RefusedHandInMinutes));
            }
            if (ctx.Step == "grp_cast") ctx.SetStep("grp_cast_failed");   // cb:fold no acknowledgement: the same spell again
            // The party's planner reads this one and drops the objective for everybody (GroupCoordinator).
            if (ctx.Failure is { CommandType: "GRIND" or "MOVE_TO", Reason: "too_strong" } heavy && DateTime.UtcNow - heavy.Utc < TimeSpan.FromSeconds(10))
                return StepResult.Wait();   // cb:fold named by the probe above
            // Hunted out: the party's planner names the next place, if there is one and the others say so too.
            if (ctx.NormalRules && o.QuestId > 0 && ctx.Failure is { CommandType: "GRIND", Reason: "no_target", Prey: > 0, Answered: false } gone && DateTime.UtcNow - gone.Utc < TimeSpan.FromSeconds(10))
                return StepResult.Wait();   // cb:fold named by the probe above
            if (ctx.Failure.CommandType == "GRIND" && ctx.Failure.Reason == "no_target")
            {
                CircuitTrace.Hit(ctx.Guid, "quest: group - grind freeze, unstick detour");
                string grsn = ctx.Failure.Reason;
                ctx.Failure = null;
                ctx.ClearObjective();   // mirrors solo Recover:675 -- the committed task is the detour, not the objective

                _logger.LogInformation("[QUEST] {Name} grind freeze ({Reason}) [group] — unstick: kill 1 in place, then resume group order",
                    ctx.Name, grsn);

                return StepResult.Send(
                    new BridgeCommand("SET_TASK", new
                    {
                        task = "GRIND",
                        x = ctx.Pos.X,
                        y = ctx.Pos.Y,
                        z = ctx.Pos.Z,
                        radius = GrindRadius,
                        creature_entry = 0,
                        kill_count = 1
                    }),
                    "TASK_COMPLETE", DetourDeadline);
            }

            CircuitTrace.Hit(ctx.Guid, "quest: group - failure cleared, fresh leg next tick");
            ctx.Failure = null;
            ctx.LastGroupOrder = GroupOrder.None;   // force a fresh leg next tick
            return StepResult.Wait();
        }

        // The host admits a group tick only from a fresh STATE snapshot, and Sense
        // copies that envelope's full quest log before reaching this planner. The
        // retired QUERY pull must not compete with that single source of truth.

        switch (o.Phase)
        {
            case GroupPhase.TravelToGiver:
            case GroupPhase.TravelToTurnIn:
                CircuitTrace.Hit(ctx.Guid, "quest: group - travel phase");
                return GroupTravel(ctx, o);
            case GroupPhase.Accept:
                CircuitTrace.Hit(ctx.Guid, "quest: group - accept phase");
                return GroupAccept(ctx, o);
            case GroupPhase.Objective:
                CircuitTrace.Hit(ctx.Guid, "quest: group - shared objective phase");
                return GroupObjective(ctx, o);
            case GroupPhase.TurnIn:
                CircuitTrace.Hit(ctx.Guid, "quest: group - turn-in phase");
                return GroupTurnIn(ctx, o);
            case GroupPhase.HoldAtAnchor:
                CircuitTrace.Hit(ctx.Guid, "quest: group - hold-at-anchor phase");
                return GroupHold(ctx, o);
            case GroupPhase.GroupGrind:
                CircuitTrace.Hit(ctx.Guid, "quest: group - grind-together phase");
                return GroupGrindTogether(ctx, o);
            case GroupPhase.GroupDefend:
                CircuitTrace.Hit(ctx.Guid, "quest: group - defend-point phase");
                return GroupDefendPoint(ctx, o);
            case GroupPhase.Errand:
                CircuitTrace.Hit(ctx.Guid, "quest: group - errand phase", o.QuestId);
                return GroupErrand(ctx, o);
            case GroupPhase.Dungeon:
                CircuitTrace.Hit(ctx.Guid, "quest: group - dungeon phase", o.TargetNpcEntry);
                return GroupDungeon(ctx, o);
            case GroupPhase.GroupTrain:
                CircuitTrace.Hit(ctx.Guid, "quest: group - train-hold phase");
                return GroupTrainHold(ctx, o);
            case GroupPhase.GroupVendor:
                CircuitTrace.Hit(ctx.Guid, "quest: group - vendor errand phase");
                return GroupVendorErrand(ctx, o);
            default:
                // Forming (transient) or a phase this v1 executor doesn't drive:
                // idle until the coordinator stamps a concrete phase. STATE keeps
                // the quest-log snapshot authoritative while waiting.
                CircuitTrace.Hit(ctx.Guid, "quest: group - forming/unhandled phase, idle");
                return StepResult.Wait();
        }
    }

    internal static bool NotLearnedYet(WaitFailure f) => f.CommandType == "QUEST_CAST" && f.Reason.Contains("unknown_spell");

    internal static bool NobodyHere(WaitFailure f) => f.CommandType == "QUEST_CAST" && f.Reason.Contains("target_not_found")
        || f.CommandType == "QUEST_USE" && (f.Reason.Contains("no_target") || f.Reason.Contains("has_pet"));      // refused every two seconds, and nobody read it

    /// <summary>The steps in which the planner does something else for a quest than kill, fetch or talk.</summary>
    internal static bool IsErrandStep(string? step) => step is "to_cast" or "casting" or "to_place" or "to_use" or "using" || IsOpenStep(step);

    internal static bool IsOpenStep(string? step) => step is "to_open" or "opening";

    /// <summary>The objects of this quest that hold something this one still lacks.</summary>
    internal static IEnumerable<PartyBox> BoxesOwed(BotContext ctx, QuestNode node)
        => !ctx.QuestLog.TryGetValue(node.QuestId, out var e) || e.Status == QuestStatusComplete ? []
            : node.ItemObjectives.Where(it => it.OnlyInObjects && it.Count > 0 && RawItemRemaining(ctx, node.QuestId, it) > 0)
                .SelectMany(it => it.GoSources).SelectMany(g => g.SpawnPositions.Select(p => new PartyBox(node.QuestId, g.GoEntry, p.X, p.Y, p.Z, g.Map)));

    internal static bool OpensNow(GroupOrder o) => o.Phase == GroupPhase.Errand && o.TargetNpcEntry < 0;

    internal static (int, int) BoxKey(PartyBox b) => Spot(b.X, b.Y);

    // The party's planner names the object of each (GroupCoordinator.HandOutBoxes). Who lacks nothing or has none at the moment stands by.
    private static StepResult GroupOpen(BotContext ctx, GroupOrder o)
    {
        if (ctx.Box is not { } box || box.Quest != o.QuestId)
        {
            if (AtNpc2D(ctx, NpcOf(o), 16f)) return StepResult.Wait();   // cb:fold standing by, the phase probe names the errand
            CircuitTrace.Hit(ctx.Guid, "quest: group errand - on the way to the objects", o.QuestId);
            ctx.SetStep("grp_travel");
            return MoveTo(new QuestNpcLocation { X = o.TargetPos.X, Y = o.TargetPos.Y, Z = o.TargetPos.Z, Map = o.TargetPos.Map });
        }
        if (ctx.Step == "grp_open")
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group errand - object opened", box.Entry);
            ctx.BoxDone = (box, null);
            ctx.Box = null;
            ctx.SetStep("grp_opened");
            return StepResult.Wait();
        }
        if (Dist2(ctx.Pos.X, ctx.Pos.Y, box.X, box.Y) > 8f)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group errand - to the own object", box.Entry);
            ctx.SetStep("grp_travel");
            return MoveTo(new QuestNpcLocation { X = box.X, Y = box.Y, Z = box.Z, Map = box.Map });
        }
        CircuitTrace.Hit(ctx.Guid, "quest: group errand - opening", box.Entry);
        ctx.SetStep("grp_open");
        return StepResult.Send(new BridgeCommand("OPEN_OBJECT", new { quest_id = box.Quest, entry = box.Entry }), "OPEN_OBJECT_ACK", TimeSpan.FromSeconds(150));
    }

    // Whoever holds the quest does it, each for itself (the server credits a place or a use to the one who was there or used it);
    // the others stand beside them and fight what comes. Until Dec 28, 2026 a party had no such phase and stood eight minutes on
    // "hold" for the priest's quest, again and again.
    private StepResult GroupErrand(BotContext ctx, GroupOrder o)
    {
        if (OpensNow(o)) return GroupOpen(ctx, o);   // cb:fold an object, named there
        var spot = NpcOf(o);
        var node = _quests.GetQuest(o.QuestId);
        bool owes = node != null && ctx.QuestLog.TryGetValue(o.QuestId, out var entry) && entry.Status != QuestStatusComplete;
        var deed = owes ? node!.Deeds.FirstOrDefault(d => d.Map == o.TargetPos.Map && d.CreatureEntry == o.TargetNpcEntry) : null;
        int alive = NeededAlive(node?.Deeds.FirstOrDefault(d => d.Map == o.TargetPos.Map && d.CreatureEntry == o.TargetNpcEntry));
        float reach = !owes ? alive > 0 ? 45f : 16f : deed is { ItemId: 0 } ? 3f : deed is { Calls: true } ? 5f : deed != null ? 45f : NpcReachYards;
        if (!AtNpc2D(ctx, spot, reach))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group errand - on the way", o.QuestId);
            ctx.SetStep("grp_travel");
            return WalkToSpared(spot, alive);
        }
        if (!owes) return StepResult.Wait();   // cb:fold standing guard, the phase probe names the errand
        if (deed is { ItemId: 0 }) return StepResult.Wait();   // cb:fold inside the place: the Core reports it, the next STATE shows it
        if (deed != null)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group errand - using the thing", deed.ItemId);
            ctx.SetStep("grp_use");
            return StepResult.Send(new BridgeCommand("QUEST_USE", new { quest_id = o.QuestId, item = deed.ItemId, entry = deed.CreatureEntry, call = deed.Calls ? 1 : 0 }),
                "QUEST_USE_ACK", TimeSpan.FromSeconds(150));
        }
        var target = node!.Objectives.FirstOrDefault(x => x.CreatureEntry == o.TargetNpcEntry && IsCastDrivable(x, node.QuestId));
        var spells = target == null ? Array.Empty<int>() : CastSpellsFor(node, target, node.QuestId);
        if (spells.Length == 0) return StepResult.Wait();   // cb:fold nothing we could do; the deadline of the errand ends it
        if (ctx.Step == "grp_cast") ctx.ErrandCast++;                        // cb:fold the last spell was acknowledged
        else if (ctx.Step != "grp_cast_failed" && ctx.Step != "grp_cast_wait") ctx.ErrandCast = 0;   // cb:fold a fresh errand
        if (ctx.ErrandCast >= spells.Length)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group errand - kit cast, waiting for the log");
            if (ctx.Step == "grp_cast_wait" && ctx.TimeInStepSec > (target!.Count > 1 ? 3 : 12)) { ctx.ErrandCast = 0; ctx.SetStep("grp_cast_again"); }   // cb:fold no credit: once more from the first spell
            else if (ctx.Step != "grp_cast_wait") ctx.SetStep("grp_cast_wait");   // cb:fold one wait per kit
            return StepResult.Wait();
        }
        CircuitTrace.Hit(ctx.Guid, "quest: group errand - casting", spells[ctx.ErrandCast]);
        ctx.SetStep("grp_cast");
        return CastSpell(target!.CreatureEntry, spells[ctx.ErrandCast], target.Count);
    }

    // Travel together to the stamped giver / ender. The coordinator flips the phase to Accept / TurnIn
    // once the whole group is within reach, so arrival needs no local detection beyond "am I there yet".
    private StepResult GroupTravel(BotContext ctx, GroupOrder o)
    {
        var npc = NpcOf(o);
        if (AtNpc(ctx, npc))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group travel - arrived, waiting for team");
            return StepResult.Wait();          // arrived; the coordinator advances the phase next tick
        }
        ctx.SetStep("grp_travel");
        return MoveTo(npc);
    }

    // In range, accept every quest this giver offers that we're eligible for and don't already hold
    // (§1 breadth -- fire for all we CAN hold; C++ bounces any it won't). One per tick (Send the ack);
    // the coordinator keeps the whole group in Accept until no eligible member still owes one here (§2).
    private StepResult GroupAccept(BotContext ctx, GroupOrder o)
    {
        var npc = NpcOf(o);
        if (!AtNpc(ctx, npc))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group accept - closing to giver");
            ctx.SetStep("grp_travel");
            return MoveTo(npc);                // close the last yards individually
        }
        if (NextAcceptableAtGiver(ctx, o.TargetNpcEntry) is int qid)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group accept - accepting quest", qid);
            ctx.SetStep("grp_accept");
            return GroupInteract(qid, o.TargetNpcEntry, accept: true);
        }
        return StepResult.Wait();              // nothing left to accept here; wait for the team
    }

    // Grind the ONE shared objective the coordinator stamped (its embedded kill directive). Indefinite
    // enriched grind (sentinel count, no WAIT), (re)issued when the objective changes OR when we just
    // arrived from another phase (Step guard) -- a member already grinding the same mob stays quiet,
    // otherwise we (re)engage. The next STATE supplies server-credited shared-kill counts to the
    // coordinator's "all holders done" gate.
    private StepResult GroupObjective(BotContext ctx, GroupOrder o)
    {
        if (o != ctx.LastGroupOrder || ctx.Step != "grp_obj")
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group objective - (re)engaging shared grind");
            ctx.SetStep("grp_obj");
            ctx.LastGroupOrder = o;
            return GroupObjectiveLeg(o.Objective);
        }
        return StepResult.Wait();
    }

    // In range, turn in every COMPLETE pool quest we hold at the stamped ender. One per tick; the
    // coordinator keeps the group in TurnIn until none holds a complete quest here.
    private StepResult GroupTurnIn(BotContext ctx, GroupOrder o)
    {
        var npc = NpcOf(o);
        if (!AtNpc(ctx, npc))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group turn-in - closing to ender");
            ctx.SetStep("grp_travel");
            return MoveTo(npc);
        }
        if (NextCompleteAtEnder(ctx, o.TargetNpcEntry) is int qid)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group turn-in - handing in", qid);
            ctx.SetStep("grp_turnin");
            return GroupInteract(qid, o.TargetNpcEntry, accept: false);
        }
        return StepResult.Wait();
    }

    // A teammate is recovering: keep grinding the latched objective if there is one, else hold at the
    // anchor coords. (The recovering member itself peeled to Maintenance via the GoalSelector hard-need.)
    private StepResult GroupHold(BotContext ctx, GroupOrder o)
    {
        if (o.Objective.IsActive)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group hold - grinding latched objective");
            return GroupObjective(ctx, o);     // grind the latched mob (change-guarded)
        }
        var anchor = NpcOf(o);                 // TargetPos carries the anchor coords (NpcEntry 0)
        if (AtNpc(ctx, anchor))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group hold - at anchor, waiting");
            return StepResult.Wait();
        }
        ctx.SetStep("grp_hold");
        return MoveTo(anchor);
    }

    // Axiom 1 (2026-07-04): the whole group grinds nearby level-appropriate mobs together at the
    // stamped clump point (grind-lock windows, no-shared-quest holds, alive-errand peel waits, and
    // the Axiom-2 corpse defense — TargetPos is the corpse/rez position there). Far from the point
    // ON A NEW ORDER -> converge first (a MOVE_TO with its normal WAIT, so MOVE_FAILED feeds the
    // no-path streak and a marooned member is quarantined instead of thrashing);
    // near -> the solo-proven indefinite SET_TASK GRIND {entry=0, kill_count=0} — C++
    // SelectGrindTarget scans nearest valid XP mobs (skips grey/critters), DoGrindPatrol keeps it
    // moving, the combat directive focus-fires the anchor's pull. Hysteresis: distance is only
    // re-checked when the ORDER changes (the point moved — e.g. a graveyard rez), so a member
    // patrolling at the leash edge is never yanked into a re-converge loop.
    private StepResult GroupGrindTogether(BotContext ctx, GroupOrder o)
    {
        var point = NpcOf(o);   // TargetPos carries the clump point (NpcEntry 0)

        if (o != ctx.LastGroupOrder)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group grind - new order");
            ctx.LastGroupOrder = o;
            if (!AtNpc2D(ctx, point, GroupGrindConvergeYards))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: group grind - converging first");
                ctx.SetStep("grp_gconverge");
                return MoveTo(point);
            }
            ctx.SetStep("grp_grind");
            return FireGroupGrind(ctx, point);
        }

        // Order unchanged: a converging member that has now arrived arms the grind once.
        if (ctx.Step == "grp_gconverge" && AtNpc2D(ctx, point, GroupGrindArriveYards))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group grind - converged, arming grind");
            ctx.SetStep("grp_grind");
            return FireGroupGrind(ctx, point);
        }

        return StepResult.Wait();
    }

    private static StepResult FireGroupGrind(BotContext ctx, QuestNpcLocation point)
        => StepResult.Fire(new BridgeCommand("SET_TASK", new
        {
            task = "GRIND",
            x = point.X,
            y = point.Y,
            z = point.Z,
            radius = GroupGrindRadius,
            creature_entry = 0,
            kill_count = 0
        }));

    // Axiom 2 hardened (2026-07-04 round 5): the DEFENSIVE converge. Walk to the point (corpse /
    // rez position / healing member), then SET_TASK IDLE — stand guard, fight ONLY what aggros
    // (the combat layer has always defended idle bots; the pre-GroupGrind HoldAtAnchor peels ran
    // exactly this way for weeks), pull NOTHING. This replaces the grind-at-corpse order that
    // turned every death into a camp dive: converge + active pulls at a corpse inside a dense
    // L8-10 camp was the round-5 wipe engine (291 deaths, flat ~80/hr, 33-45% re-deaths <90s).
    // The converge leg is a normal WAITed MoveTo, so a blocked approach feeds the Fix-3 streak
    // and enters group-leg quarantine instead of thrashing. Same order-change hysteresis as
    // GroupGrindTogether: distance is only re-checked when the point moves (e.g. a GY-rez jump).
    // In a dungeon each one does what the stage says; only the tank takes steps, the others stay with the tank and fight what comes.
    private StepResult GroupDungeon(BotContext ctx, GroupOrder o)
    {
        var stage = (Brain.DungeonStage)o.TargetNpcEntry;
        bool tank = ctx.Guid == o.AnchorGuid, inside = ctx.MapId == (stage == Brain.DungeonStage.Out ? o.TargetPos.Map : o.QuestId);
        bool here = ctx.MapId == o.TargetPos.Map;      // the same pace before the door, FAULTS 181
        var spot = NpcOf(o);
        switch (stage)
        {
            case Brain.DungeonStage.LeaderIn or Brain.DungeonStage.AllIn when !inside && ctx.Step == "dgn_door" && ctx.Pending == null && ctx.TimeInStepSec < 8:
                return StepResult.Wait();   // cb:fold through already, the next STATE shows the other map
            case Brain.DungeonStage.LeaderIn when tank && !inside:
            case Brain.DungeonStage.AllIn when !inside:
                if (!AtNpc2D(ctx, spot, 20f)) { ctx.SetStep("dgn_to_door"); return MoveTo(spot); }
                CircuitTrace.Hit(ctx.Guid, "quest: dungeon - through the door", o.QuestId);
                ctx.SetStep("dgn_door");
                return StepResult.Send(new BridgeCommand("ENTER_DOOR", new { map = o.QuestId }), "DOOR_THROUGH", TimeSpan.FromSeconds(75));
            case Brain.DungeonStage.Out when inside && ctx.Step == "dgn_out" && ctx.Pending == null && ctx.TimeInStepSec < 8:
                return StepResult.Wait();   // cb:fold through already, the next STATE shows the other map
            case Brain.DungeonStage.Out when inside:
                if (!AtNpc2D(ctx, spot, 20f)) { ctx.SetStep("dgn_to_exit"); return MoveTo(spot); }
                CircuitTrace.Hit(ctx.Guid, "quest: dungeon - out through the door", o.QuestId);
                ctx.SetStep("dgn_out");
                return StepResult.Send(new BridgeCommand("ENTER_DOOR", new { map = o.QuestId }), "DOOR_THROUGH", TimeSpan.FromSeconds(75));
            case Brain.DungeonStage.ToDoor when !inside && !AtNpc2D(ctx, spot, 15f):
                CircuitTrace.Hit(ctx.Guid, "quest: dungeon - on the way to the door");
                ctx.SetStep("dgn_to_door");
                return MoveTo(spot);
            case Brain.DungeonStage.Meet when !inside && !Brain.DungeonDriver.InYard(ctx, o.TargetPos):
                CircuitTrace.Hit(ctx.Guid, "quest: dungeon - to where the pace begins");
                ctx.SetStep("dgn_to_door");
                return MoveTo(spot);
            case Brain.DungeonStage.Step when tank && here:
                CircuitTrace.Hit(ctx.Guid, "quest: dungeon - the tank takes a step");
                ctx.SetStep("dgn_step");
                return StepResult.Send(new BridgeCommand("DUNGEON_STEP", new { x = o.TargetPos.X, y = o.TargetPos.Y, z = o.TargetPos.Z }), "DUNGEON_STEP_ACK", TimeSpan.FromSeconds(45));
            case Brain.DungeonStage.Gather when !tank && here && !AtNpc2D(ctx, spot, 8f):
                CircuitTrace.Hit(ctx.Guid, "quest: dungeon - to the tank");
                ctx.SetStep("dgn_gather");
                return MoveTo(spot);
            case Brain.DungeonStage.Back when here && !ctx.InCombat && !AtNpc2D(ctx, spot, 8f):
                CircuitTrace.Hit(ctx.Guid, "quest: dungeon - back to the camp to rest");
                ctx.SetStep("dgn_back");
                return MoveTo(spot);
            case Brain.DungeonStage.Help when here && !ctx.InCombat && !AtNpc2D(ctx, spot, 15f):
                CircuitTrace.Hit(ctx.Guid, "quest: dungeon - to the one who fights alone");
                ctx.SetStep("dgn_help");
                return MoveTo(spot);
            default:
                if (ctx.Step == "dgn_wait") return StepResult.Wait();   // cb:fold already told to stand
                ctx.SetStep("dgn_wait");
                return StepResult.Fire(new BridgeCommand("SET_TASK", new { task = "IDLE" }));
        }
    }

    private StepResult GroupDefendPoint(BotContext ctx, GroupOrder o)
    {
        var point = NpcOf(o);   // TargetPos carries the guard point (NpcEntry 0)

        if (o != ctx.LastGroupOrder)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group defend - new order");
            ctx.LastGroupOrder = o;
            if (!AtNpc2D(ctx, point, GroupDefendArriveYards))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: group defend - converging to point");
                ctx.ConvergeSentUtc = DateTime.UtcNow;
                ctx.SetStep("grp_dconverge");
                return MoveTo(point);
            }
            ctx.SetStep("grp_defend");
            return StepResult.Fire(new BridgeCommand("SET_TASK", new { task = "IDLE" }));
        }

        // Order unchanged: a converging member that has now arrived goes to guard once.
        if (ctx.Step == "grp_dconverge" && AtNpc2D(ctx, point, GroupDefendArriveYards))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group defend - converged, standing guard");
            ctx.SetStep("grp_defend");
            return StepResult.Fire(new BridgeCommand("SET_TASK", new { task = "IDLE" }));
        }

        // Away from the point, not fighting and nobody sent it anywhere: the walk was dropped for a friend's fight, or it ran off to help. The order stays the
        // same, so nobody called it again: party A waited two minutes for two who stood 70 and 86 yards off (main world, Dec 29, 2026, 19:09, FAULTS 250).
        if (ctx.NormalRules && !ctx.InCombat && !ctx.Dead && !AtNpc2D(ctx, point, GroupStrayYards) && DateTime.UtcNow - ctx.ConvergeSentUtc > ConvergeAgain)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group defend - strayed from the point, called again");
            ctx.ConvergeSentUtc = DateTime.UtcNow;
            ctx.SetStep("grp_dconverge");
            return MoveTo(point);
        }

        return StepResult.Wait();
    }

    // The group-gated training window (§4): THIS bot either has nothing new to learn, or already
    // peeled to Goal.Training via GoalSelector's groupTrainWindow carve-out (in which case DriveGroup
    // isn't even running for it -- QuestPlanner only runs under Goal.Questing). So a bot reaching this
    // case is a non-trainee waiting out the round. Unlike GroupHold there's no embedded anchor coord
    // (GroupOrder.Train carries no TargetPos -- trainees scatter to their OWN class trainers, there's
    // nothing to converge ON), so keep grinding the latched objective if one exists; otherwise just
    // sit -- moving to (0,0,0) off an unset TargetPos would be wrong.
    private StepResult GroupTrainHold(BotContext ctx, GroupOrder o)
    {
        // Axiom 1 (2026-07-04): a non-trainee NEVER idles out a training round — it grinds nearby
        // level-appropriate mobs where it stands (the latch no longer survives into GroupTrain, so
        // the old latched-mob branch is gone with it). Solo-proven wire: indefinite entry-0
        // SET_TASK GRIND at the member's own position; the KILL stream is the liveness signal.
        // Step-guarded so it fires once per round, not per tick.
        if (o.Objective.IsActive)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group train-hold - legacy latched objective");
            return GroupObjective(ctx, o);     // legacy path (latch shouldn't reach here anymore; harmless if it does)
        }
        if (ctx.Step != "grp_train_grind")
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group train-hold - arming filler grind");
            ctx.SetStep("grp_train_grind");
            ctx.ClearObjective();              // the filler grind is not a committed objective (mirrors GrindPlanner)
            return StepResult.Fire(new BridgeCommand("SET_TASK", new
            {
                task = "GRIND",
                x = ctx.Pos.X,
                y = ctx.Pos.Y,
                z = ctx.Pos.Z,
                radius = GroupGrindRadius,
                creature_entry = 0,
                kill_count = 0
            }));
        }
        return StepResult.Wait();
    }

    // The group-gated vendor errand (§4, GAP G 2026-07-02): the whole group converges on ONE shared
    // vendor the coordinator picked (unlike GroupTrain, where classes scatter to their own trainers).
    // Travel there together; on arrival a member that needs maintenance sells then (if the NPC can
    // repair and its gear is still low) repairs, exactly mirroring MaintenancePlanner's solo sell→repair
    // wire -- SELL_ITEMS {npc_entry, keep_quality} → SELL_ACK, then REPAIR_AT_NPC {npc_entry} → REPAIR_ACK.
    // A member that needs NOTHING just holds at the NPC (keeps the team together while others transact).
    // Sub-steps ride ctx.Step (grp_vendor_travel / grp_vendor_sell / grp_vendor_repair), the same
    // move→interact pattern GroupPlan.ToNpc's doc calls out. The COORDINATOR owns advancement: it keeps
    // the group in GroupVendor until no present member is still over threshold, then flips the phase.
    private StepResult GroupVendorErrand(BotContext ctx, GroupOrder o)
    {
        var npc = NpcOf(o);

        // Not in range yet -> close the last yards individually (the coordinator already gated the
        // whole group's arrival loosely; this is the per-member final approach, like GroupAccept).
        // Under normal rules provisions are sold within 5 yards only. A leg that has ended within the old reach
        // is as near as it gets.
        if (!AtNpc2D(ctx, npc, ctx.NormalRules && ctx.Step is not ("grp_vendor_travel" or "grp_vendor_sell" or "grp_vendor_repair" or "grp_vendor_wait")
                ? GroupVendorCounterYards : GroupVendorArriveYards))
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group vendor - traveling to shared vendor");
            ctx.SetStep("grp_vendor_travel");
            return MoveTo(npc);
        }

        // In range. If this member came out of a sell this tick (Step marks it), advance to repair when
        // it still owes one. The coordinator's requireRepair hard-filter guarantees the stamped vendor is
        // repair-capable whenever ANY member is below the repair floor (else the gate fell through to
        // questing and this phase was never stamped) -- so a member below that floor can REPAIR here
        // without the order needing to carry a CanRepair flag. If somehow the durability recovered
        // between stamp and now (it can't via selling, but be defensive), the sell was enough -> hold.
        if (ctx.Step == "grp_vendor_sell")
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group vendor - sold, checking repair");
            if (ctx.RepairDueBelow(GroupVendorRepairBelowDurability))
            {
                CircuitTrace.Hit(ctx.Guid, "quest: group vendor - repairing", ctx.Durability);
                ctx.SetStep("grp_vendor_repair");
                return StepResult.Send(
                    new BridgeCommand("REPAIR_AT_NPC", new { npc_entry = o.TargetNpcEntry }),
                    "REPAIR_ACK", GroupVendorAckDeadline);
            }
            return StepResult.Wait();   // sold, nothing more to do here -> hold with the team
        }
        if (ctx.Step == "grp_vendor_repair")
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group vendor - repair done, holding");
            return StepResult.Wait();   // repair ack (or its deadline) landed -> done, hold
        }

        // Fresh arrival. Does THIS member actually need the vendor? (Same thresholds the coordinator
        // gated the whole group on -- a member that's fine just holds so the team stays together.)
        // Under normal rules everybody sells once who has come to the counter: it takes a second, and the next stop is that much further off (FAULTS 328).
        bool needsSell = ctx.FreeSlots <= 0 || ctx.NormalRules && ctx.Step != "grp_vendor_wait";
        bool needsRepair = ctx.RepairDueBelow(GroupVendorRepairBelowDurability);
        if (needsSell || needsRepair)
        {
            CircuitTrace.Hit(ctx.Guid, "quest: group vendor - selling first");
            // Always sell first (frees slots AND is the natural lead-in; SellStep in the solo path
            // repairs afterward off the same arrival). keep_quality matches the solo trip.
            ctx.SetStep("grp_vendor_sell");
            return StepResult.Send(
                new BridgeCommand("SELL_ITEMS", new { npc_entry = o.TargetNpcEntry, keep_quality = GroupVendorSellKeepQuality }),
                "SELL_ACK", GroupVendorAckDeadline);
        }

        if (ctx.NormalRules && ctx.Step != "grp_vendor_wait") ctx.SetStep("grp_vendor_wait");   // cb:fold a name for standing here, nothing is sent
        return StepResult.Wait();   // this member needs nothing -> hold at the vendor with the team
    }

    // 2D proximity to an NPC within an explicit radius (the vendor arrive gate uses 15yd, wider than
    // NpcReachYards' 10). Same-map required, same shape as AtNpc but with a caller-supplied radius.
    private static bool AtNpc2D(BotContext ctx, QuestNpcLocation npc, float yards)
        => npc.Map == ctx.MapId && Dist2(ctx.Pos.X, ctx.Pos.Y, npc.X, npc.Y) <= yards;

    // QUEST_INTERACT for the group path (no BatchQuest): accept / complete by quest id at the NPC.
    private static StepResult GroupInteract(int questId, int npcEntry, bool accept)
    {
        string action = accept ? "accept" : "complete";
        string expect = accept ? "QUEST_ACCEPT_ACK" : "QUEST_COMPLETE_ACK";
        return StepResult.Send(
            new BridgeCommand("QUEST_INTERACT", new { action, quest_id = questId, npc_entry = npcEntry }),
            expect, InteractDeadline);
    }

    // The next quest THIS bot can accept at the stamped giver (eligible + unheld + uncompleted). The
    // graph scan already excludes in-log / completed, so a returned id is genuinely acceptable here.
    private int? NextAcceptableAtGiver(BotContext ctx, int giverEntry)
    {
        var id = ctx.Identity;
        if (id == null) { CircuitTrace.Hit(ctx.Guid, "quest: group accept scan - no identity"); return null; }
        int raceBit = QuestGraphLoader.RaceToBitmask(id.Race);
        int classBit = QuestGraphLoader.ClassToBitmask(id.ClassId);
        var active = new HashSet<int>(ctx.QuestLog.Keys);
        foreach (var q in _quests.GetAvailableQuests(raceBit, classBit, id.Level, id.CompletedQuestIds, active, at: id.At))
            if (q.Giver?.NpcEntry == giverEntry && !(ctx.NormalRules && id.DeferredQuestIds.ContainsKey(q.QuestId)))      // refused a moment ago: the next on the list
            {
                CircuitTrace.Hit(ctx.Guid, "quest: group accept scan - eligible quest at giver", q.QuestId);
                return q.QuestId;
            }
        return null;
    }

    /// <summary>Whether this member of a party has something to hand in with this quest: done, or one that is only brought to somebody. The party went to the shaman's giver five times in a day for
    /// "Call of Fire" (1527): the server had it open though the torch was in the bag, so its holder never asked, and the party's planner called it done. That word died with every start of the web
    /// app, and five went again, 98 minutes in all (main world, Dec 30, 2026, FAULTS 302). Asked and refused, it is put aside like any other.</summary>
    internal static bool HandsIn(BotContext m, int questId, QuestNode? node)
        => m.QuestLog.TryGetValue(questId, out var e) &&
           (e.Status == QuestStatusComplete || m.NormalRules && node != null && node.TalkOnly(true) && m.Identity?.DeferredQuestIds.ContainsKey(questId) != true);
    internal const int RefusedHandInMinutes = 240;

    // The next quest THIS bot holds at server-COMPLETE whose turn-in is the stamped ender.
    private int? NextCompleteAtEnder(BotContext ctx, int enderEntry)
    {
        foreach (var kv in ctx.QuestLog)
        {
            var q = _quests.GetQuest(kv.Key);
            if (!HandsIn(ctx, kv.Key, q)) continue;   // cb:fold per-quest log guard, match probed below
            var ender = q?.TurnIn ?? q?.Giver;
            if (ender != null && ender.NpcEntry == enderEntry)
            {
                CircuitTrace.Hit(ctx.Guid, "quest: group turn-in scan - complete quest at ender", kv.Key);
                return kv.Key;
            }
        }
        return null;
    }

    // Build a travel/interact target from the stamped order (TargetNpcEntry + TargetPos coords).
    private static QuestNpcLocation NpcOf(GroupOrder o) => new QuestNpcLocation
    {
        NpcEntry = o.TargetNpcEntry,
        X = o.TargetPos.X,
        Y = o.TargetPos.Y,
        Z = o.TargetPos.Z,
        Map = o.TargetPos.Map
    };

    // The shared-objective grind: enriched MOVE_TO (travel to the coords, then grind the creature in
    // place) with a sentinel kill_count never reached -> indefinite. Fire = no WAIT, so DriveGroup
    // keeps re-evaluating each tick (refresh cadence + change guard) and the unmatched "GRIND finished"
    // never lands. Completion is the COORDINATOR's server-count gate, not a local count.
    //
    // alt_entry1/2/3 (GAP C fix, 2026-07-02): d.Alt1/2/3 -- threaded in by the coordinator from the
    // virtual bot's own solo MoveToObjectiveLeg dispatch (see GroupCoordinator.TryExtractCoords) --
    // 0 for every kill-objective directive. Without this a grouped member's valid-kill set never
    // widened to a tied item-drop sibling the way a solo bot's already does.
    private static StepResult GroupObjectiveLeg(ExecDirective d)
        => StepResult.Fire(
            new BridgeCommand("MOVE_TO", new
            {
                mapId = d.Map,
                x = d.X,
                y = d.Y,
                z = d.Z,
                creature_entry = d.CreatureEntry,
                grind_radius = GrindRadius,
                kill_count = GroupGrindSentinel,
                alt_entry1 = d.Alt1,
                alt_entry2 = d.Alt2,
                alt_entry3 = d.Alt3
            }));

    private static StepResult Interact(BatchQuest b, bool accept)
    {
        var npc = accept ? b.Node.Giver! : (b.Node.TurnIn ?? b.Node.Giver!);
        string action = accept
            ? (b.ForceMode ? "force_accept" : "accept")
            : (b.ForceMode ? "force_complete" : "complete");
        string expect = accept ? "QUEST_ACCEPT_ACK" : "QUEST_COMPLETE_ACK";
        return StepResult.Send(
            new BridgeCommand("QUEST_INTERACT", new { action, quest_id = b.QuestId, npc_entry = npc.NpcEntry }),
            expect, InteractDeadline);
    }

    private static float Dist2(float ax, float ay, float bx, float by)
    {
        float dx = ax - bx, dy = ay - by;
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}

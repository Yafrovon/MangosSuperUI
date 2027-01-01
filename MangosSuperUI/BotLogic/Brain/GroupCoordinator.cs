using MangosSuperUI.BotLogic.Core;
using MangosSuperUI.BotLogic.Data;
using MangosSuperUI.BotLogic.Planners;   // reuse QuestPlanner.ReachTier/InReach (match solo, don't reimplement)
using MangosSuperUI.BotLogic.Tracking;
using Microsoft.Extensions.Logging;

namespace MangosSuperUI.BotLogic.Brain;

// ============================================================================
// GroupCoordinator -- the "god bot" central driver (AIBOT_GROUPING_DESIGN).
//
// A STATIC stamping pre-pass the host runs ONCE per tick (BotBrainService
// .RunBrainTicksAsync) BEFORE the per-bot TickAsync loop -- NOT an IBotPlanner.
// It holds the union of every present member's objectives and drives the whole
// group through ONE TASK AT A TIME, TOGETHER (§0): accept together, grind
// together, turn in together, then advance. No leader, no follower -- members
// are PEERS that execute the god bot's stamped GroupOrder. It issues NO command;
// the spine (BotBrain) alone turns intent into wire, so there is exactly ONE
// decision layer (§1 / §8) -- the "second live decider" that deadlocked every
// prior attempt never exists.
//
// State lives on BotGroup.Plan (a transient GroupPlan, mutated here each tick;
// never persisted -- §7). The coordinator stays static and stateless-at-fleet-
// level: it recomputes from ground truth every tick and mutates group.Plan. Every
// phase gate is a LIVE POLL over member state with a timeout + a liveness escape
// (§3 / §6) -- never a stored boolean (a miscounted flag is what froze the old
// leader, §8). The only thing held across ticks is the LATCHED objective (so the
// focus-fire target does not thrash, §3).
//
// Two seams stamped per present grouped member each tick:
//   • CombatDirective.Assist(anchor)  -- the focus-fire half, already wired end-to-
//     end (BotContext.CombatDirective -> COMBAT_DIRECTIVE -> C++ TeamPlay). UNCHANGED.
//   • GroupOrder (the §3 phase + target NPC + embedded kill objective) -- consumed
//     IN-PROCESS by GoalSelector (route on Phase != None) and QuestPlanner.DriveGroup
//     (branch on Phase). Not a wire command.
//
// v1 boundaries (deliberate, documented; the design defers them): the pool is the
// union of fully-LOCAL quests (giver + turn-in on the anchor's map, and a grindable
// on-map objective -- a creature kill OR a kill-for-loot item whose best drop source is
// an on-map creature -- or an instant-complete quest). GAME-OBJECT-sourced items (herbs
// / chests) and cross-map travel are deferred (matching the solo planner's own drop-
// source phase gate); they are accepted opportunistically for breadth but not driven as
// group objectives. Group-coordinated MAINTENANCE (the §4 whole-group vendor / repair /
// 2-level training errands) is also a follow-on -- see the note in DriveGroup; this
// driver scopes to grouped QUESTING.
// ============================================================================
public static class GroupCoordinator
{
    // ── Tunables ──
    private const int QuestLogCap = 20;               // 1.12 quest-log size (min-headroom sizing, §6)
    private const int QuestStatusComplete = 1;        // VMaNGOS QUEST_STATUS: COMPLETE=1 (INCOMPLETE=3)
    private const int QuestStatusIncomplete = 3;      // union status-merge (BuildVirtualSnapshot): merged reads COMPLETE only if EVERY holder is COMPLETE
    private const int TravelSafetyMargin = 3;         // §5.1: weakest may face up to weakest+3 on a travel leg
    private const float ArrivalReachYards = 15f;      // "the group has arrived at the NPC together" gate
    private const double GateLivenessSec = 90;        // §6 liveness escape: a stuck/away member stops gating after this
    private const int GroupTrainLevelGap = 2;         // §4: every present member must clear TrainBaselineLevel + this before a training round opens

    // ── Group-vendor thresholds (GAP G, 2026-07-02) ── mirror GoalSelector / MaintenancePlanner EXACTLY
    // so the whole-group errand triggers on the same condition the solo peel would have, and the peel
    // suppression in GoalSelector keys on the same numbers (no window where one fires and the other doesn't).
    private const int GroupDurabilityVendorThreshold = 30;   // == GoalSelector.DurabilityVendorThreshold / MaintenancePlanner.DurabilityVendorThreshold
    private const int GroupRepairRequiredBelowDurability = 70;  // == MaintenancePlanner.RepairRequiredBelowDurability — below this, the shared vendor lookup HARD-filters to repair-capable NPCs

    // ── Group-vendor window hardening (2026-07-03, the GroupVendor livelock fix) ──
    // A single member unable to REACH the shared vendor (a genuine navmesh graph disconnection — see
    // the 2026-07-03 session notes) used to hold the WHOLE group in GroupVendor forever: the gate
    // re-derived every tick for as long as anyNeedsVendor stayed true, which it does by construction
    // for a member that can never arrive. GroupVendorWindowCapSec bounds how long the group waits
    // before force-releasing to questing regardless (the member's own BotBrain no-path quarantine
    // and/or its solo MaintenancePlanner backstop
    // still own actually resolving ITS OWN wedge; this cap only stops that from ALSO freezing the
    // team). GroupVendorCooldownSec then holds the window closed so a member whose need hasn't
    // actually cleared doesn't immediately re-open a fresh window the very next tick.
    private const double GroupVendorCooldownSec = 300;
    // The window lasts three minutes, so a supply stop must lie within a good two minutes' walk.
    private const float SupplyWindowYards = 800f;
    private const int SupplyPathLevels = 5;
    private static readonly TimeSpan SupplyTripEvery = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan SupplySearchEvery = TimeSpan.FromMinutes(5);

    // ── Instrumentation (logic-neutral): make the decider SAY which door it took. ──
    // One [GROUP] line per group on a phase CHANGE, plus a ~15s heartbeat while parked in a
    // "stuck" phase (Hold/None/Forming) so a persistent park keeps reporting LIVE gate values.
    // Falls back to Console (→ journald) when no logger is attached, so this is a single-file
    // drop with zero wiring. Set GroupCoordinator.Log to route through ILogger if preferred.
    public static ILogger? Log;
    private static readonly Dictionary<int, DateTime> _lastEmit = new();
    private const double EmitHeartbeatSec = 15;

    private static void Emit(int anchorGuid, GroupPhase prev, GroupPhase now, string detail, List<BotContext> members)
    {
        bool changed = prev != now;
        bool stuck = now == GroupPhase.HoldAtAnchor || now == GroupPhase.None || now == GroupPhase.Forming
                     || now == GroupPhase.GroupGrind    // grinding windows keep the ~15s heartbeat (the countdown lines)
                     || now == GroupPhase.GroupDefend;  // ...and so do defensive stands (corpse/heal guards)
        if (!changed)
        {   // cb:fold log throttle, logging only
            if (!stuck) return;   // cb:fold log throttle, logging only
            if (_lastEmit.TryGetValue(anchorGuid, out var last)
                && (DateTime.UtcNow - last).TotalSeconds < EmitHeartbeatSec) return;   // cb:fold log throttle, logging only
        }
        _lastEmit[anchorGuid] = DateTime.UtcNow;
        var who = string.Join(" ", members.Select(m =>
            $"[{m.Guid}:L{m.Level} hp{(int)(m.HpPct * 100)} dead={m.Dead} prog{(int)m.TimeSinceProgressSec}s]"));
        var line = $"[GROUP] anchor={anchorGuid} {prev}->{now} {detail} | {who}";
        if (Log != null) Log.LogInformation(line);   // cb:fold logging only
        else Console.WriteLine(line);   // cb:fold logging only
    }

    // Rare, decision-changing events (the Fix-4 exhaust ladder; the Fix-1 virtual deadline) must
    // NEVER be swallowed by the heartbeat throttle or the unchanged-phase gate — a silent ladder is
    // the silent-gap class the 2026-07-04 shakedown flagged (a frozen Objective phase emitted
    // nothing for 10 hours). Bypasses both gates; still stamps _lastEmit so the following heartbeat
    // cadence stays honest.
    private static void EmitForce(int anchorGuid, GroupPhase prev, GroupPhase now, string detail, List<BotContext> members)
    {
        _lastEmit[anchorGuid] = DateTime.UtcNow;
        var who = string.Join(" ", members.Select(m =>
            $"[{m.Guid}:L{m.Level} hp{(int)(m.HpPct * 100)} dead={m.Dead} prog{(int)m.TimeSinceProgressSec}s]"));
        var line = $"[GROUP] anchor={anchorGuid} {prev}->{now} {detail} | {who}";
        if (Log != null) Log.LogInformation(line);   // cb:fold logging only
        else Console.WriteLine(line);   // cb:fold logging only
    }

    /// <summary>
    /// Stamp every context this tick. Pure side effect on BotContext (CombatDirective +
    /// GroupOrder) and BotGroup.Plan; issues nothing. Reads member state + group membership
    /// + the loaders (read-only).
    /// </summary>
    public static void Update(
        IReadOnlyDictionary<int, BotContext> contexts,
        GroupManager groups,
        QuestGraphLoader quests,
        ZoneSafetyMap safety,
        CreatureSpawnLoader spawns,   // Scatter Build 2: real-spawn anchor sampling for the shared objective
        QuestPlanner questPlanner,    // §Option A (2026-07-01): drives the group's shared decisions through
                                      // the REAL solo decision machinery instead of a hand-rolled parallel one
        ZoneDataLoader zoneData)      // GAP G (2026-07-02): GetNearestVendor for the whole-group vendor errand.
                                      // CALLER NOTE: the only caller is BotBrainService.RunBrainTicksAsync
                                      // (BotBrainService.cs, the GroupCoordinator.Update(...) line) -- it holds
                                      // the ZoneDataLoader singleton as a ctor-injected field and passes it here.
    {
        // Default EVERY bot to None on BOTH seams, then overwrite grouped members below. A bot
        // that left a group this tick (or the whole mode going Off) reverts to solo for combat
        // AND execution: the spine emits one combat mode=none, and GoalSelector falls back to the
        // bot's own planner (GroupOrder.None -> Phase==None -> not routed to the group executor).
        foreach (var ctx in contexts.Values)
        {
            ctx.CombatDirective = CombatDirective.None;
            ctx.GroupOrder = GroupOrder.None;
        }

        // Mode Off disbands all groups, so GetAllGroups() is empty and the None pass is the whole
        // story. The explicit guard makes the off-switch obvious + cheap.
        if (groups.Mode == GroupingMode.Off)
        {   // cb:fold fleet-level off switch, per-bot outcome probed on the clear below
            // Grouping off → drop any coordinator-assigned held objective so each bot reverts fully to
            // solo (its own producers own Held). Self-solo objectives are left untouched. (§6.)
            foreach (var ctx in contexts.Values)
                if (ctx.Held is { Source: ObjectiveSource.Coordinator })
                {
                    CircuitTrace.Hit(ctx.Guid, "group: mode off, coordinator objective dropped");
                    ctx.ClearObjective();
                }
            return;
        }

        // Track who got an active group order this tick, so the post-pass can clear stale coordinator-
        // assigned objectives on bots that dropped out of an active group (ungrouped / sub-quorum /
        // graph-not-loaded) without disturbing the grace clock of bots still on the same order.
        var groupedGuids = new HashSet<int>();

        foreach (var group in groups.GetAllGroups())
        {
            // Resolve member guids -> live contexts; skip any without a connected
            // context. [CONSCRIPTED] An enlisted bot is the RTS commander's, not
            // the coordinator's: no assist stamp, no GroupOrder, no Held churn.
            var members = new List<BotContext>(group.MemberGuids.Count);
            foreach (var guid in group.MemberGuids)
                if (contexts.TryGetValue(guid, out var ctx)
                    && !ctx.Conscripted
                    && !ctx.Possessed
                    && !ctx.HasUnreleasedControlFence)
                {
                    CircuitTrace.Hit(ctx.Guid, "group: member present this tick");
                    members.Add(ctx);
                }

            // Need >=2 PRESENT members to act as a team; otherwise leave None (solo).
            if (members.Count < 2 && (members.Count == 0 || group.Plan.Dungeon == null))   // on a visit the first one back waits for the others
            {
                CircuitTrace.Hit(members.Count == 1 ? members[0].Guid : 0, "group: sub-quorum, members stay solo", members.Count);
                continue;
            }

            // In a dungeon everybody follows the one who opens the fights.
            int anchorGuid = group.Plan.Dungeon is { } visit && members.Any(m => m.Guid == visit.TankGuid) ? visit.TankGuid : ElectAnchor(members);

            // ── Combat seam (focus-fire): every member assists the anchor's live victim. ──
            var combat = CombatDirective.Assist(anchorGuid);
            foreach (var ctx in members)
                ctx.CombatDirective = combat;

            // ── Execution seam: run the §3 machine, stamp every member the SAME GroupOrder. ──
            // The phase/target/objective are GROUP properties (the per-member differences --
            // which quests THIS bot accepts, whether IT still owes kills -- are read by the
            // executor from the bot's own log). Without the graph we can't drive questing, but
            // combat assist still stands; leave GroupOrder.None so members solo-grind.
            if (!quests.IsLoaded)
            {
                CircuitTrace.Hit(anchorGuid, "group: quest graph not loaded, assist only");
                continue;
            }

            group.Plan.Belong = group.Size;
            var order = DriveGroup(group.Plan, members, anchorGuid, quests, safety, spawns, questPlanner, zoneData);
            group.Plan.LastOrder = order;
            if (order.Phase == GroupPhase.GroupVendor)
                foreach (var m in members) m.PartyShopsUtc = DateTime.UtcNow;   // cb:fold a time mark only; the goal selector probes what it does
            foreach (var ctx in members)
            {
                ctx.GroupOrder = order;
                StampHeld(ctx, order);            // mirror the order as the reconcile/observability anchor (§3/§6)
                groupedGuids.Add(ctx.Guid);
            }
        }

        // Clear stale coordinator-assigned objectives on bots no longer in an active group this tick
        // (leaves self-solo objectives — the solo producers own those). A post-pass, NOT the default
        // None pass, so a bot still on the SAME order keeps its grace clock intact (SetObjective only
        // re-stamps the clock on a CHANGE). §6.
        foreach (var ctx in contexts.Values)
            if (!groupedGuids.Contains(ctx.Guid) && ctx.Held is { Source: ObjectiveSource.Coordinator })
            {
                CircuitTrace.Hit(ctx.Guid, "group: left active group, stale objective cleared");
                ctx.ClearObjective();
            }
    }

    // Mirror the assigned GroupOrder as the bot's held strategic objective (§3/§6) — the reconcile /
    // observability anchor. Only the MOVING (Travel) and GRINDING (Grind) phases are reconcilable; the
    // at-NPC interact phases (Accept/TurnIn) and the anchor hold are PASSIVE (Hold), never re-issued by
    // the reconcile. SetObjective preserves the grace clock when the order is unchanged.
    private static void StampHeld(BotContext ctx, GroupOrder o)
    {
        switch (o.Phase)
        {
            case GroupPhase.Objective:
                CircuitTrace.Hit(ctx.Guid, "group: held mirrors shared kill objective");
                var d = o.Objective;
                ctx.SetObjective(Objective.Grind(ObjectiveSource.Coordinator, d.CreatureEntry,
                    d.X, d.Y, d.Z, d.Map, 0, d.QuestId, d.Slot));   // killCount 0 = indefinite (coordinator gate owns completion)
                break;
            case GroupPhase.GroupDefend:
            case GroupPhase.Errand:
                CircuitTrace.Hit(ctx.Guid, "group: held mirrors defensive stand");
                // Axiom 2 hardened: passive guard at the point. Objective.Hold is never reconciled
                // (a C++ Idle echo is the CORRECT state here), so the reconcile can't re-issue
                // anything into a defensive stand.
                ctx.SetObjective(Objective.Hold(o.TargetPos));
                break;
            case GroupPhase.GroupGrind:
                CircuitTrace.Hit(ctx.Guid, "group: held mirrors clump grind");
                // Axiom 1: an indefinite entry-0 grind at the clump point. Reconcilable: echo Grind
                // (any entry) or MoveTo toward the point both match; Idle mismatches and re-issues —
                // the self-heal for a dropped C++ grind, with the Fix-3 streak backoff preventing a
                // metronome against an unreachable point.
                ctx.SetObjective(Objective.Grind(ObjectiveSource.Coordinator, 0,
                    o.TargetPos.X, o.TargetPos.Y, o.TargetPos.Z, o.TargetPos.Map, 0));
                break;
            case GroupPhase.HoldAtAnchor:
                CircuitTrace.Hit(ctx.Guid, "group: held mirrors hold-at-anchor");
                if (o.Objective.IsActive)
                {
                    CircuitTrace.Hit(ctx.Guid, "group: hold keeps latched grind");
                    var h = o.Objective;
                    ctx.SetObjective(Objective.Grind(ObjectiveSource.Coordinator, h.CreatureEntry,
                        h.X, h.Y, h.Z, h.Map, 0, h.QuestId, h.Slot));
                }
                else
                {
                    CircuitTrace.Hit(ctx.Guid, "group: hold at anchor point, nothing latched");
                    ctx.SetObjective(Objective.Hold(o.TargetPos));
                }
                break;
            case GroupPhase.GroupTrain:
                CircuitTrace.Hit(ctx.Guid, "group: held mirrors train window");
                // No NPC target (each trainee routes to its OWN class trainer) -- unlike HoldAtAnchor,
                // there's no anchor coord to fall back to when nothing's latched, so a member with no
                // mob to grind gets no committed objective at all (the reconcile has nothing to defend,
                // exactly like Forming/None below).
                if (o.Objective.IsActive)
                {
                    CircuitTrace.Hit(ctx.Guid, "group: train window keeps latched grind");
                    var t = o.Objective;
                    ctx.SetObjective(Objective.Grind(ObjectiveSource.Coordinator, t.CreatureEntry,
                        t.X, t.Y, t.Z, t.Map, 0, t.QuestId, t.Slot));
                }
                else
                {
                    CircuitTrace.Hit(ctx.Guid, "group: train window, no committed objective");
                    ctx.ClearObjective();
                }
                break;
            case GroupPhase.TravelToGiver:
            case GroupPhase.TravelToTurnIn:
                CircuitTrace.Hit(ctx.Guid, "group: held mirrors travel to NPC");
                ctx.SetObjective(Objective.Travel(ObjectiveSource.Coordinator,
                    o.TargetPos.X, o.TargetPos.Y, o.TargetPos.Z, o.TargetPos.Map, o.TargetNpcEntry));
                break;
            case GroupPhase.Accept:
            case GroupPhase.TurnIn:
                CircuitTrace.Hit(ctx.Guid, "group: held passive hold at interact NPC");
                ctx.SetObjective(Objective.Hold(o.TargetPos));   // at the NPC interacting — passive, not reconciled
                break;
            default:
                CircuitTrace.Hit(ctx.Guid, "group: no committed objective this tick");
                ctx.ClearObjective();   // Forming (transient) / None / unhandled → no committed objective this tick
                break;
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // The phase machine. Returns the single GroupOrder to stamp on every member.
    // ────────────────────────────────────────────────────────────────────────
    /// <summary>Is somebody on a ship or in the tram? The journey of the whole party gets the time that takes.</summary>
    internal static bool Riding(GroupPlan plan, List<BotContext> members, DateTime now)
    {
        if (plan.Virtual?.Pending is { CommandType: "MOVE_TO" } leg && members.Any(m => now - m.RideUtc < TimeSpan.FromMinutes(1)) && leg.DeadlineUtc < now + BotExecutor.ShipGrace)
            leg.DeadlineUtc = now + BotExecutor.ShipGrace;   // cb:fold only the clock
        return plan.LastOrder.IsActive && members.Any(m => now < m.RidingUntil);
    }

    internal static GroupOrder DriveGroup(
        GroupPlan plan, List<BotContext> members, int anchorGuid,
        QuestGraphLoader quests, ZoneSafetyMap safety, CreatureSpawnLoader spawns, QuestPlanner questPlanner,
        ZoneDataLoader zoneData)
    {
        var anchor = AnchorOf(members, anchorGuid);
        var prevPhase = plan.Phase;   // instrumentation: phase BEFORE this tick's decision

        // Round 5 (2026-07-04): death-episode bookkeeping + the meat-grinder trigger. Runs every
        // tick, before any branch, so deaths are counted no matter which phase they land in.
        TrackDeaths(plan, members, anchor, anchorGuid, prevPhase);

        // Some in the tunnel, some before it, some beyond it: three maps, and every rule about being together would call them back. The Core leads each
        // through and lets the first wait for the last; the order that brought them here stands until then (Dec 29, 2026, FAULTS 175).
        if (anchor.NormalRules && Riding(plan, members, DateTime.UtcNow))
        {
            CircuitTrace.Hit(anchorGuid, "group: riding, the last order stands");
            Emit(anchorGuid, prevPhase, plan.LastOrder.Phase, "riding: " + string.Join(",", members.Select(m => $"{m.Guid}@{m.MapId}")), members);
            return plan.LastOrder;
        }

        if (plan.Dungeon is { } visit) return DriveDungeon(plan, visit, members, anchor, prevPhase);

        if (anchor.NormalRules && members.FirstOrDefault(m => m.NoPaths.Count >= 5 && CutOff(m, members, DateTime.UtcNow)) is { } strayed)
        {
            CircuitTrace.Hit(strayed.Guid, "group: cut off from the others, the own stone");
            EmitForce(anchorGuid, prevPhase, prevPhase, $"{strayed.Guid} alone finds no path to where we go, cut off, takes the own stone", members);
            strayed.NoPaths.Clear();
            strayed.CutOffUtc = DateTime.UtcNow;
        }

        // Asked before anybody sets out alone for a smith: that is the errand this one replaces.
        if (anchor.NormalRules && DateTime.UtcNow >= plan.NextHomeAskUtc && members.Any(m => m.Durability <= 0 && m.RepairWorthAsking))
        {
            plan.NextHomeAskUtc = DateTime.UtcNow.AddSeconds(30);
            float shopYards = ShopWithin(plan, members, anchor, zoneData, safety, true) is { } shop ? Dist2(shop.X, shop.Y, anchor.Pos.X, anchor.Pos.Y) : 9999f;
            if (HomeForTheSmith(plan, members, shopYards, DateTime.UtcNow, inn => zoneData.GetNearestVendor(anchor.ZoneId, inn.Map, inn.X, inn.Y, members.Min(m => m.Level), true,
                    RacesOf(members)) is { } smith ? Dist2(smith.X, smith.Y, inn.X, inn.Y) : 9999f))
            {
                CircuitTrace.Hit(anchorGuid, "group: broken gear and no smith near, all home by the stone", shopYards);
                plan.HomeTogetherNotBefore = DateTime.UtcNow.AddHours(1);
                plan.VendorWindowCooldownUntil = DateTime.UtcNow.AddSeconds(20);
                foreach (var m in members) m.HomeTogetherUtc = DateTime.UtcNow;
                Emit(anchorGuid, prevPhase, prevPhase, $"home by the stones, broken gear, next smith {shopYards:F0}yd", members);
            }
        }

        // ── Peel preemption (§4) ──
        // A peeled (recovering) member: the REST hold on the same target at the anchor. The
        // recovering member's own GoalSelector routes it to Maintenance/Training regardless of
        // this stamp (recovery/upkeep-first is non-negotiable, §4) -- so stamping HoldAtAnchor on
        // all is correct. AnyRecovering catches death, a vendor/repair errand, AND a training trip
        // (§4) -- any of the three means this member is off running its OWN planner right now.
        if (AnyRecovering(members, DateTime.UtcNow))
        {
            CircuitTrace.Hit(anchorGuid, "group: member recovering, peel protocol");
            var peeled = string.Join(",", members
                .Where(m => m.Dead || m.Goal == Goal.Maintenance || m.Goal == Goal.Training)
                .Select(m => $"{m.Guid}({(m.Dead ? $"dead,hp{(int)(m.HpPct * 100)}" : m.Goal.ToString().ToLowerInvariant())})"));

            // Axiom 2 (Nico, 2026-07-04), HARDENED after round 5: a death NEVER splits the group —
            // AND the converge is DEFENSIVE. The clump point becomes the DEAD MEMBER'S live position
            // (the corpse while it lies there; the graveyard the moment a ghost/GY rez moves it) and
            // everyone converges there and stands GUARD: SET_TASK IDLE, fight only what aggros, pull
            // NOTHING. The first cut of this protocol ordered a GRIND at the corpse — converging the
            // team into the camp that just produced a corpse and actively pulling it was a wipe
            // engine (291 deaths at a flat ~80/hr, 33-45% of re-deaths inside 90s of the rez; every
            // top corpse coordinate a dense L8-10 camp). Position rounded to 5yd so a static corpse
            // produces a stable (change-guard-friendly) order; a GY jump changes it once,
            // deliberately, and the whole team re-paths to the member.
            var deadMember = members.FirstOrDefault(m => m.Dead);
            if (deadMember != null)
            {
                CircuitTrace.Hit(deadMember.Guid, "group: defend at dead member's corpse");
                var cp = new Vec4(
                    deadMember.ObservedBody == null ? MathF.Round(deadMember.FallenAt.X / 5f) * 5f : Even(deadMember, deadMember.FallenAt.X),   // a running ghost: not a new order with each step
                    deadMember.ObservedBody == null ? MathF.Round(deadMember.FallenAt.Y / 5f) * 5f : Even(deadMember, deadMember.FallenAt.Y),   // a running ghost: not a new order with each step
                    deadMember.FallenAt.Z, deadMember.FallenAt.Map);   // under normal rules the body, not the ghost that runs to it
                if (HuntsOn(plan, members, deadMember) is { } ground)
                {
                    CircuitTrace.Hit(deadMember.Guid, "group: one far away fell, the others hunt on");
                    plan.GrindPoint = ground;
                    plan.HasGrindPoint = true;
                    plan.SetPhase(GroupPhase.GroupGrind);
                    Emit(anchorGuid, prevPhase, GroupPhase.GroupGrind, $"member={deadMember.Guid} fell far away, the others hunt on @({ground.X:F0},{ground.Y:F0}) recovering={peeled}", members);
                    return GroupOrder.GrindAt(anchorGuid, ground);
                }
                // Three deaths in five minutes: that place is lost. Whoever still lives waits where it is quiet, the fallen come there. The way back to the
                // bodies cost the Horde party its next six members (Dec 28, 2026, 19:57 to 20:01, FAULTS 158).
                string what = $"defend corpse member={deadMember.Guid}";
                if (anchor.NormalRules && (plan.RetreatPending || plan.RecentDeaths.Count >= MeatGrinderDeaths || plan.RetreatUntil is DateTime until && DateTime.UtcNow < until || TooStrongForUs(members)))
                {
                    if (plan.WaitAt is not { } kept || plan.Fell.Any(f => f.At.Map == kept.Map && Dist2(f.At.X, f.At.Y, kept.X, kept.Y) < 150f))
                        plan.WaitAt = RefugeOf(plan, members, anchor, zoneData);
                    int groups = members.Aggregate(0, (mask, m) => mask | BotIdentity.PlayerGroupMask(m.Identity?.Race));
                    if (NearerRefuge(plan, members, p => zoneData.NearestTown(p.Map, p.X, p.Y, groups)) is { } nearer)
                    {
                        CircuitTrace.Hit(deadMember.Guid, "group: the way to the meeting place costs too many, the town near most of us instead");
                        EmitForce(anchorGuid, prevPhase, prevPhase, $"three more fell on the way to ({plan.WaitAt?.X:F0},{plan.WaitAt?.Y:F0}), meets in the town @({nearer.X:F0},{nearer.Y:F0})", members);
                        plan.WaitAt = nearer;
                        plan.WaitsSinceUtc = DateTime.UtcNow;
                    }
                    if (plan.WaitAt is { } quiet)
                    {
                        CircuitTrace.Hit(deadMember.Guid, "group: beaten, waiting for the fallen at a quiet place");
                        if (plan.WaitsSinceUtc == default) plan.WaitsSinceUtc = DateTime.UtcNow;   // cb:fold a time mark only
                        cp = quiet;
                        what = $"beaten, waits for member={deadMember.Guid}";
                    }
                }
                else { plan.WaitAt = null; plan.WaitsSinceUtc = default; }
                plan.GrindPoint = cp;
                plan.HasGrindPoint = true;
                plan.SetPhase(GroupPhase.GroupDefend);
                Emit(anchorGuid, prevPhase, GroupPhase.GroupDefend,
                    $"DOOR1 {what} @({cp.X:F0},{cp.Y:F0}) recovering={peeled}", members);
                return GroupOrder.DefendAt(anchorGuid, cp);
            }

            // A member is ALIVE but healing off a rez (50% HP, eating): keep standing GUARD at the
            // memoized point (it persists across the dead->healing flip, so this is the same spot
            // the corpse lay). Grinding here would pull the camp onto the eater — the exact loop
            // the defend phase exists to break.
            var healingMember = members.FirstOrDefault(m =>
                !m.Dead && m.Maintenance is { RezSent: true, HealDone: false });
            if (healingMember != null)
            {
                CircuitTrace.Hit(healingMember.Guid, "group: guard the healing member");
                Vec4 hp;
                if (plan.HasGrindPoint
                    && (plan.Phase == GroupPhase.GroupDefend || plan.Phase == GroupPhase.GroupGrind)
                    && !(anchor.NormalRules && plan.WaitAt == null && RoseElsewhere(healingMember.Pos, healingMember.MapId, plan.GrindPoint)))
                {
                    CircuitTrace.Hit(healingMember.Guid, "group: guard keeps memoized point");
                    hp = plan.GrindPoint;
                }
                else
                {
                    CircuitTrace.Hit(healingMember.Guid, "group: guard at healing member position");
                    hp = new Vec4(
                        Even(healingMember, healingMember.Pos.X),
                        Even(healingMember, healingMember.Pos.Y),
                        healingMember.Pos.Z, healingMember.MapId);
                }
                plan.GrindPoint = hp;
                plan.HasGrindPoint = true;
                plan.SetPhase(GroupPhase.GroupDefend);
                Emit(anchorGuid, prevPhase, GroupPhase.GroupDefend,
                    $"DOOR1 guard heal member={healingMember.Guid} @({hp.X:F0},{hp.Y:F0}) recovering={peeled}", members);
                return GroupOrder.DefendAt(anchorGuid, hp);
            }

            // Alive ERRAND peel (vendor/training trip): the waiters grind at the anchor (Axiom 1) —
            // errand ground is the group's own held position, not a hostile camp.
            var gp = EnsureGrindPoint(plan, anchor);
            if (anchor.NormalRules && WithoutHealer(members, plan.Fell.Where(f => DateTime.UtcNow - f.Utc < TimeSpan.FromMinutes(30)).Select(f => f.At), gp))
            {
                CircuitTrace.Hit(anchorGuid, "group: beaten here and the healer is away, nobody hunts");
                var calm = RefugeOf(plan, members, anchor, zoneData) ?? gp;
                if (plan.Phase == GroupPhase.GroupDefend && plan.HasGrindPoint && Dist2(plan.GrindPoint.X, plan.GrindPoint.Y, calm.X, calm.Y) < 400f) calm = plan.GrindPoint;   // cb:fold the same place as long as it will do
                plan.GrindPoint = calm;
                plan.HasGrindPoint = true;
                Emit(anchorGuid, prevPhase, GroupPhase.GroupDefend, $"beaten here and our healer is away, waits @({calm.X:F0},{calm.Y:F0}) recovering={peeled}", members);
                plan.SetPhase(GroupPhase.GroupDefend);
                return GroupOrder.DefendAt(anchorGuid, calm);
            }
            Emit(anchorGuid, prevPhase, GroupPhase.GroupGrind, $"DOOR1 peel recovering={peeled} -> grind@({gp.X:F0},{gp.Y:F0})", members);
            plan.SetPhase(GroupPhase.GroupGrind);
            return GroupOrder.GrindAt(anchorGuid, gp);
        }

        // ── Meat-grinder retreat (round 5) ──
        // Armed by TrackDeaths when the death window fills; STARTED only here — the first tick the
        // party is whole again (a corpse is never abandoned; the defend protocol above owns the
        // group until everyone is up and healed). The retreat is an Axiom-1 grind at the last
        // proven-safe ground for a fixed hold, and the active quest that kept sending the group
        // into the camp was already queued for a shelve (PendingGrinderDefer -> the virtual layer's
        // Recover) — so when normal planning resumes after the hold, it derives DIFFERENT work
        // instead of walking back in. No safe point captured yet (a group that has never had a
        // calm window) -> the retreat leg is skipped and only the shelve applies.
        if (plan.RetreatPending)
        {
            CircuitTrace.Hit(anchorGuid, "group: meat-grinder retreat consumed");
            plan.RetreatPending = false;
            if (anchor.NormalRules) plan.WaitAt ??= RefugeOf(plan, members, anchor, zoneData);
            if (plan.HasLastSafePoint || plan.WaitAt != null)
            {
                CircuitTrace.Hit(anchorGuid, "group: retreat begins toward safe point");
                plan.RetreatTo = anchor.NormalRules ? plan.WaitAt ?? plan.FallBackTo(DateTime.UtcNow) : plan.LastSafePoint;
                plan.WaitAt = null;
                float back = Dist2(anchor.Pos.X, anchor.Pos.Y, plan.RetreatTo.X, plan.RetreatTo.Y);
                plan.RetreatUntil = DateTime.UtcNow.AddSeconds(RetreatHoldSec + (anchor.NormalRules ? back / 5f : 0f));
                bool rested = anchor.NormalRules && RestedThere(plan, members, DateTime.UtcNow);
                plan.WaitsSinceUtc = default;
                if (rested)
                {
                    CircuitTrace.Hit(anchorGuid, "group: all well and long at the quiet place, no further retreat");
                    plan.RetreatUntil = null;
                }
                EmitForce(anchorGuid, prevPhase, GroupPhase.GroupGrind,
                    rested ? $"beaten, all well again at ({plan.RetreatTo.X:F0},{plan.RetreatTo.Y:F0}), on we go"
                    : $"MEAT-GRINDER retreat begins -> ({plan.RetreatTo.X:F0},{plan.RetreatTo.Y:F0}), {back:F0} yd back, for {RetreatHoldSec}s", members);
            }
        }
        if (plan.RetreatUntil is DateTime ru)
        {
            CircuitTrace.Hit(anchorGuid, "group: retreat window standing");
            if (DateTime.UtcNow < ru && (plan.HasLastSafePoint || anchor.NormalRules))
            {
                CircuitTrace.Hit(anchorGuid, "group: retreat holds at safe point", (ru - DateTime.UtcNow).TotalSeconds);
                plan.GrindPoint = plan.RetreatTo;
                plan.HasGrindPoint = true;
                plan.SetPhase(GroupPhase.GroupGrind);
                Emit(anchorGuid, prevPhase, GroupPhase.GroupGrind,
                    $"retreat {(int)(ru - DateTime.UtcNow).TotalSeconds}s -> regroup @({plan.RetreatTo.X:F0},{plan.RetreatTo.Y:F0})", members);
                return GroupOrder.GrindAt(anchorGuid, plan.RetreatTo);
            }
            plan.RetreatUntil = null;   // hold elapsed — resume normal planning below
        }

        if (anchor.NormalRules && plan.MeetsAnew(DateTime.UtcNow)) CircuitTrace.Hit(anchorGuid, "group: some were dead or shopping meanwhile, the meeting is planned anew");
        if (anchor.NormalRules && RejoinAt(plan, members, DateTime.UtcNow) is { } lost)
        {
            CircuitTrace.Hit(anchorGuid, "group: torn apart, back to those left behind");
            if (prevPhase == GroupPhase.GroupVendor)
            {
                CircuitTrace.Hit(anchorGuid, "group: the shopping waits until we are together");
                plan.ClearVendorTarget();
                plan.NextSupplyTripUtc = DateTime.UtcNow;
            }
            if (plan.OneComes)
            {
                CircuitTrace.Hit(anchorGuid, "group: hunting on until the one far away is here");
                if (WithoutHealer(members, plan.Fell.Where(f => DateTime.UtcNow - f.Utc < TimeSpan.FromMinutes(30)).Select(f => f.At), lost))
                {
                    CircuitTrace.Hit(anchorGuid, "group: beaten here and the healer is far, the others wait for it");
                    plan.SetPhase(GroupPhase.GroupDefend);
                    Emit(anchorGuid, prevPhase, GroupPhase.GroupDefend, $"beaten here and our healer is far, waits @({lost.X:F0},{lost.Y:F0})", members);
                    return GroupOrder.DefendAt(anchorGuid, lost);
                }
                plan.SetPhase(GroupPhase.GroupGrind);
                Emit(anchorGuid, prevPhase, GroupPhase.GroupGrind, $"one far away comes here, the others hunt on @({lost.X:F0},{lost.Y:F0}) "
                    + string.Join(",", members.Select(m => $"{m.Guid}:{Dist2(m.Pos.X, m.Pos.Y, lost.X, lost.Y):F0}yd")), members);
                return GroupOrder.GrindAt(anchorGuid, lost);
            }
            plan.SetPhase(GroupPhase.GroupDefend);
            Emit(anchorGuid, prevPhase, GroupPhase.GroupDefend, $"torn apart, meeting @({lost.X:F0},{lost.Y:F0}) "
                + string.Join(",", members.Select(m => $"{m.Guid}:{Dist2(m.Pos.X, m.Pos.Y, lost.X, lost.Y):F0}yd")), members);
            return GroupOrder.DefendAt(anchorGuid, lost);
        }

        // ── Group-gated training window (§4) ──
        // "Every 2 levels, together" -- not the per-bot spawn reflex the individual trigger normally
        // is. Reached only when AnyRecovering is false, i.e. nobody is CURRENTLY mid-trip -- so this
        // only meaningfully fires on the tick a round OPENS (the first trainee's very next tick flips
        // Goal.Training, which flips AnyRecovering true and this block is skipped on every subsequent
        // tick until the whole party is back).
        //
        // Lazy-seed the baseline the FIRST time this group is ever evaluated (0 = genuinely never
        // seeded -- real levels start at 1, so 0 is a safe "unset" sentinel, and it only reads 0 until
        // the first round below sets it for real). Without this a fresh L1 party would ding to L2
        // together and read "everyone already clears baseline(0)+2" on its very FIRST level-up -- the
        // exact per-bot-spawn-reflex bum-rush this phase exists to prevent, just moved from "on
        // connect" to "on first ding." Seeding to the CURRENT min level means the clock always starts
        // from wherever the party actually is, whether that's a fresh L1 spawn (next round needs L3)
        // or an already-leveled group squadded up for the first time (next round needs current+2, not
        // an immediate trip on tick one). This composes for free with the L1 case specifically: a
        // seeded baseline is always >= 1, so the gate (baseline+2) can never be satisfied by a L1
        // member -- no separate "skip at level 1" special-case needed.
        // Shopping that has begun is finished first: a lesson opened while party A was 570 yards from the merchant, the errand was forgotten with it, and the two who were short of water stopped
        // the whole party for it once more a quarter of an hour later (main world, Dec 30, 2026, 12:20 to 12:39, FAULTS 292).
        if (members.All(m => m.NormalRules) && ShopsNow(prevPhase, plan)) CircuitTrace.Hit(anchorGuid, "group: lessons wait for the end of the shopping");
        else if (members.All(m => m.NormalRules))
        {
            var (town, open) = ToSchool(plan, members, DateTime.UtcNow, School);
            if (town is { } place)
            {
                CircuitTrace.Hit(anchorGuid, "group: together to the town with the trainers");
                plan.SetPhase(GroupPhase.GroupDefend);
                Emit(anchorGuid, prevPhase, GroupPhase.GroupDefend, $"to school together @({place.X:F0},{place.Y:F0}) for "
                    + string.Join(",", members.Where(m => CanLearn(m, DateTime.UtcNow)).Select(m => m.Guid)), members);
                return GroupOrder.DefendAt(anchorGuid, place);
            }
            if (open)
            {
                CircuitTrace.Hit(anchorGuid, "group: enough of them can pay for a lesson, train window opens");
                plan.SetPhase(GroupPhase.GroupTrain);
                Emit(anchorGuid, prevPhase, GroupPhase.GroupTrain, $"train-window open for {string.Join(",", members.Where(m => CanLearn(m, DateTime.UtcNow)).Select(m => m.Guid))}", members);
                return GroupOrder.Train(anchorGuid, plan.LatchedObjective);
            }
        }
        else if (plan.TrainBaselineLevel == 0)
        {
            CircuitTrace.Hit(anchorGuid, "group: train baseline first seed");
            plan.TrainBaselineLevel = members.Min(m => m.Level);
        }

        // Every present member must have cleared TrainBaselineLevel + GroupTrainLevelGap; if nobody
        // actually owes a visit (HasUnlearnedSpells) the level bar is met for nothing to do, so just
        // advance the baseline without forcing a trip.
        if (!members.All(m => m.NormalRules) && members.All(m => m.Level >= plan.TrainBaselineLevel + GroupTrainLevelGap))
        {
            CircuitTrace.Hit(anchorGuid, "group: train level bar cleared", plan.TrainBaselineLevel);
            if (members.Any(m => m.Identity is { HasUnlearnedSpells: true }))
            {
                CircuitTrace.Hit(anchorGuid, "group: train window opens");
                plan.TrainBaselineLevel = members.Min(m => m.Level);   // lock the floor for this round
                plan.SetPhase(GroupPhase.GroupTrain);
                Emit(anchorGuid, prevPhase, GroupPhase.GroupTrain,
                    $"train-window open baseline={plan.TrainBaselineLevel} minLvl={members.Min(m => m.Level)}", members);
                return GroupOrder.Train(anchorGuid, plan.LatchedObjective);
            }
            // Level bar cleared but nobody has anything new to learn (e.g. no rank at this bracket
            // for any present class) -- reset the cadence clock so we don't re-derive this every tick,
            // but don't force a pointless trainer trip.
            plan.TrainBaselineLevel = members.Min(m => m.Level);
        }

        // ── Group-gated vendor / repair errand (§4, GAP G 2026-07-02) ──
        // "Maintenance is NEVER a solo peel" (Nico's rule: only training splits the group). A member
        // whose durability craters or bags fill would, solo, peel to MaintenancePlanner and vendor ALONE
        // while the rest HoldAtAnchor -- a split the rule forbids. Instead, when ANY present member needs
        // a vendor, route the WHOLE group to one shared vendor together (unlike training, where classes
        // scatter to different trainers). Structured exactly like the group-train gate above: reached only
        // when AnyRecovering is false (nobody already mid-trip), so it meaningfully fires on the tick the
        // round OPENS; once a member flips into the errand the peel-hold / liveness machinery carries the
        // rest. The solo durability peel in GoalSelector is SUPPRESSED for a grouped member whenever this
        // phase is STAMPED this tick (GoalSelector GAP G change keys on ctx.GroupOrder.Phase), so a member
        // can't bolt solo before the group errand forms -- but stays free to peel as a backstop on a tick
        // where no vendor was reachable and the phase was NOT stamped (see the null-vendor fall-through).
        //
        // requireRepair: if ANY member is below the repair-durability floor, hard-filter the shared lookup
        // to a repair-capable NPC (an armorer) -- a sell-only vendor wouldn't fix the gear that triggered
        // this. A null vendor (none in range, or none repair-capable when required) is a clean FALL-THROUGH
        // to questing, NOT a freeze: the member's own solo MaintenancePlanner backstop still owns actually
        // resolving an unreachable-vendor wedge; the group just doesn't gate on it. Same GateLivenessSec
        // escape as every other gate keeps one stuck member from freezing the errand forever.
        //
        // 2026-07-03 hardening (the GroupVendor livelock): two problems, fixed together.
        // (a) The lookup used to re-run EVERY TICK for as long as anyNeedsVendor stayed true — ~4/sec
        //     in the live capture that diagnosed this — and re-logged every time. The vendor is now
        //     MEMOIZED on plan.VendorNpcEntry/VendorPos the first tick the window opens, and re-stamped
        //     from the memo on every subsequent tick: one lookup per errand, not one per tick.
        // (b) Nothing stopped the group re-deriving the SAME GroupVendor phase forever if the chosen
        //     vendor happened to be unreachable for one member. plan.TimeInPhaseSec (already tracked
        //     for every phase) is now checked against GroupVendorWindowCapSec; past the cap the window
        //     force-closes and the group falls through to questing regardless of anyNeedsVendor, then
        //     cools down (GroupVendorCooldownSec) so a member whose need hasn't actually cleared can't
        //     re-open a fresh window on the very next tick — the same amnesiac-retry shape the cap
        //     exists to break.
        // 2026-12-27: under normal rules the party also goes shopping together. The Core buys by itself once they
        // stand at the counter; the window closes when everybody has what this merchant can give, or at the cap.
        bool smith = plan.VendorNpcEntry == 0 || plan.VendorRepairs;
        bool gearOrBags = members.Any(m => smith && m.RepairDueBelow(GroupDurabilityVendorThreshold) || m.FreeSlots <= 0);
        bool anyNeedsVendor = gearOrBags || plan.SupplyTrip && members.Any(m => m.NormalRules && zoneData.Sells(plan.VendorNpcEntry, m));
        // One has the thing out of the chest and four wait beside it: the smith comes after them, unless something is broken (second world, Dec 30, 2026, FAULTS 311).
        bool vendorOnCooldown = plan.VendorWindowCooldownUntil is DateTime cd && DateTime.UtcNow < cd
            || DateTime.UtcNow - plan.BoxOpenedUtc < TimeSpan.FromSeconds(90) && members.All(m => m.Durability > 0);

        if (prevPhase == GroupPhase.GroupVendor && plan.VendorNpcEntry != 0)
        {
            CircuitTrace.Hit(anchorGuid, "group: vendor window standing, review memo");
            float farthest = members.Where(m => !m.Dead && (smith && m.RepairDueBelow(GroupDurabilityVendorThreshold) || m.FreeSlots <= 0 || plan.SupplyTrip && m.NormalRules && zoneData.Sells(plan.VendorNpcEntry, m)))
                .Select(m => m.MapId == plan.VendorPos.Map ? Dist2(m.Pos.X, m.Pos.Y, plan.VendorPos.X, plan.VendorPos.Y) : 9999f).DefaultIfEmpty(0f).Max();
            if (anyNeedsVendor && plan.ShopStands(plan.TimeInPhaseSec, farthest, DateTime.UtcNow))
            {
                CircuitTrace.Hit(anchorGuid, "group: vendor order re-stamped from memo", plan.TimeInPhaseSec);
                // Re-stamp from the memo -- no re-lookup, no re-log.
                return GroupOrder.ToNpc(GroupPhase.GroupVendor, anchorGuid, plan.VendorNpcEntry, plan.VendorPos);
            }

            if (!anyNeedsVendor && plan.Lingers(members.Any(m => AtCounter(m, plan.VendorPos, smith)), DateTime.UtcNow))
            {
                CircuitTrace.Hit(anchorGuid, "group: done here, but some of us are still at the counter");
                return GroupOrder.ToNpc(GroupPhase.GroupVendor, anchorGuid, plan.VendorNpcEntry, plan.VendorPos);
            }

            if (anyNeedsVendor)
            {
                CircuitTrace.Hit(anchorGuid, "group: vendor window capped, force release", plan.TimeInPhaseSec);
                // Wall-clock cap tripped -- the group must never be hostage to one member's errand.
                plan.VendorWindowCooldownUntil = DateTime.UtcNow.AddSeconds(GroupVendorCooldownSec);
                foreach (var m in members) m.MayShopAloneUtc = DateTime.UtcNow;
                if (plan.NoteShopNotReached(farthest, DateTime.UtcNow)) CircuitTrace.Hit(anchorGuid, "group: merchant not reached, not asked for again", farthest);
                Emit(anchorGuid, prevPhase, prevPhase,
                    $"vendor-window CAPPED at {plan.TimeInPhaseSec:F0}s (npc={plan.VendorNpcEntry}) -> releasing to questing for {GroupVendorCooldownSec:F0}s; member's own escalation/backstop owns the rest",
                    members);
            }
            foreach (var m in members) m.PartyShopsUtc = null;
            // Either the need genuinely cleared (errand done) or the cap tripped -- either way this
            // window is over. Clear the memo so a future window re-derives fresh.
            plan.ClearVendorTarget();
        }

        if (!gearOrBags && !vendorOnCooldown && DateTime.UtcNow >= plan.NextSupplyTripUtc
            && members.Any(m => m.NormalRules && m.Shops) && !members.Any(m => m.InCombat))
        {
            CircuitTrace.Hit(anchorGuid, "group: supplies run low, looking for a merchant");
            var supplier = zoneData.SupplyVendor(anchor, members, v => Dist2(v.X, v.Y, anchor.Pos.X, anchor.Pos.Y) <= SupplyWindowYards
                && safety.GetMaxCreatureLevelOnPath(anchor.MapId, anchor.Pos.X, anchor.Pos.Y, v.X, v.Y,
                    ZoneSafetyMap.TeamFromFaction(anchor.Identity?.Faction)) <= members.Min(m => m.Level) + SupplyPathLevels);
            plan.NextSupplyTripUtc = DateTime.UtcNow + (supplier != null ? SupplyTripEvery : SupplySearchEvery);
            if (supplier != null)
            {
                CircuitTrace.HitNote(anchorGuid, "group: supply stop opens", supplier.NpcName);
                var spos = new Vec4(supplier.X, supplier.Y, supplier.Z, supplier.MapId);
                plan.SetVendorTarget(supplier.NpcEntry, spos);
                plan.SupplyTrip = true;
                plan.SetPhase(GroupPhase.GroupVendor);
                Emit(anchorGuid, prevPhase, GroupPhase.GroupVendor,
                    $"supply stop npc={supplier.NpcEntry} \"{supplier.NpcName}\" short={string.Join(",", members.Where(m => m.Shops).Select(m => $"{m.Guid}:{m.SupplyNeed}{(m.WeaponWish != 0 ? $"+w{m.WeaponWish}" : "")}"))}", members);
                return GroupOrder.ToNpc(GroupPhase.GroupVendor, anchorGuid, supplier.NpcEntry, spos);
            }
        }

        if (gearOrBags && !vendorOnCooldown)
        {
            CircuitTrace.Hit(anchorGuid, "group: vendor needed, shared lookup runs");
            bool anyNeedsRepair = members.Any(m => m.RepairDueBelow(GroupRepairRequiredBelowDurability));
            NpcLocation? Within(bool repair) => ShopWithin(plan, members, anchor, zoneData, safety, repair);
            var vendor = Within(anyNeedsRepair) ?? (anyNeedsRepair && members.Any(m => m.FreeSlots <= 0) ? Within(false) : null);
            if (vendor != null)
            {
                CircuitTrace.HitNote(anchorGuid, "group: shared vendor chosen, window opens", vendor.NpcName);
                var vpos = new Vec4(vendor.X, vendor.Y, vendor.Z, vendor.MapId);
                plan.SetVendorTarget(vendor.NpcEntry, vpos, vendor.CanRepair || !anyNeedsRepair);   // memoize -- one lookup for the whole window
                plan.SetPhase(GroupPhase.GroupVendor);
                Emit(anchorGuid, prevPhase, GroupPhase.GroupVendor,
                    $"vendor-window open npc={vendor.NpcEntry} \"{vendor.NpcName}\" repair={(vendor.CanRepair ? "Y" : "N")} needRepair={anyNeedsRepair}", members);
                return GroupOrder.ToNpc(GroupPhase.GroupVendor, anchorGuid, vendor.NpcEntry, vpos);
            }
            // No suitable vendor reachable from the anchor -> don't stamp the phase (would strand the group
            // walking nowhere). Fall through to questing; a genuinely broke-gear member still has its own
            // solo MaintenancePlanner backstop. That backstop stays available precisely BECAUSE the phase
            // isn't stamped: GoalSelector suppresses the solo peel only when it sees GroupPhase.GroupVendor
            // on ctx.GroupOrder this tick, so an unstamped (unreachable-vendor) tick leaves the solo peel
            // free to fire -- no need for GoalSelector to re-run the vendor lookup itself.
            plan.VendorWindowCooldownUntil = DateTime.UtcNow.AddSeconds(GroupVendorCooldownSec);
            foreach (var m in members) m.MayShopAloneUtc = DateTime.UtcNow;
            Emit(anchorGuid, prevPhase, prevPhase,
                $"vendor needed but none in range (needRepair={anyNeedsRepair}) -> questing; solo backstop owns it", members);
        }

        return DriveGroupViaVirtual(plan, members, anchorGuid, anchor, quests, safety, questPlanner, prevPhase);
    }

    // ════════════════════════════════════════════════════════════════════════════════════════
    // §Option A (2026-07-01) — the virtual member.
    //
    // Replaces the old hand-rolled Forming/GatherLocalPool/NextGiver/NextObjective/NextEnder/
    // StillOwed/ComputeAvail chain (all removed). Every one of those was GroupCoordinator's OWN
    // re-derivation of a fragment of what QuestPlanner's solo machinery already does correctly --
    // PriorityLeg's started>level>band>dist ordering, TagOutliers' red-deprioritize, GatherLocals'
    // R40 co-located-follow-up drain, the turn-in-yield check, overflow-grind, the grind-lock
    // invariant -- and every one of those fragments has independently drifted from solo at some
    // point this session (that's the actual root cause behind every "group behaves differently
    // from solo" symptom found so far). The fix: stop re-deriving. Drive a persistent SYNTHETIC
    // BotContext (GroupPlan.Virtual) through QuestPlanner.PlanNext directly -- the exact same
    // Derive/BuildBatch/GatherLocals/PriorityLeg/TagOutliers/Recover a real solo bot runs, zero
    // reimplementation, zero drift possible by construction.
    //
    // The virtual bot never has a real bridge connection. Each tick its sensory state (Pos/
    // QuestLog/Level) is refreshed from the UNION of present real members (RefreshVirtualSensory,
    // via ctx.Sense -- reused unchanged), and its durable exclusion state (CompletedQuestIds/
    // DeferredQuestIds/AbandonedGreyQuestIds/PathBlacklist) is unioned from every present member's
    // own BotIdentity ("defer for all", 2026-07-01: any ONE member's exclusion applies group-wide --
    // the conservative default). GroupOrder is NEVER set on the virtual ctx, which is what keeps
    // QuestPlanner.PlanNext routing it through the solo decision path instead of recursing back into
    // this file's own DriveGroup.
    //
    // The ONE genuinely new piece of logic -- because it has no solo analog -- is eligibility: which
    // NEW quests are offerable to AT LEAST ONE present member (GatherLocals is hardcoded to one
    // ctx.Identity and can't see this on its own), and which REAL members still owe a specific
    // accept/turn-in/kill before the virtual bot's WAIT is allowed to resolve. That's exactly the
    // "checked during quest accepts and eligibility for which group members are actually able" carve-
    // out. Everything else -- what to accept, what order to work it in, when to abandon a grey quest,
    // when to overflow-grind a stale count, when to grind-lock -- is the real QuestPlanner deciding,
    // not this file.
    //
    // A StepResult.Issue never becomes a real bridge send for the virtual bot: BuildGroupOrderFromVirtual
    // translates it into the SAME GroupOrder stamps this coordinator already produced before (ToNpc /
    // Engage / Hold) -- real per-member eligibility is then checked exactly where it always was,
    // untouched, in QuestPlanner's own GroupAccept/GroupTurnIn/GroupObjective/GroupHold executor.
    // ════════════════════════════════════════════════════════════════════════════════════════

    private const int GroupInjectCap = 8;          // mirrors QuestPlanner.BatchCap -- ceiling on how many freshly-eligible quests RefreshVirtualEligibility injects per tick
    private const float GroupInjectRadiusYards = 300f;   // loose locality gate for injection only; PriorityLeg (inside Derive) does the real near/far ordering once a candidate is in the batch
    private const float GroupInjectRadiusWideYards = 1500f;   // Fix 4 rung 4: after 4+ identical exhaust cycles, reach for the next hub (the solo ReachTier analog)

    // ── Cluster-aware path gate (2026-07-04 rounds 4/5) ──
    // The old gate vetoed a corridor on its single highest creature level — maximally sensitive
    // to exactly the noise Nico called out (patrolling mobs; a lone rare a bot simply paths
    // around). Round 4 measured it: Thuros Lightfingers L11, ONE spawn, vetoing the entire
    // kobold-cave corridor for any group with weakest under 8, while solo bots (which never run
    // this gate) cleared the same content freely. The gate now vetoes on CLUSTERS: 1-2 over-band
    // stragglers pass; a camp in one cell, a blanketed corridor, or paired deep-reds veto.
    private const int PathClusterCellVeto = 3;    // over-band spawns in ONE 100yd cell = a camp on the line
    private const int PathClusterTotalVeto = 5;   // over-band spawns across the corridor = blanketed even if spread
    private const int PathDeepPairVeto = 2;       // >= this many spawns 3+ OVER the band in one cell = lethal pocket
    private const float GroupGuardYards = 30f;    // a living groupmate this close to a corpse = the rez is guarded

    // ── Meat-grinder breaker (2026-07-04 round 5) ──
    private const int MeatGrinderDeaths = 3;         // this many alive->dead transitions...
    private const int MeatGrinderWindowSec = 300;    // ...inside this window = the camp is winning
    private const int SafePointCalmSec = 300;        // party whole + death-free this long -> current spot is proven-safe ground
    private const int RetreatHoldSec = 120;          // how long the retreat grind holds at the safe point before normal planning resumes

    // Given back, or is the one who holds it only away for a moment? After a restart of the Core four of five were there first, and the errand of the fifth
    // was dropped for ten minutes (second world, Dec 29, 2026, 15:55).
    internal static bool NobodyForGood(GroupPlan plan, List<BotContext> members, int quest, DateTime now)
    {
        if (plan.NobodyHolds.Quest != quest || members.Any(m => m.QuestLog.ContainsKey(quest))) plan.NobodyHolds = (quest, now);   // cb:fold clock of the check
        return now - plan.NobodyHolds.Since >= TimeSpan.FromSeconds(members.Count >= plan.FellKnownFrom.Count ? 20 : 180);
    }

    // The word of one was enough to put a quest aside for a quarter of an hour: nineteen of twenty-three times on Dec 29, 2026 (main world), at 15:36
    // while the other four were beating that very prey, ten minutes after the walk there (FAULTS 234). Now more than half of those alive must say it within
    // a minute and a half; a single voice counts when nobody has beaten anything meanwhile.
    internal static bool TooStrongForAll(GroupPlan plan, List<BotContext> members, int who, int quest, DateTime now)
    {
        var fresh = TimeSpan.FromSeconds(90);
        if (plan.TooStrongQuest != quest || plan.TooStrong.Count == 0 || now - plan.TooStrong.Values.Max() > fresh)
        {   // cb:fold a new series of words, the caller names the outcome
            plan.TooStrong.Clear();
            plan.TooStrongQuest = quest;
            plan.TooStrongSince = now;
        }
        plan.TooStrong[who] = now;
        var alive = members.Where(m => !m.Dead).ToList();
        int said = alive.Count(m => plan.TooStrong.TryGetValue(m.Guid, out var at) && now - at <= fresh);
        bool all = said * 2 > alive.Count || now - plan.TooStrongSince >= TimeSpan.FromSeconds(150) && members.All(m => now - m.LastKillUtc > fresh);
        if (all) plan.TooStrong.Clear();   // cb:fold the verdict is used up
        return all;
    }

    // The retreat gives a beaten party two minutes at a quiet place. Who has waited there for the fallen has had them: fourteen minutes, and then two more
    // (main world, Dec 31, 2026, 02:21 to 02:38, FAULTS 322).
    internal static bool RestedThere(GroupPlan plan, List<BotContext> members, DateTime now)
        => plan.WaitsSinceUtc != default && now - plan.WaitsSinceUtc >= TimeSpan.FromSeconds(RetreatHoldSec)
           && members.All(m => !m.Dead && m.MapId == plan.RetreatTo.Map && Dist2(m.Pos.X, m.Pos.Y, plan.RetreatTo.X, plan.RetreatTo.Y) <= 80f);

    /// <summary>Who heals us: a priest, else a druid, a shaman, a paladin. 0 = nobody.</summary>
    internal static int HealerOf(IEnumerable<BotContext> members)
    {
        int Rank(BotContext m) => (WowClass)(m.Identity?.ClassId ?? 0) switch { WowClass.Priest => 1, WowClass.Druid => 2, WowClass.Shaman => 3, WowClass.Paladin => 4, _ => 9 };
        return members.OrderBy(Rank).ThenBy(m => m.Guid).FirstOrDefault() is { } best && Rank(best) < 9 ? best.Guid : 0;
    }
    // Our healer is more than 150 yards from the place, and within 400 yards of it some of us have fallen lately (FAULTS 323).
    internal static bool WithoutHealer(List<BotContext> members, IEnumerable<Vec4> fell, Vec4 place)
        => HealerOf(members) is > 0 and var healer && members.First(m => m.Guid == healer) is var one && (one.MapId != place.Map || Dist2(one.Pos.X, one.Pos.Y, place.X, place.Y) > 150f)
           && fell.Any(f => f.Map == place.Map && Dist2(f.X, f.Y, place.X, place.Y) < 400f);

    /// <summary>One who has come to this merchant with us, or nearly, and has not sold yet, or not had the gear seen to where that is due.</summary>
    internal static bool AtCounter(BotContext m, Vec4 shop, bool smith)
    {
        if (!m.NormalRules || m.Dead || m.InCombat || m.MapId != shop.Map || Dist2(m.Pos.X, m.Pos.Y, shop.X, shop.Y) > 100f) return false;   // cb:fold pure judgement, the caller names the outcome
        if (m.Pending != null) return true;   // cb:fold as above
        return m.Step switch
        {
            "grp_vendor_wait" or "grp_vendor_repair" => false,
            "grp_vendor_sell" => smith && m.RepairDueBelow(GroupRepairRequiredBelowDurability),
            _ => true
        };
    }

    /// <summary>The Core has turned the party back on the way to a place, the second time at this level: the quest rests for each of them until they have one more. Party H was turned back
    /// from Freewind Post five times in six hours, once after a quarter of an hour, once after six minutes (main world, Dec 31, 2026, 04:07 to 10:13, FAULTS 325).</summary>
    internal static bool RefusedAgain(List<BotContext> members, Vec4 to, int questId)
    {
        var again = members.Where(m => m.Identity?.CountRefusal(to, inParty: true) == true).ToList();
        if (again.Count * 2 <= members.Count) return false;   // cb:fold pure judgement, the caller names the outcome
        foreach (var m in members) m.Identity?.RestsUntil(questId, m.Level + 1);
        return true;
    }

    internal static void FoundNobody(GroupPlan plan, int who, int prey, DateTime when)
    {
        if (plan.FoundNobodyOf != prey) { plan.FoundNobody.Clear(); plan.FoundNobodyOf = prey; plan.FoundNobodyAgain = default; }   // cb:fold counting only
        if (plan.FoundNobody.TryGetValue(who, out var before) && when > before && when - before < BotIdentity.HuntedOutFor) plan.FoundNobodyAgain = when;   // cb:fold as above
        plan.FoundNobody[who] = when;
    }
    // One who stands aside may simply not see them: more than half of those alive, within a minute. Or one says it twice: the leader looks for the prey, the others
    // only help and report nothing (second world, Dec 31, 2026, 00:10: Briarwhisper four times, the four others never).
    internal static bool AllFindNobody(GroupPlan plan, List<BotContext> members, DateTime now)
    {
        var alive = members.Where(m => !m.Dead).ToList();
        return now - plan.FoundNobodyAgain < TimeSpan.FromSeconds(60) || alive.Count(m => plan.FoundNobody.TryGetValue(m.Guid, out var at) && now - at < TimeSpan.FromSeconds(60)) * 2 > alive.Count;
    }

    private static GroupOrder DriveGroupViaVirtual(
        GroupPlan plan, List<BotContext> members, int anchorGuid, BotContext anchor,
        QuestGraphLoader quests, ZoneSafetyMap safety, QuestPlanner questPlanner, GroupPhase prevPhase)
    {
        var vctx = GetOrCreateVirtual(plan);
        var vsnap = BuildVirtualSnapshot(anchor, members);
        vctx.Sense(vsnap);                                   // Pos/MapId/ZoneId/Level/QuestLog -- exactly what Derive reads
        RefreshVirtualEligibility(vctx, members, quests, plan);    // union exclusions + inject newly-eligible-for-someone content

        // Meat-grinder shelve (round 5): the breaker also removes the quest that kept sending the
        // group into the camp. Synthesized as a normal WaitFailure so the real Recover machinery
        // shelves it — durable, escalating, logged ("shelving [id] (meat_grinder ...)"), expiring —
        // instead of a bespoke side-channel defer. No active quest (deaths during a pure grind
        // window) -> nothing to shelve; the retreat leg alone applies.
        // Most of them found nothing but prey too strong for the party: the party turns to something else.
        foreach (var m in members)
            if (m.Failure is { CommandType: "GRIND" or "MOVE_TO", Reason: "too_strong" } && !(m.Box != null && QuestPlanner.OpensNow(m.GroupOrder)))
            {
                CircuitTrace.Hit(m.Guid, "group: prey too strong, objective dropped");
                m.Failure = null;
                m.LastGroupOrder = GroupOrder.None;
                if (vctx.Quest?.Active == null) continue;   // cb:fold nothing to shelve, the probe above names the member
                if (vctx.NormalRules && !TooStrongForAll(plan, members, m.Guid, vctx.Quest.Active.QuestId, DateTime.UtcNow))
                {
                    CircuitTrace.Hit(m.Guid, "group: one finds the prey too strong, the others go on", vctx.Quest.Active.QuestId);
                    continue;
                }
                vctx.Pending = null;
                vctx.Failure = new WaitFailure { CommandType = "GRIND", Reason = "too_strong", Utc = DateTime.UtcNow };
            }

        // More than half of us find nobody left of the prey: hunted out, on to the next place where it lives (FAULTS 320).
        if (vctx.NormalRules && vctx.Quest?.Active is { } hunt && vctx.Identity is { } memory
            && members.FirstOrDefault(m => m.Failure is { CommandType: "GRIND", Reason: "no_target", Prey: > 0, Answered: false, Dest: not null }) is { } first
            && (hunt.Node.Objectives.Any(o => o.CreatureEntry == first.Failure!.Prey) || hunt.Node.ItemObjectives.Any(i => i.BestDropSource?.CreatureEntry == first.Failure!.Prey)))
        {
            int prey = first.Failure!.Prey;
            foreach (var m in members)
                if (m.Failure is { CommandType: "GRIND", Reason: "no_target" } none && none.Prey == prey) FoundNobody(plan, m.Guid, prey, none.Utc);   // cb:fold counting only
            if (AllFindNobody(plan, members, DateTime.UtcNow))
            {
                var at = first.Failure!.Dest!.Value;
                plan.FoundNobody.Clear();
                plan.FoundNobodyAgain = default;
                memory.NoteHuntedOut(prey, at.Map, at.X, at.Y, DateTime.UtcNow);
                bool other = questPlanner.AnotherSpot(memory, hunt.Node, vctx.MapId, vctx.Pos.X, vctx.Pos.Y, prey);
                CircuitTrace.Hit(vctx.Guid, other ? "group: hunted out here, on to the next place" : "group: hunted out here and no other place near", prey);
                foreach (var m in members.Where(m => m.Failure is { CommandType: "GRIND", Reason: "no_target" }))
                {
                    if (!other) { m.Failure!.Answered = true; continue; }   // cb:fold the member breaks the freeze as before, the probe above names it
                    m.Failure = null;
                    m.LastGroupOrder = GroupOrder.None;
                }
                if (!other) EmitForce(anchorGuid, prevPhase, prevPhase, $"nobody of {prey} left at ({at.X:F0},{at.Y:F0}) for q=[{hunt.QuestId}], and no other place near", members);
                else
                {
                    EmitForce(anchorGuid, prevPhase, prevPhase, $"nobody of {prey} left at ({at.X:F0},{at.Y:F0}) for q=[{hunt.QuestId}], on to the next place", members);
                    vctx.Pending = null;
                    vctx.SetStep("plan");
                }
            }
        }

        // Nobody to use the thing on where one of them looked: the party's planner names the next place.
        foreach (var m in members)
            if (m.Failure is { } lost && (QuestPlanner.NobodyHere(lost) || QuestPlanner.NotLearnedYet(lost)))
            {
                CircuitTrace.HitNote(m.Guid, "group: nobody there to use it on, or a spell not learned yet", lost.Reason);
                m.Failure = null;
                m.LastGroupOrder = GroupOrder.None;
                if (vctx.Quest?.Active == null || !QuestPlanner.IsErrandStep(vctx.Step)) continue;   // cb:fold the party is elsewhere already
                vctx.Pending = null;
                vctx.Failure = new WaitFailure { CommandType = lost.CommandType, Reason = lost.Reason, Utc = DateTime.UtcNow };
            }

        if (plan.PendingGrinderDefer)
        {
            CircuitTrace.Hit(vctx.Guid, "group: meat-grinder shelve consumed");
            plan.PendingGrinderDefer = false;
            if (vctx.Quest?.Active != null)
            {
                CircuitTrace.Hit(vctx.Guid, "group: active quest shelved via synthetic failure");
                vctx.Pending = null;
                vctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = "meat_grinder", Utc = DateTime.UtcNow };
            }
        }

        // GAP F fix (2026-07-02): consume the virtual grind-lock. When the virtual bot's own Derive hit
        // a deferral-driven batch exhaust on a PRIOR tick, it stamped GrindLockUntil on the virtual
        // identity and returned Block -- but nothing read that clock (only real members read their OWN
        // GrindLockUntil in GoalSelector), so it was set-then-ignored: the group fell to solo grind AND
        // re-ran the entire virtual Derive (batch build / gather / exhaust) every tick just to land on
        // Block again -- the quest-grind oscillation this lock exists to prevent, now at the group level.
        // While the lock is active, short-circuit BEFORE PlanNext: skip the expensive re-derive for the
        // window. The union-workability guard that PREVENTS a wrongful lock still runs where it matters:
        // it's inside the virtual Derive that SETS the lock (WorkableInLog reads the union QuestLog), so
        // the lock never gets stamped while any member has workable in-log content in the first place --
        // this consumer only honors a lock that guard already permitted.
        //
        // 2026-07-04 (Axiom 1): the lock window IS now the "grind together" form this comment once
        // deferred -- the old wire fear conflated the WAITed SET_TASK shape (where kill_count=0
        // insta-completes the WAIT) with the no-WAIT Dispatch shape solo GrindPlanner has shipped daily
        // (394 entry=0 grinds in the 2026-07-04 Server.log tail alone). The prior alternative -- holding
        // the LATCHED single mob at its verbatim spawn coordinate -- camped group B on Garrick's empty
        // one-spawn hill all night: zero XP, so the weakest-ding release below could never fire and the
        // level-keyed defers could never expire (the four-lock deadlock in the shakedown, D3/D4).
        // ── Fix 4 (2026-07-04): the exhaust escape ladder. Evaluated ONCE per lock, on the tick a
        // fresh lock is first observed (GrindLockWeakestLevel still unstamped). Fingerprint the
        // deferred set; an identical set to the previous lock means the 20-minute window changed
        // nothing — the amnesiac clockwork that ran 30+ identical cycles on 2026-07-04. Escalate:
        // cycle 2 force-expires TIME defers; cycle 3 also LEVEL defers (their stamping condition is
        // a straight-line danger read from a position the group has since left — stale by
        // definition, and their release key (the weakest leveling) is exactly what a bad lock
        // prevents); cycle 4+ additionally widens the injection radius so acquisition can reach the
        // next hub. Any expiry also DROPS the lock so the re-derive happens NOW, not in 20 minutes.
        if (vctx.Identity?.GrindLockUntil is DateTime vglLadder && DateTime.UtcNow < vglLadder
            && plan.GrindLockWeakestLevel == 0)
        {
            CircuitTrace.Hit(vctx.Guid, "group: fresh grind-lock, exhaust ladder check");
            // Dec 28, 2026: party H spent eighty minutes in its starting valley, twenty at a time, because only the fourth lock in
            // a row made it look farther than 300 yards. Under normal rules it looks once before it settles down.
            if (!plan.WideReach && members.All(m => m.NormalRules))
            {
                CircuitTrace.Hit(vctx.Guid, "group: nothing near, looking as far as the next village");
                plan.WideReach = true;
                vctx.Identity.GrindLockUntil = null;
                vctx.Quest ??= new QuestScratch();
                RefreshVirtualEligibility(vctx, members, quests, plan);
                EmitForce(anchorGuid, prevPhase, prevPhase, $"nothing left within {GroupInjectRadiusYards:F0}yd -> looking {GroupInjectRadiusWideYards:F0}yd: [{string.Join(",", vctx.Quest.Batch.Select(b => b.QuestId))}]", members);
            }
            else
            {
                plan.WideReach = false;
                var now = DateTime.UtcNow;
                plan.HubsTried.RemoveAll(h => now > h.Until);
                if (members.All(m => m.NormalRules) && quests.IsLoaded
                    && NextHub(OpenQuests(members, vctx.Identity, quests, anchor.MapId), new Vec4(vctx.Pos.X, vctx.Pos.Y, vctx.Pos.Z, anchor.MapId), members.Count, vctx.Level, plan.HubsTried.Select(h => h.At).ToList()) is { } hub)
                {
                    CircuitTrace.Hit(vctx.Guid, "group: nothing left here, on to the place with the most work for us", hub.Quests);
                    plan.Hub = (hub.At, now + HubTrip);
                    plan.HubsTried.Add((hub.At, now + TimeSpan.FromHours(2)));
                    vctx.Identity.GrindLockUntil = null;
                    vctx.Quest ??= new QuestScratch();
                    RefreshVirtualEligibility(vctx, members, quests, plan);
                    EmitForce(anchorGuid, prevPhase, prevPhase, $"nothing left within {GroupInjectRadiusWideYards:F0}yd -> on to ({hub.At.X:F0},{hub.At.Y:F0}), {hub.Quests} quests, {hub.Xp:F0} xp, {hub.Yards:F0}yd: [{string.Join(",", vctx.Quest.Batch.Select(b => b.QuestId))}]", members);
                }
            }
        }

        if (vctx.Identity?.GrindLockUntil is DateTime stillLocked && DateTime.UtcNow < stillLocked && plan.GrindLockWeakestLevel == 0)
        {
            string fp = string.Join(",", vctx.Identity.DeferredQuestIds.Keys.OrderBy(k => k));
            if (fp.Length > 0 && fp == plan.LastExhaustSet)
            {
                CircuitTrace.Hit(vctx.Guid, "group: exhaust set unchanged, cycle repeats", plan.ExhaustCycles + 1);
                plan.ExhaustCycles++;
            }
            else
            {
                CircuitTrace.Hit(vctx.Guid, "group: fresh exhaust set, ladder reset");
                plan.ExhaustCycles = 1; plan.LastExhaustSet = fp;
            }

            if (plan.ExhaustCycles >= 2)
            {
                CircuitTrace.Hit(vctx.Guid, "group: exhaust ladder escalates", plan.ExhaustCycles);
                bool expireLevel = plan.ExhaustCycles >= 3;
                int cleared = ForceExpireDeferrals(vctx, members, expireLevel);
                string widened = plan.ExhaustCycles >= 4 ? " + widened pick radius" : "";
                if (cleared > 0)
                {
                    CircuitTrace.Hit(vctx.Guid, "group: defers force-expired, re-derive now", cleared);
                    vctx.Identity.GrindLockUntil = null;   // re-derive NOW with the defers cleared
                    EmitForce(anchorGuid, prevPhase, prevPhase,
                        $"exhaust cycle={plan.ExhaustCycles} unchanged set=[{fp}] -> force-expired {cleared} defer(s){(expireLevel ? " incl level-gated" : "")}{widened} -- re-deriving now", members);
                }
                else
                {
                    CircuitTrace.Hit(vctx.Guid, "group: nothing expirable on ladder");
                    EmitForce(anchorGuid, prevPhase, prevPhase,
                        $"exhaust cycle={plan.ExhaustCycles} unchanged set=[{fp}] -> nothing expirable{widened}", members);
                }
            }
        }

        if (vctx.Identity?.GrindLockUntil is DateTime vgl && DateTime.UtcNow < vgl)
        {
            CircuitTrace.Hit(vctx.Guid, "group: virtual grind-lock active");
            // BREAK THE LOCK ON A WEAKEST LEVEL-UP (2026-07-03): a path_unsafe grind-lock waits ONLY on the
            // weakest member's level -- the shelved quests are LEVEL-deferred (requiredLevel = danger -
            // margin), and RefreshVirtualEligibility above has already pruned any the current weakest clears.
            // So a weakest-member ding is exactly the signal the block has (or may have) lifted. If the
            // weakest has risen since this lock began, DROP the lock and fall through to the real Derive to
            // re-decide -- it re-checks path safety at the new level and either resumes the now-safe quest or
            // simply re-locks. Without this the group burned the whole fixed window (~13 min live) after the
            // block had already cleared. (Solo grind-lock deliberately does NOT clear on level-up -- "earn the
            // hour of XP" -- but that's the genuinely-nothing-to-do case; a GROUP path_unsafe lock is gated on
            // a level a ding resolves, a different animal.)
            if (plan.GrindLockWeakestLevel != 0 && vctx.Level > plan.GrindLockWeakestLevel)
            {
                CircuitTrace.Hit(vctx.Guid, "group: weakest dinged, lock dropped", vctx.Level);
                vctx.Identity.GrindLockUntil = null;
                plan.GrindLockWeakestLevel = 0;
                // fall through -- the Pending resolve + PlanNext below re-derive at the new weakest level.
            }
            else
            {
                CircuitTrace.Hit(vctx.Guid, "group: lock holds, grind-together window");
                if (plan.GrindLockWeakestLevel == 0)
                {
                    CircuitTrace.Hit(vctx.Guid, "group: lock stamps weakest level", vctx.Level);
                    plan.GrindLockWeakestLevel = vctx.Level;   // stamp the weakest level this lock began at
                }

                // NEVER solo-grind in a group (Nico, 2026-07-03) — and NEVER latch a single mob for
                // the window (Nico, 2026-07-04 / Axiom 1: the old latched hold camped Garrick's empty
                // one-spawn hill all night — zero XP, so the weakest-ding release could never fire).
                // The lock window is now a real GroupGrind: everyone clumps at the memoized point and
                // grinds nearby level-appropriate mobs (entry=0, C++ scan), focus-fire on. XP flows,
                // the weakest actually levels, and both release keys (the ding above, the wall clock)
                // become reachable.
                var lockPoint = HuntingPlace(plan, members, anchor, safety);
                Emit(anchorGuid, prevPhase, GroupPhase.GroupGrind,
                    $"virtual: grind-lock {(int)Math.Ceiling((vgl - DateTime.UtcNow).TotalMinutes)}m -> grind together @({lockPoint.X:F0},{lockPoint.Y:F0})", members);
                plan.SetPhase(GroupPhase.GroupGrind);
                return GroupOrder.GrindAt(anchorGuid, lockPoint);
            }
        }
        else
        {
            CircuitTrace.Hit(vctx.Guid, "group: no grind-lock, weakest capture reset");
            plan.GrindLockWeakestLevel = 0;   // no lock active -> reset so the next lock captures fresh
        }

        // Resolve any in-flight virtual WAIT against REAL group state first. Still outstanding AND
        // within its deadline -> re-stamp the SAME order (idempotent; real members' own
        // LastGroupOrder change-guard no-ops on an unchanged stamp) and stop here without asking
        // Derive for a fresh decision this tick.
        //
        // Fix 1 (2026-07-04): the deadline check MUST run on the UNRESOLVED path. The old shape
        // returned early on "still owed" and only checked Expired after a successful resolve — but
        // every successful resolve already nulls Pending inside the resolver, so the "universal
        // deadline backstop" was unreachable under every input. Consequence: a WAIT whose union
        // gate is UNSATISFIABLE (5624's kill-a-friendly objective; a single-drop item with a
        // detached holder) was IMMORTAL, and while it stood, PlanNext never ran again — no
        // re-derive, no defer expiry, no exhaust, no turn-ins of OTHER quests. Group A froze
        // behind exactly this for 10+ hours on 2026-07-04. Now: resolve wins if it can; an
        // unresolved-but-expired WAIT becomes a deadline Failure the real Recover shelves
        // (DeferAcceptedQuest — durable, carried); only an unresolved, unexpired WAIT re-stamps.
        if (anchor.NormalRules && plan.ClockStoodStill(vctx.Pending, DateTime.UtcNow) is { Ticks: > 0 } stood)
        {
            CircuitTrace.Hit(vctx.Guid, "group: the clock of the leg stood still meanwhile (seconds)", (int)stood.TotalSeconds);
            // Trainers and merchants have led us elsewhere, and there stands somebody with work for us: planned anew, not on to where we were going before (FAULTS 316).
            if (stood.TotalSeconds > 60 && vctx.Pending is { CommandType: "MOVE_TO", IsObjectiveGrind: false } && vctx.Quest is { } list && list.Batch.FirstOrDefault(b => !b.Accepted && !b.Failed
                    && b != list.Active && b.Node.Giver is { } g && g.Map == vctx.MapId && Dist2(vctx.Pos.X, vctx.Pos.Y, g.X, g.Y) <= QuestPlanner.LocalYards(b.Node, true)) is { } offered)
            {
                CircuitTrace.Hit(vctx.Guid, "group: a giver right here, the trip waits", offered.QuestId);
                EmitForce(anchorGuid, prevPhase, prevPhase, $"q=[{offered.QuestId}] is given right here, planned anew", members);
                vctx.Pending = null;
                vctx.SetStep("plan");
            }
            else if (stood.TotalSeconds > 60) EmitForce(anchorGuid, prevPhase, prevPhase, $"back to the leg, its clock stood still for {stood.TotalSeconds:F0} s", members);
        }
        if (vctx.Pending != null && !TryResolveVirtualWait(
                plan, vctx, members, quests, anchorGuid, prevPhase))
        {
            CircuitTrace.Hit(vctx.Guid, "group: virtual WAIT unresolved");
            if (vctx.Pending is { IsObjectiveGrind: true } leg && vctx.Quest?.Active is { } work
                && plan.GainLetsItGoOn(leg, Haul(members, work.QuestId), DateTime.UtcNow))
                CircuitTrace.Hit(vctx.Guid, "group: the party gains, its objective goes on", work.QuestId);   // cb:fold clock moved, the probe names the quest
            // Over the sea or behind the mountains: two of them looked for the whole road and there is none. An hour in the mountains of Dun Morogh on
            // the way to a priest in Stormwind (Dec 28, 2026, 16:50 to 17:26, FAULTS 146). Recover puts the errand aside like a loner's.
            if (anchor.NormalRules && vctx.Pending is { CommandType: "MOVE_TO" } && plan.LastVirtualCommand is { } far
                && TryExtractCoords(far, out float fx, out float fy, out _, out _, out _, out _, out _, out _) && NoWayThere(members, fx, fy, DateTime.UtcNow) is { } why)
            {
                CircuitTrace.HitNote(vctx.Guid, "group: no way there on foot, the trip is given up", why);
                EmitForce(anchorGuid, prevPhase, prevPhase, $"{why} to ({fx:F0},{fy:F0}) on foot, the trip is given up", members);
                bool shut = why == "no_way" && members.Any(m => m.ShutPlace is { } s && Dist2(s.X, s.Y, fx, fy) < 40f);
                foreach (var m in members) m.NoWayTo = m.DeadlyWayTo = m.DeadlyPlace = m.ShutPlace = null;
                if (why == "too_strong" && vctx.Quest?.Active is { } barred && RefusedAgain(members, new Vec4(fx, fy, 0, anchor.MapId), barred.QuestId))
                {
                    CircuitTrace.Hit(vctx.Guid, "group: the way there refused again, rests until the next level", barred.QuestId);
                    EmitForce(anchorGuid, prevPhase, prevPhase, $"was refused the way to ({fx:F0},{fy:F0}) again, [{barred.QuestId}] rests until everybody has a level more", members);
                }
                vctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = why, Utc = DateTime.UtcNow, Shut = shut, Dest = shut ? new Vec4(fx, fy, 0, anchor.MapId) : null };
                vctx.Pending = null;
            }
            // The way to the place of an objective is a trip too: five swam to the Echo Isles, came nearer all the time and were called off after four
            // minutes (main world, Dec 29, 2026, 03:06 to 03:10, FAULTS 192).
            if (anchor.NormalRules && vctx.Pending is { CommandType: "MOVE_TO" } trip && plan.LastVirtualCommand is { } where
                && TryExtractCoords(where, out float gx, out float gy, out _, out _, out _, out _, out _, out _)
                && plan.NearerLetsItGoOn(trip, members.Max(m => Dist2(m.Pos.X, m.Pos.Y, gx, gy)), DateTime.UtcNow, RoadOfTheLast(members, gx, gy, DateTime.UtcNow)))
            {
                CircuitTrace.Hit(vctx.Guid, "group: the party comes nearer, the trip goes on", (int)plan.NearestYards);
                EmitForce(anchorGuid, prevPhase, prevPhase, $"nearer than ever ({plan.NearestYards:F0} yd{(plan.NearestRoad >= 0 ? $", {plan.NearestRoad:F0} of road" : "")}), the trip goes on", members);
            }
            if (anchor.NormalRules && vctx.Pending is { CommandType: "QUEST_INTERACT" } ask && vctx.Quest?.Active is { } errand
                && (vctx.Step == "turnin" ? errand.Node.TurnIn ?? errand.Node.Giver : errand.Node.Giver) is { } walker
                && UntilMet(members, walker, DateTime.UtcNow) is { } met && met > ask.DeadlineUtc)
            {
                CircuitTrace.Hit(vctx.Guid, "group: the quest giver walks a round, time to go after them", walker.NpcEntry);
                ask.DeadlineUtc = met;
            }
            if (anchor.NormalRules && vctx.Step == "turnin" && vctx.Pending is { CommandType: "QUEST_INTERACT", QuestId: int due, Expired: true } nearlyDone && vctx.Quest?.Active?.Node is { } dueNode
                && (dueNode.TurnIn ?? dueNode.Giver) is { } desk && LateOne(members, due, dueNode, desk, nearlyDone.SentUtc, DateTime.UtcNow) is { } slow)
            {
                CircuitTrace.Hit(slow.Guid, "group: one of us is on the way to the hand-in, the others wait", due);
                nearlyDone.DeadlineUtc = DateTime.UtcNow.AddSeconds(5);
            }
            if (vctx.Pending == null)
            {
                CircuitTrace.Hit(vctx.Guid, "group: on to the next errand");   // cb:fold falls through to PlanNext, as below
            }
            else if (vctx.Pending is { Expired: true })
            {
                CircuitTrace.Hit(vctx.Guid, "group: virtual WAIT deadline expired -> shelve");
                vctx.Failure ??= new WaitFailure { CommandType = vctx.Pending.CommandType, Reason = "deadline", Utc = DateTime.UtcNow };
                vctx.Pending = null;
                EmitForce(anchorGuid, prevPhase, prevPhase,
                    $"virtual: WAIT {vctx.Failure.CommandType} deadline (union gate never satisfied) -> Recover shelves it", members);
                // fall through to PlanNext — Recover consumes the Failure this same tick.
            }
            else
            {
                CircuitTrace.Hit(vctx.Guid, "group: virtual WAIT outstanding, re-stamp order");
                return BuildGroupOrderFromVirtual(plan, vctx, anchor, anchorGuid, members, safety, prevPhase);
            }
        }

        // Between two legs: a quest some of us carry and others here lack is taken by those first, or the party does it twice.
        if (anchor.NormalRules && GiverForTheLate(plan, anchor, members, quests, DateTime.UtcNow) is { } late
            && PathSafeForWeakest(members, anchor, late, safety))
        {
            CircuitTrace.Hit(anchorGuid, "group: back to the giver for those who lack the quest", plan.Late.QuestId);
            var phase = AllWithinReach(members, late, ArrivalReachYards) ? GroupPhase.Accept : GroupPhase.TravelToGiver;
            Emit(anchorGuid, prevPhase, phase, $"some of us lack q=[{plan.Late.QuestId}] -> giver={late.NpcEntry}", members);
            return ToNpc(plan, phase, anchorGuid, late);
        }

        var step = questPlanner.PlanNext(vctx, vsnap);
        if (anchor.NormalRules && step is StepResult.Issue { Command: { Type: "MOVE_TO" } longTrip } && vctx.Step != "to_giver" && LooksAround(plan, vctx, members, quests, longTrip, anchorGuid, prevPhase))
            step = questPlanner.PlanNext(vctx, vsnap);   // cb:fold probed inside

        switch (step)
        {
            case StepResult.Issue issue:
                CircuitTrace.HitNote(vctx.Guid, "group: virtual issues command, WAIT armed", issue.Command.Type);
                ArmVirtualPending(plan, vctx, issue.Command, issue.ExpectedEvent, issue.Deadline);
                break;
            case StepResult.Blocked:
            case StepResult.Done:
                CircuitTrace.Hit(vctx.Guid, "group: no shared quest -> grind together");
                // No workable SHARED quest this tick -> the group stays TOGETHER (Nico, 2026-07-03: a
                // group NEVER splits to solo-grind) and, per Axiom 1 (2026-07-04), it GRINDS — nearby
                // level-appropriate mobs at the clump point, never a latched single mob and never an
                // idle clump. When a union quest becomes workable again (a defer expires, the weakest
                // levels, the Fix-4 ladder force-expires), the next tick re-derives it.
                var idlePoint = HuntingPlace(plan, members, anchor, safety);
                Emit(anchorGuid, prevPhase, GroupPhase.GroupGrind, $"virtual: no shared quest -> grind together @({idlePoint.X:F0},{idlePoint.Y:F0})", members);
                plan.SetPhase(GroupPhase.GroupGrind);
                return GroupOrder.GrindAt(anchorGuid, idlePoint);
                // Dispatch (fire-and-forget, e.g. ABANDON_QUEST grey-drop) and Continue: nothing to arm;
                // fall through and let BuildGroupOrderFromVirtual read whatever vctx.Step/Quest.Active
                // Derive left behind (a grey-drop mutates the batch/Identity directly, no group translation
                // needed -- open item, see the note at ABANDON_QUEST below).
        }

        return BuildGroupOrderFromVirtual(plan, vctx, anchor, anchorGuid, members, safety, prevPhase);
    }

    /// <summary>The longest road one of them still has before it, -1 = one far off has told nothing.</summary>
    internal static float RoadOfTheLast(IReadOnlyList<BotContext> members, float x, float y, DateTime now)
    {
        float most = -1;
        foreach (var m in members)
        {
            float straight = Dist2(m.Pos.X, m.Pos.Y, x, y);
            if ((m.RoadTo(x, y, now) ?? (straight < 150f ? straight : (float?)null)) is not { } left) return -1;   // cb:fold as the crow flies then
            most = Math.Max(most, left);
        }
        return most;
    }

    /// <summary>Two of them say that there is no way, or only a deadly one: the reason, as a loner's planner knows it. A party stood eight minutes before
    /// a road with a lion of 23 on it and asked again every second (second world, Dec 28, 2026, FAULTS 148).</summary>
    internal static string? NoWayThere(IReadOnlyList<BotContext> members, float x, float y, DateTime now)
    {
        bool Said((float X, float Y, DateTime Utc)? word) => word is { } n && now - n.Utc < TimeSpan.FromMinutes(5) && Dist2(n.X, n.Y, x, y) < 40f;
        return members.Count(m => Said(m.NoWayTo)) >= 2 ? "no_way" : members.Count(m => Said(m.DeadlyWayTo)) < 2 ? null
            : members.Any(m => Said(m.DeadlyPlace)) ? "too_strong_there" : "too_strong";
    }

    // The party's dungeon: DungeonDriver decides, here it is counted, said and stamped.
    private static GroupOrder DriveDungeon(GroupPlan plan, DungeonVisit v, List<BotContext> members, BotContext tank, GroupPhase prevPhase)
    {
        foreach (var m in members)
            if (!m.Dead) v.Down.Remove(m.Guid);   // cb:fold up again
            else if (v.Down.Add(m.Guid))
            {
                CircuitTrace.Hit(m.Guid, "group: death in a dungeon", ++v.Deaths);
                if (v.Down.Count == members.Count) v.Wipes++;
                EmitForce(tank.Guid, prevPhase, GroupPhase.Dungeon, $"{v.Entry.Name}: {m.Name} died, {v.Deaths} deaths, {v.Wipes} wipes", members);
            }
        foreach (var m in members)
            while (m.DungeonKills.TryDequeue(out int entry))   // cb:fold the rank and file; a boss probes
                if (m.MapId == v.Entry.Map && DungeonDriver.Killed(v, entry))
                {
                    CircuitTrace.Hit(m.Guid, "group: a boss of the dungeon is dead", entry);
                    EmitForce(tank.Guid, prevPhase, GroupPhase.Dungeon, $"{v.Entry.Name}: boss {entry} is dead, next {Math.Min(v.Next + 1, v.Bosses.Count)} of {v.Bosses.Count}", members);
                }
        if (tank.DungeonReport is { } report)
        {
            tank.DungeonReport = null;
            DungeonDriver.Report(v, report, tank.MapId, DateTime.UtcNow);
            if (!report.StartsWith("phase=moved")) EmitForce(tank.Guid, prevPhase, GroupPhase.Dungeon, $"{v.Entry.Name}: {report}", members);
        }
        if (v.Over != null && !v.Told)
        {
            v.Told = true;
            CircuitTrace.HitNote(tank.Guid, "group: the dungeon visit is over", v.Over);
            EmitForce(tank.Guid, prevPhase, GroupPhase.Dungeon, $"{v.Entry.Name} {v.Over}: {(DateTime.UtcNow - v.StartedUtc).TotalMinutes:F0} min, {v.Pulls} pulls, {v.Deaths} deaths, {v.Wipes} wipes{(v.Unknown ? ", its beginning is not known" : "")}", members);
        }
        if (DungeonDriver.Finished(v, members))
        {
            CircuitTrace.Hit(tank.Guid, "group: out of the dungeon", v.Entry.Map);
            EmitForce(tank.Guid, prevPhase, GroupPhase.Dungeon, $"{v.Entry.Name}: everybody is out", members);
            plan.Dungeon = null;
        }
        var (stage, at, why) = DungeonDriver.Decide(v, members);
        CircuitTrace.HitNote(tank.Guid, "group: dungeon stage", stage.ToString());
        // Their walk leads to the door itself; whoever has come far enough waits for the others.
        if (stage == DungeonStage.Meet)
            foreach (var m in members)
                if (DungeonDriver.InYard(m, v.Door) && m.Step == "dgn_to_door" && m.Pending is { } walk && m.TryClearPending(walk))
                    m.LastGroupOrder = GroupOrder.None;
        Emit(tank.Guid, prevPhase, GroupPhase.Dungeon, $"{v.Entry.Name} {stage}: {why}", members);
        plan.SetPhase(GroupPhase.Dungeon);
        return GroupOrder.Dungeon(tank.Guid, stage, at, stage == DungeonStage.Out ? v.Door.Map : v.Entry.Map);
    }

    // Lazily create the persistent virtual member. Deliberately NOT reset by anything in this file --
    // its accrued state (deferrals, overflow-grind attempts, the in-flight leg) is exactly as durable
    // as a real bot's own BotIdentity/QuestScratch.
    private static BotContext GetOrCreateVirtual(GroupPlan plan)
    {
        if (plan.Virtual == null)
        {
            CircuitTrace.Hit(-1, "group: virtual member created");   // -1 IS the virtual bot's guid
            var vctx = new BotContext { Guid = -1, Name = "<virtual>" };
            vctx.Identity = new BotIdentity { Guid = -1, Name = "<virtual>", GroupId = 0 };   // a party is not alone: elites (133), things in chests (154)
            plan.Virtual = vctx;
            // GroupOrder is left at its default None forever -- that is what routes
            // QuestPlanner.PlanNext through the solo path instead of back into DriveGroup.
        }
        return plan.Virtual;
    }

    // Sensory snapshot for the virtual bot: Pos = anchor (the group's reference point, same as every
    // other reach/safety gate in this file already uses), Level = WEAKEST present member (so
    // grey/red/reach checks protect the low member, matching PathSafeForWeakest's existing bias),
    // QuestLog = union of every present member's own log (a quest is "in the log" if ANY holder has
    // it; per-slot MobCounts/ItemCounts = MIN across holders, Status = COMPLETE only if EVERY holder is
    // COMPLETE -- the UNION OF NEEDS: the group is only as done as its least-progressed owing member, so
    // Derive never advances turn-in ahead of anyone). Health/mana always full and
    // never dead -- the virtual bot itself is never the reason a leg stalls; real member health is
    // MaintenancePlanner's job via the normal AnyRecovering peel above.
    private static BotStateSnapshot BuildVirtualSnapshot(BotContext anchor, List<BotContext> members)
    {
        var merged = new Dictionary<int, QuestLogEntry>();
        foreach (var m in members)
        {
            foreach (var kv in m.QuestLog)
            {
                if (!merged.TryGetValue(kv.Key, out var e))
                {
                    CircuitTrace.Hit(m.Guid, "group: quest first seen in union log");
                    merged[kv.Key] = new QuestLogEntry
                    {
                        Status = kv.Value.Status,
                        MobCounts = (int[])kv.Value.MobCounts.Clone(),
                        ItemCounts = (int[])kv.Value.ItemCounts.Clone()
                    };
                }
                else
                {
                    CircuitTrace.Hit(m.Guid, "group: union takes min slot counts");
                    // UNION OF NEEDS (2026-07-03): per-slot progress is the MINIMUM across holders --
                    // the group's objective is only as done as its LEAST-progressed owing member. MAX
                    // (the old read) let the FASTEST looter's count stand in for the whole group, so Derive
                    // advanced to turn-in the moment ONE member finished and stranded the rest (the
                    // premature-advance / "group moved on before everyone collected" bug). Status is
                    // recomputed as an all-holders-complete union in the post-pass below.
                    for (int i = 0; i < 4 && i < e.MobCounts.Length && i < kv.Value.MobCounts.Length; i++)
                        e.MobCounts[i] = Math.Min(e.MobCounts[i], kv.Value.MobCounts[i]);
                    for (int i = 0; i < 4 && i < e.ItemCounts.Length && i < kv.Value.ItemCounts.Length; i++)
                        e.ItemCounts[i] = Math.Min(e.ItemCounts[i], kv.Value.ItemCounts[i]);
                }
            }
        }
        // Status merge = UNION OF NEEDS (2026-07-03): the group's quest reads COMPLETE only when EVERY
        // holder reads COMPLETE. A single holder still INCOMPLETE keeps the merged status INCOMPLETE, so
        // the virtual bot's Derive keeps the quest in-work and never advances to turn-in ahead of the
        // slowest owing member. Status-level companion to the per-slot MIN counts above. (The old rule --
        // COMPLETE if ANY holder complete -- was the OR that stranded slow members.)
        foreach (var kv in merged)
        {
            bool allComplete = true;
            foreach (var m in members)
                if (m.QuestLog.TryGetValue(kv.Key, out var he) && he.Status != QuestStatusComplete)
                {
                    CircuitTrace.Hit(m.Guid, "group: holder incomplete, union status stays incomplete");
                    allComplete = false;
                    break;
                }
            kv.Value.Status = allComplete ? QuestStatusComplete : QuestStatusIncomplete;
        }

        int weakestLevel = members.Min(m => m.Level);
        return new BotStateSnapshot
        {
            Health = 100,
            MaxHealth = 100,
            Mana = 100,
            MaxMana = 100,
            Level = weakestLevel,
            MapId = anchor.MapId,
            ZoneId = anchor.ZoneId,
            X = anchor.Pos.X,
            Y = anchor.Pos.Y,
            Z = anchor.Pos.Z,
            InCombat = false,
            IsDead = false,
            FreeSlots = (uint)Math.Max(0, members.Min(m => QuestLogCap - m.QuestLog.Count)),
            TotalSlots = (uint)QuestLogCap,
            QuestLog = merged,
            NormalRules = members.All(m => m.NormalRules),   // the party's planner knows places to reach and things to use
            StateUtc = DateTime.UtcNow
        };
    }

    // Dec 28, 2026: a quest that one member has handed in while others still carry it is not done for the party.
    // It counted as done for everybody, and three of five kept their first quest unfinished for two hours.
    internal static void KeepWhatOthersStillCarry(HashSet<int> done, IEnumerable<BotContext> members)
    {
        foreach (var m in members)
            foreach (var qid in m.QuestLog.Keys)
                if (m.Identity is { } id && !id.CompletedQuestIds.Contains(qid) && done.Remove(qid))
                    CircuitTrace.Hit(m.Guid, "group: still owed here, not done for the party", qid);
    }

    // A party looked 300 yards around it, then 1,500, and hunted for twenty minutes at a time where it stood. Party H (24) had nothing left in the southern Barrens; Ashenvale had fourteen
    // quests open for it, 27,200 experience for each of the five (main world, Dec 31, 2026, 14:11, FAULTS 340). The twenty who go alone never had such a limit.
    internal const float HubYards = 400f;
    private static readonly TimeSpan HubTrip = TimeSpan.FromMinutes(75);
    private const float HubMinutesPerQuest = 8f;

    /// <summary>What is open to us on this continent and to be done on it, and how many of us may take it.</summary>
    private static List<(QuestNode Node, int Takers)> OpenQuests(List<BotContext> members, BotIdentity? party, QuestGraphLoader quests, int map)
    {
        var open = new Dictionary<int, (QuestNode Node, int Takers)>();
        foreach (var m in members)
        {
            if (m.Identity is not { } id) continue;   // cb:fold nothing known of that one yet
            foreach (var n in quests.GetAvailableQuests(QuestGraphLoader.RaceToBitmask(id.Race), QuestGraphLoader.ClassToBitmask(id.ClassId), id.Level, id.CompletedQuestIds, new HashSet<int>(m.QuestLog.Keys), at: id.At))
                if (n.ClassMask == 0 && n.Giver is { } g && g.Map == map && QuestPlanner.IsPickable(n, id) && party?.DeferredQuestIds.ContainsKey(n.QuestId) != true && party?.AbandonedGreyQuestIds.Contains(n.QuestId) != true
                    && n.Objectives.All(o => o.GrindMap == map) && n.ItemObjectives.All(i => i.BestDropSource is not { } s || s.GrindMap == map))
                    open[n.QuestId] = (n, open.TryGetValue(n.QuestId, out var known) ? known.Takers + 1 : 1);   // cb:fold one of many
        }
        return open.Values.ToList();
    }

    /// <summary>The place with the most experience for the time: the walk there and some minutes for each quest. At least three quests which most of us may take.</summary>
    internal static (Vec4 At, int Quests, float Xp, float Yards)? NextHub(IReadOnlyList<(QuestNode Node, int Takers)> open, Vec4 from, int members, int level, IReadOnlyList<Vec4> tried)
    {
        (Vec4 At, int Quests, float Xp, float Yards)? best = null;
        float most = 0;
        var fit = open.Where(o => o.Takers * 2 > members && o.Node.QuestLevel <= level + 2 && o.Node.Giver != null).ToList();
        foreach (var (node, _) in fit)
        {
            var g = node.Giver!;
            if (Dist2(from.X, from.Y, g.X, g.Y) <= GroupInjectRadiusWideYards) continue;   // cb:fold looked at already, with nothing for us
            if (tried.Any(t => t.Map == g.Map && Dist2(t.X, t.Y, g.X, g.Y) <= HubYards)) continue;   // cb:fold been there, or on the way
            var here = fit.Where(o => Dist2(o.Node.Giver!.X, o.Node.Giver.Y, g.X, g.Y) <= HubYards).ToList();
            if (here.Count < 3) continue;   // cb:fold not worth a journey
            float xp = here.Sum(o => o.Node.XpAt(level) * o.Takers / members), yards = Dist2(from.X, from.Y, g.X, g.Y);
            float worth = xp / (yards * 1.3f / 7f / 60f + here.Count * HubMinutesPerQuest);
            if (worth <= most) continue;   // cb:fold the better one stays
            most = worth;
            best = (new Vec4(g.X, g.Y, g.Z, g.Map), here.Count, xp, yards);
        }
        return best;
    }

    // Before a long trip: is there work here, or on this side of the goal? As long as anything was left in the log the party looked no farther than 300 yards. Party H flew 5,300 yards from Stonetalon
    // for one quest of 1,500 experience in the Barrens; five quests (9,150) were open where it stood, fourteen (27,200) next door in Ashenvale (main world, Dec 31, 2026, 17:52, FAULTS 350).
    // Of 958 goals the parties chose in three days 443 lay more than 1,500 yards away.
    internal static bool LooksAround(GroupPlan plan, BotContext vctx, List<BotContext> members, QuestGraphLoader quests, BridgeCommand trip, int anchorGuid, GroupPhase prevPhase)
    {
        var now = DateTime.UtcNow;
        var here = new Vec4(vctx.Pos.X, vctx.Pos.Y, vctx.Pos.Z, vctx.MapId);
        if (vctx.MapId > 1 || vctx.Identity == null || vctx.Quest is not { } work || !quests.IsLoaded || !TryExtractCoords(trip, out float x, out float y, out _, out _, out _, out _, out _, out _)) return false;   // cb:fold no trip over land
        float yards = Dist2(here.X, here.Y, x, y);
        if (yards <= GroupInjectRadiusWideYards || !plan.MayLookAround(here, now)) return false;   // cb:fold a short way, or looked at already
        int Fresh() => work.Batch.Count(b => !b.Accepted && !b.Failed);
        int before = Fresh();
        bool wide = plan.WideReach;
        plan.WideReach = true;
        RefreshVirtualEligibility(vctx, members, quests, plan);
        plan.WideReach = wide;
        string what = $"{Fresh() - before} more within {GroupInjectRadiusWideYards:F0}yd";
        if (Fresh() == before)
        {
            plan.HubsTried.RemoveAll(h => now > h.Until);
            if (NextHub(OpenQuests(members, vctx.Identity, quests, vctx.MapId), here, members.Count, vctx.Level, plan.HubsTried.Select(h => h.At).ToList()) is { } hub && hub.Yards < yards)
            {
                CircuitTrace.Hit(vctx.Guid, "group: more work on this side of the goal", hub.Quests);
                plan.Hub = (hub.At, now + HubTrip);
                plan.HubsTried.Add((hub.At, now + TimeSpan.FromHours(2)));
                RefreshVirtualEligibility(vctx, members, quests, plan);
                what = $"on to ({hub.At.X:F0},{hub.At.Y:F0}), {hub.Quests} quests, {hub.Xp:F0} xp, {hub.Yards:F0}yd";
            }
        }
        bool found = Fresh() > before;
        plan.LookedAround(here, found, now);
        CircuitTrace.Hit(vctx.Guid, found ? "group: work close by, the long trip waits" : "group: nothing else close by, the long trip it is", (int)yards);
        EmitForce(anchorGuid, prevPhase, prevPhase, $"looks around before {yards:F0}yd for q=[{work.Active?.QuestId}]: {(found ? $"{what}: [{string.Join(",", work.Batch.Where(b => !b.Accepted && !b.Failed).Select(b => b.QuestId))}]" : "nothing on this side of it")}", members);
        if (!found) return false;
        work.Active = null;
        vctx.SetStep("plan");
        return true;
    }

    // Union the durable exclusion state ("defer for all") and inject newly-eligible-for-someone
    // content. This is the one place group-specific eligibility logic belongs (§ above).
    private static void RefreshVirtualEligibility(BotContext vctx, List<BotContext> members, QuestGraphLoader quests, GroupPlan plan)
    {
        var vid = vctx.Identity!;
        vid.Level = vctx.Level;
        if (vctx.NormalRules)
        {   // cb:fold where members fell, for FellHere
            vid.Fallen.Clear();
            foreach (var (utc, at) in plan.Fell) vid.Fallen.Add((at.X, at.Y, at.Map, utc));
            vid.Shunned.Clear();
            foreach (var m in members) if (m.Identity is { } known) vid.Shunned.AddRange(known.Shunned);
        }

        foreach (var m in members)
        {
            var id = m.Identity;
            if (id == null) { CircuitTrace.Hit(m.Guid, "group: member identity missing, skip union"); continue; }
            foreach (var qid in id.CompletedQuestIds) vid.CompletedQuestIds.Add(qid);
            foreach (var qid in id.AbandonedGreyQuestIds) vid.AbandonedGreyQuestIds.Add(qid);
            foreach (var kv in id.DeferredQuestIds)
                if (!vid.DeferredQuestIds.TryGetValue(kv.Key, out var known) || kv.Value.ExpiresAt > known.ExpiresAt)
                {
                    CircuitTrace.Hit(m.Guid, "group: member defer unioned group-wide", kv.Key);
                    vid.DeferredQuestIds[kv.Key] = kv.Value;
                }
            foreach (var kv in id.PathBlacklist)
                if (!vid.PathBlacklist.TryGetValue(kv.Key, out var d) || kv.Value > d)
                {
                    CircuitTrace.Hit(m.Guid, "group: member path blacklist unioned");
                    vid.PathBlacklist[kv.Key] = kv.Value;
                }
        }
        KeepWhatOthersStillCarry(vid.CompletedQuestIds, members);
        vid.PruneExpiredDeferrals();
        vid.PrunePathBlacklist();

        // GAP E fix (2026-07-02): the inverse down-union for grey-drops. The virtual bot runs the real
        // solo Derive, whose "0. grey drop" phase calls AbandonGrey on the VIRTUAL identity and returns
        // an ABANDON_QUEST Fire -- but that Fire never reaches the wire for a bodyless virtual bot (it
        // falls through BuildGroupOrderFromVirtual to HoldAtAnchor). So the group's PLANNING correctly
        // stops working the grey quest, but nothing tells real members holding it to drop it -- a member
        // under a GroupOrder isn't running its own solo grey-drop, so it lingers in that member's log.
        // Pushing the virtual grey set back DOWN onto each present member's own AbandonedGreyQuestIds is
        // the exact inverse of the up-union above, and it's all real members need: every solo consult
        // that could re-work the quest (BuildBatch resume, Pickable, WorkableInLog) already excludes its
        // own AbandonedGreyQuestIds, so the quest leaves every member's planning and can't re-enter. This
        // does NOT force an immediate in-game ABANDON_QUEST (that would be option 1, a new GroupOrder
        // phase); it guarantees no member re-works the grey, and each member's next solo-path visit
        // clears it from the C++ log.
        //
        // TIGHTENED (2026-07-02): gate the push on "grey at the GROUP's level" (vctx.Level = the weakest
        // present member, which the virtual bot already plans at). vid.AbandonedGreyQuestIds is a UNION,
        // so it also contains greys a HIGHER member solo-abandoned pre-group that may still be GREEN for a
        // lower member -- pushing those down unconditionally would stamp a quest onto a member for whom
        // it's still workable (over-exclusion). GrayLevel is monotonic in level, so a quest grey at the
        // weakest level is grey for EVERY present member: one check per id at vctx.Level is exact -- it
        // pushes only genuine group-greys (safe for all) and skips the higher-member solo-history entries
        // (which those members already carry in their own set anyway). The grey test is QuestPlanner's own
        // IsQuestGreyForLevel -- the SAME IsGrey/GrayLevel the solo path uses, not a parallel copy here.
        foreach (var qid in vid.AbandonedGreyQuestIds)
        {
            if (!QuestPlanner.IsQuestGreyForLevel(quests, qid, vctx.Level))
            {
                CircuitTrace.Hit(vctx.Guid, "group: grey only above weakest, not pushed", qid);
                continue;   // a higher member's pre-group solo grey, still green for the weakest -> don't propagate
            }
            foreach (var m in members)
                m.Identity?.AbandonedGreyQuestIds.Add(qid);
        }

        if (!quests.IsLoaded) { CircuitTrace.Hit(vctx.Guid, "group: graph unloaded, no injection"); return; }
        var q = vctx.Quest;
        if (q == null) { CircuitTrace.Hit(vctx.Guid, "group: no batch yet, nothing to inject into"); return; }   // BuildBatch hasn't run yet this cycle (first-ever tick)
        if (plan.Hub is { } goal && (DateTime.UtcNow > goal.Until || goal.At.Map != vctx.MapId || Dist2(vctx.Pos.X, vctx.Pos.Y, goal.At.X, goal.At.Y) < GroupInjectRadiusYards)) plan.Hub = null;   // cb:fold there, or it took too long
        Vec4? hub = plan.Hub?.At;
        var have = q.Batch.Select(b => b.QuestId).ToHashSet();
        int injected = 0;

        foreach (var m in members)
        {
            if (!m.NormalRules && (q.Batch.Count >= GroupInjectCap || injected >= GroupInjectCap)) { CircuitTrace.Hit(vctx.Guid, "group: inject cap reached", injected); break; }
            var id = m.Identity;
            if (id == null) { CircuitTrace.Hit(m.Guid, "group: member identity missing, skip inject"); continue; }
            int raceBit = QuestGraphLoader.RaceToBitmask(id.Race);
            int classBit = QuestGraphLoader.ClassToBitmask(id.ClassId);
            var active = new HashSet<int>(m.QuestLog.Keys);
            foreach (var node in quests.GetAvailableQuests(raceBit, classBit, id.Level, id.CompletedQuestIds, active, at: id.At))
            {
                if (q.Batch.Count >= GroupInjectCap || injected >= GroupInjectCap)
                {
                    if (!m.NormalRules) { CircuitTrace.Hit(vctx.Guid, "group: inject cap reached mid-scan", injected); break; }
                    if (!QuestPlanner.RoomForOurClass(node, true, m.QuestLog.Count)) continue;   // cb:fold only what our own class is asked still goes in
                }
                if (have.Contains(node.QuestId)) { CircuitTrace.Hit(m.Guid, "group: quest already in batch"); continue; }
                if (!QuestPlanner.IsPickable(node, id)) { CircuitTrace.Hit(m.Guid, "group: not pickable for this member"); continue; }               // THIS member's own eligibility (grey/red/blacklist/etc for them)
                if (vid.DeferredQuestIds.ContainsKey(node.QuestId)) { CircuitTrace.Hit(m.Guid, "group: group-deferred, skip inject"); continue; }    // group-level defer (any member) still applies
                if (vid.AbandonedGreyQuestIds.Contains(node.QuestId)) { CircuitTrace.Hit(m.Guid, "group: group-grey, skip inject"); continue; }
                if (node.Giver == null || node.Giver.Map != vctx.MapId) { CircuitTrace.Hit(m.Guid, "group: giver missing or off-map, skip inject"); continue; }
                // Fix 4 rung 4: a group stuck in identical exhaust cycles widens its reach so
                // acquisition can seed the NEXT hub (Goldshire -> Westbrook / the Westfall border
                // givers) instead of re-locking on a drained one forever.
                float injectRadius = plan.WideReach || plan.ExhaustCycles >= 4 ? GroupInjectRadiusWideYards : GroupInjectRadiusYards;
                if (m.NormalRules) injectRadius = Math.Max(injectRadius, QuestPlanner.LocalYards(node, true));   // cb:fold a radius, the outcome is probed below
                bool ahead = hub is { } h && Dist2(h.X, h.Y, node.Giver.X, node.Giver.Y) <= HubYards;
                if (!ahead && Dist2(vctx.Pos.X, vctx.Pos.Y, node.Giver.X, node.Giver.Y) > injectRadius) { CircuitTrace.Hit(m.Guid, "group: giver beyond inject radius"); continue; }

                q.Batch.Add(new BatchQuest { QuestId = node.QuestId, Node = node, Accepted = false, NearestToGiver = Dist2(vctx.Pos.X, vctx.Pos.Y, node.Giver.X, node.Giver.Y) });
                have.Add(node.QuestId);
                injected++;
            }
        }
    }

    // Given the virtual bot's CURRENT in-flight WAIT (vctx.Pending), decide whether REAL group state
    // has produced a terminal outcome. True = resolved progress OR an explicit Failure (Pending
    // cleared, safe to ask PlanNext to advance/recover this tick). False = still outstanding (caller
    // re-stamps the same order).
    internal static bool TryResolveVirtualWait(
        GroupPlan plan, BotContext vctx, List<BotContext> members, QuestGraphLoader quests,
        int anchorGuid, GroupPhase prevPhase)
    {
        var p = vctx.Pending;
        if (p == null) { CircuitTrace.Hit(vctx.Guid, "group: no pending WAIT, trivially resolved"); return true; }
        var active = vctx.Quest?.Active;

        // Dec 27, 2026: a party stood for ten minutes with two orders a second. The planner worked on a quest that nobody held
        // (offered to the union of all, open to none of them), so nobody owed anything and the leg was done as soon as it began.
        if (active != null && vctx.Quest is { } plans && members.All(m => !m.QuestLog.ContainsKey(active.QuestId)
                && (p.IsObjectiveGrind || QuestPlanner.IsErrandStep(vctx.Step) && NobodyForGood(plan, members, active.QuestId, DateTime.UtcNow) || p.ExpectedEvent == "QUEST_ACCEPT_ACK" && !CanStillAccept(m, active.QuestId, quests))))
        {
            CircuitTrace.Hit(vctx.Guid, "group: nobody holds this quest, dropped from the plan", active.QuestId);
            vctx.Identity?.DeferQuest(active.QuestId, TimeSpan.FromMinutes(10));
            plans.Batch.RemoveAll(b => b.QuestId == active.QuestId);
            plans.Active = null;
            plan.LatchedObjective = ExecDirective.None;
            vctx.Pending = null;
            return true;
        }

        // An errand is over when nobody who holds the quest still owes it, however it was done.
        if (QuestPlanner.IsErrandStep(vctx.Step) && active != null)
        {
            CircuitTrace.Hit(vctx.Guid, "group: resolving errand WAIT", active.QuestId);
            if (plan.NobodyHolds.Quest == active.QuestId && members.All(m => !m.QuestLog.ContainsKey(active.QuestId))) return false;   // cb:fold nobody here holds it: given back, or its holder is away
            bool objects = QuestPlanner.IsOpenStep(vctx.Step) && vctx.Quest is { Deed.ObjectEntry: > 0 };
            if (objects && HandOutBoxes(plan, vctx, members, active.Node, DateTime.UtcNow)) return false;   // cb:fold still objects to open here, the probe above names the quest
            if (vctx.Failure != null) { vctx.Pending = null; return true; }   // cb:fold named where it was set
            if (!objects && members.Any(m => m.QuestLog.TryGetValue(active.QuestId, out var e) && e.Status != QuestStatusComplete))
                return false;   // cb:fold still owed, the probe above names the quest
            vctx.Pending = null;
            vctx.SetStep("plan");
            vctx.MarkProgress();
            plan.ExhaustCycles = 0; plan.LastExhaustSet = "";
            return true;
        }

        if (p.CommandType == "MOVE_TO" && p.IsObjectiveGrind)
        {
            CircuitTrace.Hit(vctx.Guid, "group: resolving objective-grind WAIT");
            if (active == null || plan.LastVirtualCommand == null) { CircuitTrace.Hit(vctx.Guid, "group: WAIT resolves, no active quest or command"); vctx.Pending = null; return true; }
            if (!TryExtractCoords(plan.LastVirtualCommand, out _, out _, out _, out _, out int creatureEntry, out _, out _, out _))
            { CircuitTrace.Hit(vctx.Guid, "group: WAIT resolves, coords unreadable"); vctx.Pending = null; return true; }

            // Which objective/item slot(s) does this creature_entry actually satisfy? (ActiveSlot is
            // NOT usable here -- DispatchObjectiveLeg hardcodes it to 0 for the normal dispatch path;
            // "legs aren't slot-routed" per its own comment. Match on creature_entry directly instead,
            // exactly what the leg was dispatched on.)
            var killSlots = active.Node.Objectives.Where(o => o.IsCreature && o.CreatureEntry == creatureEntry)
                                                   .Select(o => o.Slot).ToList();
            var itemSlots = active.Node.ItemObjectives.Where(it =>
                                    it.BestDropSource?.CreatureEntry == creatureEntry ||
                                    (it.AltDropEntries?.Contains(creatureEntry) ?? false))
                                                   .Select(it => it.Slot).ToList();
            if (killSlots.Count == 0 && itemSlots.Count == 0) { CircuitTrace.Hit(vctx.Guid, "group: WAIT resolves, leg unidentifiable"); vctx.Pending = null; return true; }   // can't identify the leg -- don't wedge

            bool reachableStillOwes = false;
            bool quarantinedStillOwes = false;
            Vec4? quarantinedDest = null;
            foreach (var m in members)
            {
                // COMPLETION IS A HARD UNION (2026-07-03): a slow-but-alive member still OWES and MUST gate --
                // NO TimeSinceProgressSec liveness bypass here (that bypass was the second leak that let the
                // group advance while a member was still killing/collecting, stranding it). A quarantined
                // member still owes the work; it is a proven route FAILURE, not successful completion. Let
                // reachable holders finish, then surface no_path into the virtual planner so Recover shelves
                // this objective for the whole group instead of false-advancing to obj_sync.
                // Under normal rules the dead come back on foot and still owe: skipping them ended the leg and began it anew.
                if (m.Dead && !m.NormalRules) { CircuitTrace.Hit(m.Guid, "group: dead member skipped in owes check"); continue; }
                if (!m.QuestLog.TryGetValue(active.QuestId, out var e)) { CircuitTrace.Hit(m.Guid, "group: not a holder of this quest"); continue; }   // not a holder
                if (e.Status == QuestStatusComplete) { CircuitTrace.Hit(m.Guid, "group: holder already complete"); continue; }
                bool owes = false;
                foreach (var slot in killSlots)
                {
                    if (slot < 1 || slot > e.MobCounts.Length) { CircuitTrace.Hit(m.Guid, "group: kill slot out of range", slot); continue; }
                    var obj = active.Node.Objectives.First(o => o.Slot == slot);
                    if (obj.Count > e.MobCounts[slot - 1]) { CircuitTrace.Hit(m.Guid, "group: member still owes kills", e.MobCounts[slot - 1]); owes = true; break; }
                }
                if (!owes)
                {
                    CircuitTrace.Hit(m.Guid, "group: kills clear, checking item slots");
                    foreach (var slot in itemSlots)
                    {
                        if (slot < 1 || slot > e.ItemCounts.Length) { CircuitTrace.Hit(m.Guid, "group: item slot out of range", slot); continue; }
                        var it = active.Node.ItemObjectives.First(x => x.Slot == slot);
                        if (it.Count > e.ItemCounts[slot - 1]) { CircuitTrace.Hit(m.Guid, "group: member still owes items", e.ItemCounts[slot - 1]); owes = true; break; }
                    }
                }

                if (!owes) { CircuitTrace.Hit(m.Guid, "group: member owes nothing on this leg"); continue; }
                if (m.NoPathQuarantinedOrder is { } quarantined && quarantined == m.GroupOrder)
                {
                    CircuitTrace.Hit(m.Guid, "group: owing member quarantined no-path");
                    quarantinedStillOwes = true;
                    quarantinedDest ??= m.NoPathQuarantinedDest;
                }
                else
                {
                    CircuitTrace.Hit(m.Guid, "group: reachable member still owes, WAIT gates");
                    reachableStillOwes = true;
                }
            }

            if (reachableStillOwes) { CircuitTrace.Hit(vctx.Guid, "group: WAIT unresolved, reachable member owes"); return false; }
            if (quarantinedStillOwes)
            {
                CircuitTrace.Hit(vctx.Guid, "group: only quarantined owe, surface no_path");
                vctx.Pending = null;
                vctx.Failure = new WaitFailure
                {
                    CommandType = "MOVE_TO",
                    Reason = "no_path",
                    Dest = quarantinedDest,
                    Utc = DateTime.UtcNow
                };
                return true;   // caller runs QuestPlanner.Recover this tick; this is NOT progress
            }

            vctx.Pending = null;
            vctx.MarkProgress();
            plan.ExhaustCycles = 0; plan.LastExhaustSet = "";   // Fix 4: real progress resets the ladder
            return true;
        }

        if (p.CommandType == "MOVE_TO")
        {
            CircuitTrace.Hit(vctx.Guid, "group: resolving travel WAIT");
            // Plain travel (to_giver / to_turnin): resolved once the WHOLE present group has arrived.
            var npc = vctx.Step == "to_giver" ? active?.Node.Giver : (active?.Node.TurnIn ?? active?.Node.Giver);
            if (npc == null) { CircuitTrace.Hit(vctx.Guid, "group: travel WAIT resolves, no NPC target"); vctx.Pending = null; return true; }
            if (!AllWithinReach(members, npc, ArrivalReachYards)) { CircuitTrace.Hit(vctx.Guid, "group: travel WAIT gates, not all arrived"); return false; }
            vctx.Pending = null;
            vctx.MarkProgress();
            plan.ExhaustCycles = 0; plan.LastExhaustSet = "";   // Fix 4: real progress resets the ladder
            return true;
        }

        if (p.CommandType == "QUEST_INTERACT")
        {
            CircuitTrace.Hit(vctx.Guid, "group: resolving quest-interact WAIT");
            int? qid = p.QuestId;
            if (qid == null) { CircuitTrace.Hit(vctx.Guid, "group: interact WAIT resolves, no quest id"); vctx.Pending = null; return true; }
            bool accept = p.ExpectedEvent == "QUEST_ACCEPT_ACK";
            bool anyoneStillOwes = members.Any(m =>
            {
                var id = m.Identity;
                if (id == null) { CircuitTrace.Hit(m.Guid, "group: no identity, never owes interact"); return false; }
                if (accept)
                {
                    CircuitTrace.Hit(m.Guid, "group: accept-side owes check");
                    if (m.QuestLog.ContainsKey(qid.Value)) { CircuitTrace.Hit(m.Guid, "group: member already holds quest"); return false; }
                    if (id.NormalRules && id.DeferredQuestIds.ContainsKey(qid.Value)) { CircuitTrace.Hit(m.Guid, "group: the giver refused this member"); return false; }
                    int raceBit = QuestGraphLoader.RaceToBitmask(id.Race);
                    int classBit = QuestGraphLoader.ClassToBitmask(id.ClassId);
                    var activeIds = new HashSet<int>(m.QuestLog.Keys);
                    // NOTE: intentionally NOT gated on QuestPlanner.IsPickable here -- once the virtual
                    // bot has committed to accepting this quest, a member who's simply eligible per the
                    // graph (race/class/level/prereqs) should accept it too, even if some OTHER solo-only
                    // pick filter would have deprioritized it for them individually.
                    return quests.GetAvailableQuests(raceBit, classBit, id.Level, id.CompletedQuestIds, activeIds, at: id.At)
                                 .Any(n => n.QuestId == qid.Value);
                }
                return QuestPlanner.HandsIn(m, qid.Value, quests?.GetQuest(qid.Value));
            });
            if (anyoneStillOwes) { CircuitTrace.Hit(vctx.Guid, "group: interact WAIT gates, someone still owes"); return false; }
            vctx.Pending = null;
            vctx.MarkProgress();
            plan.ExhaustCycles = 0; plan.LastExhaustSet = "";   // Fix 4: real progress resets the ladder
            return true;
        }

        // A virtual WAIT is a closed set: every command the virtual planner can arm must have an
        // explicit real-state resolver above. Clearing an unknown type as if it succeeded false-advanced
        // the shared plan and erased the only evidence that the command was never observed complete.
        // Convert it to a normal failure instead. Returning true is intentional: the caller proceeds to
        // QuestPlanner.PlanNext this tick, whose ordinary Recover path shelves/re-derives the active leg.
        CircuitTrace.HitNote(vctx.Guid, "group: unsupported virtual WAIT -> recover", p.CommandType);
        vctx.Pending = null;
        vctx.Failure = new WaitFailure
        {
            CommandType = p.CommandType,
            Reason = "unsupported_virtual_wait",
            Utc = DateTime.UtcNow
        };
        EmitForce(anchorGuid, prevPhase, prevPhase,
            $"virtual: WAIT {p.CommandType} has no resolver -> Recover (fail-closed)", members);
        return true;
    }

    private static bool CanStillAccept(BotContext m, int questId, QuestGraphLoader quests) =>
        m.Identity is { } id && !(id.NormalRules && id.DeferredQuestIds.ContainsKey(questId)) && quests.GetAvailableQuests(QuestGraphLoader.RaceToBitmask(id.Race), QuestGraphLoader.ClassToBitmask(id.ClassId),
            id.Level, id.CompletedQuestIds, new HashSet<int>(m.QuestLog.Keys), at: id.At).Any(n => n.QuestId == questId);

    internal const float LateGiverYards = 300f;
    internal const float HereYards = 40f;

    // Dec 28, 2026: whoever was with a trainer or a smith while the party accepted a quest never got it: one holder is enough for the
    // party to count it as taken. "Lazy Peons" was done twice, first by three and then by the other two, and it was not the only one.
    // Only for a giver nearby, only while somebody still has work on the quest, and once an hour for each quest.
    internal static QuestNpcLocation? GiverForTheLate(GroupPlan plan, BotContext anchor, List<BotContext> members, QuestGraphLoader quests, DateTime now)
    {
        if (!quests.IsLoaded) return null;
        QuestNpcLocation? Lacking(int questId) => members
            .Select(m => m.QuestLog.Count < QuestLogCap && !m.QuestLog.ContainsKey(questId) && m.Identity is { } id
                ? quests.GetAvailableQuests(QuestGraphLoader.RaceToBitmask(id.Race), QuestGraphLoader.ClassToBitmask(id.ClassId), id.Level,
                    id.CompletedQuestIds, new HashSet<int>(m.QuestLog.Keys), at: id.At).FirstOrDefault(n => n.QuestId == questId && QuestPlanner.IsPickable(n, id))?.Giver
                : null)
            .FirstOrDefault(g => g != null && g.Map == anchor.MapId);

        if (plan.Late.QuestId != 0)
        {
            if (now < plan.Late.Until && Lacking(plan.Late.QuestId) is { } still) return still;
            CircuitTrace.Hit(anchor.Guid, "group: those who lacked the quest have it, or time is up", plan.Late.QuestId);
            plan.Late = default;
        }
        (QuestNpcLocation Giver, int QuestId, float Yards)? best = null;
        // Whoever stands right here may have more for us, above all the next one after the quest just handed in: "Evershine" was
        // offered by the very one the party walked away from, and it came back four minutes later (Dec 28, 2026, twice in ten minutes).
        foreach (var m in members)
        {
            if (m.QuestLog.Count > QuestLogCap - 4 || m.Identity is not { } id) continue;
            foreach (var n in quests.GetAvailableQuests(QuestGraphLoader.RaceToBitmask(id.Race), QuestGraphLoader.ClassToBitmask(id.ClassId), id.Level,
                         id.CompletedQuestIds, new HashSet<int>(m.QuestLog.Keys), at: id.At))
            {
                if (n.Giver is not { } here || here.Map != anchor.MapId || plan.LateAsked.TryGetValue(n.QuestId, out var asked) && now - asked < TimeSpan.FromHours(1)) continue;
                float yards = Dist2(anchor.Pos.X, anchor.Pos.Y, here.X, here.Y);
                if (yards <= HereYards && (best == null || yards < best.Value.Yards) && QuestPlanner.IsPickable(n, id)) best = (here, n.QuestId, yards);
            }
        }
        if (best is { } next)
        {
            CircuitTrace.Hit(anchor.Guid, "group: there is more to take right here", next.QuestId);
            plan.LateAsked[next.QuestId] = now;
            plan.Late = (next.QuestId, now.AddSeconds(90));
            return next.Giver;
        }
        foreach (int questId in members.SelectMany(m => m.QuestLog).Where(q => q.Value.Status != QuestStatusComplete).Select(q => q.Key).Distinct())
        {
            if (plan.LateAsked.TryGetValue(questId, out var asked) && now - asked < TimeSpan.FromHours(1)) continue;
            if (Lacking(questId) is not { } giver) continue;
            float yards = Dist2(anchor.Pos.X, anchor.Pos.Y, giver.X, giver.Y);
            if (yards <= LateGiverYards && (best == null || yards < best.Value.Yards)) best = (giver, questId, yards);
        }
        if (best is not { } go) return null;
        CircuitTrace.Hit(anchor.Guid, "group: some of us lack a quest the others carry", go.QuestId);
        plan.LateAsked[go.QuestId] = now;
        plan.Late = (go.QuestId, now.AddMinutes(3));
        return go.Giver;
    }

    internal const float BoxYards = 45f;
    private const int BoxesRefusedAtMost = 4;

    /// <summary>Everybody who still lacks something from an object gets one of their own around the place of the errand, the nearest nobody else is at. False = nothing left to do
    /// here: everybody has theirs, or this area is empty and the next one is due (its objects are then marked as seen for the party's planner).</summary>
    internal static bool HandOutBoxes(GroupPlan plan, BotContext vctx, List<BotContext> members, QuestNode node, DateTime now)
    {
        var at = vctx.Quest!.DeedPlace;
        foreach (var k in plan.BoxesShut.Where(k => now >= k.Value).Select(k => k.Key).ToList()) plan.BoxesShut.Remove(k);
        var owed = members.ToDictionary(m => m.Guid, m => QuestPlanner.BoxesOwed(m, node).Where(b => b.Map == at.Map).ToList());
        var here = owed.Values.SelectMany(b => b).Where(b => Dist2(b.X, b.Y, at.X, at.Y) <= BoxYards).Distinct().ToList();
        // One object for all of us, or hardly more: whoever comes next waits until it is there again.
        bool few = owed.Values.Max(b => b.Count) <= members.Count;
        foreach (var m in members)
        {
            if (m.BoxDone is { } done)
            {
                CircuitTrace.HitNote(m.Guid, "group: through with an object", done.Failed ?? "opened");
                m.BoxDone = null;
                // Two kinds share a place and one of them is there; and the Core has looked for the same kind thirty yards around (second world, Dec 30, 2026: every second walk was to an empty place).
                foreach (var b in here.Append(done.Box).Where(b => QuestPlanner.BoxKey(b) == QuestPlanner.BoxKey(done.Box) && (done.Failed == null || b.Entry == done.Box.Entry)
                             || done.Failed?.Contains("not_found") == true && b.Entry == done.Box.Entry && Dist2(b.X, b.Y, m.Pos.X, m.Pos.Y) <= 25f))
                    plan.BoxesShut[b] = now.AddSeconds(few ? 15 : 180);
                if (done.Failed == null)
                {
                    CircuitTrace.Hit(m.Guid, "group: opened, the errand goes on");
                    plan.BoxOpenedUtc = now;
                    plan.BoxesRefused = 0;
                    if (vctx.Pending is { } p && p.DeadlineUtc < now.AddMinutes(3)) p.DeadlineUtc = now.AddMinutes(3);   // cb:fold the clock of the errand, the probe above names it
                }
                else if (done.Failed.Contains("locked") || done.Failed.Contains("failed")) plan.BoxesRefused++;   // cb:fold counted, judged below
            }
            if (m.Box is { } mine && (mine.Quest != node.QuestId || m.Dead || !here.Contains(mine) || owed[m.Guid].Count == 0)) m.Box = null;   // cb:fold no longer ours
        }
        if (plan.BoxesRefused >= BoxesRefusedAtMost)
        {
            CircuitTrace.Hit(vctx.Guid, "group: these objects do not open for us", node.QuestId);
            plan.BoxesRefused = 0;
            foreach (var m in members) m.Box = null;
            vctx.Failure = new WaitFailure { CommandType = "OPEN_OBJECT", Reason = "locked", Utc = now };
            return false;
        }
        var free = here.Where(b => !plan.BoxesShut.ContainsKey(b) && members.All(m => m.Box is not { } theirs || QuestPlanner.BoxKey(theirs) != QuestPlanner.BoxKey(b))).ToList();
        foreach (var m in members.Where(m => m.Box == null && !m.Dead && owed[m.Guid].Count > 0 && m.MapId == at.Map && Dist2(m.Pos.X, m.Pos.Y, at.X, at.Y) <= BoxYards + 15f)
                     .OrderBy(m => Dist2(m.Pos.X, m.Pos.Y, at.X, at.Y)))
        {
            var near = free.Where(owed[m.Guid].Contains).OrderBy(b => Dist2(b.X, b.Y, m.Pos.X, m.Pos.Y)).Take(1).ToList();
            if (near.Count == 0) continue;   // cb:fold all taken, stands by
            CircuitTrace.Hit(m.Guid, "group: an object of their own", near[0].Entry);
            m.Box = near[0];
            free.RemoveAll(b => QuestPlanner.BoxKey(b) == QuestPlanner.BoxKey(near[0]));
        }
        bool waits = few && here.Count > 0 && now - plan.BoxOpenedUtc < TimeSpan.FromMinutes(2);
        if (owed.Values.Any(b => b.Count > 0) && (free.Count > 0 || members.Any(m => m.Box != null) || waits)) return true;   // cb:fold goes on, the caller names the quest
        CircuitTrace.Hit(vctx.Guid, "group: no object left here, or everybody has theirs", node.QuestId);
        foreach (var b in here) vctx.Quest.DeedSeen.Add(QuestPlanner.BoxKey(b));
        vctx.Quest.DeedSeen.Add(QuestPlanner.BoxKey(new PartyBox(node.QuestId, 0, at.X, at.Y, at.Z, at.Map)));
        foreach (var m in members) m.Box = null;
        return false;
    }

    // Mirrors BotExecutor.IssueAsync's Outstanding construction, minus the actual bridge send (the
    // virtual bot has no real connection). LastVirtualCommand carries the payload BuildGroupOrderFromVirtual
    // needs for the enriched-objective case (x/y/z/creature_entry aren't retained on Outstanding itself).
    private static readonly TimeSpan ErrandDeadline = TimeSpan.FromMinutes(6);

    private static void ArmVirtualPending(GroupPlan plan, BotContext vctx, BridgeCommand cmd, string expectedEvent, TimeSpan deadline)
    {
        var now = DateTime.UtcNow;
        bool objectiveGrind = cmd.Type == "MOVE_TO" && cmd.Payload.ContainsKey("creature_entry");
        int? questId = null;
        if (cmd.Type == "QUEST_INTERACT" && cmd.Payload.TryGetValue("quest_id", out var qo) && qo is IConvertible)
        {
            CircuitTrace.Hit(vctx.Guid, "group: pending interact carries quest id");
            questId = Convert.ToInt32(qo);
        }

        if (QuestPlanner.IsErrandStep(vctx.Step)) deadline = ErrandDeadline;   // the walk there and the work of everybody who holds it

        vctx.Pending = new Outstanding
        {
            CommandType = cmd.Type,
            ExpectedEvent = expectedEvent,
            SentUtc = now,
            DeadlineUtc = now + deadline,
            IsObjectiveGrind = objectiveGrind,
            QuestId = questId
        };
        plan.LastVirtualCommand = cmd;
        plan.Haul = -1;
        plan.NearestYards = -1;
    }

    // Everything the party's logs show for one quest: kills and things, all members together.
    internal static int Haul(IEnumerable<BotContext> members, int questId)
        => members.Sum(m => m.QuestLog.TryGetValue(questId, out var e) ? e.MobCounts.Sum() + e.ItemCounts.Sum() : 0);

    // Translate the virtual bot's CURRENT state (Step / Pending / Quest.Active) into the GroupOrder to
    // stamp on real members this tick. Called both right after a fresh Issue (arms + translates the
    // same tick) and when re-stamping an unresolved WAIT (reads the same state, produces the same
    // order -- idempotent by construction). This is where the group-only travel-safety gate applies:
    // solo has no concept of "protect the weakest teammate", so PathSafeForWeakest is checked HERE,
    // and an unsafe target is fed back into the virtual ctx as a path_unsafe Failure -- letting the
    // REAL Recover() (blacklist + level-gated defer) handle it next tick, exactly like solo.
    private static GroupOrder BuildGroupOrderFromVirtual(
        GroupPlan plan, BotContext vctx, BotContext anchor, int anchorGuid, List<BotContext> members,
        ZoneSafetyMap safety, GroupPhase prevPhase)
    {
        var active = vctx.Quest?.Active;

        switch (vctx.Step)
        {
            case "to_giver" when active?.Node.Giver != null:
                {
                    CircuitTrace.Hit(vctx.Guid, "group: virtual step to-giver");
                    var npc = active.Node.Giver;
                    if (!PathSafeForWeakest(members, anchor, npc, safety))
                    {
                        CircuitTrace.Hit(anchorGuid, "group: giver path unsafe for weakest -> defer + grind");
                        RouteVirtualUnsafe(vctx, npc, anchor, safety);
                        Emit(anchorGuid, prevPhase, GroupPhase.GroupGrind, $"virtual: giver={npc.NpcEntry} unsafe -> path_unsafe defer; grind together", members);
                        return GroupGrindAt(plan, anchor, anchorGuid);
                    }
                    // Two-phase, matching the old design: TravelToGiver (StampHeld mirrors this as a
                    // RECONCILABLE Objective.Travel -- the self-heal catches a C++ task silently dropping
                    // mid-walk) until everyone's actually there, THEN Accept (passive Hold; GroupAccept's
                    // own per-member AtNpc/MoveTo already covers the last few individual yards regardless).
                    if (AllWithinReach(members, npc, ArrivalReachYards))
                    {
                        CircuitTrace.Hit(anchorGuid, "group: all at giver -> accept phase");
                        Emit(anchorGuid, prevPhase, GroupPhase.Accept, $"virtual: giver={npc.NpcEntry} q=[{active.QuestId}] allInReach=T", members);
                        return ToNpc(plan, GroupPhase.Accept, anchorGuid, npc);
                    }
                    Emit(anchorGuid, prevPhase, GroupPhase.TravelToGiver, $"virtual: giver={npc.NpcEntry} q=[{active.QuestId}] traveling", members);
                    return ToNpc(plan, GroupPhase.TravelToGiver, anchorGuid, npc);
                }

            case "to_turnin" when active != null && (active.Node.TurnIn ?? active.Node.Giver) != null:
                {
                    CircuitTrace.Hit(vctx.Guid, "group: virtual step to-turnin");
                    var npc = active.Node.TurnIn ?? active.Node.Giver!;
                    if (!PathSafeForWeakest(members, anchor, npc, safety))
                    {
                        CircuitTrace.Hit(anchorGuid, "group: turn-in path unsafe for weakest -> defer + grind");
                        RouteVirtualUnsafe(vctx, npc, anchor, safety);
                        Emit(anchorGuid, prevPhase, GroupPhase.GroupGrind, $"virtual: ender={npc.NpcEntry} unsafe -> path_unsafe defer; grind together", members);
                        return GroupGrindAt(plan, anchor, anchorGuid);
                    }
                    if (AllWithinReach(members, npc, ArrivalReachYards))
                    {
                        CircuitTrace.Hit(anchorGuid, "group: all at ender -> turn-in phase");
                        Emit(anchorGuid, prevPhase, GroupPhase.TurnIn, $"virtual: ender={npc.NpcEntry} q=[{active.QuestId}] allInReach=T", members);
                        return ToNpc(plan, GroupPhase.TurnIn, anchorGuid, npc);
                    }
                    Emit(anchorGuid, prevPhase, GroupPhase.TravelToTurnIn, $"virtual: ender={npc.NpcEntry} q=[{active.QuestId}] traveling", members);
                    return ToNpc(plan, GroupPhase.TravelToTurnIn, anchorGuid, npc);
                }

            case "to_objective" when active != null && plan.LastVirtualCommand != null
                                      && TryExtractCoords(plan.LastVirtualCommand, out float x, out float y, out float z, out int map, out int creatureEntry, out int alt1, out int alt2, out int alt3):
                {
                    CircuitTrace.Hit(vctx.Guid, "group: virtual step to-objective");
                    var dest = new QuestNpcLocation { NpcEntry = 0, X = x, Y = y, Z = z, Map = map };
                    if (!PathSafeForWeakest(members, anchor, dest, safety))
                    {
                        CircuitTrace.Hit(anchorGuid, "group: objective path unsafe for weakest -> defer + grind");
                        RouteVirtualUnsafe(vctx, dest, anchor, safety);
                        Emit(anchorGuid, prevPhase, GroupPhase.GroupGrind, $"virtual: objective cre={creatureEntry} unsafe -> path_unsafe defer; grind together", members);
                        return GroupGrindAt(plan, anchor, anchorGuid);
                    }
                    var directive = ExecDirective.Objective(active.QuestId, 0, creatureEntry, x, y, z, map, anchorGuid, alt1, alt2, alt3);
                    plan.LatchedObjective = directive;
                    plan.SetPhase(GroupPhase.Objective);
                    Emit(anchorGuid, prevPhase, GroupPhase.Objective, $"virtual: quest={active.QuestId} cre={creatureEntry}", members);
                    return GroupOrder.Engage(anchorGuid, directive);
                }

            case var errand when QuestPlanner.IsErrandStep(errand) && active != null && vctx.Quest!.DeedPlace is { Map: >= 0 } at:
                {
                    CircuitTrace.Hit(vctx.Guid, "group: virtual step errand", active.QuestId);
                    var place = new QuestNpcLocation { NpcEntry = at.Entry, X = at.X, Y = at.Y, Z = at.Z, Map = at.Map };
                    if (!PathSafeForWeakest(members, anchor, place, safety))
                    {
                        CircuitTrace.Hit(anchorGuid, "group: errand path unsafe for weakest -> defer + grind");
                        RouteVirtualUnsafe(vctx, place, anchor, safety);
                        Emit(anchorGuid, prevPhase, GroupPhase.GroupGrind, $"virtual: errand q=[{active.QuestId}] unsafe -> path_unsafe defer; grind together", members);
                        return GroupGrindAt(plan, anchor, anchorGuid);
                    }
                    plan.SetPhase(GroupPhase.Errand);
                    int whom = QuestPlanner.IsOpenStep(errand) && vctx.Quest.Deed is { ObjectEntry: > 0 } box ? -box.ObjectEntry : at.Entry;   // an object below zero, as in the quest table
                    Emit(anchorGuid, prevPhase, GroupPhase.Errand, $"virtual: errand q=[{active.QuestId}] cre={whom} @({at.X:F0},{at.Y:F0})", members);
                    return GroupOrder.Errand(anchorGuid, active.QuestId, whom, new Vec4(at.X, at.Y, at.Z, at.Map));
                }

            // 2026-07-01 BUG FIX: "accept" and "turnin" are the step names PlanNext's OWN switch sets
            // — inside its "to_giver"/"to_turnin" cases — in the SAME call that returns the
            // QUEST_INTERACT Issue, once AtNpc(vctx, ...) (checked against the anchor's position) is
            // already true. That Issue was falling into `default` below, completely untranslated: no
            // GroupOrder ever told a real member to actually fire the accept/turn-in, so
            // TryResolveVirtualWait's "does anyone still owe this" check could never resolve --
            // permanent stall, and silently at that (no Emit in the old default branch either). This
            // is what a "totally stalled immediately" fresh group was hitting on the very first accept.
            case "accept" when active?.Node.Giver != null:
                {
                    CircuitTrace.Hit(vctx.Guid, "group: virtual step accept at giver");
                    var npc = active.Node.Giver;
                    Emit(anchorGuid, prevPhase, GroupPhase.Accept, $"virtual: accept giver={npc.NpcEntry} q=[{active.QuestId}]", members);
                    return ToNpc(plan, GroupPhase.Accept, anchorGuid, npc);
                }

            case "turnin" when active != null && (active.Node.TurnIn ?? active.Node.Giver) != null:
                {
                    CircuitTrace.Hit(vctx.Guid, "group: virtual step turnin at ender");
                    var npc = active.Node.TurnIn ?? active.Node.Giver!;
                    Emit(anchorGuid, prevPhase, GroupPhase.TurnIn, $"virtual: turnin ender={npc.NpcEntry} q=[{active.QuestId}]", members);
                    return ToNpc(plan, GroupPhase.TurnIn, anchorGuid, npc);
                }

            default:
                CircuitTrace.HitNote(vctx.Guid, "group: virtual step unhandled -> hold", vctx.Step);
                // Genuine between-leg transients (obj_sync / detour / grind_obj / plan -- PlanNext
                // returned Continue and will re-derive once external state catches up, e.g. obj_sync
                // waiting for the next STATE heartbeat), OR an ABANDON_QUEST grey-drop tick. The grey-drop
                // is now HANDLED at the identity level (GAP E fix, 2026-07-02): RefreshVirtualEligibility
                // unions the virtual bot's grey set down onto every present member, so by the time we're
                // here the quest has already left every member's planning -- the Fire itself has no group
                // wire translation and correctly needs none. Hold at the anchor rather than going fully
                // idle, so a latched objective (if any) keeps the rest productive -- but SAY so, so a real
                // stall here is still visible in the log instead of silent (the gap that hid the
                // accept/turnin bug above).
                Emit(anchorGuid, prevPhase, GroupPhase.HoldAtAnchor, $"virtual: step={vctx.Step} unhandled -> hold", members);
                return HoldAtAnchor(plan, anchor);
        }
    }

    // Feed a path_unsafe failure back into the virtual ctx -- Recover() (the REAL solo logic) picks
    // this up on the NEXT PlanNext call and blacklists + level-defers it, exactly like a real bot.
    private static void RouteVirtualUnsafe(BotContext vctx, QuestNpcLocation target, BotContext anchor, ZoneSafetyMap safety)
    {
        int danger = safety.IsLoaded
            ? safety.GetMaxCreatureLevelOnPath(anchor.MapId, anchor.Pos.X, anchor.Pos.Y, target.X, target.Y,
                                               ZoneSafetyMap.TeamFromFaction(anchor.Identity?.Faction))
            : 0;
        vctx.Pending = null;   // the leg never really committed -- nothing to ack, just fail it now
        vctx.Failure = new WaitFailure
        {
            CommandType = "MOVE_TO",
            Reason = "path_unsafe",
            Dest = new Vec4(target.X, target.Y, 0, target.Map),
            DangerLevel = danger,
            Utc = DateTime.UtcNow
        };
    }

    // Same extraction pattern BotExecutor.ExtractTarget uses -- BridgeCommand.Payload is a flat
    // key/value bag built from an anonymous object, so this is the only way back to the raw
    // coordinates once a StepResult.Issue has been produced.
    //
    // alt1/2/3 (GAP C fix, 2026-07-02): the virtual bot's LastVirtualCommand IS the real solo
    // MoveToObjectiveLeg dispatch (the virtual bot ran DispatchObjectiveLeg for real), so
    // alt_entry1/2/3 -- the tied item-drop siblings -- are already sitting in this same payload
    // whenever the leg has any. Pulled here so BuildGroupOrderFromVirtual's to_objective case can
    // thread them into ExecDirective.Objective(...) with no new resolution logic of its own. Plain
    // scalar out-params, not a list -- ExecDirective's own equality is load-bearing (see its
    // comment on BotContext), so nothing on this path should ever construct a reference type that
    // would defeat it.
    private static bool TryExtractCoords(BridgeCommand cmd, out float x, out float y, out float z, out int map, out int creatureEntry, out int alt1, out int alt2, out int alt3)
    {
        x = y = z = 0; map = 0; creatureEntry = 0; alt1 = 0; alt2 = 0; alt3 = 0;
        if (!cmd.Payload.TryGetValue("x", out var xo) || !cmd.Payload.TryGetValue("y", out var yo) || !cmd.Payload.TryGetValue("z", out var zo))
            return false;   // cb:fold pure helper, outcome probed at caller
        x = ToFloat(xo); y = ToFloat(yo); z = ToFloat(zo);
        if (cmd.Payload.TryGetValue("mapId", out var mo)) map = ToInt(mo);   // cb:fold pure helper, parse detail
        if (cmd.Payload.TryGetValue("creature_entry", out var ceo)) creatureEntry = ToInt(ceo);   // cb:fold pure helper, parse detail
        if (cmd.Payload.TryGetValue("alt_entry1", out var a1o)) alt1 = ToInt(a1o);   // cb:fold pure helper, parse detail
        if (cmd.Payload.TryGetValue("alt_entry2", out var a2o)) alt2 = ToInt(a2o);   // cb:fold pure helper, parse detail
        if (cmd.Payload.TryGetValue("alt_entry3", out var a3o)) alt3 = ToInt(a3o);   // cb:fold pure helper, parse detail
        return true;
    }

    private static float ToFloat(object o) => o is IConvertible ? Convert.ToSingle(o) : 0f;
    private static int ToInt(object o) => o is IConvertible ? Convert.ToInt32(o) : 0;

    // ── Whole-group errands (§4) ──

    // TRANSIENT hold only (2026-07-04): between-leg ticks (obj_sync / detour / grey-drop) where the
    // right move is "keep whatever task is running, stamp nothing new". Every real idle state goes
    // through GroupGrindAt instead (Axiom 1). Still embeds the latch so an Objective<->hold flap
    // doesn't drop a live shared grind mid-objective.
    private static GroupOrder HoldAtAnchor(GroupPlan plan, BotContext anchor)
    {
        plan.SetPhase(GroupPhase.HoldAtAnchor);
        var anchorPos = new Vec4(anchor.Pos.X, anchor.Pos.Y, anchor.Pos.Z, anchor.MapId);
        return GroupOrder.Hold(anchor.Guid, plan.LatchedObjective, anchorPos);
    }

    // Axiom 1 (2026-07-04): the group's idle behavior — grind nearby level-appropriate mobs together
    // at a memoized clump point. Point = wherever the group stood when the window opened (or the
    // corpse/rez position on the DOOR1 corpse-defense path, which sets plan.GrindPoint directly).
    private static GroupOrder GroupGrindAt(GroupPlan plan, BotContext anchor, int anchorGuid)
    {
        var gp = EnsureGrindPoint(plan, anchor);
        plan.SetPhase(GroupPhase.GroupGrind);
        return GroupOrder.GrindAt(anchorGuid, gp);
    }

    // Memoize the clump point for the CURRENT GroupGrind window (a live anchor position would change
    // the stamped order — structural equality — every tick and re-path the team at tick speed, the
    // vendor-memo lesson). Rounded to 5yd; SetPhase clears it when the window closes.
    // A party without a quest hunted where it stood: among raptors of 16 to 18 with members of 11 (Horde party, Dec 28, 2026, 20:35, three dead a minute
    // later, FAULTS 163). It stays if there is something for the weakest and nothing far above, else it goes where that is so.
    internal static Vec4 HuntingPlace(GroupPlan plan, List<BotContext> members, BotContext anchor, ZoneSafetyMap safety)
    {
        if (!anchor.NormalRules || !safety.IsLoaded) return EnsureGrindPoint(plan, anchor);   // cb:fold everybody else as before
        var now = DateTime.UtcNow;
        if (plan.HuntAt is { } kept && now < kept.Until && kept.At.Map == anchor.MapId && !plan.FellNear(kept.At.Map, kept.At.X, kept.At.Y, 150f)
            && !members.Any(m => m.Identity?.ShunsHere(kept.At.Map, kept.At.X, kept.At.Y, now) == true)) return kept.At;   // cb:fold every tick of the hunt
        int weakest = members.Min(m => m.Level);
        var team = ZoneSafetyMap.TeamFromFaction(anchor.Identity?.Faction);
        int map = anchor.MapId;
        bool TooHot(float x, float y) => plan.FellNear(map, x, y, 200f) || members.Any(m => m.Identity?.ShunsHere(map, x, y, now) == true)
            || Math.Max(safety.GetMaxCreatureLevelOnPath(map, x - 120, y, x + 120, y, team), safety.GetMaxCreatureLevelOnPath(map, x, y - 120, x, y + 120, team)) > weakest + 4;
        GrindCell? Ground(float yards, int crowd) => safety.FindGrindCell(map, anchor.Pos.X, anchor.Pos.Y, weakest, yards, team, highOffset: 2, dangerCeil: 3, minSpawn: crowd,
            onLand: true, reject: (x, y) => TooHot(x, y) || safety.IsNoPathDest(map, x, y) || safety.IsEnemyGuardCell(map, x, y, team));
        Vec4 at;
        if (Ground(150f, 2) != null)
        {
            CircuitTrace.Hit(anchor.Guid, "group: enough to hunt right here", weakest);
            at = new Vec4(MathF.Round(anchor.Pos.X / 5f) * 5f, MathF.Round(anchor.Pos.Y / 5f) * 5f, anchor.Pos.Z, map);
        }
        else if ((Ground(1000f, 4) ?? Ground(2500f, 4)) is { } ground)
        {
            CircuitTrace.Hit(anchor.Guid, "group: nothing fitting here, to better hunting ground", ground.DistYards);
            at = new Vec4(ground.X, ground.Y, ground.Z, map);
        }
        else return EnsureGrindPoint(plan, anchor);   // cb:fold nothing better known: as before
        plan.HuntAt = (at, now.AddMinutes(10));
        plan.GrindPoint = at;
        plan.HasGrindPoint = true;
        return at;
    }

    private static Vec4 EnsureGrindPoint(GroupPlan plan, BotContext anchor)
    {
        if (plan.Phase == GroupPhase.GroupGrind && plan.HasGrindPoint)
        {
            CircuitTrace.Hit(anchor.Guid, "group: grind point memo reused");
            return plan.GrindPoint;
        }
        var p = new Vec4(
            MathF.Round(anchor.Pos.X / 5f) * 5f,
            MathF.Round(anchor.Pos.Y / 5f) * 5f,
            anchor.Pos.Z, anchor.MapId);
        plan.GrindPoint = p;
        plan.HasGrindPoint = true;
        return p;
    }

    private static Vec4? RefugeOf(GroupPlan plan, List<BotContext> members, BotContext anchor, ZoneDataLoader zoneData)
        => plan.Refuge(DateTime.UtcNow, members.Where(m => !m.Dead).Select(m => new Vec4(m.Pos.X, m.Pos.Y, m.Pos.Z, m.MapId)),
            zoneData.NearestTown(anchor.MapId, anchor.Pos.X, anchor.Pos.Y, members.Aggregate(0, (mask, m) => mask | BotIdentity.PlayerGroupMask(m.Identity?.Race))));

    // Aeramar fell 1,700 yards away, on the way to the others; all four set out for the body, past elites of level 33, and Aeramar was up long before they could be there (party H, main world,
    // Dec 31, 2026, 13:33, FAULTS 336). Farther than one walks alone to the many, nobody goes. Not where we were beaten ourselves, and three of us have to be together.
    internal static Vec4? HuntsOn(GroupPlan plan, List<BotContext> members, BotContext fallen)
    {
        if (!fallen.NormalRules || plan.RetreatPending || plan.RetreatUntil != null || members.Count(m => m.Dead) > 1) return null;   // cb:fold every tick somebody lies there
        var living = members.Where(m => !m.Dead).ToList();
        int Near(BotContext m) => living.Count(o => o.MapId == m.MapId && Dist2(o.Pos.X, o.Pos.Y, m.Pos.X, m.Pos.Y) <= TornApartHuntingYards);
        if (living.Count == 0 || living.OrderByDescending(Near).ThenBy(m => m.Guid).First() is not { } amid || Near(amid) < 3) return null;   // cb:fold too few of us in one place
        var body = fallen.FallenAt;
        if (body.Map == amid.MapId && Dist2(body.X, body.Y, amid.Pos.X, amid.Pos.Y) <= OneComesYards) return null;   // cb:fold near enough to help
        if (WithoutHealer(members, plan.Fell.Where(f => f.At.Map == amid.MapId && Dist2(f.At.X, f.At.Y, amid.Pos.X, amid.Pos.Y) <= OneComesYards && DateTime.UtcNow - f.Utc < TimeSpan.FromMinutes(30)).Select(f => f.At),
            new Vec4(amid.Pos.X, amid.Pos.Y, amid.Pos.Z, amid.MapId))) return null;   // cb:fold beaten here without the healer: that wait stays
        // The same place as long as we hunt around it.
        if (plan.HasGrindPoint && plan.Phase == GroupPhase.GroupGrind && plan.GrindPoint.Map == amid.MapId && Dist2(plan.GrindPoint.X, plan.GrindPoint.Y, amid.Pos.X, amid.Pos.Y) <= TornApartHuntingYards) return plan.GrindPoint;
        return new Vec4(Even(amid, amid.Pos.X), Even(amid, amid.Pos.Y), amid.Pos.Z, amid.MapId);
    }

    // Nobody guards a body beside those we cannot beat: Aeramar fell to elites of level 33, four of level 24 set out for the body, and two more fell on the way (party H, main world,
    // Dec 31, 2026, 12:59 to 13:06, FAULTS 333). Seven levels above the strongest of us; dungeons are chosen for their level and are not meant.
    internal const int FarAboveUs = 7;
    internal static bool TooStrongForUs(List<BotContext> members) => members.Any(m => m.Dead && m.FellToLevel >= members.Max(o => o.Level) + FarAboveUs);

    // The one who still lived waited at the foot of the Great Lift, the others rose 2,300 yards away and came one by one past elites of level 33 to 34: 26 deaths in 47 minutes, and the
    // place stayed, for nobody fell beside it (party H, main world, Dec 31, 2026, 11:47 to 12:34, FAULTS 333). Three more on the way there: the town nearest to where most of us are.
    internal static Vec4? NearerRefuge(GroupPlan plan, List<BotContext> members, Func<Vec4, Vec4?> town)
    {
        if (plan.WaitAt is not { } kept || plan.WaitsSinceUtc == default || plan.Fell.Count(f => f.Utc > plan.WaitsSinceUtc) < MeatGrinderDeaths) return null;   // cb:fold every tick of the wait
        var away = members.Where(m => m.MapId != kept.Map || Dist2(m.Pos.X, m.Pos.Y, kept.X, kept.Y) > 300f).ToList();
        if (away.Count * 2 <= members.Count) return null;   // cb:fold most of us are there
        var amid = away.OrderByDescending(m => away.Count(o => o.MapId == m.MapId && Dist2(o.Pos.X, o.Pos.Y, m.Pos.X, m.Pos.Y) <= OneComesYards)).ThenBy(m => m.Guid).First();
        return town(new Vec4(amid.Pos.X, amid.Pos.Y, amid.Pos.Z, amid.MapId)) is { } there && (there.Map != kept.Map || Dist2(there.X, there.Y, kept.X, kept.Y) > 300f) ? there : null;
    }

    // Risen at the graveyard and weak for ten minutes: we go there. Three of the Horde party stood guard over two empty bodies among raptors of 18, the two
    // were alive 570 yards away (Dec 28, 2026, 19:55, FAULTS 158).
    internal static bool RoseElsewhere(Vec3 at, int map, Vec4 guarded) => map != guarded.Map || Dist2(at.X, at.Y, guarded.X, guarded.Y) > 80f;

    // Round 5 (2026-07-04): death-episode bookkeeping. Counts alive->dead TRANSITIONS (not
    // dead-ticks) into a rolling window; captures proven-safe ground whenever the party has been
    // whole and death-free for a full calm window; and arms the meat-grinder breaker when the
    // window fills — the retreat itself is applied by DriveGroup once the party is whole, and the
    // active-quest shelve by DriveGroupViaVirtual where the virtual context is in scope.
    private static void TrackDeaths(GroupPlan plan, List<BotContext> members, BotContext anchor,
        int anchorGuid, GroupPhase prevPhase)
    {
        var now = DateTime.UtcNow;

        if (RecallTheFallen(plan, members)) EmitForce(anchorGuid, prevPhase, prevPhase, $"somebody joined ({members.Count} here), the party plans anew", members);
        var deadNow = new HashSet<int>(members.Where(m => m.Dead).Select(m => m.Guid));
        foreach (var g in deadNow)
        {
            if (!plan.LastDeadGuids.Contains(g))
            {
                CircuitTrace.Hit(g, "group: new death recorded in window");
                plan.RecentDeaths.Enqueue(now);
                if (members.FirstOrDefault(m => m.Guid == g) is { } fallen) plan.Fell.Add((now, fallen.FallenAt));   // cb:fold named by the line above
                plan.LastDeathUtc = now;
            }
        }
        plan.LastDeadGuids.Clear();
        foreach (var g in deadNow) plan.LastDeadGuids.Add(g);

        // Rez guard stamp (round 5): every tick a LIVING groupmate stands within guard range of a
        // dead member's corpse, refresh that member's GroupGuardNearUtc. MaintenancePlanner's
        // in-place rez gate reads this — a grouped bot does not stand up at 50% HP alone in the
        // camp that killed it; it waits (capped) for the defend protocol's converge to arrive.
        foreach (var dm in members)
        {
            if (!dm.Dead) { CircuitTrace.Hit(dm.Guid, "group: rez-guard scan skips living member"); continue; }
            bool guarded = members.Any(o => o.Guid != dm.Guid && !o.Dead
                && o.MapId == dm.FallenAt.Map
                && Dist2(o.Pos.X, o.Pos.Y, dm.FallenAt.X, dm.FallenAt.Y) <= GroupGuardYards);
            if (guarded) { CircuitTrace.Hit(dm.Guid, "group: corpse guarded by teammate"); dm.GroupGuardNearUtc = now; }
        }

        while (plan.RecentDeaths.Count > 0
               && (now - plan.RecentDeaths.Peek()).TotalSeconds > MeatGrinderWindowSec)
            plan.RecentDeaths.Dequeue();

        // Proven-safe ground: the party is whole and has not lost anyone for the full calm window.
        // (LastDeathUtc default = MinValue, so a fresh group's spawn point qualifies immediately.)
        if (deadNow.Count == 0 && (now - plan.LastDeathUtc).TotalSeconds > SafePointCalmSec)
        {
            CircuitTrace.Hit(anchor.Guid, "group: calm window, safe point captured");
            plan.LastSafePoint = new Vec4(
                MathF.Round(anchor.Pos.X / 5f) * 5f,
                MathF.Round(anchor.Pos.Y / 5f) * 5f,
                anchor.Pos.Z, anchor.MapId);
            plan.HasLastSafePoint = true;
            plan.Calm(plan.LastSafePoint);
        }

        bool retreatActive = plan.RetreatUntil is DateTime r && now < r;
        if (plan.RecentDeaths.Count >= MeatGrinderDeaths && !plan.RetreatPending && !retreatActive)
        {
            CircuitTrace.Hit(anchor.Guid, "group: meat-grinder breaker armed", plan.RecentDeaths.Count);
            plan.RetreatPending = true;
            plan.PendingGrinderDefer = true;
            RememberDefeat(plan, members);
            EmitForce(anchorGuid, prevPhase, prevPhase,
                $"MEAT-GRINDER: {plan.RecentDeaths.Count} deaths/{MeatGrinderWindowSec}s"
                + (plan.HasLastSafePoint
                    ? $" -> retreat when whole + shelve active quest, last calm at ({plan.LastSafePoint.X:F0},{plan.LastSafePoint.Y:F0})"
                    : " -> no safe point yet; shelve active quest only")
                + (anchor.NormalRules ? $", the place is closed until level {members.Min(m => m.Level) + 2}" : ""), members);
        }
    }

    // What beat the party is remembered by everybody in it, and so outlives a restart (BotMemory): the first time for an hour, then longer each time.
    // Only the party's own planner knew it, for some minutes: party H went back to the same caves twice after a restart and was wiped out a third
    // time (main world, Dec 29, 2026, 11:54, 12:02, 13:33, FAULTS 229). A quest that is done stays open, its way does not lead back into the camp.
    // And the other way round: where each of them fell before a restart is where the party fell. Whoever joins brings that and the quests put aside, so the
    // party plans anew: in the first second after a restart two of five were there, chose the caves that had beaten all five, and nobody asked again
    // (main world, Dec 29, 2026, 13:51:22).
    internal static bool RecallTheFallen(GroupPlan plan, List<BotContext> members)
    {
        bool joined = false;
        foreach (var m in members)
        {
            if (!m.NormalRules || m.Identity is not { } id || !plan.FellKnownFrom.Add(m.Guid)) continue;   // cb:fold asked already
            joined = true;
            foreach (var f in id.Fallen) plan.Fell.Add((f.Utc, new Vec4(f.X, f.Y, 0, f.Map)));
            CircuitTrace.Hit(m.Guid, "group: a member's falls known to the party", id.Fallen.Count);
        }
        if (!joined || plan.Virtual is not { Quest: { Active: not null } chosen } planner) return false;   // cb:fold nothing chosen yet
        CircuitTrace.Hit(planner.Guid, "group: somebody joined, the party plans anew", chosen.Active.QuestId);
        chosen.Active = null;
        planner.Pending = null;
        planner.SetStep("plan");
        plan.LatchedObjective = ExecDirective.None;
        return true;
    }

    internal static readonly TimeSpan PlaceShunnedFor = TimeSpan.FromHours(4);

    // The place as well, whatever quest leads there, for four hours: party H had put one quest aside for an hour, came back for it when the hour was over,
    // turned to a second one in the same caves and was wiped out a fifth time (main world, Dec 29, 2026, 15:25, FAULTS 233). A fall counts for
    // three quarters of an hour (FellHere, two of them close a place); these are dated ahead, so that they count for longer and outlive a restart.
    private static void ShunThePlace(GroupPlan plan, List<BotContext> members, DateTime now)
    {
        var ahead = now + PlaceShunnedFor - BotIdentity.FallenFor;
        for (int i = 0; i < plan.Fell.Count; i++)
            if (plan.Fell[i].Utc <= now && (now - plan.Fell[i].Utc).TotalSeconds <= MeatGrinderWindowSec) plan.Fell[i] = (ahead, plan.Fell[i].At);   // cb:fold list walk
        int weakest = members.Min(m => m.Level);
        foreach (var m in members.Where(m => m.NormalRules && m.Identity != null))
            foreach (var body in members.Where(d => d.Dead)) m.Identity!.Shun(body.FallenAt, weakest, now);
        foreach (var m in members)
        {
            if (!m.Dead || !m.NormalRules || m.Identity is not { } id) continue;   // cb:fold only who fell
            CircuitTrace.Hit(m.Guid, "group: the place that beat the party is shunned");
            id.Fallen.RemoveAll(f => f.Utc <= now && (now - f.Utc).TotalSeconds <= MeatGrinderWindowSec);
            id.Fallen.Add((m.FallenAt.X, m.FallenAt.Y, m.FallenAt.Map, ahead));
        }
    }

    internal static void RememberDefeat(GroupPlan plan, List<BotContext> members)
    {
        ShunThePlace(plan, members, DateTime.UtcNow);
        if (plan.Virtual?.Quest?.Active is not { } active) return;   // cb:fold no quest to blame
        if (!members.Any(m => m.QuestLog.TryGetValue(active.QuestId, out var e) && e.Status != QuestStatusComplete)) return;   // cb:fold on the way to hand it in
        foreach (var m in members)
        {
            if (!m.NormalRules || m.Identity is not { } id) continue;   // cb:fold only leveling characters
            int times = id.QuestFailStreak.GetValueOrDefault(active.QuestId, 0) + 1;
            CircuitTrace.Hit(m.Guid, "group: the party was beaten at this quest", active.QuestId);
            id.QuestFailStreak[active.QuestId] = times;
            id.DeferQuest(active.QuestId, TimeSpan.FromHours(Math.Min(times, 6)));
        }
    }

    // Fix 4 (2026-07-04): force-expire the group's deferrals — from the VIRTUAL identity AND from
    // every present member's own identity (the virtual re-unions the raw member dicts every tick,
    // so clearing only the virtual copy would be undone one tick later). Time-based always;
    // level-based only when the ladder has escalated to rung 3. Also clears the per-quest fail
    // bookkeeping so the retry isn't instantly re-shelved by a stale streak.
    private static int ForceExpireDeferrals(BotContext vctx, List<BotContext> members, bool includeLevel)
    {
        var vid = vctx.Identity;
        if (vid == null) { CircuitTrace.Hit(vctx.Guid, "group: no virtual identity, nothing to expire"); return 0; }

        var toClear = vid.DeferredQuestIds
            .Where(kv => kv.Value.ExpiresAt.HasValue || (includeLevel && kv.Value.RequiredLevel.HasValue))
            .Select(kv => kv.Key)
            .ToList();

        foreach (var qid in toClear)
        {
            vid.DeferredQuestIds.Remove(qid);
            vid.QuestFailStreak.Remove(qid);
            vid.QuestDeferralCounts.Remove(qid);
            foreach (var m in members)
            {
                var id = m.Identity;
                if (id == null) { CircuitTrace.Hit(m.Guid, "group: member identity missing, skip expire"); continue; }
                id.DeferredQuestIds.Remove(qid);
                id.QuestFailStreak.Remove(qid);
                id.QuestDeferralCounts.Remove(qid);
            }
        }
        return toClear.Count;
    }

    // ── Predicates / helpers ──

    // A peeled member -- dead (death recovery), or ALIVE but off on its own survival/upkeep
    // errand (a vendor/repair trip under Goal.Maintenance, or a training trip under Goal.Training).
    // All three are solo trips this bot's OWN planner drives outside the group's stamp; without
    // catching the alive cases here the coordinator kept advancing the shared objective as if
    // every member were still present, so a bot mid-vendor-run or mid-trainer-run got left behind
    // ungated (until the §6 liveness escape eventually stopped counting it) instead of the team
    // holding for it the same way it already holds for a death.
    //
    // 2026-07-01: the two ALIVE cases (Maintenance / Training) carry the SAME liveness escape every
    // other gate in this file already uses (GateLivenessSec) -- a vendor/trainer errand that's
    // genuinely wedged (unreachable NPC, dead-end pocket, stuck cooldown loop) must not freeze the
    // whole team FOREVER; its own planner's give-up backstop (VendorRouteGiveupSec / TrainingPlanner's
    // RouteDeadline) still owns actually resolving the wedge -- this only stops it from ALSO
    // deadlocking the group in the meantime. DEATH is deliberately left unconditional, matching the
    // original (pre-this-session) behavior: a slow multi-phase heal-to-full can legitimately run
    // TimeSinceProgressSec past 90s without being stuck, and MaxDeadSec (300s) is already death's own
    // backstop -- narrowing the escape to just the two NEW cases avoids regressing a working path to
    // chase a bug that may not even be there.
    // Under normal rules the server says who could pay for a lesson. The rule of two more levels for everybody counts from a
    // level kept in memory only: ten characters had learned five lessons between them by level 8 (Dec 28, 2026), and every restart
    // began the count anew. Half the party is worth the way at once, a single one after a quarter of an hour.
    internal static readonly TimeSpan LonePupilWaits = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TrainLeave = TimeSpan.FromSeconds(15);

    internal static bool CanLearn(BotContext m, DateTime now)
        => !m.Dead && m.Identity is { HasUnlearnedSpells: true } id && !(id.TrainCooldownUntil is DateTime until && now < until);

    // One lesson is not worth tearing the party apart: Torhoof walked 1,000 yards from the Barrens back to Razor Hill, two of the four left behind
    // died, and nine minutes were gone (Dec 28, 2026, 11:38). Alone one goes when a trainer is near; an hour without one is long enough.
    internal const float SchoolIsNear = 400f;
    // Two and a half hours, about a level: at one hour ten of twenty trips were for one or two of five, eight minutes there and eight back, for one to four lessons
    // (both parties, Dec 28, 22:00 to Dec 30, 2026, 02:45; all trips together 15 and 18 % of their time, FAULTS 266).
    internal static readonly TimeSpan LonePupilWaitsAtMost = TimeSpan.FromMinutes(150);

    /// <summary>The trainer nearest to a place who has something for this one, null = none in reach. Set at start.</summary>
    public static Func<BotContext, Vec4, Vec4?>? School;

    // Each one alone to another town: of eleven times a mage set out, four ended with a lesson; three of party H turned back before enemies the
    // five of them pass (Dec 28, 2026, 05:00 to 13:23). So the party goes to the town where most of its pupils find a trainer, and only there
    // everyone looks for their own.
    internal const float TownYards = 600f;
    private static readonly TimeSpan SchoolTripFor = TimeSpan.FromMinutes(15), SchoolTripPause = TimeSpan.FromMinutes(30), SchoolTripMore = TimeSpan.FromMinutes(5), SchoolTripAtMost = TimeSpan.FromMinutes(45);

    /// <summary>Town: everybody goes there. Open: those with a trainer in this town have leave now.</summary>
    internal static (Vec4? Town, bool Open) ToSchool(GroupPlan plan, List<BotContext> members, DateTime now, Func<BotContext, Vec4, Vec4?>? school)
    {
        static float Far(Vec4 a, Vec4 b) => Dist2(a.X, a.Y, b.X, b.Y);
        static Vec4 At(BotContext m) => new(m.Pos.X, m.Pos.Y, m.Pos.Z, m.MapId);
        float? Own(BotContext m) => school!(m, At(m)) is { } t ? Far(At(m), t) : null;
        if (plan.SchoolTrip is { } trip)
        {
            // Whoever comes nearer is not late: party H landed in Orgrimmar 24 seconds after its quarter of an hour, 170 yards before the trainers, and flew back without a
            // lesson; three of 30 trips ended like that (main world, Dec 29, 2026, 23:31 to 23:48, FAULTS 259). Three quarters of an hour is the end of it all the same.
            float left = members.Where(m => m.MapId == trip.Place.Map).Select(m => Far(At(m), trip.Place)).OrderBy(d => d).ElementAtOrDefault(members.Count / 2);
            if (left > 0 && left < trip.Nearest - 50f)
            {
                CircuitTrace.Hit(members[0].Guid, "group: nearer to the town of the trainers than ever", (int)left);
                var longer = now + SchoolTripMore < trip.Last ? now + SchoolTripMore : trip.Last;
                plan.SchoolTrip = trip = trip with { Nearest = left, Until = longer > trip.Until ? longer : trip.Until };
            }
            if (now >= trip.Until || members.Any(m => m.MapId != trip.Place.Map))
            {
                CircuitTrace.Hit(members[0].Guid, "group: the town of the trainers was not reached in time");
                plan.SchoolTrip = null;
                plan.NoSchoolBefore = now + SchoolTripPause;
                PupilsWaitAnew(members, now);
                return (null, false);
            }
            if (!members.Any(m => CanLearn(m, now)))
            {
                CircuitTrace.Hit(members[0].Guid, "group: nobody has a lesson to pay any more, no trip");
                plan.SchoolTrip = null;
                return (null, false);
            }
            if (members.Any(m => Far(At(m), trip.Place) > TogetherYards)) return (trip.Place, false);   // cb:fold every tick of the way
            plan.SchoolTrip = null;
        }
        else
        {
            if (now < plan.NoSchoolBefore || !LessonsAreDue(plan, members, now, school == null ? null : Own)) return (null, false);   // cb:fold nothing due
            if (school != null && !members.Any(m => CanLearn(m, now) && Own(m) <= SchoolIsNear))
            {
                var pupils = members.Where(m => CanLearn(m, now)).ToList();
                var town = pupils.Select(m => school(m, At(m))).OfType<Vec4>()
                    .OrderByDescending(p => pupils.Count(m => school(m, p) is { } t && Far(t, p) <= TownYards)).ThenBy(p => Far(At(members[0]), p)).First();
                plan.SchoolTrip = (town, now + TimeSpan.FromSeconds(Math.Max(SchoolTripFor.TotalSeconds, Far(At(members[0]), town) / 4f)), now + SchoolTripAtMost,
                    members.Select(m => Far(At(m), town)).OrderBy(d => d).ElementAt(members.Count / 2));
                return (town, false);
            }
        }
        plan.PupilsSince = null;
        PupilsWaitAnew(members, now);
        foreach (var m in members.Where(m => school == null || Own(m) <= TownYards)) m.TrainLeaveUntil = now + TrainLeave;
        return (null, true);
    }

    private static void PupilsWaitAnew(List<BotContext> members, DateTime now)
    {
        foreach (var m in members)
            if (m.Identity is { PupilSinceUtc: not null } id) id.PupilSinceUtc = now;   // cb:fold every pupil of the party
    }

    /// <summary>One of us finds no path to where all the others go, five times in more than two minutes: cut off, and the others are called back to a place they cannot reach either. Torhoof had
    /// fallen through the floor of Orgrimmar and ran about under the city; the party was sent off and called back for half an hour (main world, Dec 30, 2026, 21:30, FAULTS 317).</summary>
    internal static bool CutOff(BotContext one, IReadOnlyList<BotContext> members, DateTime now)
    {
        if (!one.NormalRules || one.Dead || members.Count < 3) return false;
        bool There(BotContext m, float x, float y, DateTime at) => m.NoPaths.Any(p => now - p.Utc < TimeSpan.FromMinutes(12) && Dist2(p.X, p.Y, x, y) <= 40f && p.Utc <= at);
        foreach (var p in one.NoPaths)
        {   // cb:fold pure judgement, the caller names the outcome
            var same = one.NoPaths.Where(q => now - q.Utc < TimeSpan.FromMinutes(12) && Dist2(p.X, p.Y, q.X, q.Y) <= 40f).ToList();
            if (same.Count >= 5 && same.Max(q => q.Utc) - same.Min(q => q.Utc) >= TimeSpan.FromMinutes(2) && now - same.Max(q => q.Utc) < TimeSpan.FromMinutes(5)
                && members.All(m => m == one || m.MapId == one.MapId && !There(m, p.X, p.Y, now))) return true;
        }
        return false;
    }

    private static int RacesOf(List<BotContext> members) => members.Aggregate(0, (mask, m) => mask | BotIdentity.PlayerGroupMask(m.Identity?.Race));

    // As with the supplies: the way there is judged first, and who was not reached is left out (FAULTS 309).
    private static NpcLocation? ShopWithin(GroupPlan plan, List<BotContext> members, BotContext anchor, ZoneDataLoader zoneData, ZoneSafetyMap safety, bool repair)
    {
        var shut = plan.ShopsNotReached(DateTime.UtcNow);
        for (int i = 0; i < 6; i++)
        {   // cb:fold candidates one by one, the caller names the outcome
            var one = zoneData.GetNearestVendor(anchor.ZoneId, anchor.MapId, anchor.Pos.X, anchor.Pos.Y, members.Min(m => m.Level), repair, RacesOf(members), avoidAlso: shut);
            if (one == null || Dist2(one.X, one.Y, anchor.Pos.X, anchor.Pos.Y) < 300f || safety.GetMaxCreatureLevelOnPath(anchor.MapId, anchor.Pos.X, anchor.Pos.Y, one.X, one.Y,
                    ZoneSafetyMap.TeamFromFaction(anchor.Identity?.Faction)) <= members.Min(m => m.Level) + SupplyPathLevels) return one;
            shut.Add(new Vec4(one.X, one.Y, one.Z, one.MapId));
        }
        return null;
    }

    /// <summary>Somebody wears broken gear and the next smith is far, or there is none we know a way to: a party of people opens its bags and goes home together. Only if all of them
    /// can, live in the same place, and a smith works there; once an hour. Ninjaqueen fought for an hour with nothing whole on her body and died three times, the last time alone on
    /// the way to a smith 2,985 yards off, while all five were bound at the Crossroads (main world, Dec 30, 2026, 17:46 to 18:46, FAULTS 309).</summary>
    internal static bool HomeForTheSmith(GroupPlan plan, List<BotContext> members, float shopYards, DateTime now, Func<(int Map, float X, float Y), float> smithFromInn)
    {
        if (shopYards <= 1000f || members.Count < plan.Belong || now < plan.HomeTogetherNotBefore || !members.Any(m => m.Durability <= 0 && m.RepairWorthAsking)) return false;   // cb:fold pure judgement, the caller names the outcome
        if (members.Any(m => !m.NormalRules || m.Dead || m.InCombat || m.StoneReady != true || m.Inn == null || !BotBrain.MayHearth(m, now))) return false;   // cb:fold as above
        var inn = members[0].Inn!.Value;
        if (members.Any(m => m.Inn!.Value.Map != inn.Map || Dist2(m.Inn.Value.X, m.Inn.Value.Y, inn.X, inn.Y) > 300f)) return false;   // cb:fold as above
        if (members.Any(m => m.MapId == inn.Map && Dist2(m.Pos.X, m.Pos.Y, inn.X, inn.Y) < 800f)) return false;   // cb:fold as above
        return smithFromInn(inn) <= 400f;
    }

    internal static bool ShopsNow(GroupPhase before, GroupPlan plan)
        => before == GroupPhase.GroupVendor && plan.VendorNpcEntry != 0 && plan.ShopStands(plan.TimeInPhaseSec, DateTime.UtcNow);

    internal const float YardsForALevel = 500f;

    /// <summary>A long way for a lesson has to pay: each level somebody has not been to school since is worth 500 yards of it, and whoever is four levels behind goes in any case. Eleven trips each in 23
    /// hours cost both parties 9 % of their time without the way back, five levels long; three brought nothing, others one lesson (main world, Dec 29, 2026, 12:00 to Dec 30, 11:22, FAULTS 283).</summary>
    internal static bool WorthTheWay(List<BotContext> members, DateTime now, Func<BotContext, float?> school)
    {
        var pupils = members.Where(m => CanLearn(m, now)).Select(m => (Way: school(m), Behind: m.Identity!.TaughtAtLevel == 0 ? 3 : Math.Max(0, m.Level - m.Identity.TaughtAtLevel)))
            .Where(p => p.Way != null).ToList();
        return pupils.Count > 0 && (pupils.Any(p => p.Way <= SchoolIsNear || p.Behind >= 4) || pupils.Sum(p => p.Behind) * YardsForALevel >= pupils.Average(p => p.Way!.Value));
    }

    internal static bool LessonsAreDue(GroupPlan plan, List<BotContext> members, DateTime now, Func<BotContext, float?>? school = null)
    {
        // Whoever finds no trainer in reach is no pupil today: the window opened for three, two had nobody to go to, and the third walked
        // 1,200 yards alone (party A, Dec 28, 2026, 12:44).
        int pupils = members.Count(m => CanLearn(m, now) && (school == null || school(m) != null));
        if (pupils == 0)
        {
            plan.PupilsSince = null;   // cb:fold nobody owes a visit
            return false;
        }
        plan.PupilsSince ??= members.Where(m => CanLearn(m, now) && (school == null || school(m) != null)).Min(m => m.Identity!.PupilSinceUtc) is { } since
            && since < now ? since : now;
        // Not out of a fight, and not out of a dungeon: only the two continents have trainers.
        if (members.Any(m => m.InCombat || m.MapId > 1)) return false;   // cb:fold asked again next tick
        if (pupils * 2 >= members.Count) return school == null || WorthTheWay(members, now, school);   // cb:fold half of us: at once
        var waited = now - plan.PupilsSince;
        return waited >= LonePupilWaits
            && (school == null || waited >= LonePupilWaitsAtMost && members.Any(m => CanLearn(m, now) && school(m) != null && m.Identity!.TaughtAtLevel < m.Level) && WorthTheWay(members, now, school) || members.Any(m => CanLearn(m, now) && school(m) <= SchoolIsNear));
    }

    internal static bool AnyRecovering(List<BotContext> members, DateTime now)
    {
        bool any = false;
        foreach (var m in members)
        {
            bool errand = m.Goal == Goal.Maintenance || m.Goal == Goal.Training;
            bool nearer = ComesNearer(m, errand, now);   // asked of everybody each time: the next trip to the same place begins anew
            any |= m.Dead || errand && (m.TimeSinceProgressSec <= GateLivenessSec || nearer);
        }
        return any;
    }

    // A walk of more than 90 seconds is no standstill. Without this the party went on while one of them was still on the way to the trainer,
    // found itself torn apart, and met at a place that one had long left: eight minutes, twice (party A, Dec 28, 2026, 12:44 to 12:52).
    private static bool ComesNearer(BotContext m, bool errand, DateTime now)
    {
        Vec4? goal = !errand || !m.NormalRules || m.Dead ? null : m.Goal == Goal.Training ? m.Train?.TrainerPos : m.Service?.TargetPos;
        if (goal is not { } to || to.Map != m.MapId)
        {
            m.Errand = null;   // cb:fold no errand on this map
            return false;
        }
        float left = Dist2(m.Pos.X, m.Pos.Y, to.X, to.Y);
        if (m.Errand is not { } way || way.To.X != to.X || way.To.Y != to.Y || left < way.Left - 10f)
        {
            m.Errand = (to, left, now);   // cb:fold every few steps of the way
            return true;
        }
        return (now - way.Utc).TotalSeconds <= GateLivenessSec;
    }

    // Isolation is proven: enough consecutive isolated failures from the same spot, and the latest one is fresh.
    // An idle sealed member retries only about once a minute, hence the wide bound; it still requires the same
    // session, map and spot.
    internal const int StrandedIslandStreak = 3;
    internal static readonly TimeSpan StrandedEvidenceAge = TimeSpan.FromMinutes(3);
    internal static bool Stranded(BotContext m, DateTime now)
        => m.IsolatedStart is { } mark && m.BridgeSessionId != 0 && mark.Session == m.BridgeSessionId &&
           mark.Map == m.MapId && now >= mark.Utc && now - mark.Utc <= StrandedEvidenceAge &&
           m.Pos.Dist3D(mark.Origin) <= 4 && (m.Identity?.IslandStreak ?? 0) >= StrandedIslandStreak;

    // A member that is dead or hasn't made progress within the liveness window stops gating the
    // group's phases (§6): one frozen member must never freeze the team. Its own progress clock
    // (kill / quest / level / ack) resets this, so it is stateless.
    private static bool IsStuck(BotContext m)
        => m.Dead
           || (m.NoPathQuarantinedOrder is { } order && order == m.GroupOrder)
           || m.TimeSinceProgressSec > GateLivenessSec;

    // Hunting we spread out: two at 105 yards were called back in the middle of a fight, 73 seconds for nothing (Dec 28, 2026, 09:57).
    internal const float TornApartYards = 100f, TornApartHuntingYards = 160f, TogetherYards = 40f;
    private static readonly TimeSpan RejoinFor = TimeSpan.FromMinutes(3), RejoinPause = TimeSpan.FromMinutes(5);

    // Everybody got the same goal and walked there alone. Whoever had to fight on the way fell behind, and then the Core would not let him
    // follow: what five of us carry is too much for one. Three of a party stood in Orgrimmar and two before its gate, 650 yards apart, for
    // ten minutes (Dec 28, 2026, FAULTS 107). The many go back to the few, they are the ones who can.
    // A place where somebody stands is taken as it is: two yards beside it, at the same height, can be the air above the street below. Three went
    // 33 yards under the one they were to meet (Orgrimmar, Dec 28, 2026, 13:49).
    private static float Even(BotContext m, float at) => m.NormalRules ? at : MathF.Round(at / 5f) * 5f;

    // Three minutes are 1260 yards for somebody nothing stops. Torhoof had gone home by Hearthstone, 1550 yards away: the four gave up on half the
    // way, and all five went on to the next goal, 1350 yards apart (Dec 28, 2026, 14:54 to 14:59, FAULTS 138).
    internal static TimeSpan TimeToMeet(float yards) => TimeSpan.FromSeconds(Math.Clamp(yards / 4f, RejoinFor.TotalSeconds, 900));

    internal static Vec4? RejoinAt(GroupPlan plan, List<BotContext> members, DateTime now)
    {
        static float Apart(BotContext a, BotContext b) => Dist2(a.Pos.X, a.Pos.Y, b.Pos.X, b.Pos.Y);
        BotContext Amid() => members.OrderByDescending(m => members.Count(o => Apart(m, o) <= TogetherYards)).ThenBy(m => m.Guid).First();
        BotContext Lone() => members.OrderBy(m => members.Count(o => Apart(m, o) <= TogetherYards)).ThenBy(m => m.Guid).First();
        // On the road and in the hunt nobody is within forty yards of everybody; for who is far away a hundred count as together.
        int Near(BotContext m) => members.Count(o => Apart(m, o) <= TornApartYards);
        bool oneMap = members.Count > 1 && members.All(m => m.MapId == members[0].MapId);
        // Asked anew on the way as well: after a start of the web app they report one by one, and the place was chosen when two of five were known.
        BotContext far = members.OrderBy(Near).ThenBy(m => m.Guid).First(), amid = members.OrderByDescending(Near).ThenBy(m => m.Guid).First();
        bool comes = oneMap && !far.Dead && Apart(amid, far) > OneComesYards && Near(amid) >= 3;
        if (comes && !plan.OneComes && !plan.RejoinTurned && plan.Rejoin != null && !WayRefused(far, new Vec4(amid.Pos.X, amid.Pos.Y, amid.Pos.Z, amid.MapId), now))
        {
            CircuitTrace.Hit(far.Guid, "group: it is the one who comes after all");
            plan.Rejoin = null;
            plan.NoRejoinBefore = now;
        }
        if (plan.Rejoin is { } going)
        {
            // Those who hunt meanwhile are never all within forty yards.
            float together = plan.OneComes ? TornApartYards : TogetherYards;
            bool refused = plan.OneComes && oneMap && WayRefused(far, going.Place, now);
            if (now < going.Until && !refused && oneMap && members[0].MapId == going.Place.Map
                && members.Any(a => members.Any(b => Apart(a, b) > together)))   // cb:fold every tick of the way; together anywhere is together
            {
                if (plan.OneComes) return going.Place;   // cb:fold who hunts is always in a fight, that is no reason to move the place
                if (HeldByEnemies(members, going.Place) is not { } held || now < plan.RejoinMovedUtc + RejoinStays) return going.Place;   // cb:fold nobody is kept from coming
                CircuitTrace.Hit(held.Guid, "group: who fights cannot come, the others go there");
                plan.RejoinMovedUtc = now;
                var fight = new Vec4(Even(held, held.Pos.X), Even(held, held.Pos.Y), held.Pos.Z, held.MapId);
                plan.Rejoin = (fight, going.Until);
                return fight;
            }
            // The many could not get to the one: then the one comes to the many. The Alliance party gave up after three minutes, hunted on, and five minutes
            // later Yorrider was 450 yards away (Dec 28, 2026, 20:18 to 20:23, FAULTS 162).
            // Its time is counted as the crow flies. Vanishdruid had 6,300 yards of road for 1,587, was at 3,700 when the time was up, and then stood and waited for the four, who had set out
            // (party A, main world, Dec 31, 2026, 12:52 to 13:06, FAULTS 335). As long as the road gets shorter it goes on.
            if (plan.OneComes && !refused && oneMap && now >= going.Until && far.RoadTo(going.Place.X, going.Place.Y, now) is { } road && road < plan.RejoinRoad - 200f)
            {
                CircuitTrace.Hit(far.Guid, "group: a long road, but it comes nearer, more time", (int)road);
                plan.RejoinRoad = road;
                plan.Rejoin = (going.Place, now + TimeSpan.FromSeconds(Math.Clamp(road / 6f, 60, 900)));
                return going.Place;
            }
            // Nor do the fights on the way count. Four were called to Vanishdruid, 843 yards, 210 seconds; they fought four times, stood before the last ones when the time was up, and went off
            // to a merchant the other way. Vanishdruid fell alone two minutes later (13:37:56 to 13:43:46, FAULTS 335). Who has come clearly nearer gets more time.
            float gap = members.Max(m => Dist2(m.Pos.X, m.Pos.Y, going.Place.X, going.Place.Y));
            if (!refused && oneMap && now >= going.Until && members[0].MapId == going.Place.Map && gap > TogetherYards && gap < plan.RejoinGap - 100f)
            {
                CircuitTrace.Hit(members[0].Guid, "group: not there yet, but clearly nearer, more time", (int)gap);
                plan.RejoinGap = gap;
                plan.Rejoin = (going.Place, now + TimeSpan.FromSeconds(Math.Clamp(gap / 4f, 60, 900)));
                return going.Place;
            }
            if ((now >= going.Until || refused) && oneMap && !plan.RejoinTurned)
            {
                var host = plan.OneComes ? far : Amid();
                CircuitTrace.Hit(host.Guid, "group: not together in time, now the other way round");
                plan.RejoinTurned = true;
                plan.OneComes = false;
                var there = new Vec4(Even(host, host.Pos.X), Even(host, host.Pos.Y), host.Pos.Z, host.MapId);
                plan.RejoinGap = members.Max(m => Apart(m, host));
                plan.Rejoin = (there, now + TimeToMeet(plan.RejoinGap));
                return there;
            }
            CircuitTrace.Hit(members[0].Guid, now < going.Until ? "group: together again" : "group: not together in time, on with those who are here");
            plan.RejoinTurned = plan.OneComes = false;
            plan.Rejoin = null;
            plan.NoRejoinBefore = now < going.Until ? now : now + RejoinPause;
            return null;
        }
        float torn = plan.Phase is GroupPhase.Objective or GroupPhase.GroupGrind ? TornApartHuntingYards : TornApartYards;
        if (!oneMap || now < plan.NoRejoinBefore || !members.Any(a => members.Any(b => Apart(a, b) > torn))) return null;   // cb:fold every tick of a party that is together
        plan.OneComes = comes;
        plan.RejoinRoad = float.MaxValue;
        if (plan.OneComes) CircuitTrace.Hit(far.Guid, "group: far away, comes to the others, who hunt on", (int)Apart(amid, far));   // cb:fold else the many go to the few, as ever
        var to = plan.OneComes ? amid : Lone();
        var place = new Vec4(Even(to, to.Pos.X), Even(to, to.Pos.Y), to.Pos.Z, to.MapId);
        plan.RejoinGap = members.Max(m => Apart(m, to));
        plan.Rejoin = (place, now + TimeToMeet(plan.RejoinGap));
        return place;
    }

    // Nershadow had gone home by Hearthstone, 2100 yards away: four walked there for five minutes and earned nothing, where one could have walked alone, as the twenty
    // others do all day (main world, Dec 29, 2026, 12:20, FAULTS 225). Nearer than this the many still go to the few (107), and also when the Core refuses the one the way.
    internal const float OneComesYards = 700f;
    private static bool WayRefused(BotContext m, Vec4 place, DateTime now)
    {
        bool There((float X, float Y, DateTime Utc)? way) => way is { } w && now - w.Utc < TimeSpan.FromMinutes(2) && Dist2(w.X, w.Y, place.X, place.Y) <= 60f;
        return m.Dead || There(m.NoWayTo) || There(m.DeadlyWayTo) || m.Failure is { CommandType: "MOVE_TO", Reason: "too_strong" or "no_way" } no && now - no.Utc < TimeSpan.FromMinutes(1);
    }

    // The place was the tank's, 46 yards from a mage with four murlocs, a paladin and a hunter: they could not come, the tank stood there for 36 seconds
    // with nothing to do, and three were dead (party A, Dec 29, 2026, 08:02:53 to 08:03:29, FAULTS 214). Where most of the fighting ones stand.
    // Only where help comes in time. Oringlade walked 3000 yards alone to the four in Redridge; every thief of level 6 on the way moved the place to the
    // priest, 2287 yards from those who could not get there at all (08:50 to 08:53, the first half hour of this rule). And only for somebody who has arrived
    // and waits: four on the march stopped half way because one of them had a wolf on him (08:57).
    internal const float HelpYards = 150f;
    private static readonly TimeSpan RejoinStays = TimeSpan.FromSeconds(15);

    internal static BotContext? HeldByEnemies(List<BotContext> members, Vec4 place)
    {
        var fighting = members.Where(m => m.InCombat && !m.Dead).ToList();
        if (fighting.Count == 0 || fighting.Count == members.Count(m => !m.Dead)) return null;   // cb:fold nobody fights, or nobody is free to go
        if (fighting.Any(m => Dist2(m.Pos.X, m.Pos.Y, place.X, place.Y) <= TogetherYards)) return null;   // cb:fold there is help to give at the place itself
        var waiting = members.Where(m => !m.InCombat && !m.Dead && Dist2(m.Pos.X, m.Pos.Y, place.X, place.Y) <= TogetherYards).ToList();
        fighting.RemoveAll(m => !waiting.Any(o => Dist2(m.Pos.X, m.Pos.Y, o.Pos.X, o.Pos.Y) <= HelpYards));
        if (fighting.Count == 0) return null;   // cb:fold nobody waits at the place, or too far from the fight
        return fighting.OrderByDescending(m => fighting.Count(o => Dist2(m.Pos.X, m.Pos.Y, o.Pos.X, o.Pos.Y) <= TogetherYards)).ThenBy(m => Dist2(m.Pos.X, m.Pos.Y, place.X, place.Y)).First();
    }

    // The time for a hand-in is 35 seconds, and Gann was 268 yards away on his round: all five set out for him, and the quest was put aside on the way, twice (party H, main world,
    // Dec 31, 2026, 11:41 and 14:10, FAULTS 339). From the moment the Core said where: the walk there of the farthest, and he walks on meanwhile.
    internal static DateTime? UntilMet(List<BotContext> members, QuestNpcLocation npc, DateTime now)
    {
        if (Strollers.Sighting(npc, now) is not { } seen) return null;   // cb:fold every tick of a hand-in; the caller names the other outcome
        var going = members.Where(m => !m.Dead && m.MapId == npc.Map).Select(m => Dist2(m.Pos.X, m.Pos.Y, seen.At.X, seen.At.Y)).DefaultIfEmpty(0).Max();
        return seen.Utc + TimeSpan.FromSeconds(Math.Clamp(going / 5f + 45, 45, 240));
    }

    // Ninjaqueen went to the innkeeper, 82 yards, while the four others handed in; the time was over, the quest was put aside and the party flew off to the Barrens, 2,100 experience left behind
    // (party H, main world, Dec 31, 2026, 17:51:48 to 17:52:23, FAULTS 349). Some have done it and one close by still owes it: two minutes in all.
    internal static BotContext? LateOne(List<BotContext> members, int questId, QuestNode node, QuestNpcLocation where, DateTime asked, DateTime now)
    {
        if (now - asked > TimeSpan.FromMinutes(2) || members.All(m => QuestPlanner.HandsIn(m, questId, node))) return null;   // cb:fold nobody could: then it is not the time that is short
        var npc = Strollers.Now(where);
        return members.FirstOrDefault(m => !m.Dead && m.MapId == npc.Map && Dist2(m.Pos.X, m.Pos.Y, npc.X, npc.Y) <= 150f && QuestPlanner.HandsIn(m, questId, node));
    }

    // Every present, LIVE member is within reach of the NPC on the same map (a stuck/away member is
    // waited-for only up to the liveness escape, then ignored so the group can advance).
    // Under normal rules one of us at least stands there: on a walk of more than 90 seconds nobody "makes progress", all five were passed
    // over, and the party had arrived 1500 yards before its goal (Dec 28, 2026, 09:11).
    internal static bool AllWithinReach(List<BotContext> members, QuestNpcLocation where, float reach)
    {
        var npc = Strollers.Now(where);
        if (members.Count > 0 && members[0].NormalRules && !members.Any(m => m.MapId == npc.Map && Dist2(m.Pos.X, m.Pos.Y, npc.X, npc.Y) <= reach)) return false;   // cb:fold every tick of the way
        foreach (var m in members)
        {
            if (IsStuck(m)) { CircuitTrace.Hit(m.Guid, "group: stuck member ignored by arrival gate"); continue; }
            if (m.MapId != npc.Map) { CircuitTrace.Hit(m.Guid, "group: member off-map, group not arrived"); return false; }
            if (Dist2(m.Pos.X, m.Pos.Y, npc.X, npc.Y) > reach) { CircuitTrace.Hit(m.Guid, "group: member out of reach, group not arrived"); return false; }
        }
        return true;
    }

    // §5.1 weakest-member travel gate: don't march the group to a target whose path (from the anchor)
    // runs through creatures above the WEAKEST present member's safe band. Acceptance stays per-member;
    // only the group's TRAVEL TARGET is gated. Degrades open if the grid isn't loaded.
    // Cluster-aware (2026-07-04): the corridor is judged by the SHAPE of what's over the band,
    // not its single maximum. Over-band count 0 = the old clean pass. A camp (3+ over-band in one
    // cell), a blanketed corridor (5+ over-band total), or paired deep-reds (2+ spawns 3+ over the
    // band in one cell) veto. Anything else — a lone rare, a straggler pair, a patrol read — is
    // pathable-around and PASSES: the area rule ("avoid what is simply beyond our level") stays,
    // the lone-mob veto goes. The defer-level math downstream still keys the corridor MAX
    // (RouteVirtualUnsafe reads GetMaxCreatureLevelOnPath), unchanged.
    private static bool PathSafeForWeakest(List<BotContext> members, BotContext anchor, QuestNpcLocation target, ZoneSafetyMap safety)
    {
        if (target.Map != anchor.MapId) { CircuitTrace.Hit(anchor.Guid, "group: cross-map target, not group-travelable"); return false; }   // cross-map travel is per-bot, later
        if (!safety.IsLoaded) { CircuitTrace.Hit(anchor.Guid, "group: safety grid unloaded, degrade open"); return true; }
        // A long way is never the straight line: the Core flies, takes the tram or a road, checks the stretches really walked and refuses them itself, and two such
        // refusals put the quest aside (NoWayThere). Seven quests of a party of 17 in Loch Modan were closed until level 49 to 57 for the
        // mountains between it and Redridge, with the flight to Stormwind known to all five (main world, Dec 29, 2026, FAULTS 236).
        // Nor a short one, since the Core walks round enemies above us (FAULTS 245): on the way to Darkshire with five finished quests, by a road the Core had laid around
        // them, the party was called back as soon as 900 yards of straight line were left, and in Redridge four goals fell in two seconds (Dec 29, 2026, 20:56 and
        // 21:06, FAULTS 254). Who stands beside the road is weighed there step by step, with everybody who is here.
        if (anchor.NormalRules) { CircuitTrace.Hit(anchor.Guid, "group: the Core lays the way and judges it"); return true; }
        int weakest = members.Min(m => m.Level);
        int threshold = weakest + TravelSafetyMargin;
        // A group is single-faction — the anchor's team is the group's team (FINDING_002).
        var threat = safety.GetPathThreat(anchor.MapId, anchor.Pos.X, anchor.Pos.Y, target.X, target.Y, threshold,
                                          ZoneSafetyMap.TeamFromFaction(anchor.Identity?.Faction));
        if (threat.OverCount == 0) { CircuitTrace.Hit(anchor.Guid, "group: corridor clean for weakest", threshold); return true; }
        if (threat.MaxCellOver >= PathClusterCellVeto) { CircuitTrace.Hit(anchor.Guid, "group: camp cluster on line, veto", threat.MaxCellOver); return false; }
        if (threat.OverCount >= PathClusterTotalVeto) { CircuitTrace.Hit(anchor.Guid, "group: corridor blanketed over-band, veto", threat.OverCount); return false; }
        if (threat.MaxCellDeep >= PathDeepPairVeto) { CircuitTrace.Hit(anchor.Guid, "group: deep-red pocket on line, veto", threat.MaxCellDeep); return false; }
        return true;
    }

    // Stamp a travel-or-interact phase keyed to an NPC, recording the phase on the plan.
    private static GroupOrder ToNpc(GroupPlan plan, GroupPhase phase, int anchorGuid, QuestNpcLocation npc)
    {
        plan.SetPhase(phase);
        return GroupOrder.ToNpc(phase, anchorGuid, npc.NpcEntry, new Vec4(npc.X, npc.Y, npc.Z, npc.Map));
    }

    // Highest level wins; lowest guid breaks ties (stable tick-to-tick). Members is non-empty.
    private static int ElectAnchor(List<BotContext> members)
    {
        var anchor = members[0];
        foreach (var ctx in members)
            if (ctx.Level > anchor.Level || (ctx.Level == anchor.Level && ctx.Guid < anchor.Guid))
            {
                CircuitTrace.Hit(ctx.Guid, "group: anchor candidate wins election");
                anchor = ctx;
            }
        return anchor.Guid;
    }

    private static BotContext AnchorOf(List<BotContext> members, int anchorGuid)
    {
        foreach (var m in members)
            if (m.Guid == anchorGuid) return m;   // cb:fold pure lookup, anchor identity probed at election
        return members[0];
    }

    private static float Dist2(float ax, float ay, float bx, float by)
    {
        float dx = ax - bx, dy = ay - by;
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}

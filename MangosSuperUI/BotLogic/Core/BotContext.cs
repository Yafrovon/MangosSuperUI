namespace MangosSuperUI.BotLogic.Core;

using MangosSuperUI.BotLogic.Data;   // QuestNode (quest scratch)
using MangosSuperUI.BotLogic.Tracking;

// ============================================================================
// BotContext — THE live state. The keystone of the rebuild (§3.4).
//
// One per bot: the authoritative record of what the bot is doing and how it's
// going. The architecture fix AND the observability fix in one object — dump it
// (FleetReport) and you have the complete picture, no grep, no six log streams.
//
// Owned and mutated by the brain (BotBrain/BotExecutor). The Supervisor writes
// the verdict fields. Planners READ it and never mutate control state.
// ============================================================================

// ------------------------------ Geometry -----------------------------------
public readonly struct Vec3
{
    public float X { get; }
    public float Y { get; }
    public float Z { get; }
    public Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }

    public float Dist2D(Vec3 o) { float dx = X - o.X, dy = Y - o.Y; return MathF.Sqrt(dx * dx + dy * dy); }
    public float Dist3D(Vec3 o) { float dx = X - o.X, dy = Y - o.Y, dz = Z - o.Z; return MathF.Sqrt(dx * dx + dy * dy + dz * dz); }

    public override string ToString() => $"({X:F0},{Y:F0},{Z:F0})";
}

public readonly struct Vec4
{
    public float X { get; }
    public float Y { get; }
    public float Z { get; }
    public int Map { get; }
    public Vec4(float x, float y, float z, int map) { X = x; Y = y; Z = z; Map = map; }

    public Vec3 Pos => new(X, Y, Z);
    public override string ToString() => $"({X:F0},{Y:F0},{Z:F0})@{Map}";
}

// ---------------------------- The WAIT (§3.5) ------------------------------
// Every command BotBrain issues sets ctx.Pending. The matching outcome clears
// it and stamps a progress timer. The Supervisor's first, universal stall rule
// is DeadlineUtc exceeded — independent of any domain.
public sealed class Outstanding
{
    /// <summary>
    /// Protocol correlation id sent as top-level <c>cbt</c>. Real bridge WAITs
    /// always use a positive value; the coordinator's synthetic/virtual waits
    /// use zero because no wire outcome resolves them.
    /// </summary>
    public long CorrelationId { get; init; }
    public string CommandType { get; init; } = "";
    public string ExpectedEvent { get; init; } = "";
    public DateTime SentUtc { get; init; }
    public DateTime DeadlineUtc { get; set; }   // settable so the executor can PUSH it on KILL — progress-extending objective deadline (§6B.2)

    /// <summary>The party's order this command was sent under (None: alone).</summary>
    internal GroupOrder Order { get; init; } = GroupOrder.None;

    // True when this WAIT is an ENRICHED objective MOVE_TO (§4): a MOVE_TO that carries
    // creature_entry/kill_count, so C++ travels then GRINDS IN PLACE under one WAIT. The
    // initial deadline (TravelDeadline) covers the travel leg; once the bot arrives and
    // starts killing, the executor's KILL-push rolls the deadline forward on each kill —
    // exactly as it does for a SET_TASK grind — so a long grind never false-fails on the
    // travel ceiling. Set in BotExecutor.IssueAsync from the command payload.
    public bool IsObjectiveGrind { get; init; }

    // When set, this WAIT is an INTERRUPTIBLE leg (a quest trek): while it's still
    // pending, BotBrain calls the planner's Rescan on this cadence WITHOUT clearing the
    // WAIT, so newly-discovered work en route can preempt a long journey. Null = not
    // interruptible (the default — most legs ride to their ack/deadline untouched).
    // Settable so the brain can push it forward when the planner chooses to keep waiting.
    public DateTime? RescanAtUtc { get; set; }

    // Quest id this WAIT is acting on — set only for a QUEST_INTERACT (accept OR complete),
    // pulled from the issued command's quest_id payload field (same trick as the MOVE_TO target
    // cache below). 2026-06-30: turn-in is the one planner step whose bookkeeping
    // (BotIdentity.CompletedQuestIds.Add) writes DURABLE, NON-RE-DERIVABLE state — a rewarded
    // quest vanishes from C++'s log entirely, so ctx.QuestLog can never resurrect "this was
    // completed" if the bookkeeping is missed on a goal bounce (e.g. GoalSelector's Training
    // trigger firing off the SAME LEVEL_UP event the reward granted, before QuestPlanner's
    // "turnin" case ever runs). Stamped ack-driven in BotExecutor.OnEvent so it can never be
    // skipped regardless of what the goal does next tick; QuestPlanner's own Add stays as a
    // harmless idempotent duplicate on the happy path.
    public int? QuestId { get; init; }

    public double AgeSec => (DateTime.UtcNow - SentUtc).TotalSeconds;
    public bool Expired => DateTime.UtcNow > DeadlineUtc;
}

/// <summary>
/// Ownership token for a behavioral command that deliberately has no deadline
/// WAIT. Protocol v4 can still return negative/terminal events for these
/// commands; retaining the exact cbt prevents a delayed outcome from an older
/// fire-and-forget task from mutating the current one.
/// </summary>
public sealed class NoWaitCommandOwner
{
    public long CorrelationId { get; init; }
    public string CommandType { get; init; } = "";
    public bool OwnsTaskMotion { get; init; }
    public bool CanGrindBlock { get; init; }
}

// ---------------------- Negative-ack outcome (§3.5b) -----------------------
// A pending WAIT can be resolved two ways: by its positive ack (ExpectedEvent),
// or NEGATED by a failure event that means "this won't complete" — MOVE_FAILED /
// PATH_UNSAFE (a MOVE_TO WAIT) or QUEST_INTERACT_FAIL (a QUEST_INTERACT WAIT).
// The executor clears the WAIT and stamps this so the planner escapes PROMPTLY
// (PlanNext → Blocked(reason) → OnStall) instead of waiting out the deadline
// (the no_path-plateau fix). The brain clears it once consumed.
public sealed class WaitFailure
{
    /// <summary>The prey of a hunt that found nobody (GRIND, no_target), and whether the party's planner knows no other place for it.</summary>
    public int Prey { get; init; }
    public bool Answered { get; set; }
    public string CommandType { get; init; } = "";   // the command that failed (MOVE_TO / QUEST_INTERACT)
    public string Reason { get; init; } = "";          // no_path / no_progress / empty_path / cross_map / path_unsafe / interact reason
    public Vec4? Dest { get; init; }                    // failed destination (for blacklist / last-leg force detection)
    public int DangerLevel { get; init; }               // PATH_UNSAFE danger_level (0 if n/a)
    public int? QuestId { get; init; }                  // QUEST_INTERACT_FAIL quest_id (if carried)
    public DateTime Utc { get; init; }
    /// <summary>[FINDING_020] MOVE_FAILED start_isolated=1: the core probed the bot's OWN start and
    /// found it cannot path ~20yd in any direction (navmesh island / WMO pocket / water). The failure
    /// says nothing about the destination — do NOT feed it into the fleet no-path memory.</summary>
    public bool StartIsolated { get; init; }
    /// <summary>no_way with shut=1: the ground of the goal hangs together with nothing we stand on. Said before setting out (FAULTS 271).</summary>
    public bool Shut { get; init; }

    /// <summary>QUEST_INTERACT_FAIL npc_not_found: where the giver is just now, if the Core knows (FAULTS 327).</summary>
    public Vec4? NpcAt { get; init; }

    /// <summary>MOVE_FAILED reason=no_ship: the harbour that would serve, on the map we are on. To be gone to first (FAULTS 202).</summary>
    public Vec4? Pier { get; init; }

    public double AgeSec => (DateTime.UtcNow - Utc).TotalSeconds;
}

// --------------------- Typed goal scratch (§3.4) ---------------------------
// TYPED per goal — never an untyped bag. This is what replaces PhaseData.
// Only the active goal's scratch is populated; the rest stay null.

// One quest inside the batch. CARRIED — accepted in the C++ quest log with its
// partial kill progress — until it is rewarded, goes grey (out-leveled), or, for
// the span of a single sweep, gets shelved (far outlier or a failed leg). The
// durable truth is the C++ quest-log snapshot carried on STATE; this list is rebuilt from it
// on every (re)entry to Questing, so shelving survives goal bounces for free.
public sealed class BatchQuest
{
    /// <summary>How near we have been to its giver, as long as it is not taken yet.</summary>
    internal float NearestToGiver { get; set; } = float.MaxValue;
    public int QuestId { get; init; }
    public QuestNode Node { get; init; } = null!;
    public bool Accepted { get; set; }      // in the log (resumed) or QUEST_ACCEPT_ACK'd this run
    public bool TurnedIn { get; set; }       // QUEST_COMPLETE_ACK seen — dropped from the batch next derive
    public bool Deferred { get; set; }       // far outlier THIS sweep: skip; cleared on reprocess
    public bool Failed { get; set; }         // a leg failed THIS sweep: skip, keep accepted; cleared on fresh BuildBatch
    public bool ForceMode { get; set; }      // WMO-interior NPC: interact via force_*
}

// Batch quest scratch (§ P3 batching). Drives ALL quests the bot accepted in the
// current sweep, not one at a time:
//   gather → accept-all → objective-sweep (nearest-first, outlier-shelved) →
//   turn-in-all → reprocess (follow-ups + new locals re-evaluated) → ↺
public sealed class QuestScratch
{
    // The carried batch. Rebuilt from the C++ quest log on (re)entry.
    public List<BatchQuest> Batch { get; } = new();

    // The quest whose leg armed the current WAIT (to_giver/accept/to_objective/
    // to_turnin/turnin). Cleared when that leg's outcome is applied.
    public BatchQuest? Active { get; set; }
    public int ActiveSlot { get; set; }                  // objective index within Active.Node.Objectives

    // Which spell in the active CAST objective's ordered spell list has been fired so far (0-based).
    // Reset to 0 when a cast leg is dispatched; advanced only on a real QUEST_CAST_ACK (see
    // QuestPlanner's "casting" step). Lets a multi-spell script-credited kit (e.g. Garments'
    // [heal, fortify]) fire one spell per QUEST_CAST across ticks. Irrelevant to non-cast legs.
    public int CastIndex { get; set; }

    /// <summary>What the hunt of the active quest is for, until it is done.</summary>
    internal (int Entry, int Quest)? Hunting { get; set; }

    /// <summary>The deed (a place to reach, a thing to use) under way, and the places where nothing was found.</summary>
    public QuestDeed? Deed { get; set; }
    public (float X, float Y, float Z, int Map, int Entry) DeedPlace { get; set; }
    public HashSet<(int, int)> DeedSeen { get; } = new();

    // En-route re-gather throttle: re-scan for new local givers once the bot has
    // moved this far from where we last gathered (so a hub passed mid-sweep is caught).
    public Vec3 LastGatherPos { get; set; }

    // FleetReport display — the live batch ids.
    public List<int> ActiveQuestIds { get; } = new();

    // ---- back-compat read shims (anything that peeked the old single-quest scratch) ----
    public int QuestId => Active?.QuestId ?? (Batch.Count > 0 ? Batch[0].QuestId : 0);
    public QuestNode? Node => Active?.Node ?? (Batch.Count > 0 ? Batch[0].Node : null);
}

public sealed class GrindScratch
{
    public int CreatureEntry { get; set; }
    public Vec4 AreaCenter { get; set; }
    public float Radius { get; set; }
    public int KillGoal { get; set; }                     // 0 = indefinite grind (never TASK_COMPLETEs)
    public int KillCount { get; set; }
}

// Stage of a vendor/repair errand (driven by MaintenancePlanner under Goal.Maintenance,
// on ctx.Service). None = no errand in flight (the GoalSelector hold keys off this).
public enum VendorPhase { None, Route, Sell, Repair, Supply }

/// <summary>
/// C# half of the bounded combat-still recovery handshake. The reset command is
/// never treated as permission to teleport by itself: a correlated ACK first
/// advances this state machine, then a newer STATE must prove the bot is out of
/// combat before the existing safe-hub escape can run.
/// </summary>
internal enum CombatStillRecoveryStage
{
    None,
    AwaitingResetOutcome,
    AwaitingPostResetState
}

public sealed class ServiceScratch
{
    public int TargetNpcEntry { get; set; }               // vendor or trainer
    public Vec4 TargetPos { get; set; }
    public List<int> ToLearn { get; } = new();            // spell ids queued to train
    public long GoldNeeded { get; set; }                  // > 0 when gold-blocked
    public Dictionary<string, DateTime> Cooldowns { get; } = new();

    // ── Vendor/repair errand (MaintenancePlanner) ──
    public VendorPhase Phase { get; set; }                // route → sell → repair → done
    public bool CanRepair { get; set; }                   // selected vendor has UNIT_NPC_FLAG_REPAIR
    public DateTime StartedUtc { get; set; }              // trip start — drives the never-arrived give-up
    public int RouteFails { get; set; }                   // consecutive no_paths on the vendor route leg — drives the teleport-assist (TeleportAssist.AfterNoPaths)
    public bool NearEnough { get; set; }                  // a leg ended a few yards short of the counter: one more was tried
    internal float Nearest { get; set; } = float.MaxValue;   // how near the walk has come so far
    public DateTime SupplySinceUtc { get; set; }          // standing at the counter while the Core buys provisions
    public bool NothingToSell { get; set; }               // correlated SELL_ACK said sold=0/free_slots=0; use the longer retry cooldown
}

// Trainer errand scratch (driven by TrainingPlanner under Goal.Training, on ctx.Train).
// Non-null = a training trip is in flight (the GoalSelector hold keys off this, exactly
// like the vendor hold keys off ctx.Service). Nulled by the brain on goal change, or by
// TrainingPlanner on done / give-up.
public sealed class TrainScratch
{
    public int TrainerEntry { get; set; }                 // class trainer NPC entry (TRAIN_AT_NPC target)
    public Vec4 TrainerPos { get; set; }                  // where to MOVE_TO
    public DateTime StartedUtc { get; set; }              // trip start
    public int ApproachFails { get; set; }                // consecutive no_paths on the to_trainer leg — drives the teleport-assist (TeleportAssist.AfterNoPaths)
}

// Death-recovery scratch (Goal.Maintenance). Transient per death: armed by
// MaintenancePlanner on the first dead tick, nulled by the brain on goal (re)entry.
// Death-LOOP detection is NOT here (it must survive this reset) — it rides durable
// BotIdentity fields (LastDeathTime / LastDeathLocation / RecordDeath / PathBlacklist).
//
// Recovery is a three-phase machine: REZ (corpse-run delay → RESURRECT; at_graveyard on
// a same-spot loop), then RELOCATE (a best-effort 25yd MOVE_TO to safer ground when the
// rez cell has hostile spawns — ported from the old MaintenanceDomain.FindSafeRezSpot,
// but run while ALIVE since a ghost can't move on this binary), then HEAL-TO-FULL
// (SET_TASK IDLE + poll STATE.health). The heal phase is the survival fix: C++ rezzes the
// bot at 50% HP, and a TASKED bot only tops off below 40% while the grind patrol breaks
// the eat channel — so re-engaging at 50% is the death spiral. An IDLE bot below 100%
// eats every tick and never wanders, so we hold it IDLE until ~full, THEN release.
public sealed class MaintenanceScratch
{
    public DateTime DeadSinceUtc { get; set; }            // entered recovery — drives the dead-time backstop
    public DateTime RezAtUtc { get; set; }                // when the corpse-run delay elapses → send RESURRECT
    public Vec4 DeathPos { get; set; }                    // where we died (death-spot blacklist target on a loop)
    public bool DeathLoop { get; set; }                   // quick SAME-SPOT re-death → escalate (blacklist + at_graveyard port)
    public bool DeathCluster { get; set; }                // goal-agnostic: ≥N deaths in the rolling window (any spot/goal) → force the graveyard port even when DeathLoop is false
    public bool HearthEscape { get; set; }                // FINDING_008: persistent loop the graveyard port can't break → port the ghost to the RACIAL START (same-map) instead + hard-reset
    public bool RezSent { get; set; }                     // RESURRECT issued — guards against duplicate sends
    public bool Escalated { get; set; }                   // death-spot blacklisted + at_graveyard sent (once per recovery)

    // ── Post-rez phases (alive) ──
    public bool Rezzed { get; set; }                      // bot was seen ALIVE after RESURRECT — a later dead tick = a re-death → re-arm
    public bool RelocateSent { get; set; }                // safe-spot MOVE_TO issued once (best-effort, ported FindSafeRezSpot)
    public bool RelocateDone { get; set; }                // relocate finished or skipped → heal next
    public bool IdleFired { get; set; }                   // SET_TASK IDLE sent once for the heal phase
    public bool LongDeadLogged { get; set; }              // a corpse run that takes very long was reported once
    public DateTime HealSinceUtc { get; set; }            // heal phase entered — drives the heal timeout backstop
    public bool HealDone { get; set; }                    // healed (or timed out) → recovery releases to the GoalSelector
}

// ---------------------- Teleport-assist round-trip (final-NPC-approach) ----------------------
// When a final-approach MOVE_TO to a service NPC (trainer / vendor / repair) repeatedly no_paths
// while the bot is already in the vicinity — a nav-dead pocket at the NPC (building interior, bad
// mesh stitch) — the planner teleports the bot the last few yards to the NPC, lets it do its
// business at real proximity, then teleports it BACK to where it came from. The whole round-trip
// rides ctx.Teleport (non-null = a hop is committed/in-flight; the GoalSelector pins the goal while
// it is). The approach no_path COUNT lives on the planner scratch (TrainScratch.ApproachFails /
// ServiceScratch.RouteFails); THIS object exists only once a hop is COMMITTED. Nulled by the brain
// on a death/preempt goal change (recovery owns the bot), and by the planner on return. C++ side:
// BridgeHandleTeleport (NearTeleportTo + TELEPORT_ACK x|y|z|map, max_dist-capped). It shares the
// generic teleport primitive the hearth will use. Orchestration: Planners/TeleportAssist.
public enum TpPhase { Outbound, AtTarget, Inbound }

public sealed class TeleportTrip
{
    public Vec4 Anchor { get; init; }     // on-mesh return point — the bot's pos when the hop was committed (it pathed there, so it's reachable)
    public Vec4 Target { get; init; }     // the NPC coord we hopped to
    public TpPhase Phase { get; set; }    // Outbound (hopping in) → AtTarget (doing business) → Inbound (hopping back)
    public bool Failed { get; set; }      // the business failed at the NPC — return anyway, THEN give up (never strand the bot in the pocket)
}

// One quest's authoritative server-side state, parsed from the full quest-log snapshot on
// STATE. Lets the QuestPlanner RESUME an in-log quest
// after a death/restart instead of re-accepting it (which C++ rejects → zombie).
public sealed class QuestLogEntry
{
    public int Status { get; set; }                       // VMaNGOS QUEST_STATUS — COMPLETE=1, INCOMPLETE=3 (counterintuitive; NONE=0, UNAVAILABLE=2)
    public int[] MobCounts { get; set; } = new int[4];    // per-slot kill counts, indexed by (QuestObjective.Slot - 1)
    public int[] ItemCounts { get; set; } = new int[4];   // per-slot item counts, indexed by (QuestItemReq.Slot - 1)
    /// <summary>Everything counted so far, killed or collected.</summary>
    public int Gained => MobCounts.Sum() + ItemCounts.Sum();
}

// ----------------------------- Group (Phase 5) -----------------------------
// GroupRole is new; GroupDirective already exists in BotIdentity.cs (same Core
// namespace) with None/Questing/HoldAndGrind/Regroup/GroupErrand — reuse it so
// BotContext.Directive and BotIdentity.GroupDirective share one source of truth.
public enum GroupRole { None, Leader, Member }

// ----------------------- Combat directive (grouping §3.6) ------------------
// The per-member combat seam -- mirror of the C++ CombatDirective struct on AiBotAI
// (NONE=0, ASSIST=1). The god bot (GroupCoordinator pre-pass) stamps this each tick
// alongside the execution directive (§3.2); the emit half fires it as COMBAT_DIRECTIVE
// (BridgeContracts.Combat). v1 carries ONLY Mode + AnchorGuid. Re-stamped every tick,
// idempotent (§3.8.4): assign Assist(anchor) to drive focus-fire, None to clear -- there
// is no in-place mutation, the stamp is replaced wholesale (mirrors the C++ Clear()).
//
// RESERVED as documented intent, NOT declared (the dead-field discipline §3.6): Role
// (holder/escort), FocusGuid (explicit target lock), InterruptGuid (kick target),
// MoveToAllyGuid (formation pull). They arrive as NEW wire keys when their behaviour
// ships -- never as speculative dead props now.
public enum CombatMode { None = 0, Assist = 1 }

public readonly record struct CombatDirective
{
    public CombatMode Mode { get; }
    public int AnchorGuid { get; }      // low GUID of the anchor member to assist (mirrors C++ anchorGuidLow)

    public CombatDirective(CombatMode mode, int anchorGuid)
    {
        Mode = mode;
        AnchorGuid = anchorGuid;
    }

    /// <summary>A non-None mode currently stamped (mirrors C++ IsActive()).</summary>
    public bool IsActive => Mode != CombatMode.None;

    /// <summary>The cleared seam -- solo / unstamped. Emitted as mode=none.</summary>
    public static readonly CombatDirective None = new(CombatMode.None, 0);

    /// <summary>Stamp assist focus-fire on the given anchor member.</summary>
    public static CombatDirective Assist(int anchorGuid) => new(CombatMode.Assist, anchorGuid);
}

// ----------------------- Execution directive (grouping §7.1) ---------------
// The shared KILL-OBJECTIVE payload -- the enriched-grind target (creature_entry + coords), keyed by
// quest+slot so the coordinator can read each holder's remaining count off its quest log. Originally
// the whole per-member execution stamp; as of the central-driver build it is the EMBEDDED payload that
// GroupOrder carries in its Objective / HoldAtAnchor phases (GroupOrder is now the per-member stamp --
// see GroupPlan.cs). UNCHANGED in shape: still a readonly record struct with value-equality and the
// same Objective(...) factory the coordinator builds the shared mob with. A "holder" is simply a member
// whose log contains the quest; a member ineligible for it (e.g. a warrior on a priest quest) still
// helps but never gates completion -- the gate reads each holder's OWN server count. None = no kill
// objective (every phase except Objective / HoldAtAnchor), and the cleared GroupOrder.Objective.
public enum ExecMode { None = 0, Objective = 1 }

public readonly record struct ExecDirective
{
    public ExecMode Mode { get; }
    public int QuestId { get; }          // the group quest this objective belongs to
    public int Slot { get; }             // QuestObjective.Slot (1-4) -- to read each holder's own remaining
    public int CreatureEntry { get; }    // the mob to kill (the enriched-MOVE_TO target)
    public float X { get; }
    public float Y { get; }
    public float Z { get; }
    public int Map { get; }
    public int AnchorGuid { get; }       // the reference member (stable "nearest" origin; whose credit the count nominally feeds)
    // Tied item-drop alt-entries (GAP C fix, 2026-07-02) -- three plain ints, not a list: this
    // struct's equality is load-bearing (see the LastGroupOrder change-check comment below on
    // BotContext), and a list gets REFERENCE equality by default, which would make every tick's
    // freshly-extracted list compare "different" even with identical values and defeat that guard.
    // 0 = unused slot, same convention as the wire's own alt_entry1/2/3. Threaded through from the
    // virtual bot's own LastVirtualCommand payload (see GroupCoordinator.TryExtractCoords) -- the
    // virtual bot ran the real solo MoveToObjectiveLeg dispatch, so the alternates are already
    // sitting in that payload; this just carries them the rest of the way to GroupObjectiveLeg.
    public int Alt1 { get; }
    public int Alt2 { get; }
    public int Alt3 { get; }

    public ExecDirective(ExecMode mode, int questId, int slot, int creatureEntry,
        float x, float y, float z, int map, int anchorGuid, int alt1 = 0, int alt2 = 0, int alt3 = 0)
    {
        Mode = mode; QuestId = questId; Slot = slot; CreatureEntry = creatureEntry;
        X = x; Y = y; Z = z; Map = map; AnchorGuid = anchorGuid; Alt1 = alt1; Alt2 = alt2; Alt3 = alt3;
    }

    public bool IsActive => Mode != ExecMode.None;
    public static readonly ExecDirective None = new(ExecMode.None, 0, 0, 0, 0f, 0f, 0f, 0, 0);
    public static ExecDirective Objective(int questId, int slot, int creatureEntry,
        float x, float y, float z, int map, int anchorGuid, int alt1 = 0, int alt2 = 0, int alt3 = 0)
        => new(ExecMode.Objective, questId, slot, creatureEntry, x, y, z, map, anchorGuid, alt1, alt2, alt3);
}

// =============================== BotContext =================================
public sealed class BotContext
{
    // ---- identity snapshot ----
    public int Guid { get; init; }
    public string Name { get; set; } = "";
    public int Level { get; set; }
    /// <summary>Exact active TCP session that produced the sensed snapshot.</summary>
    public long BridgeSessionId { get; private set; }

    // ---- durable roster back-ref (set once by the host at seed) ----
    // Quest completed-set / deferrals / path blacklist live on BotIdentity (durable,
    // survive reconnect). The quest planner READS them to pick+filter and routes
    // defer/abandon/blacklist through BotIdentity's own methods. Null until seeded.
    public BotIdentity? Identity { get; set; }

    // ---- intent ----
    public Goal Goal { get; private set; } = Goal.Idle;   // current high-level intent
    public string Step { get; private set; } = "idle";    // explicit step within the goal
    public Vec4? Target { get; set; }                     // x,y,z,map the brain is driving toward

    // Why the GoalSelector chose the current goal — set every tick by the arbitration so
    // FleetReport can explain it (e.g. "q av=12 pick=0", "no-identity"). The decision is
    // first-class observable state, not a throwaway log.
    public string GoalReason { get; set; } = "";

    // ---- THE WAIT — the observability spine ----
    private Outstanding? _pending;
    private NoWaitCommandOwner? _latestNoWaitCommand;
    private NoWaitCommandOwner? _noWaitTaskOwner;

    /// <summary>
    /// Serializes the brain tick, group pre-pass, and inbound EVENT mutation for
    /// this bot. Socket callbacks and the 250 ms planner loop run on different
    /// tasks, but BotContext is deliberately a single-writer state machine.
    /// </summary>
    internal SemaphoreSlim MutationGate { get; } = new(1, 1);

    public Outstanding? Pending
    {
        get => Volatile.Read(ref _pending);
        set => Volatile.Write(ref _pending, value);
    }

    /// <summary>
    /// Clear only the exact waiter previously classified by an event. This is a
    /// defensive atomic wall in addition to MutationGate: an old outcome can
    /// never erase a replacement waiter if a future caller bypasses serialization.
    /// </summary>
    internal bool TryClearPending(Outstanding expected)
        => ReferenceEquals(Interlocked.CompareExchange(ref _pending, null, expected), expected);

    /// <summary>Latest no-WAIT command of any kind, used to authenticate control-fence drops.</summary>
    internal NoWaitCommandOwner? LatestNoWaitCommand
    {
        get => Volatile.Read(ref _latestNoWaitCommand);
        set => Volatile.Write(ref _latestNoWaitCommand, value);
    }

    /// <summary>Latest no-WAIT SET_TASK/MOVE_TO owner, used for delayed motion/task failures.</summary>
    internal NoWaitCommandOwner? NoWaitTaskOwner
    {
        get => Volatile.Read(ref _noWaitTaskOwner);
        set => Volatile.Write(ref _noWaitTaskOwner, value);
    }

    internal bool TryReplaceLatestNoWaitOwner(NoWaitCommandOwner expected, NoWaitCommandOwner? replacement)
        => ReferenceEquals(
            Interlocked.CompareExchange(ref _latestNoWaitCommand, replacement, expected),
            expected);

    internal bool TryReplaceNoWaitTaskOwner(NoWaitCommandOwner expected, NoWaitCommandOwner? replacement)
        => ReferenceEquals(
            Interlocked.CompareExchange(ref _noWaitTaskOwner, replacement, expected),
            expected);

    // ---- last negative outcome (set by the executor when a WAIT is negated; consumed by the brain) ----
    public WaitFailure? Failure { get; set; }

    // ---- death attribution (set by the brain at the death transition; consumed by MaintenancePlanner) ----
    // When the bot dies while Questing, BotBrain.EnterGoalAsync stamps the active quest id here
    // BEFORE ResetScratch wipes ctx.Quest, so MaintenancePlanner can count the death against that
    // quest and shelve it (the macro-loop exit). NOT goal scratch — survives the scratch reset.
    // Consumed + cleared by MaintenancePlanner on the first dead tick. Null = no blame pending.
    public int? DeathBlameQuestId { get; set; }

    // ---- progress ----
    public DateTime LastProgressUtc { get; set; } = DateTime.UtcNow;  // acknowledged/outcome progress; physical travel is tracked separately
    public DateTime LastKillUtc { get; set; }

    /// <summary>What the smith will want before a lesson may be paid: worn to half and less, about 0.6 copper for each lost percent and level (146 repairs, 80 % cost less). Nine of 166 lessons in a day took
    /// that money: Bearraven paid 2,000 with gear at 40 %, had 545 copper at the smith's, died twice more and wore nothing whole after that (main world, Dec 30, 2026, 13:28, FAULTS 297).</summary>
    internal static int SmithFirst(int durability, int level) => durability is > 50 or < 0 ? 0 : (int)((100 - durability) * level * 0.6f);

    /// <summary>What was killed in the last minutes, and where, for whoever asks whether the hunt is good here (FAULTS 296). Gray ones do not count.</summary>
    internal List<(DateTime Utc, int Entry, float X, float Y, int Map)> KillsLately { get; } = new();
    internal void NoteKill(int entry, DateTime now)
    {
        KillsLately.RemoveAll(k => now - k.Utc > TimeSpan.FromMinutes(5));
        KillsLately.Add((now, entry, Pos.X, Pos.Y, MapId));
    }
    /// <summary>Since when one hunts on, and when that was last decided; and until when not at all, after a try that found nothing. Not by the place: Epicroot followed the herd, 500 yards in ten minutes,
    /// and every new place would have begun the time anew (second world, Dec 30, 2026, 14:20).</summary>
    internal (DateTime Since, DateTime Last)? Staying { get; set; }
    internal DateTime NoStayBefore { get; set; }

    /// <summary>Whether we go after this giver once more: three times within ten minutes.</summary>
    internal bool GoesAfter(int npc, DateTime now)
    {
        if (_after.Npc != npc || now - _after.Since > TimeSpan.FromMinutes(10)) _after = (npc, 0, now);   // cb:fold pure judgement, the caller names the outcome
        if (_after.Times >= 3) return false;   // cb:fold as above
        _after.Times++;
        return true;
    }
    private (int Npc, int Times, DateTime Since) _after;
    public DateTime LastQuestAdvanceUtc { get; set; }
    public DateTime LastLevelUtc { get; set; }
    public float LastPosDelta { get; set; }
    public Vec3 LastPosRef { get; set; }                  // ping-pong / no-progress detection

    // ---- autonomous MovePoint refusal evidence ----
    // MOVE_POINT_REFUSED is deliberately NOT a command outcome. It is an unsolicited, cbt=0
    // observation that a short C++-owned wander/patrol/combat candidate could not path. Keep it
    // live-context-local so it can inform bounded liveness decisions without ever entering
    // WaitFailure, ConsecutiveFailures, or BotIdentity's durable destination/island memory.
    private const int MaxAutonomousMoveRefusalStreak = 8;
    private const float AutonomousMoveRefusalAnchorRadius = 8f;
    // The producer has a global 10s traffic limiter and a patrol can retry on a slower cadence;
    // 75s admits three 10-20s-spaced samples while still expiring transient evidence quickly.
    private static readonly TimeSpan AutonomousMoveRefusalChainWindow = TimeSpan.FromSeconds(75);

    internal int AutonomousMoveRefusalStreak { get; private set; }
    internal int AutonomousMoveRefusalPointId { get; private set; }
    internal int AutonomousMoveRefusalMapId { get; private set; } = -1;
    internal Vec3 AutonomousMoveRefusalAnchor { get; private set; }
    internal Vec3 AutonomousMoveRefusalDest { get; private set; }
    internal DateTime AutonomousMoveRefusalSinceUtc { get; private set; }
    internal DateTime AutonomousMoveRefusalUtc { get; private set; }
    internal long AutonomousMoveRefusalBridgeSessionId { get; private set; }

    internal void RecordAutonomousMoveRefusal(int pointId, Vec3 dest, DateTime observedUtc)
    {
        float dx = Pos.X - AutonomousMoveRefusalAnchor.X;
        float dy = Pos.Y - AutonomousMoveRefusalAnchor.Y;
        float dz = Pos.Z - AutonomousMoveRefusalAnchor.Z;
        bool sameChain = AutonomousMoveRefusalStreak > 0
            && AutonomousMoveRefusalPointId == pointId
            && AutonomousMoveRefusalMapId == MapId
            && AutonomousMoveRefusalBridgeSessionId == BridgeSessionId
            && observedUtc >= AutonomousMoveRefusalUtc
            && observedUtc - AutonomousMoveRefusalUtc <= AutonomousMoveRefusalChainWindow
            && observedUtc - AutonomousMoveRefusalSinceUtc <= AutonomousMoveRefusalChainWindow
            && dx * dx + dy * dy + dz * dz
                <= AutonomousMoveRefusalAnchorRadius * AutonomousMoveRefusalAnchorRadius;

        if (!sameChain)
        {
            CircuitTrace.Hit(Guid, "ctx: autonomous move refusal chain restarted", pointId);
            AutonomousMoveRefusalStreak = 1;
            AutonomousMoveRefusalPointId = pointId;
            AutonomousMoveRefusalMapId = MapId;
            AutonomousMoveRefusalAnchor = Pos;
            AutonomousMoveRefusalSinceUtc = observedUtc;
            AutonomousMoveRefusalBridgeSessionId = BridgeSessionId;
        }
        else
        {
            CircuitTrace.Hit(Guid, "ctx: autonomous move refusal chain advanced", pointId);
            AutonomousMoveRefusalStreak = Math.Min(
                MaxAutonomousMoveRefusalStreak,
                AutonomousMoveRefusalStreak + 1);
        }

        AutonomousMoveRefusalDest = dest;
        AutonomousMoveRefusalUtc = observedUtc;
    }

    internal bool HasRecentAutonomousMoveRefusals(int pointId, int minimumCount, DateTime nowUtc)
        => minimumCount > 0
            && AutonomousMoveRefusalStreak >= minimumCount
            && AutonomousMoveRefusalPointId == pointId
            && AutonomousMoveRefusalMapId == MapId
            && AutonomousMoveRefusalBridgeSessionId == BridgeSessionId
            && nowUtc >= AutonomousMoveRefusalUtc
            && nowUtc - AutonomousMoveRefusalUtc <= AutonomousMoveRefusalChainWindow
            && nowUtc - AutonomousMoveRefusalSinceUtc <= AutonomousMoveRefusalChainWindow;

    internal void ClearAutonomousMoveRefusals()
    {
        if (AutonomousMoveRefusalStreak > 0)   // cb:fold evidence-presence guard; clearing decision is probed below
            CircuitTrace.Hit(Guid, "ctx: autonomous move refusal evidence cleared");
        AutonomousMoveRefusalStreak = 0;
        AutonomousMoveRefusalPointId = 0;
        AutonomousMoveRefusalMapId = -1;
        AutonomousMoveRefusalAnchor = default;
        AutonomousMoveRefusalDest = default;
        AutonomousMoveRefusalSinceUtc = default;
        AutonomousMoveRefusalUtc = default;
        AutonomousMoveRefusalBridgeSessionId = 0;
    }

    // ---- no-progress circuit breaker (brain-owned; the universal silent/fast-stall net) ----
    // ConsecutiveFailures: negated WAITs since the last success — a fast fail-loop (e.g. relocate
    // MOVE_FAILED no_path at 1Hz) that the slow no-progress clock would take too long to catch.
    // Reset on any positive ack / kill (OnGrindProgress / the executor's ack path).
    public int ConsecutiveFailures { get; set; }

    // ConsecutiveReselects: quest/goal reselects (StallActionKind.ReselectGoal — e.g. quest:no_progress)
    // fired since the last REAL progress. A bot that keeps reselecting the SAME dead batch without a
    // kill/quest/level advance in between is churning in place: GoalSelector reads pick>0 and returns
    // Questing, QuestPlanner can't realize any leg and stalls, the reselect bounces through SET_TASK IDLE,
    // and next tick recomputes the identical dead answer (the Darkshore "standing still" livelock). The
    // physical-stuck ejector reads this to SHORTEN its window — a churning + physically-frozen bot is
    // provably in a dead pocket, so it need not wait the full still window. Reset on any real progress.
    public int ConsecutiveReselects { get; set; }
    public DateTime LastReselectUtc { get; set; } = DateTime.MinValue;

    // ---- fresh-telemetry physical-still recovery ----
    // The position anchor itself remains on BotIdentity so it survives a C++
    // reconnect while this C# process stays alive. These stamps belong to the
    // live BotContext: they prove which STATE samples formed the timer and own
    // the correlated combat-reset handshake for the current bridge session.
    internal DateTime LastStillObservationStateUtc { get; set; }
    internal long LastStillObservationBridgeSessionId { get; set; }
    internal int StillAnchorMapId { get; set; } = -1;
    // Positive, fresh-STATE proof that the bot crossed the physical-still radius. The wedge breaker
    // consumes this separately from LastProgressUtc so travel can disprove stranding without pretending
    // that walking completed a kill, quest, or acknowledged objective.
    internal DateTime LastPhysicalAdvanceUtc { get; set; }
    internal long LastPhysicalAdvanceBridgeSessionId { get; set; }
    internal CombatStillRecoveryStage CombatStillRecoveryStage { get; set; }
    internal DateTime CombatStillResetIssuedStateUtc { get; set; }
    internal DateTime CombatStillResetAckReceivedUtc { get; set; }
    internal long CombatStillResetBridgeSessionId { get; set; }
    internal DateTime? CombatStillResetCooldownUntilUtc { get; set; }

    // Recently-tried grind cell centers (cell granularity) that produced no kills. The breaker records
    // the current spot here on a wedge so the next forced relocation goes somewhere NEW, not back onto
    // the same grid-"good"-but-dead cell. Cleared on a real KILL/level (OnGrindProgress).
    private readonly List<(int X, int Y)> _deadGrindCells = new();
    public void RecordDeadGrindCell(float x, float y)
    {
        var k = ((int)MathF.Round(x / 100f), (int)MathF.Round(y / 100f));
        _deadGrindCells.Remove(k);
        _deadGrindCells.Add(k);
        while (_deadGrindCells.Count > 8) _deadGrindCells.RemoveAt(0);
    }
    public bool IsDeadGrindCell(float x, float y)
    {
        var k = ((int)MathF.Round(x / 100f), (int)MathF.Round(y / 100f));
        return _deadGrindCells.Contains(k);
    }
    // Hunting grounds the Core would not let us walk to. Nobody remembered them: Vorthorn (30), in a village among beasts of 35 and more, was sent to two of them 400 yards apart in Stonetalon,
    // 4,400 and 4,700 yards away, and stood in between for three minutes each time; Crazyreaper seventeen minutes without a kill (main world, Dec 31, 2026, 16:35 to 16:53, FAULTS 346).
    // Far away the neighbours lie at the end of the same road.
    private readonly List<(float X, float Y, float Yards, DateTime Utc)> _refusedGrounds = new();
    private static readonly TimeSpan RefusedFor = TimeSpan.FromMinutes(20);
    internal void RecordRefusedGround(float x, float y, DateTime now)
    {
        _refusedGrounds.RemoveAll(g => now - g.Utc > RefusedFor);
        float dx = x - Pos.X, dy = y - Pos.Y;
        _refusedGrounds.Add((x, y, dx * dx + dy * dy > 1000f * 1000f ? 500f : 100f, now));
    }
    internal bool IsRefusedGround(float x, float y, DateTime now) => _refusedGrounds.Any(g => now - g.Utc <= RefusedFor && (g.X - x) * (g.X - x) + (g.Y - y) * (g.Y - y) <= g.Yards * g.Yards);
    /// <summary>One look for a road costs the server up to half a second: four in five minutes, then a pause as before.</summary>
    internal bool MayAskForAnother(DateTime now) => _refusedGrounds.Count(g => now - g.Utc < TimeSpan.FromMinutes(5)) < 4;

    /// <summary>A real kill/level — the area works, so forget the dead-cell history and the fail streak.</summary>
    public void OnGrindProgress()
    {
        _deadGrindCells.Clear();
        ConsecutiveFailures = 0;
        if (Identity != null) { CircuitTrace.Hit(Guid, "ctx: grind progress resets wedge streak"); Identity.WedgeStreak = 0; Identity.WedgesHere = 0; }   // killing again = not stranded (FINDING_010)
    }

    // ---- step / goal timing ----
    public DateTime GoalSinceUtc { get; private set; } = DateTime.UtcNow;
    public DateTime StepSinceUtc { get; private set; } = DateTime.UtcNow;

    // ---- verdict (written by the Supervisor) ----
    public bool Stalled { get; set; }
    public string StallReason { get; set; } = "";
    public DateTime StalledSinceUtc { get; set; }

    // A correlated core ownership fence (human possession / RTS conscription)
    // rejected a planner command. Hold until a STATE newer than this event says
    // who owns the bot; ACK/control traffic may not clear the handoff.
    public DateTime ControlFenceObservedUtc { get; set; }
    public string ControlFenceReason { get; set; } = "";
    public bool HasUnreleasedControlFence => ControlFenceObservedUtc != default
        && LastStateReceivedUtc <= ControlFenceObservedUtc;

    // ---- sensory (refreshed each tick from BotStateSnapshot) ----
    public Vec3 Pos { get; set; }
    public int MapId { get; set; }
    public int ZoneId { get; set; }
    public float HpPct { get; set; } = 1f;
    public float ManaPct { get; set; } = 1f;
    public int FreeSlots { get; set; }
    public long Copper { get; set; }
    public int Durability { get; set; } = 100;            // min equipped-slot durability % (100 = full); drives the repair errand

    // ---- normal rules (2026-12-27) ----
    /// <summary>STATE normal_rules: this one is never revived, ported or set down by command. False on an older core.</summary>
    /// <summary>The party has let its members go to their trainers until then.</summary>
    internal DateTime TrainLeaveUntil { get; set; }

    /// <summary>One of a party that has not said anything yet: the web app or the server has just started, and the first decision falls before the party's first order. Torhoof set out alone for a
    /// teacher 6,700 yards of road away in that half second, and the other four waited (main world, Dec 30, 2026, 15:13:56, FAULTS 301). Not for ever: the others may be gone.</summary>
    internal bool AwaitsTheParty(DateTime now) => NormalRules && Identity is { IsGrouped: true } && now - BornUtc < TimeSpan.FromMinutes(3);
    internal DateTime BornUtc { get; set; } = DateTime.UtcNow;

    /// <summary>In a party's errand to things in crates and nests: the one this member opens, and what came of the last (null = opened). Handed out by the party's planner,
    /// so that five who each need their own do not run to the same one (FAULTS 311).</summary>
    internal PartyBox? Box { get; set; }
    internal (PartyBox Box, string? Failed)? BoxDone { get; set; }

    /// <summary>In a party's errand: which spell of the kit is next (GroupPhase.Errand).</summary>
    internal int ErrandCast { get; set; }

    public bool NormalRules { get; internal set; }
    public int SupplyNeed { get; set; }                    // 1 food, 2 water, 4 arrows, 8 bullets, 32 food for the pet
    public int PetDiet { get; set; }
    /// <summary>STATE weaponWish: the weapon within reach that the Core would buy now with the own money (0 = none).</summary>
    public int WeaponWish { get; set; }
    /// <summary>STATE weak: seconds the spirit healer's weakness still lasts.</summary>
    public int WeakSec { get; set; }
    internal bool Shops => (SupplyNeed & 15) != 0 || WeaponWish != 0;

    // The smith's work is paid now. A repair can end half done or be refused, and the worst item then stays
    // below the threshold that sends for the smith: that must not start the next trip at once. It waits until
    // the purse has filled or some time has passed. Full bags still warrant a sale.
    internal DateTime RepairRetryUtc { get; set; }
    internal long? RepairRefusedCopper { get; set; }
    internal static readonly TimeSpan RepairRetry = TimeSpan.FromMinutes(15);
    // Three silver at level 10, thirty at 30, one gold at 60.
    internal bool RepairWorthAsking => DateTime.UtcNow >= RepairRetryUtc || RepairRefusedCopper is long had && Copper >= had + 3L * Level * Level;
    /// <summary>When this one was last sent to the meeting point of its party (GroupDefendPoint).</summary>
    internal DateTime ConvergeSentUtc { get; set; }
    /// <summary>When the way to a smith was last refused while a piece of gear was broken.</summary>
    internal DateTime? NoWayToSmithUtc { get; set; }
    /// <summary>The party goes home by its stones, all at once (GroupCoordinator.HomeForTheSmith).</summary>
    internal DateTime? HomeTogetherUtc { get; set; }

    /// <summary>When the party was last on its way to a merchant together; null when that trip was given up or is over.</summary>
    internal DateTime? PartyShopsUtc { get; set; }
    /// <summary>The party has given a trip to a merchant up or knows none: each may go alone for a while.</summary>
    internal DateTime? MayShopAloneUtc { get; set; }
    /// <summary>Since when this one has needed a merchant without a break.</summary>
    internal DateTime? NeedsShopSinceUtc { get; set; }

    /// <summary>Where this one found no path lately, and when the party's planner saw that only this one finds none there (GroupCoordinator.CutOff).</summary>
    internal List<(float X, float Y, DateTime Utc)> NoPaths { get; } = new();
    internal DateTime? CutOffUtc { get; set; }

    private (float X, float Y, int Times, DateTime Utc)? _noPath;
    /// <summary>No path to the same place, asked four times within a minute and a half of each other: there is no way. A party stood before a hole in the ground and
    /// asked 135 times in five minutes, until its time was up (main world, Dec 29, 2026, 22:05, FAULTS 256).</summary>
    internal void NoPathAgain(float x, float y, DateTime now)
    {
        bool same = _noPath is { } n && now - n.Utc < TimeSpan.FromSeconds(90) && Math.Pow(n.X - x, 2) + Math.Pow(n.Y - y, 2) <= 40.0 * 40.0;
        int times = same ? _noPath!.Value.Times + 1 : 1;
        _noPath = (x, y, times, now);
        NoPaths.RemoveAll(p => now - p.Utc > TimeSpan.FromMinutes(12));
        NoPaths.Add((x, y, now));
        if (times < 4) return;
        CircuitTrace.Hit(Guid, "event: no path there again and again", times);
        NoWayTo = (x, y, now);
    }

    private (float X, float Y, int Map, int Quest, DateTime Utc)? _handedBack;
    /// <summary>An errand came back as too dangerous. True if another one did so from the same spot a moment ago: then those beside us are at fault and not the quest.
    /// Vorhand came to life again in a camp, and thirteen quests were put aside within three minutes (main world, Dec 29, 2026, 20:39, FAULTS 253).</summary>
    internal bool TheSpotIsAtFault(int quest, DateTime now)
    {
        bool same = _handedBack is { } h && h.Quest != quest && h.Map == MapId && now - h.Utc < TimeSpan.FromMinutes(4) && Math.Pow(h.X - Pos.X, 2) + Math.Pow(h.Y - Pos.Y, 2) <= 40.0 * 40.0;
        _handedBack = (Pos.X, Pos.Y, MapId, quest, now);
        return same;
    }
    internal bool RepairDueBelow(int threshold) => Durability < threshold && RepairWorthAsking;
    internal void RepairPaidOrRefused(long purse, DateTime now)
    {
        RepairRetryUtc = now + RepairRetry;
        RepairRefusedCopper = purse;
        Copper = purse;   // the next STATE is seconds away, and the old purse would look like new money
    }

    /// <summary>No trip to a merchant for food, drink or ammunition before this.</summary>
    internal DateTime NextSupplyTripUtc { get; set; }
    // The Core buys by itself beside a merchant; the brain only has to bring the character there. Whoever is in a
    // party goes with the party.
    internal bool SupplyTripDue(DateTime now) => NormalRules && Shops && now >= NextSupplyTripUtc &&
        !GroupId.HasValue && !GroupOrder.IsActive && !InPlayerParty && !InCombat;

    // A returning ghost's coordinates are not the location of the body.
    // Only the native recovery events for the current bridge session opt in.
    public bool RunningToCorpse { get; private set; }
    public Vec4? ObservedBody { get; private set; }

    /// <summary>What the Core said about the last step in a dungeon (the tank's), until the coordinator has read it.</summary>
    internal string? DungeonReport { get; set; }
    /// <summary>Where a fallen member is to be guarded: its body while it runs back to it, else where it is.</summary>
    internal Vec4 FallenAt => NormalRules && ObservedBody is { } lies ? lies : new Vec4(Pos.X, Pos.Y, Pos.Z, MapId);
    /// <summary>The highest level among those who beat us, as long as we lie there; 0 = nobody known.</summary>
    internal int FellToLevel { get; private set; }

    // ...|by=7873:34:100+7874:33:98   entry, level and health of each
    internal static int KillersLevel(string? data)
    {
        int at = data?.IndexOf("|by=", StringComparison.Ordinal) ?? -1;
        if (at < 0) return 0;   // cb:fold nobody named
        string by = data![(at + 4)..];
        int end = by.IndexOf('|');
        return (end < 0 ? by : by[..end]).Split('+').Select(k => k.Split(':')).Select(p => p.Length > 1 && int.TryParse(p[1], out int level) ? level : 0).DefaultIfEmpty(0).Max();
    }

    /// <summary>No way led from here to the body: when, where and on which map.</summary>
    internal (DateTime Utc, Vec3 At, int Map)? NoWayFromGrave { get; set; }
    /// <summary>When a walk of the living one was last refused for want of a way.</summary>
    internal DateTime NoWayUtc { get; set; }

    /// <summary>When this session last asked the core to cast the bot's own Hearthstone.</summary>
    internal DateTime? HearthRequestedUtc { get; set; }
    /// <summary>The core could not cast it (mostly the hour of cooldown): not asked for again before this.</summary>
    internal DateTime? HearthBlockedUntil { get; private set; }

    /// <summary>HEARTH phase=begun|waiting|done|failed|refused, reason=state|moving|cast|interrupted. Only the
    /// cast itself is worth standing still for, and a refusal must not be answered with the same request.</summary>
    internal void ObserveHearth(string? data, DateTime now)
    {
        string phase = Field(data, "phase"), reason = Field(data, "reason");
        switch (phase)
        {
            case "begun":   // cb:fold pure reading of one event; the executor probes phase and reason
                HoldStillUntil = now.AddSeconds(13);
                break;
            case "waiting":   // cb:fold pure reading of one event; the executor probes phase and reason
                if (HearthRequestedUtc is DateTime asked && now - asked < TimeSpan.FromMinutes(1)) HoldStillUntil = now.AddSeconds(13);
                break;
            case "done":   // cb:fold pure reading of one event; the executor probes phase and reason
                HoldStillUntil = null;
                NoWayFromGrave = null;
                LastProgressUtc = now;   // at the inn everything begins anew
                // The smith of this town was refused from far away, for the enemies on the road. Now we stand beside him.
                if (Inn is { } inn) Identity?.ShopsBeyondReach.RemoveAll(s => s.At.Map == inn.Map && MathF.Abs(s.At.X - inn.X) < 250f && MathF.Abs(s.At.Y - inn.Y) < 250f);
                break;
            case "failed" or "refused":   // cb:fold pure reading of one event; the executor probes phase and reason
                HoldStillUntil = null;
                HearthBlockedUntil = now.AddMinutes(reason == "cast" ? 15 : 2);
                break;
        }
    }

    // Dec 28, 2026: rock on all sides, and an enemy behind it whom neither side can reach. The fight never ends, so nothing
    // that waits for its end ever came. Two reports a minute apart from the same place are proof.
    private (DateTime First, DateTime Last, Vec3 At, int Map)? _shutIn;
    internal void NoteShutIn(DateTime now)
    {
        bool same = _shutIn is { } s && now - s.Last < TimeSpan.FromMinutes(5) && s.Map == MapId && s.At.Dist3D(Pos) < 40f;
        _shutIn = (same ? _shutIn!.Value.First : now, now, same ? _shutIn!.Value.At : Pos, MapId);
    }
    internal bool ShutIn(DateTime now)
        => _shutIn is { } s && s.Last - s.First >= TimeSpan.FromSeconds(45) && now - s.Last < TimeSpan.FromMinutes(2) && s.Map == MapId && s.At.Dist3D(Pos) < 40f;

    private (Vec3 At, int Map, DateTime Since, int Steps)? _stay;
    private DateTime? _fightSince;
    /// <summary>Eight minutes at one place without beating anything, and either a few steps out of a hollow and back in it again and again, or a fight of five minutes that does not end: caught.
    /// Rendblade was in a hollow of Ashenvale for 43 minutes, 19 such steps, beside a bear that neither could rightly reach (main world, Dec 30, 2026, 23:38 to 00:21, FAULTS 321).
    /// Alone only: a party would be torn apart by it.</summary>
    internal void NoteStay(DateTime now)
    {
        if (Dead || !NormalRules || WeakSec > 0 || Identity is { IsGrouped: true }) { _stay = null; _fightSince = null; return; }
        _fightSince = InCombat ? _fightSince ?? now : null;
        if (_stay is not { } s || s.Map != MapId || s.At.Dist3D(Pos) >= 40f || LastKillUtc > s.Since) { _stay = (Pos, MapId, now, 0); return; }
        if (now - s.Since >= TimeSpan.FromMinutes(8) && (s.Steps >= 3 || _fightSince is { } fight && now - fight >= TimeSpan.FromMinutes(5)))
            _shutIn = (now.AddMinutes(-1), now, Pos, MapId);   // cb:fold a proof only; the hearth rule probes it
    }
    internal void NotePocket() { if (_stay is { } s) _stay = (s.At, s.Map, s.Since, s.Steps + 1); }

    // No floor within reach and the land eight yards or more above the head: inside a hill, nobody has to wait for a second report
    // (Silentlava, Dec 28, 2026: a quarter of an hour 22 yards under the Barrens).
    internal static bool Buried(string? data)
        => data?.StartsWith("phase=no_floor", StringComparison.Ordinal) == true
           && float.TryParse(Field(data, "z"), System.Globalization.CultureInfo.InvariantCulture, out float z)
           && float.TryParse(Field(data, "land"), System.Globalization.CultureInfo.InvariantCulture, out float land)
           && land - z > 8f && land < 5000f;

    // One value of a "key=value|key=value" event, or empty.
    internal static string Field(string? data, string key)
    {
        foreach (var part in (data ?? "").Split('|'))
            if (part.Length > key.Length && part[key.Length] == '=' && part.StartsWith(key, StringComparison.Ordinal))
                return part[(key.Length + 1)..];
        return "";
    }

    /// <summary>The inn this one is bound to, and whether the Hearthstone can be used now. Null on an older core.</summary>
    internal (int Map, float X, float Y)? Inn { get; set; }
    internal bool? StoneReady { get; set; }
    /// <summary>Nothing here to fight, and every way out leads past enemies far above this character (2026-12-27).</summary>
    internal DateTime? OnlyDeadlyWaysUtc { get; set; }
    internal void ReadHome(string? home)
    {
        var p = home?.Split(',');
        if (p is not { Length: 4 } || !int.TryParse(p[0], out int map) ||
            !float.TryParse(p[1], System.Globalization.CultureInfo.InvariantCulture, out float x) ||
            !float.TryParse(p[2], System.Globalization.CultureInfo.InvariantCulture, out float y)) { Inn = null; StoneReady = null; return; }
        Inn = (map, x, y);
        StoneReady = p[3] == "1";
    }
    internal DateTime? HoldStillUntil { get; set; }       // ten seconds of casting the stone

    // The bot's own start could not path anywhere. A different session or real motion ends it.
    internal (long Session, int Map, Vec3 Origin, DateTime Utc)? IsolatedStart { get; set; }

    private static Vec4? ReadBody(string? data)
    {
        var parts = new Dictionary<string,string>();
        foreach (var field in (data ?? "").Split('|'))
        {
            var pair = field.Split('=', 2);
            if (pair.Length != 2 || !parts.TryAdd(pair[0],pair[1])) return null;
        }
        bool Coord(string key, out float value) =>
            float.TryParse(parts.GetValueOrDefault(key), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
        if (!int.TryParse(parts.GetValueOrDefault("map"), out int map) ||
            !Coord("x", out var x) || !Coord("y", out var y) || !Coord("z", out var z)) return null;
        return new Vec4(x,y,z,map);
    }

    internal void ObserveCorpseRun(BotEvent evt)
    {
        if (evt.EventType is "DEATH" or "RESPAWN")
        {
            ObservedBody = evt.EventType == "DEATH" ? ReadBody(evt.Data) : null;
            FellToLevel = evt.EventType == "DEATH" ? KillersLevel(evt.Data) : 0;   // cb:fold read with the body
            RunningToCorpse = false;
            // A new life begins with a fresh clock. Lostearth rose, rested for its mana and was called stuck because of the time as a ghost; the walk to
            // another ground was dropped before the first step, and it hunted on where it had died twice (Dec 28, 2026, 23:50, FAULTS 173).
            if (NormalRules && evt.EventType == "RESPAWN") LastProgressUtc = DateTime.UtcNow;
        }
        else if (evt.EventType == "WORLD_FOOTING" && evt.Data?.StartsWith("phase=road|", StringComparison.Ordinal) == true)
            ObserveRoad(evt.Data, DateTime.UtcNow);   // cb:fold pure reading of one event; the rules of the walks probe it
        else if (evt.EventType == "WORLD_FOOTING" && evt.Data?.StartsWith("phase=shut_in", StringComparison.Ordinal) == true)
            NoteShutIn(DateTime.UtcNow);   // cb:fold pure reading of one event; the hearth rule probes it
        else if (evt.EventType == "WORLD_FOOTING" && evt.Data?.StartsWith("phase=walk|pocket=1", StringComparison.Ordinal) == true)
            NotePocket();   // cb:fold as above
        else if (evt.EventType == "WORLD_FOOTING" && Buried(evt.Data))
            _shutIn = (DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow, Pos, MapId);   // cb:fold as above
        else if (evt.EventType == "CORPSE_RUN" && evt.Data?.StartsWith("phase=body|", StringComparison.Ordinal) == true)
        {
            // The first release can precede brain activation after a relog.
            // Restore the native guard point without recording another death.
            if (Dead && ReadBody(evt.Data) is { } body && body.Map == MapId)
            {
                ObservedBody = body;
                RunningToCorpse = true;
            }
        }
        else if (evt.EventType == "CORPSE_RUN")
        {
            // Whoever died before the brain was on: the ghost on its way names the body. Without it the party guarded the ghost
            // and followed it from the graveyard through the whole wood (Dec 28, 2026).
            if (NormalRules && Dead && ObservedBody == null && Field(evt.Data, "phase") == "walk" && ReadBody($"{evt.Data}|map={MapId}") is { } lies)
                ObservedBody = lies;   // cb:fold pure reading of one event
            ObserveGhost(Field(evt.Data, "phase"));
        }
    }

    // 2026-12-27: a Core with normal rules reports more of the way back, partly with further fields behind the
    // phase, so only the phase itself is compared. The Core alone acts on all of it; the brain just wants to know
    // whether there is a ghost under way whose body can be guarded, and whether a graveyard has no way down.
    private void ObserveGhost(string phase)
    {
        switch (phase)
        {
            case "release" or "walk" or "alternate" or "cover" or "await_partner":   // cb:fold pure reading of one event; the executor probes the phase
                RunningToCorpse = true;
                break;
            case "no_path" or "stuck":   // cb:fold pure reading of one event; the executor probes the phase
                if (Dead) NoWayFromGrave = (DateTime.UtcNow, Pos, MapId);
                break;
            case "healer_instead" or "spirit_healer":   // cb:fold pure reading of one event; the executor probes the phase
                RunningToCorpse = false;
                ObservedBody = null;   // nobody has to guard it any more
                break;
            case "accept" or "reclaimed":   // cb:fold pure reading of one event; the executor probes the phase
                RunningToCorpse = false;
                NoWayFromGrave = null;   // it got there after all, or was fetched
                break;
            case "await_rez":   // cb:fold pure reading of one event; the executor probes the phase
                RunningToCorpse = false;
                break;
        }
    }
    public bool InCombat { get; set; }
    public bool Dead { get; set; }
    public bool InPlayerParty { get; set; }                // [PLAYERPARTY] a REAL player leads this bot's group (C++ pparty; GoalSelector holds Idle on it)
    public bool Possessed { get; set; }                    // direct human/free-view control owns intent; planner stands down until STATE clears it
    public bool Conscripted { get; set; }                  // [CONSCRIPTED] enlisted in a player's RTS army (C++ conscripted; the brain stands down, objective preserved)
    /// <summary>Dedicated receive time of the last STATE copied by Sense.</summary>
    public DateTime LastStateReceivedUtc { get; set; }
    /// <summary>
    /// Host-owned fail-closed latch. While true the context remains observable,
    /// but neither group coordination nor the per-bot driver may consume it.
    /// </summary>
    public bool SensoryFeedStale { get; set; }
    public int BridgeProtocol { get; set; }
    public bool BridgeProtocolIncompatible { get; set; }
    public double SensoryStateAgeSec => LastStateReceivedUtc == DateTime.MinValue
        ? 0
        : Math.Max(0, (DateTime.UtcNow - LastStateReceivedUtc).TotalSeconds);

    // ---- C++ held-task echo (Held-Objective build §4; refreshed each tick from STATE) ----
    // What C++ reports it is ACTUALLY running right now (mirror of m_currentTask). Unknown until the
    // C++ STATE echo lands (Session 3) — the reconcile (BotBrain) treats Unknown as "no readback →
    // today's behavior", so this is a no-op until the wire half ships. Copied from the snapshot in Sense.
    public HeldTaskEcho HeldTask { get; set; } = HeldTaskEcho.Unknown;

    // ---- goal scratch (typed; only the active goal's is populated) ----
    public QuestScratch? Quest { get; set; }
    public GrindScratch? Grind { get; set; }
    public ServiceScratch? Service { get; set; }
    public MaintenanceScratch? Maintenance { get; set; }
    /// <summary>The way of an errand (trainer, merchant): how near it has come and when it last came nearer.</summary>
    internal (Vec4 To, float Left, DateTime Utc)? Errand { get; set; }
    public TrainScratch? Train { get; set; }              // Goal.Training — trainer trip (TrainingPlanner)

    // ---- teleport-assist round-trip (final-NPC-approach; cross-goal, not goal scratch) ----
    // Non-null = a TELEPORT_TO hop-in / do-business / hop-back is committed for the current goal's
    // service-NPC approach. Set by a planner (TrainingPlanner / MaintenancePlanner) when the
    // final-approach MOVE_TO no_paths in the vicinity; nulled by the planner on return or by the
    // brain's ResetScratch on a death/preempt goal change. The GoalSelector holds the goal while
    // it's set so nothing interrupts the short round-trip.
    public TeleportTrip? Teleport { get; set; }

    // ---- hub-errand consumed run token ([HUB-ERRAND] 2026-07-08 §3; cross-goal, NOT scratch) ----
    // Set to the HubErrandUntil stamp when a "do your rounds" round finishes/aborts
    // (HubErrandPlanner), wedges (its IsProgressing ceiling), or the bot dies mid-round
    // (GoalSelector's dead branch). The GoalSelector runs the errand goal only while the live
    // stamp != this — the timestamp IS the once-only latch: a re-issued command carries a NEW
    // timestamp and runs fresh, while the same stamp can never run twice. Like DeathBlameQuestId
    // above, this is a plain property the brain's scratch reset doesn't know BY DESIGN —
    // surviving the goal change is the whole mechanism.
    public DateTime? HubErrandDone { get; set; }

    // ---- quest-log snapshot (refreshed by STATE; read by QuestPlanner to resume) ----
    // Reference-swapped by the executor (not mutated in place) so the planner can read a
    // stable snapshot without locking. Stamp = when it was last refreshed.
    public Dictionary<int, QuestLogEntry> QuestLog { get; set; } = new();
    public DateTime QuestLogStampUtc { get; set; }

    // ---- group (Phase 5 — empty until then) ----
    public int? GroupId { get; set; }
    public GroupRole Role { get; set; } = GroupRole.None;
    public int? LeaderGuid { get; set; }
    public GroupDirective Directive { get; set; } = GroupDirective.None;
    public Vec4? Anchor { get; set; }

    // The per-member combat seam (grouping §3.6) -- the god bot re-stamps this each tick
    // (Assist(anchor) / None) and the emit half fires it as COMBAT_DIRECTIVE. Mirror of the
    // C++ m_combatDirective; a transient per-tick stamp, so it lives HERE on the live context,
    // not on durable BotIdentity. Default None = solo / unstamped (a no-op seam).
    public CombatDirective CombatDirective { get; set; } = CombatDirective.None;

    // The combat seam the spine last EMITTED to C++ (BotBrain step 1a). The coordinator re-stamps
    // CombatDirective every tick (idempotent), but the wire only fires when it differs from this --
    // keeping COMBAT_DIRECTIVE at brain-cadence, not per-tick traffic (§3.8.4 / §1). The session
    // marker invalidates that cache when a replacement bridge connection is sensed: C++ may have
    // lost its overlay even though the desired value is unchanged.
    public CombatDirective LastEmittedCombat { get; set; } = CombatDirective.None;
    private long _lastEmittedCombatSessionId;

    internal bool NeedsCombatDirectiveEmission
        => CombatDirective != LastEmittedCombat
            || BridgeSessionId != _lastEmittedCombatSessionId;

    internal void MarkCombatDirectiveEmitted()
    {
        LastEmittedCombat = CombatDirective;
        _lastEmittedCombatSessionId = BridgeSessionId;
    }

    // The group ORDER (grouping §7.1) -- the god bot's (GroupCoordinator pre-pass) per-tick per-member
    // stamp. It GENERALIZES the old kill-only ExecDirective stamp (which carried only the shared mob) to
    // the full §3 phase machine: the phase the whole group is in this tick, the target NPC for the
    // travel / accept / turn-in / errand phases, and the embedded ExecDirective kill objective for the
    // Objective / HoldAtAnchor phases (see GroupPlan.cs). Consumed IN-PROCESS by this bot's own
    // QuestPlanner consult (DriveGroup branches on GroupOrder.Phase) -- not a wire command, so unlike
    // CombatDirective it needs no LastEmitted WIRE marker. The no-WAIT group grind uses LastGroupOrder to
    // re-issue the leg only when the order CHANGES (structural value-equality on the record struct),
    // keeping the bridge quiet while the member works the same stamped order. Default None = solo /
    // ungrouped; GoalSelector routes a grouped member to Goal.Questing whenever Phase != None (IsActive).
    public GroupOrder GroupOrder
    {
        get => _groupOrder;
        set
        {
            // The coordinator takes every order back at the start of its tick and gives it anew. Counted as a change, the clock began again
            // each time and no old walk was ever dropped (none from 05:00 to 13:39 on Dec 28, 2026; 21 of 144 came to a meeting 45 seconds late).
            if (value.IsActive && value != _lastActiveOrder)
            {
                GroupOrderSince = DateTime.UtcNow;   // cb:fold a new order
                _lastActiveOrder = value;
            }
            _groupOrder = value;
        }
    }
    private GroupOrder _lastActiveOrder = GroupOrder.None;
    private GroupOrder _groupOrder = GroupOrder.None;
    internal DateTime GroupOrderSince { get; private set; }

    /// <summary>Whoever is on the way hears nothing until he is there: a party torn apart was to meet, two obeyed and three walked on to where the
    /// party had been going before, past each other (Dec 28, 2026, FAULTS 107). The walk is over when the party has wanted to be elsewhere for
    /// two seconds; orders that change to and fro within a second do not count.</summary>
    internal bool WalksForAnOldOrder(DateTime now)
    {
        if (!NormalRules || Dead || Goal != Goal.Questing || Pending is not { CommandType: "MOVE_TO" } walk || !GroupOrder.IsActive
            || walk.Order == GroupOrder || now - GroupOrderSince < TimeSpan.FromSeconds(2)) return false;
        static (int Map, float X, float Y) Where(GroupOrder o) => o.Objective.IsActive ? (o.Objective.Map, o.Objective.X, o.Objective.Y) : (o.TargetPos.Map, o.TargetPos.X, o.TargetPos.Y);
        // Planned before the party was there: after a start of the web app Vanishdruid set out alone for a hand-in 7,100 yards away, and the four ran after them (main world,
        // Dec 31, 2026, 13:56 to 14:02, FAULTS 338).
        if (!walk.Order.IsActive && Target is not { }) return false;
        var (was, wants) = (walk.Order.IsActive ? Where(walk.Order) : (Target!.Value.Map, Target.Value.X, Target.Value.Y), Where(GroupOrder));
        if (wants is (_, 0, 0) || was is (_, 0, 0)) return false;     // an order without a place (training)
        // In a dungeon forty yards are the next pack: four walked on to where the tank had stood before the fight, 36 yards from it, and the five
        // who stood there killed them all (Ragefire Chasm, Dec 28, 2026, 13:47).
        float far = GroupOrder.Phase == GroupPhase.Dungeon ? 12f : 40f;
        return was.Map != wants.Map || MathF.Sqrt((was.X - wants.X) * (was.X - wants.X) + (was.Y - wants.Y) * (was.Y - wants.Y)) > far;
    }
    public GroupOrder LastGroupOrder { get; set; } = GroupOrder.None;

    // A group leg that repeatedly has no Detour route is quarantined until the
    // coordinator changes the structural order. This prevents both a hot
    // MOVE_TO retry loop and the former uncapped teleport-to-destination escape.
    public GroupOrder? NoPathQuarantinedOrder { get; set; }
    /// <summary>On a ship or in the tram, or waiting there for the others of the party: until then nobody plans anything for it (ship_* of the Core, every 20 s).</summary>
    internal DateTime RidingUntil { get; private set; }
    /// <summary>When its journey was last known to lead over a ship or the tram.</summary>
    internal DateTime RideUtc { get; private set; }
    /// <summary>What fell to us in a dungeon since the party last looked: a dead boss need not be visited (FAULTS 200).</summary>
    internal System.Collections.Concurrent.ConcurrentQueue<int> DungeonKills { get; } = new();

    internal void ObserveRide(string? data, DateTime now)
    {
        string phase = Field(data, "phase");
        RideUtc = now;
        RidingUntil = phase switch
        {
            "ship_way" or "ship_tram_way" => now,                                        // still on foot, the party walks as always
            "ship_ashore" or "ship_tram_out" or "ship_given_up" => now.AddSeconds(8),    // its next state shows the other shore
            _ => now.AddMinutes(1)
        };
    }
    /// <summary>A member of a party looked for the whole road and there is none on foot: where to, and when (NO_WAY of the Core).</summary>
    internal (float X, float Y, DateTime Utc)? NoWayTo { get; set; }
    /// <summary>The same for a way that leads past something far too strong (PATH_UNSAFE).</summary>
    internal (float X, float Y, DateTime Utc)? DeadlyWayTo { get; set; }
    /// <summary>The same when that something stands at the place itself: no other road and no other hour helps.</summary>
    internal (float X, float Y, DateTime Utc)? DeadlyPlace { get; set; }
    /// <summary>There is no way because the ground at that place is shut off from all the rest: another place of the same quest may be open.</summary>
    internal (float X, float Y, DateTime Utc)? ShutPlace { get; set; }
    public Vec4? NoPathQuarantinedDest { get; set; }
    public DateTime NoPathQuarantinedUtc { get; set; }

    /// <summary>Round 5 (2026-07-04): last time the GroupCoordinator saw a LIVING groupmate within
    /// guard range of this bot's corpse (stamped by TrackDeaths every tick while dead+guarded).
    /// MaintenancePlanner's in-place rez gate waits for a fresh stamp — capped — so a grouped bot
    /// never stands up at 50% HP alone in the camp that killed it. Solo bots never read it.</summary>
    public DateTime GroupGuardNearUtc { get; set; }

    // ---- held strategic objective (Held-Objective build §2) ----
    // The bot's COMMITTED strategic task, ABOVE Goal and OUTLIVING the leg-level WAIT (ctx.Pending),
    // ResetScratch, and the EnterGoalAsync SET_TASK IDLE bounce. Set by the strategic decider (a
    // planner committing a leg, or the GroupCoordinator assigning the shared objective); CLEARED only
    // on done / reassign / hard cap — NEVER by a goal change. That survival is the whole point: it lets
    // the reconcile detect "C++ dropped my objective" (echo=IDLE while Held=Grind) and re-commit.
    // GoalSelector consults it to stay the course instead of re-deriving the pick filter every tick.
    // Null = no objective held → free to select. (Nothing stamps it until the producer movement; until
    // then every consult/reconcile branch is inert and behavior is byte-for-byte today's.)
    public Objective? Held { get; private set; }
    public DateTime ObjectiveSinceUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>Commit (or re-commit) the held strategic objective. Stamps the grace clock only on a
    /// CHANGE (structural equality on the record), so re-stamping the SAME objective each tick doesn't
    /// keep resetting the reconcile adoption grace.</summary>
    public void SetObjective(Objective o)
    {
        if (Held is not { } cur || !cur.Equals(o)) { CircuitTrace.Hit(Guid, "ctx: held objective changed, adoption grace stamped"); ObjectiveSinceUtc = DateTime.UtcNow; }
        Held = o;
    }

    /// <summary>Drop the held objective (done / reassigned / capped) → free to select next.</summary>
    public void ClearObjective() => Held = null;

    /// <summary>Seconds since the held objective was last (re)committed — the reconcile adoption grace.</summary>
    public double TimeSinceObjectiveSec => (DateTime.UtcNow - ObjectiveSinceUtc).TotalSeconds;

    /// <summary>Last time BotBrain.ReconcileHeldObjective actually ACTED on a mismatch (cleared
    /// Pending/LastGroupOrder and re-issued) for the CURRENTLY held objective — 2026-07-03, the
    /// reconcile-storm fix. Distinct from ObjectiveSinceUtc (when the objective was committed): this
    /// is a re-fire COOLDOWN, not an adoption grace, so the reconcile can't hammer the bridge with a
    /// fresh re-issue every tick while C++ is still working the previous one. Compared against
    /// ObjectiveSinceUtc (not used as a bare timestamp) so a cooldown stamp left over from a PRIOR
    /// objective can never suppress a legitimate reconcile on a freshly-committed one. Default
    /// DateTime.MinValue = never fired yet.</summary>
    public DateTime LastReconcileUtc { get; set; } = DateTime.MinValue;

    // ----------------------------- helpers ---------------------------------
    public double TimeInGoalSec => (DateTime.UtcNow - GoalSinceUtc).TotalSeconds;
    public double TimeInStepSec => (DateTime.UtcNow - StepSinceUtc).TotalSeconds;
    public double TimeSinceProgressSec => (DateTime.UtcNow - LastProgressUtc).TotalSeconds;
    public float DistToTarget => Target.HasValue ? Pos.Dist2D(Target.Value.Pos) : -1f;

    private (Vec4 To, float Nearest)? _walk;
    /// <summary>A walk is ordered: from how far. The same place again goes on with what was reached.</summary>
    internal void WalkBegins(Vec4 to)
    {
        if (_walk is { } w && w.To.Map == to.Map && w.To.Pos.Dist2D(to.Pos) <= 30f && Pos.Dist2D(to.Pos) <= w.Nearest + 50f) return;   // cb:fold the same walk again
        _walk = (to, Pos.Dist2D(to.Pos));
    }

    /// <summary>The time of a walk is up. True if it came nearer than ever by fifty yards since it was asked last: then it only takes long.</summary>
    internal bool WalkCameNearer()
    {
        if (_walk is not { } w || w.To.Map != MapId) return false;
        float left = Pos.Dist2D(w.To.Pos);
        bool straight = left <= w.Nearest - 50f, byRoad = RoadCameNearer(w.To.Pos.X, w.To.Pos.Y, DateTime.UtcNow);
        if (!straight && !byRoad) return false;
        CircuitTrace.Hit(Guid, "walk: took long but came nearer, going on", left);
        _walk = (w.To, Math.Min(left, w.Nearest));
        return true;
    }

    /// <summary>How much road is left, as the server says twice a minute. As the crow flies nobody comes nearer who has to go round a mountain: from the Barrens to Thunder Bluff
    /// the road leads 1,900 yards away first; 84 quests and 39 ways to merchants and trainers of the twenty ended that way after eight minutes in six and a half hours
    /// (main world, Dec 30, 2026, FAULTS 270).</summary>
    private (float X, float Y, int Map, float Left, DateTime Utc, float Asked)? _road;
    internal void ObserveRoad(string? data, DateTime now)
    {
        if (!NormalRules || Reading(data, "left=") is not { } left || Reading(data, "dest_x=") is not { } x || Reading(data, "dest_y=") is not { } y) return;
        bool same = _road is { } r && r.Map == MapId && Math.Abs(r.X - x) < 40f && Math.Abs(r.Y - y) < 40f && now - r.Utc < TimeSpan.FromMinutes(5);
        _road = (x, y, MapId, left, now, same ? _road!.Value.Asked : left);
    }
    private static float? Reading(string? data, string key)
    {
        int at = data?.IndexOf(key, StringComparison.Ordinal) ?? -1;
        if (at < 0) return null;
        int from = at + key.Length, end = data!.IndexOf('|', from);
        return float.TryParse(data.AsSpan(from, (end < 0 ? data.Length : end) - from), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : null;
    }

    /// <summary>Yards of road still before us on the way to this place, null = not told lately.</summary>
    internal float? RoadTo(float x, float y, DateTime now)
        => _road is { } r && r.Map == MapId && now - r.Utc < TimeSpan.FromMinutes(2) && Math.Abs(r.X - x) < 40f && Math.Abs(r.Y - y) < 40f ? r.Left : null;

    /// <summary>True if fifty yards of the road were made since it was asked last.</summary>
    internal bool RoadCameNearer(float x, float y, DateTime now)
    {
        if (RoadTo(x, y, now) is not { } left || left > _road!.Value.Asked - 50f) return false;
        CircuitTrace.Hit(Guid, "walk: the road gets shorter, going on", left);
        _road = _road.Value with { Asked = left };
        return true;
    }

    /// <summary>Switch the high-level goal, resetting step + timers. Scratch is the brain's to swap.</summary>
    public void SetGoal(Goal goal, string step)
    {
        if (Goal != goal) { CircuitTrace.Hit(Guid, "ctx: goal changed, goal timer reset"); GoalSinceUtc = DateTime.UtcNow; }
        Goal = goal;
        SetStep(step);
    }

    /// <summary>Move to a new step within the current goal; stamps the step timer on change.</summary>
    public void SetStep(string step)
    {
        if (Step != step) { CircuitTrace.HitNote(Guid, "ctx: step changed", step); StepSinceUtc = DateTime.UtcNow; }
        Step = step;
    }

    /// <summary>Stamp generic forward progress (resets the no-progress clock + the reselect-churn streak).</summary>
    public void MarkProgress()
    {
        LastProgressUtc = DateTime.UtcNow;
        ConsecutiveReselects = 0;   // real progress ⇒ not churning a dead batch
        ClearAutonomousMoveRefusals();
    }

    /// <summary>Refresh the sensory fields from the latest bridge snapshot. No control logic here.</summary>
    public void Sense(BotStateSnapshot snap)
    {
        if (AutonomousMoveRefusalStreak > 0)   // cb:fold evidence-presence guard; clearing decision is probed below
        {   // cb:fold evidence-presence guard; clearing decision is probed below
            float refusalDx = snap.X - AutonomousMoveRefusalAnchor.X;
            float refusalDy = snap.Y - AutonomousMoveRefusalAnchor.Y;
            float refusalDz = snap.Z - AutonomousMoveRefusalAnchor.Z;
            bool sessionReplaced = BridgeSessionId != snap.BridgeSessionId;
            bool meaningfullyMoved = snap.MapId != AutonomousMoveRefusalMapId
                || refusalDx * refusalDx + refusalDy * refusalDy + refusalDz * refusalDz
                    > AutonomousMoveRefusalAnchorRadius * AutonomousMoveRefusalAnchorRadius;
            if (sessionReplaced || meaningfullyMoved)
            {
                CircuitTrace.HitNote(Guid, "ctx: clearing autonomous refusal evidence from STATE",
                    sessionReplaced ? "bridge-session-replaced" : "meaningful-movement");
                ClearAutonomousMoveRefusals();
            }
        }

        // Release can precede the first dead STATE. Re-sensing the previous
        // living sample must not send survivors chasing the newly released ghost.
        if ((Dead && !snap.IsDead) || BridgeSessionId != snap.BridgeSessionId)
        {   // cb:fold pure state projection
            RunningToCorpse = false;
            ObservedBody = null;
        }
        BridgeSessionId = snap.BridgeSessionId;
        Level = snap.Level;
        Pos = new Vec3(snap.X, snap.Y, snap.Z);
        MapId = snap.MapId;
        ZoneId = snap.ZoneId;
        HpPct = snap.HealthPercent;
        ManaPct = snap.ManaPercent;
        FreeSlots = (int)snap.FreeSlots;
        Copper = snap.Copper;
        Durability = (int)snap.Durability;
        NormalRules = snap.NormalRules;
        SupplyNeed = snap.SupplyNeed;
        WeaponWish = snap.WeaponWish;
        WeakSec = snap.Weak;
        // Under normal rules the server says what a trainer would teach and at what price. Of the first 63 visits 45 taught
        // nothing (Dec 27, 2026): every new level sent everybody there, purse empty or nothing to learn.
        if (Identity != null)
        {
            Identity.NormalRules = NormalRules;
            Identity.At = NormalRules ? (snap.MapId, snap.X, snap.Y) : null;
        }
        if (NormalRules && snap.TrainCost >= 0 && Identity is { } pupil)
        {
            pupil.HasUnlearnedSpells = snap.TrainCost > 0 && snap.Copper >= snap.TrainCost + SmithFirst((int)snap.Durability, snap.Level);
            pupil.PupilSinceUtc = pupil.HasUnlearnedSpells ? pupil.PupilSinceUtc ?? DateTime.UtcNow : null;
        }
        PetDiet = snap.PetDiet;
        ReadHome(snap.Home);
        InCombat = snap.InCombat;
        NoteStay(DateTime.UtcNow);
        Dead = snap.IsDead;
        InPlayerParty = snap.InPlayerParty;
        Possessed = snap.Possessed;
        Conscripted = snap.Conscripted;
        HeldTask = snap.HeldTask;   // C++ task readback (Unknown until the Session-3 STATE echo lands)
        LastStateReceivedUtc = snap.StateUtc;
        SensoryFeedStale = false;
        BridgeProtocol = snap.BridgeProtocol;

        // Quest log now rides on STATE (the QUERY_QUEST_STATUS pull is retired). Set it here — on the TICK
        // thread, the SINGLE writer — so there is no cross-thread mutation race and no request/reply cache to
        // go stale, partial, or empty. snap.QuestLog is the full C++ player log; StateUtc is when this STATE
        // landed, so QuestLogStampUtc is a true "data produced at" clock (advances only on a new STATE, not
        // every 250ms tick) — exactly what the objective re-derive freshness gate needs.
        QuestLog = snap.QuestLog;
        QuestLogStampUtc = snap.StateUtc;
    }
}

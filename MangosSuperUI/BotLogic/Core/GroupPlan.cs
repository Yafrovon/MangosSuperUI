namespace MangosSuperUI.BotLogic.Core;

using MangosSuperUI.BotLogic.Tracking;

// ============================================================================
// GroupPlan — the locked group-coordinator contract (AIBOT_GROUPING_DESIGN §7.1).
//
// Step 1 of the central-driver build. Defines the three types the "god bot"
// coordinator and its thin phase executor share:
//
//   • GroupPhase  — the §3 phase machine's states. ONE loop the whole group runs
//                   in lockstep: Forming → TravelToGiver → Accept → Objective →
//                   TravelToTurnIn → TurnIn, with GroupTrain / GroupVendor /
//                   HoldAtAnchor as the errand / peel branches.
//   • GroupOrder  — the PER-MEMBER stamp (mirrors CombatDirective / ExecDirective:
//                   a readonly record struct, structural value-equality for the
//                   change-guard). It GENERALIZES the old kill-only ExecDirective to
//                   carry the group PHASE + the TARGET NPC (giver / ender / trainer /
//                   vendor for the travel + interact phases) + the embedded kill
//                   OBJECTIVE (the shared mob, active only in the Objective /
//                   HoldAtAnchor phases). ExecDirective is KEPT, unchanged, as that
//                   embedded payload — it still defines the enriched-grind MOVE_TO.
//   • GroupPlan   — the PER-GROUP held state the coordinator mutates each tick (the
//                   union pool / phase / cursor / latched objective / train baseline).
//                   Lives as a TRANSIENT field on BotGroup (added in step 3); dies on
//                   disband; NEVER persisted.
//
// No leader, no follower (§0 / §1). The coordinator STAMPS each member a GroupOrder;
// the spine (BotBrain) alone turns intent into a wire command. Exactly one decision
// layer — the "second live decider" that deadlocked every prior attempt never exists
// (§1 / §8).
//
// Lives in the Core namespace alongside BotContext, so it sees Vec4 and the embedded
// ExecDirective with no using (ExecDirective stays DEFINED in BotContext.cs; this
// file only references it).
// ============================================================================

// ---------------------------- GroupPhase (§3) ------------------------------
// The §3 phase table, in order. None = no group order this tick (solo / ungrouped /
// sub-2 present members) — the member falls back to its own planner, exactly as
// ExecMode.None did. Every gate that ADVANCES these phases is a LIVE POLL over member
// ground-truth with a timeout + a liveness escape (§3 / §6) — never a stored boolean
// (a miscounted stored flag is what froze the old leader; §8). The coordinator owns
// the transitions; the executor (QuestPlanner.DriveGroup) only READS the stamped phase.
public enum GroupPhase
{
    None = 0,

    // (re)build the union pool, elect the anchor, pick the first target. Transient:
    // resolves to a concrete phase the same tick.
    Forming = 1,

    // The whole group travels to the current giver together. Gate: every present, live
    // member is within reach of the giver.
    TravelToGiver = 2,

    // Each member, ON ITS OWN ARRIVAL in range, accepts its eligible subset (§1 breadth,
    // §2 accept-sync). Out-of-range members are still travelling and are WAITED FOR. Gate:
    // no present, eligible member still owes an in-range accept (the no-bot-left-behind
    // rule, §2).
    Accept = 3,

    // Every member runs the SAME enriched grind at the shared mob; the combat directive
    // focus-fires it. LATCHED (held on GroupPlan, not re-sampled per tick). Gate: no
    // present, LIVE holder still owes kills (eligibility-gated; the liveness escape drops
    // a frozen holder, §6).
    Objective = 4,

    // The whole group travels to the ender together. Gate: all present, live members at
    // the ender.
    TravelToTurnIn = 5,

    // Each member turns in the pool quests it holds at server-COMPLETE. Gate: no present
    // member still holds an unturned, complete pool quest.
    TurnIn = 6,

    // The group-gated training window (§4): every present member must reach
    // TrainBaselineLevel + 2 AND at least one still owes a trainer visit (HasUnlearnedSpells).
    // A member with something to learn peels via its OWN TrainingPlanner trip to its OWN class
    // trainer (GoalSelector authorizes the individual trigger only during this phase); a member
    // with nothing new grinds the embedded latched objective in place, if any, until every
    // trainee returns. No single shared NPC target -- classes need different trainers. This
    // also structurally ends the L1 bum-rush -- training is a group-gated event, not a per-bot
    // spawn reflex.
    GroupTrain = 7,

    // The whole group routes to one shared vendor / repair stop together; each needing
    // member sells / repairs. Trigger = any present member over the durability / bags
    // threshold (§3 / §4). Maintenance is NEVER a solo peel.
    GroupVendor = 8,

    // A member peeled to its own recovery (Maintenance — the survival hard-needs always
    // win, §4). The REST hold ON THE SAME TARGET at the anchor, still gaining XP / loot,
    // until the peeled member returns OR the liveness escape fires (then press on).
    // 2026-07-04: DEMOTED to the between-leg TRANSIENT hold only (obj_sync / detour /
    // grey-drop ticks). Every real idle state — grind-lock windows, no-shared-quest,
    // peel waits, corpse defense — now resolves to GroupGrind (Axiom 1 / Axiom 2).
    HoldAtAnchor = 9,

    // Axiom 1 (Nico, 2026-07-04): the whole group grinds nearby LEVEL-APPROPRIATE mobs
    // together at a shared clump point — the solo-proven SET_TASK GRIND {entry=0,
    // kill_count=0} wire per member, focus-fire on via the combat directive, C++
    // SelectGrindTarget/DoGrindPatrol owning the scan. No latched single mob, no marching
    // to a spawn coordinate. Used for: grind-lock windows, batch-exhaust holds, and
    // alive-errand peel waits — TargetPos carries the clump point.
    GroupGrind = 10,

    // Axiom 2 hardened (2026-07-04 round 5): the DEFENSIVE converge. Members walk to the
    // point (a corpse, a rez position, a healing member) and go SET_TASK IDLE — they fight
    // ONLY what aggros, and pull NOTHING. This exists because the first corpse protocol
    // ordered a GRIND at the corpse: converging three bots into the camp that just produced
    // a corpse and telling them to actively pull it was a wipe engine — 291 deaths at a flat
    // ~80/hr, 33-45% of re-deaths inside 90s of the rez, every top corpse coordinate a dense
    // L8-10 camp (round-5 forensics). Defend = stand on the body, guard the rez and the
    // heal, pull nothing, leave together.
    GroupDefend = 11,

    // What a quest asks for besides killing and fetching (2026-12-28): cast on somebody, reach a place, use a thing. Those who
    // hold the quest do it, each for itself; the others stand guard beside them. Gate: nobody who holds it still owes it.
    Errand = 12,

    // A party of five in a dungeon (2026-12-28), see DungeonDriver. TargetNpcEntry carries the DungeonStage, QuestId the map.
    Dungeon = 13
}

// ---------------------------- GroupOrder (§7.1) ----------------------------
// The per-member stamp the coordinator writes to BotContext.GroupOrder each tick (with
// BotContext.LastGroupOrder as the value-equality change-guard for the no-WAIT group
// grind, exactly as LastGroupExec guarded the old ExecDirective). A readonly record
// struct so equality is structural and free — assign a new value to re-stamp, compare to
// detect a change; never mutate in place (mirrors CombatDirective / ExecDirective).
//
// Carries, per the §7.1 generalization:
//   • Phase          — which §3 phase the whole group is in this tick.
//   • AnchorGuid     — the elected anchor (§5.3): stable across phases; whose live victim
//                      the team focus-fires and the "nearest" origin for objective
//                      selection. Set in Forming, held through the loop.
//   • TargetNpcEntry — the giver / ender / trainer / vendor the group converges on for the
//     / TargetPos      travel + interact + errand phases (TravelToGiver, Accept,
//                      TravelToTurnIn, TurnIn, GroupTrain, GroupVendor). 0 / default when
//                      the phase has no NPC target.
//   • Objective      — the embedded ExecDirective: the shared kill mob (creature + enriched-
//                      grind coords + the holder's quest+slot to read its OWN remaining
//                      count). Active ONLY in the Objective and HoldAtAnchor phases;
//                      ExecDirective.None otherwise.
//
// IsActive => Phase != None. NOTE the semantic shift from the old stamp: a GroupOrder is
// ACTIVE through the travel / accept / turn-in phases that carry NO kill objective — so
// GoalSelector routes a grouped member to Goal.Questing whenever Phase != None, not only
// when a kill mob is stamped (§7.5). HasObjective is the narrower "there is a mob to grind".
/// <summary>An object that holds something for a quest, and where it stands.</summary>
internal readonly record struct PartyBox(int Quest, int Entry, float X, float Y, float Z, int Map);

public readonly record struct GroupOrder
{
    public GroupPhase Phase { get; }
    public int AnchorGuid { get; }
    public int TargetNpcEntry { get; }
    public Vec4 TargetPos { get; }
    public ExecDirective Objective { get; }

    /// <summary>The quest an Errand is for (0 in every other phase).</summary>
    public int QuestId { get; }

    public GroupOrder(GroupPhase phase, int anchorGuid, int targetNpcEntry,
        Vec4 targetPos, ExecDirective objective, int questId = 0)
    {
        QuestId = questId;
        Phase = phase;
        AnchorGuid = anchorGuid;
        TargetNpcEntry = targetNpcEntry;
        TargetPos = targetPos;
        Objective = objective;
    }

    /// <summary>A group order is stamped this tick (mirrors ExecDirective.IsActive, but
    /// keyed on the PHASE — active across the no-objective travel / accept / turn-in phases
    /// too, so a grouped member never falls back to its solo planner mid-loop).</summary>
    public bool IsActive => Phase != GroupPhase.None;

    /// <summary>True only while the group is grinding the shared mob (the Objective phase or
    /// the HoldAtAnchor hold) — i.e. there IS a live kill objective to drive the enriched
    /// grind / focus-fire. Lets the executor branch grind-vs-travel without re-deriving.</summary>
    public bool HasObjective => Objective.IsActive;

    /// <summary>The cleared stamp — solo / ungrouped / sub-2 (mirrors ExecDirective.None /
    /// CombatDirective.None). Emitted by the coordinator's default pass over every context.</summary>
    public static readonly GroupOrder None =
        new(GroupPhase.None, 0, 0, default, ExecDirective.None);

    // ---- per-phase factories (the coordinator stamps one of these on each member) ----

    /// <summary>Forming: anchor elected, pool (re)building. Resolves to a concrete phase the
    /// same tick; stamped so a mid-form tick still reads as an active order, not a solo gap.</summary>
    public static GroupOrder Forming(int anchorGuid)
        => new(GroupPhase.Forming, anchorGuid, 0, default, ExecDirective.None);

    /// <summary>A travel-or-interact phase keyed to an NPC the whole group converges on:
    /// TravelToGiver / Accept / TravelToTurnIn / TurnIn / GroupTrain / GroupVendor. The Phase
    /// tells the executor WHAT to do on arrival (move / accept / turn in / train / vendor);
    /// TargetNpcEntry + TargetPos tell it WHERE. (Train/Vendor are single §3 phases whose
    /// move→interact sub-steps the executor drives via ctx.Step, like TrainingPlanner.)</summary>
    public static GroupOrder ToNpc(GroupPhase phase, int anchorGuid, int npcEntry, Vec4 npcPos)
        => new(phase, anchorGuid, npcEntry, npcPos, ExecDirective.None);

    /// <summary>Objective: the whole group grinds the shared mob together (latched on
    /// GroupPlan). The embedded ExecDirective is the enriched-grind MOVE_TO target the
    /// member fires when in range; the combat directive focus-fires the anchor's victim.</summary>
    public static GroupOrder Engage(int anchorGuid, ExecDirective objective)
        => new(GroupPhase.Objective, anchorGuid, 0, default, objective);

    /// <summary>HoldAtAnchor: a member peeled to recover; the REST keep killing the SAME
    /// objective at the anchor (§4). Carries the latched objective AND the anchor hold-pos so
    /// the executor keeps the held members on the mob at the formation point.</summary>
    public static GroupOrder Hold(int anchorGuid, ExecDirective objective, Vec4 anchorPos)
        => new(GroupPhase.HoldAtAnchor, anchorGuid, 0, anchorPos, objective);

    /// <summary>GroupGrind (Axiom 1 / Axiom 2, 2026-07-04): the whole group grinds nearby
    /// level-appropriate mobs together at the clump point in TargetPos. No NPC, no latched
    /// objective — each member fires the solo-shaped indefinite SET_TASK GRIND at the point
    /// (converging first if far); the combat directive keeps the focus-fire. The point is
    /// memoized on GroupPlan.GrindPoint (an anchor spot, or a dead member's corpse/rez
    /// position for the DOOR1 corpse-defense case) so a drifting anchor can't re-path the
    /// team every tick.</summary>
    public static GroupOrder GrindAt(int anchorGuid, Vec4 point)
        => new(GroupPhase.GroupGrind, anchorGuid, 0, point, ExecDirective.None);

    /// <summary>Errand: the quest, whom it is about (0 = a place), and where.</summary>
    public static GroupOrder Errand(int anchorGuid, int questId, int npcEntry, Vec4 place)
        => new(GroupPhase.Errand, anchorGuid, npcEntry, place, ExecDirective.None, questId);

    /// <summary>Dungeon: what the party does this moment, where, and on which map.</summary>
    internal static GroupOrder Dungeon(int anchorGuid, Brain.DungeonStage stage, Vec4 at, int map)
        => new(GroupPhase.Dungeon, anchorGuid, (int)stage, at, ExecDirective.None, map);

    /// <summary>GroupDefend (Axiom 2 hardened, 2026-07-04): converge on TargetPos (a corpse /
    /// rez position / healing member) and stand DEFENSIVE — SET_TASK IDLE on arrival, fight only
    /// what aggros, pull nothing. Used while any member is dead or healing off a rez. The point
    /// rides the same GroupPlan.GrindPoint memo as GroupGrind (it persists across the
    /// dead->healing flip so the group keeps guarding the same spot).</summary>
    public static GroupOrder DefendAt(int anchorGuid, Vec4 point)
        => new(GroupPhase.GroupDefend, anchorGuid, 0, point, ExecDirective.None);

    /// <summary>GroupTrain: the group-gated training window is open (§4). No NPC target -- each
    /// trainee routes to its OWN class trainer via its own TrainingPlanner, never a single shared
    /// NPC (classes differ). Carries the latched objective (if any) so a member with nothing new
    /// to learn keeps grinding it in place instead of standing idle while trainees are away.</summary>
    public static GroupOrder Train(int anchorGuid, ExecDirective objective)
        => new(GroupPhase.GroupTrain, anchorGuid, 0, default, objective);
}

// ----------------------------- GroupPlan (§7) ------------------------------
// The per-group held state the coordinator mutates each tick. Lives as a TRANSIENT field
// on BotGroup (added when step 3 wires the coordinator); dies on disband; NEVER persisted
// (SaveGroupsToDbAsync writes its 5 fixed columns and ignores this). The coordinator stays
// a STATIC pre-pass that MUTATES group.Plan — so the group state is here, not in a second
// decider, and there is still exactly one decision layer (§7 / §8).
public sealed class GroupPlan
{
    /// <summary>The persistent "virtual member" (§Option A, 2026-07-01). A synthetic BotContext the
    /// coordinator drives through the REAL QuestPlanner.PlanNext -- Derive, BuildBatch, GatherLocals,
    /// PriorityLeg, TagOutliers, Recover, all of it -- instead of a hand-rolled parallel
    /// reimplementation (Forming/NextGiver/NextObjective/NextEnder are RETIRED; this replaces them).
    /// Never has a real bridge connection: its sensory state is refreshed each tick from the union of
    /// present real members (GroupCoordinator.RefreshVirtualSensory), and GroupOrder is NEVER set on
    /// it, which is what keeps QuestPlanner.PlanNext routing it through the solo decision path rather
    /// than recursing into the group executor. Lazily created; survives ResetForForming (the virtual
    /// bot's own accrued state -- deferrals, overflow-grind attempt counts, the in-flight leg -- is
    /// exactly as durable as a real bot's own BotIdentity/QuestScratch and must not be wiped just
    /// because the pool needs a fresh union pass).</summary>
    public BotContext? Virtual { get; set; }

    /// <summary>The raw command the virtual bot's last StepResult.Issue carried (§Option A). Outstanding
    /// (ctx.Pending) doesn't retain the payload, so this is where BuildGroupOrderFromVirtual reads the
    /// enriched-objective leg's x/y/z/creature_entry back out -- set by ArmVirtualPending, read once per
    /// translation, never needs to survive longer than that.</summary>
    public BridgeCommand? LastVirtualCommand { get; set; }

    /// <summary>What the whole party holds of its present objective, as last seen (-1 = not yet), and until when a gain lets it go on.</summary>
    public int Haul { get; set; } = -1;

    /// <summary>Five characters who collect twelve things each need more than the eight minutes one leg is given: the party of the Horde
    /// was taken off three quests in the middle of the work (Dec 28, 2026). Whoever still gains goes on; four minutes without a gain end it.</summary>
    internal bool GainLetsItGoOn(Outstanding pending, int haul, DateTime now)
    {
        bool gained = Haul >= 0 && haul > Haul;
        Haul = haul;
        if (!gained || pending.DeadlineUtc >= now + GainWindow) return false;
        pending.DeadlineUtc = now + GainWindow;
        return true;
    }
    internal static readonly TimeSpan GainWindow = TimeSpan.FromMinutes(4);

    /// <summary>A trip goes on while the last of the party still comes nearer: forty yards nearer than ever before buy the same four minutes.</summary>
    internal bool NearerLetsItGoOn(Outstanding pending, float yards, DateTime now, float road = -1)
    {
        bool straight = NearestYards >= 0 && yards <= NearestYards - 40f, byRoad = road >= 0 && NearestRoad >= 0 && road <= NearestRoad - 40f;
        if (NearestYards < 0 || straight) NearestYards = yards;
        if (road >= 0 && (NearestRoad < 0 || byRoad)) NearestRoad = road;
        if (!straight && !byRoad || pending.DeadlineUtc >= now + GainWindow) return false;
        pending.DeadlineUtc = now + GainWindow;
        return true;
    }
    internal float NearestYards { get => _nearestYards; set { _nearestYards = value; if (value < 0) NearestRoad = -1; } }
    private float _nearestYards = -1;
    /// <summary>The same along the road (FAULTS 270), -1 = not told.</summary>
    internal float NearestRoad { get; private set; } = -1;

    /// <summary>The clock of a leg stands still while the party does something else (trainer, smith, someone fallen). Both parties were
    /// called off on the way to hand in a quest because those minutes were counted (Dec 28, 2026).</summary>
    internal TimeSpan ClockStoodStill(Outstanding? pending, DateTime now)
    {
        var away = AskedUtc == default ? TimeSpan.Zero : now - AskedUtc;
        AskedUtc = now;
        if (pending == null || away < TimeSpan.FromSeconds(10)) return TimeSpan.Zero;
        if (pending.SentUtc > now - away) away = now - pending.SentUtc;
        pending.DeadlineUtc += away;
        // Whoever comes back from there begins the way anew: party H had been 300 yards before its goal, went to the trainers, and the 2,100 yards back were
        // never "nearer than ever"; given up a few hundred yards before it (main world, Dec 30, 2026, 02:37 to 02:53, FAULTS 266).
        if (away > TimeSpan.FromSeconds(60)) NearestYards = -1;
        return away;
    }
    internal DateTime AskedUtc { get; set; }

    /// <summary>The union pool: every pool quest id the group is working this cluster (the
    /// union across present members' eligible pickups, sized by §6 min-headroom — the
    /// tightest member's free quest-log slots, NOT BatchCap). Rebuilt in Forming; the
    /// cursor walks it one task at a time.</summary>
    public List<int> Pool { get; } = new();

    /// <summary>The phase the whole group is in (the §3 machine). The coordinator advances
    /// it on a live-poll gate; every member is stamped this same phase.</summary>
    public GroupPhase Phase { get; private set; } = GroupPhase.None;

    /// <summary>Cursor into the ordered worklist — which pool task (giver → accept →
    /// objective → turn-in) the group is on. "One task at a time, together" (§1). Advanced
    /// only when the current task's turn-in gate clears.</summary>
    public int Cursor { get; set; }

    /// <summary>The §3 LATCHED objective — the shared kill mob held ACROSS ticks (not
    /// re-sampled every tick, which would thrash the focus-fire target). Set when the
    /// Objective phase is entered; cleared when its completion gate clears. Stamped onto
    /// each member as GroupOrder.Objective.</summary>
    public ExecDirective LatchedObjective { get; set; } = ExecDirective.None;

    /// <summary>Memoized shared-vendor target for the current GroupVendor window (2026-07-03 hardening
    /// — the GroupVendor livelock fix). Set once when the window opens (GroupCoordinator.DriveGroup);
    /// re-read on every subsequent tick the window stays open so ZoneDataLoader.GetNearestVendor runs
    /// ONCE per errand instead of once per tick (the observed ~4Hz [VENDOR] lookup spam during the
    /// 2026-07-03 freeze). 0 = no window open / memo cleared.</summary>
    public int VendorNpcEntry { get; private set; }
    public Vec4 VendorPos { get; private set; }

    /// <summary>Cooldown after a capped (force-released) vendor window, so a member whose durability/
    /// bags haven't actually improved doesn't immediately re-open a fresh window on the very next tick
    /// — the same amnesiac-retry shape GroupCoordinator.GroupVendorWindowCapSec exists to break.
    /// Mirrors BotIdentity.TrainCooldownUntil's pattern for the analogous solo case. Null = no
    /// cooldown active.</summary>
    public DateTime? VendorWindowCooldownUntil { get; set; }

    /// <summary>The present vendor window was opened for food, drink or ammunition, and no further one for that
    /// opens before NextSupplyTripUtc, however this one ends (2026-12-27).</summary>
    public bool SupplyTrip { get; set; }
    public DateTime NextSupplyTripUtc { get; set; }

    /// <summary>Open (or re-affirm) the memoized vendor target for this window.</summary>
    public void SetVendorTarget(int npcEntry, Vec4 pos, bool repairs = true)
    {
        VendorRepairs = repairs;
        VendorNpcEntry = npcEntry;
        VendorPos = pos;
        _shopNearest = float.MaxValue;
        _shopNearerUtc = default;
        _lingersSinceUtc = null;
    }

    /// <summary>What the party came for is done, and some of us are still at the counter: half a minute for them. Five stood there at 07:59:44, one had sold a second later, and with that the stop
    /// was over; Keldvale carried 35 things to sell through eight stops at seven merchants. 31 stops of party H in a day, 35 sales (main world, Dec 30 and 31, 2026, FAULTS 328).</summary>
    internal bool Lingers(bool someAtCounter, DateTime now)
    {
        if (!someAtCounter) return false;   // cb:fold pure judgement, the caller names the outcome
        _lingersSinceUtc ??= now;
        return now - _lingersSinceUtc < TimeSpan.FromSeconds(30);
    }
    private DateTime? _lingersSinceUtc;

    /// <summary>The three minutes of a shopping stop counted from the call, not from the counter: from the hunting ground the walk alone took two and more, so five stops
    /// in one hour ended before or while the party stood there, and the same two lacked the same things (main world, Dec 30, 2026, 14:27 to 15:17, FAULTS 306). While the
    /// last of those who need something still comes nearer the stop stands, and three quarters of a minute longer for the buying; never more than a quarter of an hour.</summary>
    internal bool ShopStands(double seconds, float farthest, DateTime now)
    {
        if (farthest < _shopNearest - 8f) { _shopNearest = farthest; _shopNearerUtc = now; }   // cb:fold clock of the approach, the caller names the outcome
        return ShopStands(seconds, now);
    }
    internal bool ShopStands(double seconds, DateTime now) => seconds < ShopSeconds || seconds < ShopSecondsAtMost && now - _shopNearerUtc < TimeSpan.FromSeconds(45);
    internal const double ShopSeconds = 180, ShopSecondsAtMost = 900;
    /// <summary>Only a smith cures broken gear; at any other merchant the window is over when the bags are empty again.</summary>
    internal bool VendorRepairs { get; private set; } = true;

    /// <summary>Merchants the party set out for and did not reach. Party H set out four times in three quarters of an hour for a smith in Felwood, 1,300 yards off as the crow flies
    /// and behind the mountains, was called back half way and set out again (main world, Dec 30, 2026, 17:46 to 18:32, FAULTS 309).</summary>
    private readonly List<(Vec4 At, DateTime Until)> _shopsNotReached = new();
    internal List<Vec4> ShopsNotReached(DateTime now)
    {
        _shopsNotReached.RemoveAll(s => now >= s.Until);
        return _shopsNotReached.ConvertAll(s => s.At);
    }
    internal bool NoteShopNotReached(float farthest, DateTime now)
    {
        if (VendorNpcEntry == 0 || farthest < 40f) return false;   // cb:fold pure judgement, the caller names the outcome
        _shopsNotReached.Add((VendorPos, now.AddHours(3)));
        return true;
    }
    /// <summary>Objects emptied or not found lately, and until when nobody is sent there; when the last one was opened, and how many since then would not open.</summary>
    internal Dictionary<PartyBox, DateTime> BoxesShut { get; } = new();
    internal DateTime BoxOpenedUtc { get; set; }
    internal int BoxesRefused { get; set; }
    internal DateTime HomeTogetherNotBefore { get; set; }
    internal DateTime NextHomeAskUtc { get; set; }
    /// <summary>How many belong to the party, whether they are here at the moment or not.</summary>
    internal int Belong { get; set; }
    private float _shopNearest = float.MaxValue;
    private DateTime _shopNearerUtc;

    /// <summary>Close the window — the errand is over (need cleared) or was force-released (cap
    /// tripped). Next open re-derives the vendor fresh.</summary>
    /// <summary>Since when the party waits for its fallen at the quiet place.</summary>
    internal DateTime WaitsSinceUtc { get; set; }

    /// <summary>Who of the party found nobody left of the prey at the present place, and when.</summary>
    internal Dictionary<int, DateTime> FoundNobody { get; } = new();
    internal int FoundNobodyOf { get; set; }
    /// <summary>One of us said so a second time.</summary>
    internal DateTime FoundNobodyAgain { get; set; }

    public void ClearVendorTarget()
    {
        VendorNpcEntry = 0;
        VendorPos = default;
        SupplyTrip = false;
    }

    /// <summary>Axiom 1 (2026-07-04): the memoized GroupGrind clump point. Set when the phase is
    /// entered (from the anchor's position, or overwritten each tick from a dead member's live
    /// position in the DOOR1 corpse-defense case so a graveyard rez pulls the whole group to the
    /// member); cleared by SetPhase on any transition off GroupGrind. Memoized for the same reason
    /// as the vendor target — re-deriving it from the anchor's LIVE position every tick would
    /// change the stamped order every tick (structural equality) and re-path the whole team at
    /// tick speed.</summary>
    public Vec4 GrindPoint { get; set; }
    public bool HasGrindPoint { get; set; }

    /// <summary>Meat-grinder breaker state (2026-07-04 round 5). RecentDeaths holds the UTC of
    /// every alive->dead transition inside the rolling window; LastDeadGuids detects the
    /// transitions; LastSafePoint is the anchor's position last time the party went a full calm
    /// window whole and death-free — the proven-safe ground a retreat falls back to. When the
    /// window fills (3 deaths / 5 min), RetreatPending arms and PendingGrinderDefer asks the
    /// virtual layer to shelve the active quest (through the normal Recover machinery, so it is
    /// durable, logged, and expiring); the retreat itself starts only once the party is whole
    /// (never abandon a corpse) and holds for RetreatHoldSec of Axiom-1 grinding at the safe
    /// point. This is what breaks the flat ~80-deaths/hr loop: previously NOTHING ever decided
    /// "this camp is beating us — leave".</summary>
    public Queue<DateTime> RecentDeaths { get; } = new();
    public HashSet<int> LastDeadGuids { get; } = new();
    public DateTime LastDeathUtc { get; set; }
    public Vec4 LastSafePoint { get; set; }
    public bool HasLastSafePoint { get; set; }

    /// <summary>Calm places on the way here, a hundred yards apart, the latest last, and where members fell in the last quarter of an hour. The last calm
    /// place was where the party had stood shortly before, beside what killed it: of seven retreats on Dec 28, 2026 four led to the next deaths at
    /// the same place within four minutes (FAULTS 158).</summary>
    internal List<Vec4> CalmTrail { get; } = new();
    internal List<(DateTime Utc, Vec4 At)> Fell { get; } = new();
    /// <summary>Whose own memory of falls (BotMemory) is in <see cref="Fell"/> already.</summary>
    internal HashSet<int> FellKnownFrom { get; } = new();
    /// <summary>Who called the prey of the quest under way too strong, and when; since when somebody has been saying so.</summary>
    internal Dictionary<int, DateTime> TooStrong { get; } = new();
    internal int TooStrongQuest { get; set; }
    /// <summary>The errand nobody present holds, and since when. The one who does may only be away for a restart.</summary>
    internal (int Quest, DateTime Since) NobodyHolds { get; set; }
    internal DateTime TooStrongSince { get; set; }
    internal Vec4 RetreatTo { get; set; }
    internal Vec4? WaitAt { get; set; }
    /// <summary>Where a party without a quest hunts, and until when.</summary>
    internal (Vec4 At, DateTime Until)? HuntAt { get; set; }
    internal bool FellNear(int map, float x, float y, float yards) => Fell.Any(f => f.At.Map == map && (f.At.X - x) * (f.At.X - x) + (f.At.Y - y) * (f.At.Y - y) < yards * yards);
    private const float CalmStep = 100f, FarFromTheDead = 200f;

    private static float Yards(Vec4 a, Vec4 b) => a.Map != b.Map ? float.MaxValue : MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    internal void Calm(Vec4 at)
    {
        if (CalmTrail.Count > 0 && Yards(CalmTrail[^1], at) < CalmStep) return;   // cb:fold every calm tick
        CalmTrail.Add(at);
        if (CalmTrail.Count > 40) CalmTrail.RemoveAt(0);   // cb:fold bounded memory
    }

    /// <summary>The latest calm place far from where somebody fell, else the last safe one.</summary>
    internal Vec4 FallBackTo(DateTime now)
    {
        Fell.RemoveAll(f => now - f.Utc > BotIdentity.FallenFor);
        var lately = Fell.Where(f => (now - f.Utc).TotalMinutes <= 15).ToList();
        int k = CalmTrail.FindLastIndex(p => lately.All(f => Yards(f.At, p) >= FarFromTheDead) && (lately.Count == 0 || p.Map == lately[^1].At.Map));
        return k >= 0 ? CalmTrail[k] : LastSafePoint;
    }

    /// <summary>Where the living of a beaten party wait for the others: a calm place, else the next town, else beside one who stands far from the dead.</summary>
    internal Vec4? Refuge(DateTime now, IEnumerable<Vec4> living, Vec4? town = null)
    {
        var calm = FallBackTo(now);
        // Calm, but not beside the dead: the last safe place stands in the trail as well, and party A fell back 13 yards, into the middle of the keep that had just beaten it. It never came to the
        // town below (main world, Dec 30, 2026, 12:56, FAULTS 295).
        if (CalmTrail.Contains(calm) && !Fell.Any(f => (now - f.Utc).TotalMinutes <= 15 && Yards(f.At, calm) < FarFromTheDead)) return calm;
        if (town != null) return town;   // cb:fold named by the caller
        foreach (var p in living)
            if (Fell.Count > 0 && Fell.All(f => Yards(f.At, p) >= FarFromTheDead)) return p;
        return null;
    }
    public bool RetreatPending { get; set; }
    public DateTime? RetreatUntil { get; set; }

    /// <summary>What everybody was told last; it stands while some of them ride (FAULTS 175).</summary>
    internal GroupOrder LastOrder { get; set; }
    public bool PendingGrinderDefer { get; set; }

    /// <summary>Fix 4 (2026-07-04): the exhaust escape ladder. LastExhaustSet fingerprints the
    /// deferred-quest set at the moment each grind-lock is stamped; an identical set on the next
    /// lock increments ExhaustCycles (a changed set resets to 1). The coordinator's ladder then
    /// escalates: cycle 2 force-expires TIME defers, cycle 3 also force-expires LEVEL defers
    /// (their stamping condition — a straight-line danger read from a position the group has since
    /// left — is stale by definition), cycle 4+ widens the virtual pick's injection radius so
    /// acquisition can seed the next hub (the group's door out of a drained zone). Reset to 0 by
    /// any resolved virtual WAIT (real group progress) and by ResetForForming.</summary>
    public string LastExhaustSet { get; set; } = "";
    public int ExhaustCycles { get; set; }
    /// <summary>Normal rules: nothing left near, so quests of the next village count before the party settles down to grind.</summary>
    internal bool WideReach { get; set; }
    /// <summary>Nothing left within the wide reach either: the place on this continent with the most work for us, and until when we are on the way there.</summary>
    internal (Vec4 At, DateTime Until)? Hub { get; set; }
    /// <summary>Such places we have set out for already, and until when they are not chosen again.</summary>
    internal List<(Vec4 At, DateTime Until)> HubsTried { get; } = new();
    private readonly List<(Vec4 At, DateTime Until)> _looked = new();
    /// <summary>May we look around here for more work before a long trip? Not again at the same place for twenty minutes, two if something was found: what is not taken by then was no good.</summary>
    internal bool MayLookAround(Vec4 here, DateTime now) => !_looked.Any(l => now < l.Until && l.At.Map == here.Map && Yards(l.At, here) < 500f);
    internal void LookedAround(Vec4 here, bool found, DateTime now)
    {
        _looked.RemoveAll(l => now >= l.Until);
        _looked.Add((here, now + TimeSpan.FromMinutes(found ? 2 : 20)));
    }

    /// <summary>The group's weakest present-member level captured when the current path_unsafe
    /// grind-lock BEGAN (2026-07-03). A path_unsafe lock waits ONLY on the weakest member's level
    /// (level-based defers, requiredLevel = danger - margin), so a weakest-member level-up is exactly
    /// what clears it. DriveGroupViaVirtual drops the lock and re-derives the moment the weakest rises
    /// above this, instead of burning the full fixed window after the block has already lifted (the
    /// ~13-min waste on 2026-07-03: lock set at L5-weakest, weakest dinged L6 minutes later, but the lock
    /// ran its whole 20-min course before resuming quest 6). 0 = no lock currently captured.</summary>
    public int GrindLockWeakestLevel { get; set; }

    /// <summary>The GroupTrain cadence baseline (§4): the level all present members must
    /// reach +2 before the next group-train fires. Default 0 means "never seeded" (real levels
    /// start at 1) -- GroupCoordinator.DriveGroup lazy-seeds it to the current min present member
    /// level the FIRST time it's ever evaluated, so a fresh or freshly-squadded party's clock
    /// starts from wherever they actually are, not from zero (else everyone clearing "0 + 2" on
    /// their very first level-up would fire an immediate training round -- the same per-bot
    /// bum-rush this phase exists to prevent). After that, set to the MIN present member level
    /// the moment each round OPENS -- whether it actually sends anyone to a trainer (someone owed
    /// a visit) or just resets the clock (nobody did) -- so a mid-round level-up can't
    /// retroactively raise the bar for members already en route. The trigger is "every present
    /// member Level >= this + 2", so training is a whole-group, every-2-levels event — never a
    /// per-bot spawn reflex.</summary>
    public int TrainBaselineLevel { get; set; }

    /// <summary>The dungeon this party is visiting; while it lasts everything else waits.</summary>
    internal Data.DungeonVisit? Dungeon { get; set; }

    /// <summary>Since when somebody of the party could pay for a lesson a trainer has for them (null: nobody).</summary>
    internal DateTime? PupilsSince { get; set; }

    /// <summary>The party walks to the town where most of its pupils have a trainer (null: it does not).</summary>
    internal (Vec4 Place, DateTime Until, DateTime Last, float Nearest)? SchoolTrip { get; set; }
    internal DateTime NoSchoolBefore { get; set; }

    /// <summary>The quest some of us carry and others here could still take: the party passes its giver first (QuestId 0 = none).</summary>
    internal (int QuestId, DateTime Until) Late { get; set; }

    /// <summary>The party was torn apart and meets here (null: it is together, or nobody noticed yet).</summary>
    internal (Vec4 Place, DateTime Until)? Rejoin { get; set; }
    internal DateTime NoRejoinBefore { get; set; }
    internal DateTime RejoinAskedUtc { get; set; }
    /// <summary>The time to meet does not run while one lies dead or shops, nobody walks to the meeting then. Two at the merchant and one dead for six minutes: "not together in time", and the
    /// party set out for its trainers 950 yards apart, to be called back after five more (party H, main world, Dec 31, 2026, 15:36 to 15:47, FAULTS 343). After more than a minute the place is
    /// chosen anew.</summary>
    internal bool MeetsAnew(DateTime now)
    {
        var off = RejoinAskedUtc == default ? TimeSpan.Zero : now - RejoinAskedUtc;
        RejoinAskedUtc = now;
        if (Rejoin is not { } meeting || off.TotalSeconds <= 10) return false;   // cb:fold every tick
        bool anew = off.TotalSeconds > 60;
        Rejoin = anew ? null : (meeting.Place, meeting.Until + off);
        if (anew) RejoinTurned = OneComes = false;   // cb:fold named by the caller
        return anew;
    }
    internal bool RejoinTurned { get; set; }
    /// <summary>One of us is far away and comes to the others, who hunt on meanwhile.</summary>
    internal bool OneComes { get; set; }
    /// <summary>The road the one far away had left when its time was up last.</summary>
    internal float RejoinRoad { get; set; } = float.MaxValue;
    /// <summary>How far the farthest of us was from the meeting place when the time for it was given.</summary>
    internal float RejoinGap { get; set; }
    internal DateTime RejoinMovedUtc { get; set; }

    /// <summary>When the party last went back to a giver for whom: once an hour for each quest, whatever comes of it.</summary>
    internal Dictionary<int, DateTime> LateAsked { get; } = new();

    /// <summary>When the current Phase was entered (UTC). Drives the §2 / §3 phase TIMEOUT
    /// half of every gate (the bounded hold): the live-poll answers "are we done yet"; this
    /// bounds "how long do we wait for a straggler before the liveness escape advances us
    /// anyway". Stamped by SetPhase on every phase change.</summary>
    public DateTime PhaseSinceUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>Seconds the group has been in the current phase (the timeout clock).</summary>
    public double TimeInPhaseSec => (DateTime.UtcNow - PhaseSinceUtc).TotalSeconds;

    /// <summary>Move the whole group to a new phase, stamping the timeout clock on a change.
    /// The coordinator calls this; member GroupOrders are then re-stamped from the new phase.</summary>
    public void SetPhase(GroupPhase phase)
    {
        if (Phase != phase) { CircuitTrace.Hit(0, "plan: group phase changed, timeout clock stamped"); PhaseSinceUtc = DateTime.UtcNow; }

        // Fix 2 (2026-07-04): the latch LIVES only while the group is actually on an objective
        // (Objective, and the HoldAtAnchor transient that can interleave with it — obj_sync /
        // detour ticks). Any other phase clears it, so a turned-in quest's mob can never again
        // become the eternal idle target (the Garrick-all-night bug: set once at Objective entry,
        // previously cleared only by ResetForForming). Re-entry to Objective re-latches naturally
        // from the leg's own translation.
        if (phase != GroupPhase.Objective && phase != GroupPhase.HoldAtAnchor)
        {
            CircuitTrace.Hit(0, "plan: off-objective phase clears latched objective");
            LatchedObjective = ExecDirective.None;
        }

        // Axiom 1 / Axiom 2: the memoized clump point lives across the grind<->defend family
        // (a corpse point set while a member was dead must persist through the dead->healing
        // flip so the group keeps guarding the same spot) and dies on any transition out of it.
        if (phase != GroupPhase.GroupGrind && phase != GroupPhase.GroupDefend)
        {
            CircuitTrace.Hit(0, "plan: leaving grind/defend family clears clump point");
            GrindPoint = default;
            HasGrindPoint = false;
        }

        Phase = phase;
    }

    /// <summary>Rebuild-from-scratch on (re)Forming: drop the pool, cursor, and latched
    /// objective so the union is recomputed clean (a disband→reform or a hub change starts
    /// fresh). Keeps TrainBaselineLevel — the train cadence survives a re-form. Also clears the
    /// vendor memo (a stale NPC target shouldn't survive a reform), but NOT
    /// VendorWindowCooldownUntil — like the train cadence, the cooldown survives a re-form so a
    /// just-capped vendor errand can't immediately re-open under a fresh Forming pass.</summary>
    public void ResetForForming()
    {
        Pool.Clear();
        Cursor = 0;
        LatchedObjective = ExecDirective.None;
        GrindLockWeakestLevel = 0;
        GrindPoint = default;
        HasGrindPoint = false;
        ExhaustCycles = 0;
        LastExhaustSet = "";
        RecentDeaths.Clear();
        LastDeadGuids.Clear();
        LastDeathUtc = default;
        LastSafePoint = default;
        HasLastSafePoint = false;
        RetreatPending = false;
        RetreatUntil = null;
        PendingGrinderDefer = false;
        TooStrong.Clear();
        TooStrongQuest = 0;
        ClearVendorTarget();
        SetPhase(GroupPhase.Forming);
    }
}
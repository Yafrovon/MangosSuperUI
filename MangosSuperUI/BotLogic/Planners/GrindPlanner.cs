using MangosSuperUI.BotLogic.Core;
using MangosSuperUI.BotLogic.Data;
using MangosSuperUI.BotLogic.Tracking;

namespace MangosSuperUI.BotLogic.Planners;

// ============================================================================
// GrindPlanner — Goal.Grinding. DEAD SIMPLE (2026-06-22 rewrite).
//
// Directive: find the nearest LEVEL-APPROPRIATE mob that gives XP, kill it, rescan,
// repeat. That scan is a C++ job (SelectGrindTarget) — only C++ sees live nearby
// creatures (entry / level / type / position) at grind time. The C# safety grid holds
// cell AGGREGATES only (avg/max level + spawn count), so it cannot name a reachable mob.
// This planner therefore does ONE thing: arm an indefinite SET_TASK GRIND at the bot's
// current spot and let C++ scan → kill → rescan.
//
// REMOVED (the stranding machinery): cell/density scoring, "spot weak → relocate to a
// denser cell", FindGrindCell, the dead-cell ring, HereIsGood, the relocate state machine.
// The relocate chased AVG creature density; density climbs toward higher-level zones, so it
// dragged bots (Ocagey) westward into red zones they then couldn't path out of. Gone.
//
// A bot with no valid mobs nearby simply lands no REAL kills → IsProgressing goes false →
// the brain's no-progress breaker escalates (park → hearth home), instead of this planner
// walking it off a cliff chasing density. (Real-kill gating lives in BotExecutor: a
// critter/grey KILL logs "trash kill — not progress" and does NOT advance LastKillUtc, so
// a chicken farmer reads as no-progress here by construction.)
//
// "Armed" = ctx.Grind != null; the brain nulls it on (re)entry to re-arm here.
// ============================================================================
public sealed class GrindPlanner : IBotPlanner
{
    private const float GrindRadius = 60f;       // solo-grind radius (C++ SelectGrindTarget leash)
    private const int GuardTownParkSec = 120;    // guard-town bail: hold Idle this long instead of re-bailing at tick speed
    private const double ArmGraceSec = 45;       // grace after entry before KILL-recency applies
    private const double KillRecencySec = 120;   // a bot landing REAL kills is progressing
    private const int GrindPatrolPointId = 102;   // C++ AIBOT_POINT_GRIND_PATROL
    private const int GrindPatrolRefusalBarrenCount = 3; // three 10s-rate-limited refusals beat the 45s silent grace

    // [GRIND-RELOCATE] (FINDING_003 residual) — see the relocate block in PlanNext.
    private const float RelocateSearchRadius = 350f; // a modest walk, never a cross-zone trek
    private const float RelocateMinDist = 80f;       // beyond the 60yd grind leash — nearer is the same spot
    private const int WalkRiskCeil = 6;             // normal rules: the most a dangerous road may be above the character (the Core uses the same)
    private const int RelocatePathDangerCeil = 5;    // corridor mobs over botLevel+this → reject the route
    private const int RelocateCooldownMin = 15;      // one relocate ATTEMPT per ~lock window (009 lesson: never at tick speed)
    private static readonly TimeSpan RelocateDeadline = TimeSpan.FromMinutes(3); // 350yd at ~7yd/s + recovery slack
    // Under normal rules nobody is ported to a proven camp, so the way on foot may be longer and is tried more often.
    private const float WalkSearchRadius = 1000f;
    /// <summary>A hunting ground has at least so many creatures. With one of them 48 visits brought 4.7 kills each and 44 % none at all, with four to seven
    /// 22 visits 18.4 and 18 % (Dec 28, 2026, 16:00 to 19:27, FAULTS 153).</summary>
    private const int GroundCrowd = 4;
    private const int WalkCooldownMin = 3;

    /// <summary>Whoever still stands where it fell may set out again: after a new death at once, or when the walk begun three quarters of a minute ago was
    /// broken off. Without this it hunted on beside its body until the pause between two walks was over (FAULTS 173).</summary>
    internal static bool StillWhereItFell(DateTime died, DateTime setOut, DateTime now) => died > setOut || now - setOut > TimeSpan.FromSeconds(45);
    private static readonly TimeSpan WalkDeadline = TimeSpan.FromMinutes(6);
    private const int GrindHubJumpCooldownMin = 10;  // bound a bad camp/data landing; never continent-ping-pong
    private const int GrindHubQuestRescanParkSec = 8; // wait for cross-map STATE, then select quests at the new camp

    private readonly ILogger<GrindPlanner> _log;
    private readonly ZoneSafetyMap _safety;

    private readonly QuestGraphLoader? _quests;

    public GrindPlanner(ILogger<GrindPlanner> log, ZoneSafetyMap safety, QuestGraphLoader? quests = null)
    {
        _quests = quests;
        _log = log;
        _safety = safety;
    }

    public Goal Handles => Goal.Grinding;

    internal static readonly TimeSpan VoyageTime = TimeSpan.FromMinutes(90);
    private const int VoyageFromLevel = 10;
    private const float HarbourYards = 60f;
    private static float Yards(BotStateSnapshot s, Vec4 p) => MathF.Sqrt((s.X - p.X) * (s.X - p.X) + (s.Y - p.Y) * (s.Y - p.Y));

    /// <summary>One step of the journey over the sea. Null = there is none (any more), the hunt goes on.</summary>
    internal StepResult? Sail(BotContext ctx, BotStateSnapshot snap, DateTime now)
    {
        if (!ctx.NormalRules || ctx.Identity is not { Overseas: { } sea } id) return null;   // cb:fold nobody is under way; every arm of a journey probes
        float away = sea.To.Map == snap.MapId ? MathF.Sqrt((snap.X - sea.To.X) * (snap.X - sea.To.X) + (snap.Y - sea.To.Y) * (snap.Y - sea.To.Y)) : float.MaxValue;
        bool failed = ctx.Failure is { CommandType: "MOVE_TO" };
        int fails = sea.Fails + (failed ? 1 : 0);
        if (away < 60f || now >= sea.Until || fails >= 4 || ctx.GroupOrder.IsActive)
        {
            CircuitTrace.HitNote(ctx.Guid, "voyage: over", away < 60f ? "arrived" : "given up");
            _log.LogInformation("[VOYAGE] {Name} {End} on map {Map} @ ({X:F0},{Y:F0}), goal ({GX:F0},{GY:F0}) on map {GMap}, {Fails} failures, last {Why}", ctx.Name,
                away < 60f ? "has arrived" : "gives up", snap.MapId, snap.X, snap.Y, sea.To.X, sea.To.Y, sea.To.Map, fails, ctx.Failure?.Reason ?? "none");
            id.Overseas = null;
            id.OverseasNotBefore = now.AddHours(away < 60f ? 4 : 2);
            id.GrindLockUntil = null;               // look for quests here first
            id.ClearGrindRelocate();
            if (failed) ctx.Failure = null;
            return null;
        }
        if (failed)
        {
            CircuitTrace.HitNote(ctx.Guid, "voyage: a leg failed, once more in a moment", ctx.Failure!.Reason);
            _log.LogInformation("[VOYAGE] {Name} held up ({Why}) on map {Map} @ ({X:F0},{Y:F0}), {Fails} of 4", ctx.Name, ctx.Failure.Reason, snap.MapId, snap.X, snap.Y, fails);
            Vec4? harbour = sea.Via == null && ctx.Failure.Reason == "no_ship" && ctx.Failure.Pier is { } p && p.Map == snap.MapId && Yards(snap, p) > HarbourYards ? p : null;
            id.Overseas = sea with { Fails = fails, Via = harbour };
            if (harbour is { } h)
            {
                CircuitTrace.Hit(ctx.Guid, "voyage: to the harbour first");
                _log.LogInformation("[VOYAGE] {Name} goes to the harbour at ({X:F0},{Y:F0}) first, {D:F0} yd", ctx.Name, h.X, h.Y, Yards(snap, h));
            }
            else id.WedgeBackoffUntil = now.AddSeconds(20);
            ctx.Failure = null;
            return StepResult.Block("voyage:held-up");
        }
        ctx.Grind = null;
        if (sea.Via is { } via && snap.MapId is 0 or 1 && (via.Map != snap.MapId || Yards(snap, via) <= HarbourYards)) id.Overseas = sea = sea with { Via = null };
        if (sea.Via is { } pier)
        {
            CircuitTrace.Hit(ctx.Guid, "voyage: MOVE_TO the harbour");
            ctx.SetStep("voyage-harbour");
            return StepResult.Send(new BridgeCommand("MOVE_TO", new { mapId = pier.Map, x = pier.X, y = pier.Y, z = pier.Z }), "TASK_COMPLETE", TimeSpan.FromMinutes(20));
        }
        CircuitTrace.Hit(ctx.Guid, "voyage: MOVE_TO over the sea", sea.To.Map);
        ctx.SetStep("voyage");
        return StepResult.Send(new BridgeCommand("MOVE_TO", new { mapId = sea.To.Map, x = sea.To.X, y = sea.To.Y, z = sea.To.Z }), "TASK_COMPLETE", TimeSpan.FromMinutes(15));
    }

    /// <summary>Is it time to look for work over the sea? Alone, nothing left here that is worth the hunt.</summary>
    private bool SetsSail(BotContext ctx, BotStateSnapshot snap, float huntLevel, DateTime now)
    {
        if (!ctx.NormalRules || _quests is not { IsLoaded: true } || ctx.Identity is not { } id || id.IsGrouped || ctx.GroupOrder.IsActive || ctx.Level < VoyageFromLevel || snap.MapId is not (0 or 1)
            || huntLevel > ctx.Level - 3 || id.OverseasNotBefore is DateTime rest && now < rest) return false;   // cb:fold most of the time; setting out probes
        var team = ZoneSafetyMap.TeamFromFaction(id.Faction);
        var land = QuestPlanner.LandOverTheSea(QuestPlanner.Pickable(_quests, id), snap.MapId, ctx.Level,
            (map, x, y) => _safety.IsNearEnemyGuardCell(map, x, y, team, 400f) || id.FellHere(map, x, y, 2),
            // Work here is what the next walks can lead to, and what is not in the log already.
            q => ctx.QuestLog?.ContainsKey(q.QuestId) != true && QuestPlanner.InReach(q, snap.X, snap.Y, snap.MapId, QuestPlanner.WidestReach(ctx)), out string why);
        if (land is not { } l)
        {
            CircuitTrace.Hit(ctx.Guid, "voyage: nothing better over the sea");
            id.OverseasNotBefore = now.AddMinutes(30);
            _log.LogInformation("[VOYAGE] {Name} (level {Level}) stays on map {Map}, hunting ground of level {Hunt:F0}: {Why}", ctx.Name, ctx.Level, snap.MapId, huntLevel, why);
            return false;
        }
        CircuitTrace.Hit(ctx.Guid, "voyage: sets out", l.Quests);
        id.Overseas = (l.Place, now + VoyageTime, 0, null);
        id.ClearGrindRelocate();
        _log.LogInformation("[VOYAGE] {Name} (level {Level}) has nothing left on map {Map}, hunting ground of level {Hunt:F0}: over the sea to ({X:F0},{Y:F0}) on map {To}, {N} quests around it",
            ctx.Name, ctx.Level, snap.MapId, huntLevel, l.Place.X, l.Place.Y, l.Place.Map, l.Quests);
        return true;
    }

    public StepResult PlanNext(BotContext ctx, BotStateSnapshot snap)
    {
        if (Sail(ctx, snap, DateTime.UtcNow) is { } leg) return leg;
        // [GRIND-HUB] C++ already tells us the decisive fact after three wildcard scans:
        // GRIND_BLOCKED reason=no_target. QuestPlanner consumes that signal for objective grinds,
        // but filler Grinding historically ignored it (ctx.Failure stayed set forever) and waited
        // for the 150s/6-wedge town escape. Consume it here and jump to a PROVEN hostile-spawn camp,
        // preferring the other continent so a bad local town/zone cannot recycle the bot.
        //
        // The jump clears grind-lock and parks briefly. Once the cross-map STATE arrives,
        // GoalSelector runs normally from the new position: nearby viable quests win; only if none
        // exist does it re-arm wildcard grinding at the already-validated level-safe camp.
        // The core signal is authoritative when its scan is literally empty. It is not sufficient by
        // itself, though: a town can contain a nominally valid mob that never becomes a REAL kill
        // (unreachable/contested/bad combat pocket), so C++ never says no_target. The old 45s planner
        // stall then re-issued SET_TASK GRIND, resetting the core scan and preserving the bad pocket.
        // Treat the planner's own bounded no-real-kill verdict as the same relocation request.
        DateTime now = DateTime.UtcNow;
        bool patrolCannotLeave = ctx.Failure == null
            && ctx.Grind is { KillGoal: 0 }
            && !ctx.InCombat
            && ctx.HasRecentAutonomousMoveRefusals(
                GrindPatrolPointId,
                GrindPatrolRefusalBarrenCount,
                now);
        if (patrolCannotLeave)
        {
            CircuitTrace.Hit(ctx.Guid,
                "grind: repeated autonomous patrol refusals prove barren spot",
                ctx.AutonomousMoveRefusalStreak);
        }

        WaitFailure? empty = ctx.Failure is { CommandType: "GRIND", Reason: "no_target" } reported
            ? reported
            : patrolCannotLeave
              ? new WaitFailure
                {
                    CommandType = "GRIND",
                    Reason = "patrol_no_path",
                    Dest = ctx.Grind!.AreaCenter,
                    Utc = now
                }
            : ctx.Failure == null
              && ctx.Grind != null
              && ctx.TimeInGoalSec >= ArmGraceSec
              && (now - ctx.LastKillUtc).TotalSeconds >= KillRecencySec
                ? new WaitFailure
                {
                    CommandType = "GRIND",
                    Reason = "no_kills",
                    Dest = ctx.Grind.AreaCenter,
                    Utc = now
                }
                : null;

        if (empty != null && ctx.Identity is { } hid)
        {
            CircuitTrace.HitNote(ctx.Guid, "grind: barren verdict", empty.Reason);
            ctx.Failure = null;
            ctx.RecordDeadGrindCell(empty.Dest?.X ?? snap.X, empty.Dest?.Y ?? snap.Y);

            if (ctx.InCombat || ctx.InPlayerParty)
            {
                CircuitTrace.Hit(ctx.Guid, "grind-hub: port blocked by combat/party, parking");
                int pause = ctx.NormalRules && !ctx.InPlayerParty ? 10 : GuardTownParkSec;   // the fight passes, there is no port to wait for
                hid.WedgeBackoffUntil = DateTime.UtcNow.AddSeconds(pause);
                ctx.Grind = null;
                _log.LogInformation("[GRIND-HUB] {Name} empty grind but combat/player-party blocks port — parking {P}s",
                    ctx.Name, pause);
                return StepResult.Block("grind:hub-port-blocked");
            }

            if (ctx.NormalRules)
            {
                // A player walks on. The short grind-lock opens the relocate branch below; a quest that can be
                // worked again releases it early, as for everybody (GoalSelector).
                // The pause after a move is there so that nobody leaves before having hunted. Whoever walked here and finds nothing goes on at
                // once: they stood about for two minutes, 67 times in six hours (Dec 28, 2026, FAULTS 123).
                if (hid.GrindRelocateArrived)
                {
                    CircuitTrace.Hit(ctx.Guid, "grind: the new place is empty too, on to the next");
                    ctx.RecordDeadGrindCell(ctx.Pos.X, ctx.Pos.Y);      // Haldguard (16) went to and fro between two such places for an hour
                    hid.GrindRelocateArrived = false;
                    hid.GrindRelocateCooldownUntil = null;
                }
                bool rested = !(hid.GrindRelocateCooldownUntil is DateTime tried && now < tried);
                CircuitTrace.Hit(ctx.Guid, "grind: barren under normal rules, walking on instead of a port", rested ? 1 : 0);
                hid.WedgeBackoffUntil = now.AddSeconds(rested ? GrindHubQuestRescanParkSec : GuardTownParkSec);
                if (!(hid.GrindLockUntil is DateTime held && held > now.AddMinutes(WalkCooldownMin)))
                    hid.GrindLockUntil = now.AddMinutes(WalkCooldownMin);
                ctx.Grind = null;
                _log.LogInformation("[GRIND] {Name} finds nothing to kill here ({Reason}), walks on", ctx.Name, empty.Reason);
                return StepResult.Block("grind:walk-on");
            }

            if (hid.GrindHubJumpCooldownUntil is DateTime hcd && DateTime.UtcNow < hcd)
            {
                CircuitTrace.Hit(ctx.Guid, "grind-hub: in jump cooldown, parking");
                hid.WedgeBackoffUntil = DateTime.UtcNow.AddSeconds(GuardTownParkSec);
                ctx.Grind = null;
                _log.LogInformation("[GRIND-HUB] {Name} empty grind during hub-jump cooldown — parking {P}s",
                    ctx.Name, GuardTownParkSec);
                return StepResult.Block("grind:hub-cooldown");
            }

            int otherContinent = snap.MapId == 0 ? 1 : 0;
            var hteam = ZoneSafetyMap.TeamFromFaction(hid.Faction);
            int seed = unchecked((int)ctx.Guid + hid.GrindHubJumpRotation * 7919);
            var hub = _safety.FindGlobalGrindCell(
                ctx.Level, hteam, seed, otherContinent,
                reject: (map, x, y) =>
                    map == snap.MapId && (ctx.IsDeadGrindCell(x, y) || hid.IsPathBlacklisted(x, y)));

            if (hub is { } h)
            {
                CircuitTrace.Hit(ctx.Guid, "grind-hub: cross-continent camp jump issued");
                hid.GrindHubJumpCooldownUntil = DateTime.UtcNow.AddMinutes(GrindHubJumpCooldownMin);
                hid.GrindHubJumpRotation++;
                hid.GrindLockUntil = null;
                hid.GrindLockReleaseCooldownUntil = null;
                hid.ClearGrindRelocate();
                hid.WedgeBackoffUntil = DateTime.UtcNow.AddSeconds(GrindHubQuestRescanParkSec);
                ctx.LastProgressUtc = hid.WedgeBackoffUntil.Value;
                ctx.Grind = null;
                ctx.Quest = null;
                ctx.ClearObjective();

                _log.LogWarning(
                    "[GRIND-HUB] {Name} barren grind ({Reason}) @ map{From} ({PX:F0},{PY:F0}) — cross-continent jump to map{Map} camp ({X:F0},{Y:F0},{Z:F0}) avg L{Avg:F1} max L{Max} spawns {N}; quest rescan after {Park}s",
                    ctx.Name, empty.Reason, snap.MapId, snap.X, snap.Y, h.MapId, h.X, h.Y, h.Z,
                    h.AvgLevel, h.MaxLevel, h.SpawnCount, GrindHubQuestRescanParkSec);
                return StepResult.Fire(new BridgeCommand("SET_TASK", new
                {
                    task = "PORT_HOME",
                    home_x = h.X,
                    home_y = h.Y,
                    home_z = h.Z,
                    home_map = h.MapId
                }));
            }

            // No camp data is safer than a blind teleport. Park and let the existing wedge ladder
            // remain the fail-safe; this path is visible and bounded rather than lying as Grinding.
            CircuitTrace.Hit(ctx.Guid, "grind-hub: no camp on either continent, parking");
            hid.WedgeBackoffUntil = DateTime.UtcNow.AddSeconds(GuardTownParkSec);
            ctx.Grind = null;
            _log.LogWarning("[GRIND-HUB] {Name} no level-safe camp found on either continent — parking {P}s",
                ctx.Name, GuardTownParkSec);
            return StepResult.Block("grind:no-global-hub");
        }

        // Arm / re-arm: indefinite grind at the bot's CURRENT position. C++ SelectGrindTarget
        // does the nearest-level-appropriate-XP-mob scan and keeps rescanning; we never steer it
        // beyond "here". creature_entry=0 = "nearest valid hostile" (C++ skips critters/grey);
        // kill_count=0 = indefinite (never TASK_COMPLETEs — the KILL stream is the only feedback,
        // so there is no WAIT that could false-stall a killing bot).
        if (ctx.Grind == null)
        {
            CircuitTrace.Hit(ctx.Guid, "grind: not armed yet");
            // GUARD-TOWN BAIL (FINDING_005). Never arm a filler grind while standing in an ENEMY city-guard
            // cell: city guards social-assist + respawn, so an L18 that strayed into Menethil grinds L47
            // guards forever (100-attacker chain-pull → 1%-HP grind-lock). The C++ SelectGrindTarget
            // IsGuard() exclusion stops the bot PICKING a guard; this stops it committing to grind here at
            // all, so no SET_TASK is sent and the stall path (OnStall→ReselectGoal, then the wedge breaker's
            // park→relocate/hearth) bails it out of the town instead of pinning it on the garrison. Record
            // the cell dead so a relocate doesn't drop back onto it. Fail-open: no grid/guard data → no-op.
            if (_safety.IsLoaded &&
                _safety.IsEnemyGuardCell(snap.MapId, snap.X, snap.Y, ZoneSafetyMap.TeamFromFaction(ctx.Identity?.Faction)))
            {
                CircuitTrace.Hit(ctx.Guid, "grind: refusing enemy guard cell, parking");
                ctx.RecordDeadGrindCell(snap.X, snap.Y);
                // PARK, don't just Block: Block → OnStall → ReselectGoal re-enters Grinding next tick
                // (grind-lock / pick=0 hasn't changed), which re-bails here at tick speed — observed
                // 2026-08-08, 8 bots at ~1.5Hz for hours. Stamping the wedge backoff makes GoalSelector
                // hold Idle (its backoff check sits BEFORE the grind-lock), and we deliberately do NOT
                // future-stamp LastProgressUtc, so the real wedge breaker still accrues no-progress and
                // runs its park→dead-cell→escalation ladder on schedule.
                if (ctx.Identity is { } gid)
                {
                    CircuitTrace.Hit(ctx.Guid, "grind: guard-cell park stamped");
                    gid.WedgeBackoffUntil = DateTime.UtcNow.AddSeconds(GuardTownParkSec);
                }
                _log.LogWarning(
                    "[GRIND] {Name} refusing filler grind in enemy guard cell @ ({X:F0},{Y:F0}) map {M} — parking {P}s (FINDING_005)",
                    ctx.Name, snap.X, snap.Y, snap.MapId, GuardTownParkSec);
                return StepResult.Block("grind:guard-town");
            }

            // [GRIND-RELOCATE] (FINDING_003 residual) A grind-LOCKED bot parked where nothing is
            // killable used to idle out the whole window (417 bots observed 2026-08-16). Walk it to
            // the nearest LEVEL-SAFE cell instead. This is NOT the removed density-chaser: the old
            // relocate scored raw density and dragged bots into red zones; FindGrindCell's level
            // ceiling/band plus the rejects below (dead cells, per-bot blacklist, enemy-guard cells,
            // fleet-known no-path dests, corridor danger) are the rails it lacked. One ATTEMPT per
            // cooldown window, and every failure path falls through to today's arm-here behavior —
            // worst case is exactly the status quo.
            if (ctx.Identity is { } rid)
            {   // cb:fold identity gate, every inner arm probed
                // Who died here does not go on hunting here: Mordcaller (17), Haldbeard (16) and Lostearth (16) died three and four times at one spot
                // within ten minutes, the hunt began where they had risen (Dec 28, 2026, 21:27 to 21:44, FAULTS 167).
                bool fell = ctx.NormalRules && rid.FellHere(snap.MapId, snap.X, snap.Y, 1);
                if (rid.GrindRelocating && ctx.Failure is { CommandType: "MOVE_TO" } rf)
                {
                    CircuitTrace.HitNote(ctx.Guid, "grind-relocate: leg failed, arming in place", rf.Reason);
                    // relocate leg failed — grind here as before; this window's attempt is spent
                    if (rf.Reason is "no_path" or "empty_path")
                    {
                        CircuitTrace.Hit(ctx.Guid, "grind-relocate: failed dest recorded dead");
                        // [FINDING_020] an isolated START says nothing about the dest — keep it per-bot only
                        if (!rf.StartIsolated)
                        {
                            CircuitTrace.Hit(ctx.Guid, "grind-relocate: fleet-wide no-path dest recorded");
                            _safety.RecordNoPathDest(snap.MapId, rid.GrindRelocateX, rid.GrindRelocateY);
                        }
                        ctx.RecordDeadGrindCell(rid.GrindRelocateX, rid.GrindRelocateY);
                    }
                    // No way from here: the same ground was chosen again every three minutes, six times (Xanstrider, Dec 28, 2026, 16:29 to 16:45).
                    if (rf.Reason == "no_way" || fell) ctx.RecordDeadGrindCell(rid.GrindRelocateX, rid.GrindRelocateY);
                    if (ctx.NormalRules && rf.Reason == "path_unsafe") ctx.OnlyDeadlyWaysUtc = DateTime.UtcNow;
                    bool refused = ctx.NormalRules && rf.Reason is "too_strong" or "no_way" or "path_unsafe" or "no_path" && !rf.StartIsolated;
                    if (refused) ctx.RecordRefusedGround(rid.GrindRelocateX, rid.GrindRelocateY, now);   // cb:fold the branch below names it
                    rid.ClearGrindRelocate();
                    ctx.Failure = null;
                    if (fell)
                    {
                        CircuitTrace.Hit(ctx.Guid, "grind-relocate: died here, another place instead of this one");
                        rid.GrindRelocateCooldownUntil = null;
                        _log.LogInformation("[GRIND] {Name} relocate leg failed ({Reason}), died here - looks for another place", ctx.Name, rf.Reason);
                        return StepResult.Wait();
                    }
                    if (refused && (now - ctx.LastKillUtc).TotalSeconds > KillRecencySec && ctx.MayAskForAnother(now))
                    {
                        CircuitTrace.HitNote(ctx.Guid, "grind-relocate: refused, and nothing to hunt here, the next place at once", rf.Reason);
                        rid.GrindRelocateCooldownUntil = null;
                        _log.LogInformation("[GRIND] {Name} relocate leg failed ({Reason}), nothing to hunt here - looks for another place", ctx.Name, rf.Reason);
                        return StepResult.Wait();
                    }
                    _log.LogInformation("[GRIND] {Name} relocate leg failed ({Reason}) — arming grind in place",
                        ctx.Name, rf.Reason);
                }
                else if (rid.GrindRelocating)
                {
                    CircuitTrace.Hit(ctx.Guid, "grind-relocate: leg in flight, checking arrival");
                    float rdx = snap.X - rid.GrindRelocateX, rdy = snap.Y - rid.GrindRelocateY;
                    if (rdx * rdx + rdy * rdy <= 20f * 20f)
                    {
                        CircuitTrace.Hit(ctx.Guid, "grind-relocate: arrived, arming at new spot");
                        rid.ClearGrindRelocate();   // arrived — fall through, arm at the NEW spot
                        rid.GrindRelocateArrived = true;
                        _log.LogInformation("[GRIND] {Name} relocate arrived @ ({X:F0},{Y:F0}) — arming grind",
                            ctx.Name, snap.X, snap.Y);
                    }
                    else
                    {
                        CircuitTrace.Hit(ctx.Guid, "grind-relocate: still walking the leg");
                        return StepResult.Wait();   // C++ is still walking the relocate leg
                    }
                }
                else if ((fell || rid.GrindLockUntil is DateTime rgl && DateTime.UtcNow < rgl
                    && (DateTime.UtcNow - ctx.LastKillUtc).TotalSeconds > KillRecencySec)
                    && !(rid.GrindRelocateCooldownUntil is DateTime rcd && DateTime.UtcNow < rcd && !(fell && StillWhereItFell(ctx.Identity.LastDeathTime, rcd.AddMinutes(-WalkCooldownMin), DateTime.UtcNow)))
                    && _safety.IsLoaded)
                {
                    CircuitTrace.Hit(ctx.Guid, "grind-relocate: attempt window opened");
                    rid.GrindRelocateCooldownUntil = DateTime.UtcNow.AddMinutes(ctx.NormalRules ? WalkCooldownMin : RelocateCooldownMin);
                    rid.GrindRelocateArrived = false;
                    var rteam = ZoneSafetyMap.TeamFromFaction(rid.Faction);
                    // Alone: one level above on the average and two at most to begin with. Ground of 17 with some of 19 killed Vorthorn (15) three times,
                    // Berenmane (15) and Haldguard (16) on the day it was "fitting" (Dec 28, 2026, FAULTS 145).
                    int easier = rid.EasierBy() + (ctx.NormalRules ? 1 : 0);
                    var cell = _safety.FindGrindCell(
                        snap.MapId, snap.X, snap.Y, ctx.Level, ctx.NormalRules ? WalkSearchRadius : RelocateSearchRadius, rteam,
                        highOffset: 2 - easier, dangerCeil: 3 - easier, minSpawn: ctx.NormalRules ? GroundCrowd : 1, onLand: ctx.NormalRules,
                        reject: (wx, wy) =>
                            ctx.IsDeadGrindCell(wx, wy)
                            || ctx.IsRefusedGround(wx, wy, now)
                            || rid.IsPathBlacklisted(wx, wy)
                            || rid.FellHere(snap.MapId, wx, wy, 1)
                            || _safety.IsEnemyGuardCell(snap.MapId, wx, wy, rteam)
                            || _safety.IsNoPathDest(snap.MapId, wx, wy)
                            || _safety.GetMaxCreatureLevelOnPath(snap.MapId, snap.X, snap.Y, wx, wy, rteam)
                                > ctx.Level + RelocatePathDangerCeil);
                    // Nobody is ported home under normal rules. Whoever stands where everything is far above them, every
                    // way out leading past it, must still leave: the nearest fitting ground, at the risk of the road.
                    bool risky = ctx.NormalRules && !(cell is { } near && near.DistYards >= RelocateMinDist);
                    if (risky)
                    {
                        CircuitTrace.Hit(ctx.Guid, "grind-relocate: no quiet way out, taking the risky one");
                        // And if everything within a thousand yards is far too easy: further, up to a land away. Berenmane (15) stood 47 minutes among
                        // the wolves of Mulgore without a single kill (Dec 28, 2026, 17:37 to 18:24, FAULTS 150).
                        foreach (var (radius, crowd) in new[] { (WalkSearchRadius, GroundCrowd), (2.5f * WalkSearchRadius, GroundCrowd), (WalkSearchRadius, 1),
                                                                (5f * WalkSearchRadius, GroundCrowd), (5f * WalkSearchRadius, 1) })
                            if (!(cell is { } far && far.DistYards >= RelocateMinDist)) cell = _safety.FindGrindCell(
                            snap.MapId, snap.X, snap.Y, ctx.Level, radius, rteam,
                            highOffset: 2 - easier, dangerCeil: 3 - easier, minSpawn: crowd, onLand: true,
                            reject: (wx, wy) =>
                                ctx.IsDeadGrindCell(wx, wy)
                                || ctx.IsRefusedGround(wx, wy, now)
                                || rid.IsPathBlacklisted(wx, wy)
                                || rid.FellHere(snap.MapId, wx, wy, 1)
                                || _safety.IsEnemyGuardCell(snap.MapId, wx, wy, rteam)
                                || _safety.IsNoPathDest(snap.MapId, wx, wy)
                                // Seven levels above is no risk any more, it is the end (level 18 against 4, Dec 27).
                                || _safety.GetMaxCreatureLevelOnPath(snap.MapId, snap.X, snap.Y, wx, wy, rteam) > ctx.Level + WalkRiskCeil
                                || (wx - snap.X) * (wx - snap.X) + (wy - snap.Y) * (wy - snap.Y) < RelocateMinDist * RelocateMinDist);
                    }
                    if (SetsSail(ctx, snap, cell is { } best && best.DistYards >= RelocateMinDist ? best.AvgLevel : 0f, now) && Sail(ctx, snap, now) is { } first) return first;
                    if (cell is { } c && c.DistYards >= RelocateMinDist)
                    {
                        CircuitTrace.Hit(ctx.Guid, "grind-relocate: safe cell found, MOVE_TO issued", c.DistYards);
                        rid.GrindRelocating = true;
                        rid.GrindRelocateMoveIssued = true;
                        rid.GrindRelocateX = c.X;
                        rid.GrindRelocateY = c.Y;
                        rid.GrindRelocateZ = ctx.NormalRules ? c.Z : snap.Z;   // a thousand yards on, the own height says nothing
                        ctx.SetStep("grind-relocate");
                        _log.LogInformation(
                            "[GRIND] {Name} barren grind-lock — relocating {D:F0}yd to cell ({X:F0},{Y:F0}) avg L{Avg:F0} max L{Max} spawns {N}",
                            ctx.Name, c.DistYards, c.X, c.Y, c.AvgLevel, c.MaxLevel, c.SpawnCount);
                        return StepResult.Send(
                            new BridgeCommand("MOVE_TO", new { mapId = snap.MapId, x = c.X, y = c.Y, z = rid.GrindRelocateZ, risky = risky ? 1 : 0 }),
                            "TASK_COMPLETE", !ctx.NormalRules ? RelocateDeadline : TimeSpan.FromSeconds(Math.Max(WalkDeadline.TotalSeconds, c.DistYards / 3.0)));
                    }
                    // no viable safe cell in range — grind here exactly as before (attempt spent)
                    if (ctx.NormalRules) ctx.OnlyDeadlyWaysUtc = DateTime.UtcNow;
                }
            }

            // Fallback grind is the re-evaluated FILLER, not a strategic commitment — so it carries no
            // held objective (the GoalSelector re-picks the moment a quest/group order appears, exactly
            // as today). Clear any stale held objective (e.g. a coordinator order left on a just-ungrouped
            // bot) so the reconcile (Held-Objective build §3) has nothing to defend here. (Held-Objective
            // anchor is inert until the Session-3 echo lands; this keeps it clean regardless.)
            ctx.ClearObjective();

            ctx.Grind = new GrindScratch
            {
                CreatureEntry = 0,
                AreaCenter = new Vec4(snap.X, snap.Y, snap.Z, snap.MapId),
                Radius = GrindRadius,
                KillGoal = 0,
                KillCount = 0
            };
            ctx.SetStep("grind");
            CircuitTrace.Hit(ctx.Guid, "grind: armed SET_TASK GRIND here");

            // Wire shape ported 1:1 from CombatDomain.BuildGrind (snake_case keys the C++
            // BridgeHandleSetTask parses; radius<10→40 clamp doesn't bite at 60).
            var cmd = new BridgeCommand("SET_TASK", new
            {
                task = "GRIND",
                x = snap.X,
                y = snap.Y,
                z = snap.Z,
                radius = GrindRadius,
                creature_entry = 0,
                kill_count = 0
            });
            return StepResult.Fire(cmd);   // no-WAIT — KILL stream is the only feedback
        }

        // Already armed; C++ owns the scan + kills. Nothing to issue.
        return StepResult.Wait();
    }

    public bool IsProgressing(BotContext ctx, BotStateSnapshot snap)
    {
        // A relocate walk IS progress (per the BotIdentity design note): the Send deadline
        // bounds it, and the goal-change / wedge clears abort it — no unbounded pass.
        if (ctx.Identity is { GrindRelocating: true }) { CircuitTrace.Hit(ctx.Guid, "grind: progressing (relocate walk)"); return true; }

        // Once armed, PlanNext owns the no-real-kill verdict and converts it into the same hub jump as
        // GRIND_BLOCKED. Returning false here used to route through OnStall -> EnterGoal(Idle), which
        // cancelled and re-issued the C++ patrol every ~45s before its negative feedback could help.
        // Keep the patrol intact; PlanNext still runs every tick because grind carries no Pending WAIT.
        if (ctx.Grind != null) { CircuitTrace.Hit(ctx.Guid, "grind: progressing (armed, C++ owns scan)"); return true; }

        return ctx.TimeInGoalSec < ArmGraceSec
            || (DateTime.UtcNow - ctx.LastKillUtc).TotalSeconds < KillRecencySec;
    }

    public StallAction OnStall(BotContext ctx)
        => StallAction.Of(StallActionKind.ReselectGoal, "grind:no_kills");
}

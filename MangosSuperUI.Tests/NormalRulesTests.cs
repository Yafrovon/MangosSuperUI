using System.Reflection;
using System.Text.Json;
using MangosSuperUI.BotLogic.Brain;
using MangosSuperUI.BotLogic.Core;
using MangosSuperUI.BotLogic.Data;
using MangosSuperUI.BotLogic.Planners;
using MangosSuperUI.Models;
using MangosSuperUI.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MangosSuperUI.Tests;

/// <summary>
/// The contract with the Core of 2026-12-27: a character whose STATE says normal_rules = 1 is never revived, ported or
/// set down by command. With 0, or without the field, everything stays as it was.
/// </summary>
public sealed class NormalRulesTests
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private static ConnectionFactory NoDb() => new(new ConfigurationBuilder().Build());
    private static BotExecutor Executor() => new(new BotBridgeService(NullLogger<BotBridgeService>.Instance, hub: null!),
        new ZoneSafetyMap(NoDb(), NullLogger<ZoneSafetyMap>.Instance), NullLogger<BotExecutor>.Instance);
    private static BotBrain Brain() => new(Executor(), null!, null!, [], NullLogger<BotBrain>.Instance);
    private static MaintenancePlanner Maintenance(ZoneDataLoader? zones = null) =>
        new(zones ?? Zones(), NullLogger<MaintenancePlanner>.Instance);

    private static BotContext Bot(int normalRules, int guid = 7, int level = 10)
    {
        var ctx = new BotContext { Guid = guid, Name = "Test", Identity = new BotIdentity { Guid = guid, Name = "Test", Race = 1, ClassId = 1, Level = level, Faction = "Alliance" } };
        Sense(ctx, normalRules, level: level);
        return ctx;
    }

    private static void Sense(BotContext ctx, int normalRules, bool dead = false, int level = 10, float x = 0, float y = 0, int supplies = 0,
        uint copper = 1000, string? home = null, int map = 0, float hp = 1) =>
        ctx.Sense(new BotStateSnapshot
        {
            BridgeSessionId = 5, Level = level, MapId = map, X = x, Y = y, IsDead = dead, Health = (int)(100 * hp), MaxHealth = 100,
            NormalRules = normalRules == 1, SupplyNeed = supplies, Copper = copper, Home = home, StateUtc = DateTime.UtcNow
        });

    private static ZoneDataLoader Zones(params (NpcLocation Shop, ZoneDataLoader.Provision[] Stock)[] shops)
    {
        var zones = new ZoneDataLoader(NoDb(), NullLogger<ZoneDataLoader>.Instance);
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var byMap = (Dictionary<int, List<NpcLocation>>)typeof(ZoneDataLoader).GetField("_vendorsByMap", hidden)!.GetValue(zones)!;
        foreach (var map in shops.GroupBy(s => s.Shop.MapId)) byMap[map.Key] = map.Select(s => s.Shop).ToList();
        typeof(ZoneDataLoader).GetField("_stock", hidden)!.SetValue(zones, shops.SelectMany(s => s.Stock).ToLookup(p => p.Seller));
        return zones;
    }
    private static (NpcLocation, ZoneDataLoader.Provision[]) Shop(int entry, float x, int needs, long price = 25, int minLevel = 1, int hostile = 0, bool smith = false) =>
        (new NpcLocation { NpcEntry = entry, NpcName = $"shop {entry}", X = x, HostileMask = hostile, CanRepair = smith },
            Enumerable.Range(0, 6).Select(b => 1 << b).Where(b => (needs & b) != 0)
                .Select(b => new ZoneDataLoader.Provision { Seller = entry, Need = b, Price = price, MinLevel = minLevel }).ToArray());

    private static BridgeCommand? Sent(StepResult step) => step switch
    {
        StepResult.Issue i => i.Command, StepResult.Dispatch d => d.Command, _ => null
    };

    // ── the wire ──

    [Theory]
    [InlineData("""{"guid":7,"normal_rules":1,"supplyNeed":3,"home":"0,10.5,-20.25,1"}""", true, 3, true)]
    [InlineData("""{"guid":7,"normal_rules":0,"supplyNeed":17}""", false, 1, null)]   // 16 is not known here
    [InlineData("""{"guid":7}""", false, 0, null)]                                      // the present Core
    public async Task StateReachesTheContext(string state, bool normal, int supplies, bool? stone)
    {
        var bridge = new BotBridgeService(NullLogger<BotBridgeService>.Instance, hub: null!);
        var conn = new BotConnection { Guid = 7, SessionId = 5, State = new BotState { Guid = 7 } };
        bridge.Connections[7] = conn;
        using var json = JsonDocument.Parse(state);
        await (Task)typeof(BotBridgeService).GetMethod("HandleStateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(bridge, [json.RootElement, conn])!;
        var ctx = new BotContext { Guid = 7 };
        ctx.Sense(BotStateSnapshot.FromBridgeState(bridge.BotStates[7]));
        Assert.Equal(normal, ctx.NormalRules);
        Assert.Equal(supplies, ctx.SupplyNeed);
        Assert.Equal(stone, ctx.StoneReady);
        if (stone != null) Assert.Equal((0, 10.5f, -20.25f), ctx.Inn);
    }

    [Theory]
    [InlineData("RESURRECT", null, true)]
    [InlineData("TELEPORT_TO", null, true)]
    [InlineData("RESET_COMBAT_STUCK", null, true)]
    [InlineData("SET_TASK", "PORT_HOME", true)]
    [InlineData("SET_TASK", "HEARTH", false)]
    [InlineData("SET_TASK", "GRIND", false)]
    [InlineData("MOVE_TO", null, false)]
    public async Task TheLastGateRefusesEveryCheat(string type, string? task, bool cheat)
    {
        var cmd = task == null ? new BridgeCommand(type) : new BridgeCommand(type, new { task });
        Assert.Equal(cheat, BotExecutor.BreaksNormalRules(true, cmd));
        Assert.False(BotExecutor.BreaksNormalRules(false, cmd));

        var ctx = Bot(1);
        await Executor().IssueAsync(ctx, cmd, "RESPAWN", TimeSpan.FromSeconds(5));
        Assert.Equal(cheat, ctx.Failure?.Reason == "normal_rules");
        ctx = Bot(0);
        await Executor().IssueAsync(ctx, cmd, "RESPAWN", TimeSpan.FromSeconds(5));
        Assert.NotEqual("normal_rules", ctx.Failure?.Reason);
    }

    // ── dead ──

    [Fact]
    public void Dead_NormalRulesHoldsUntilAliveAndThenHeals()
    {
        var planner = Maintenance();
        var ctx = Bot(1);
        ctx.SetGoal(Goal.Maintenance, "start");
        Sense(ctx, 1, dead: true);
        // However often it died before and however long it takes: nothing is ever sent.
        for (int i = 0; i < 6; i++) ctx.Identity!.RecordRecentDeathAndCount(600);
        for (int i = 0; i < 5; i++)
        {
            ctx.Failure = i == 3 ? new WaitFailure { CommandType = "RESURRECT", Reason = "deadline" } : null;
            Assert.IsType<StepResult.Continue>(planner.PlanNext(ctx, new BotStateSnapshot()));
            Assert.Equal("corpse_run", ctx.Step);
            ctx.Maintenance!.DeadSinceUtc = Now.AddHours(-1);
            ctx.Maintenance.RezAtUtc = Now.AddHours(-1);
        }
        Sense(ctx, 1, hp: .5f);
        var heal = Sent(planner.PlanNext(ctx, new BotStateSnapshot()));
        Assert.Equal("IDLE", heal!.Payload["task"]);
        // It dies again: a new death, held the same way.
        Sense(ctx, 1, dead: true);
        Assert.IsType<StepResult.Continue>(planner.PlanNext(ctx, new BotStateSnapshot()));
        Assert.False(ctx.Maintenance!.Rezzed);
        Assert.Equal("corpse_run", ctx.Step);
    }

    [Fact]
    public void Dead_OldRulesStillSendResurrect()
    {
        var planner = Maintenance();
        var ctx = Bot(0);
        ctx.SetGoal(Goal.Maintenance, "start");
        Sense(ctx, 0, dead: true);
        Assert.IsType<StepResult.Continue>(planner.PlanNext(ctx, new BotStateSnapshot()));
        Assert.Equal("rez_wait", ctx.Step);
        ctx.Maintenance!.RezAtUtc = Now.AddSeconds(-1);
        var rez = Assert.IsType<StepResult.Issue>(planner.PlanNext(ctx, new BotStateSnapshot()));
        Assert.Equal("RESURRECT", rez.Command.Type);
        Assert.Equal("RESPAWN", rez.ExpectedEvent);
        Assert.Empty(rez.Command.Payload);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public void Graveyard_OnlyTheOldRulesPortThere(int normalRules)
    {
        var planner = Maintenance();
        var ctx = Bot(normalRules);
        ctx.SetGoal(Goal.Maintenance, "start");
        for (int i = 0; i < 3; i++) ctx.Identity!.RecordRecentDeathAndCount(600);
        Sense(ctx, normalRules, dead: true);
        planner.PlanNext(ctx, new BotStateSnapshot());
        var next = Sent(planner.PlanNext(ctx, new BotStateSnapshot()));
        if (normalRules == 1) { Assert.Null(next); return; }
        Assert.Equal("RESURRECT", next!.Type);
        Assert.Equal(1, next.Payload["at_graveyard"]);
    }

    [Theory]
    [InlineData("phase=release", true)]
    [InlineData("phase=walk|yards=310", true)]
    [InlineData("phase=alternate", true)]
    [InlineData("phase=cover|x=1", true)]
    [InlineData("phase=await_partner", true)]
    [InlineData("phase=await_rez", false)]
    [InlineData("phase=accept", false)]
    [InlineData("phase=reclaimed", false)]
    [InlineData("phase=something_new", false)]
    public void CorpseRunPhases(string data, bool running)
    {
        var ctx = Bot(1);
        ctx.ObserveCorpseRun(new BotEvent { EventType = "DEATH", Data = "x=100.0|y=50.0|z=3.0|map=0|attackers=2|normal=1" });
        Sense(ctx, 1, dead: true, x: 900);
        ctx.ObserveCorpseRun(new BotEvent { EventType = "CORPSE_RUN", Data = data });
        Assert.Equal(running, ctx.RunningToCorpse);
        Assert.Equal(new Vec4(100, 50, 3, 0), ctx.FallenAt);
        ctx.ObserveCorpseRun(new BotEvent { EventType = "RESPAWN" });
        Assert.False(ctx.RunningToCorpse);
        Assert.Null(ctx.ObservedBody);
    }

    [Fact]
    public void ThePartyGuardsTheBodyAndNotTheGhost()
    {
        var up = Bot(1, guid: 1);
        var fallen = Bot(1);
        fallen.ObserveCorpseRun(new BotEvent { EventType = "DEATH", Data = "x=100.0|y=50.0|z=3.0|map=0|normal=1" });
        Sense(fallen, 1, dead: true, x: 900);
        fallen.ObserveCorpseRun(new BotEvent { EventType = "CORPSE_RUN", Data = "phase=walk" });
        GroupOrder Order() => GroupCoordinator.DriveGroup(new GroupPlan(), [up, fallen], 1, null!, null!, null!, null!, null!);
        Assert.Equal(GroupPhase.GroupDefend, Order().Phase);
        Assert.Equal(100, Order().TargetPos.X);
        // Up again at the graveyard: the body is nobody's concern any more.
        fallen.ObserveCorpseRun(new BotEvent { EventType = "CORPSE_RUN", Data = "phase=healer_instead|reason=no_path" });
        Assert.Equal(900, Order().TargetPos.X);
        // The present Core reports where somebody fell as well. There the member's own position counts, as before.
        fallen.ObserveCorpseRun(new BotEvent { EventType = "DEATH", Data = "x=100.0|y=50.0|z=3.0|map=0|attackers=1" });
        Sense(fallen, 0, dead: true, x: 900);
        Assert.Equal(900, Order().TargetPos.X);
    }

    // ── stranded ──

    private static BotContext Sealed(int normalRules)
    {
        var ctx = Bot(normalRules);
        ctx.Identity!.IslandStreak = 3;
        ctx.Identity.IslandStreakSinceUtc = Now.AddMinutes(-2);
        ctx.IsolatedStart = (5, 0, ctx.Pos, Now.AddSeconds(-20));
        return ctx;
    }

    [Fact]
    public async Task Stranded_NormalRulesUsesTheOwnStoneOnce()
    {
        var brain = Brain();
        var ctx = Sealed(1);
        Assert.False(await brain.TryEscapeIslandAsync(ctx));
        Assert.True(await brain.TryOwnStoneAsync(ctx));
        Assert.NotNull(ctx.HearthRequestedUtc);
        var asked = ctx.HearthRequestedUtc;
        Assert.True(await brain.TryOwnStoneAsync(ctx));   // stands still for the cast
        Assert.Equal(asked, ctx.HearthRequestedUtc);
        ctx.ObserveHearth("phase=failed|reason=cast", DateTime.UtcNow);
        Assert.False(await brain.TryOwnStoneAsync(ctx));   // released, and not asked again
        Assert.False(BotBrain.MayHearth(ctx, Now.AddMinutes(10)));
        Assert.True(BotBrain.MayHearth(ctx, Now.AddMinutes(20)));
    }

    [Fact]
    public async Task Stranded_OldRulesKeepThePort()
    {
        var brain = Brain();
        var ctx = Sealed(0);
        Assert.False(await brain.TryOwnStoneAsync(ctx));
        Assert.Null(ctx.HearthRequestedUtc);
        Assert.True(await brain.TryEscapeIslandAsync(ctx));
        Assert.NotNull(ctx.Identity!.IslandEscapeCooldownUntil);
    }

    [Fact]
    public void AStoneNeedsLastingProofAndAReadyStone()
    {
        Assert.True(BotBrain.ShouldHearth(Sealed(1), Now));
        var m = Sealed(1); m.Identity!.IslandStreakSinceUtc = Now.AddSeconds(-30); Assert.False(BotBrain.ShouldHearth(m, Now));
        m = Sealed(1); m.Identity!.IslandStreak = 2; Assert.False(BotBrain.ShouldHearth(m, Now));
        m = Sealed(1); m.Pos = new Vec3(30, 0, 0); Assert.False(BotBrain.ShouldHearth(m, Now));
        m = Sealed(1); m.ReadHome("0,500,0,0"); Assert.False(BotBrain.ShouldHearth(m, Now));
        m = Sealed(1); m.ReadHome("0,500,0,1"); Assert.True(BotBrain.ShouldHearth(m, Now));
        m = Sealed(1); m.InCombat = true; Assert.False(BotBrain.ShouldHearth(m, Now));
        m = Sealed(1); m.Dead = true; Assert.False(BotBrain.ShouldHearth(m, Now));
        m = Sealed(1); m.InPlayerParty = true; Assert.False(BotBrain.ShouldHearth(m, Now));
    }

    [Theory]
    [InlineData("phase=begun", true, false)]
    [InlineData("phase=waiting|reason=moving", true, false)]
    [InlineData("phase=done", false, false)]
    [InlineData("phase=failed|reason=interrupted", false, true)]
    [InlineData("phase=refused|reason=state", false, true)]
    public void HearthReports(string data, bool still, bool blocked)
    {
        var ctx = Bot(1);
        ctx.HearthRequestedUtc = Now.AddSeconds(-2);
        ctx.HoldStillUntil = Now.AddSeconds(5);
        ctx.ObserveHearth(data, Now);
        Assert.Equal(still, BotBrain.CastingHomeward(ctx, Now.AddSeconds(1)));
        Assert.Equal(blocked, ctx.HearthBlockedUntil > Now);
    }

    [Fact]
    public void NoWayFromTheGraveyardLeadsToTheInn()
    {
        var ctx = Bot(1);
        Sense(ctx, 1, dead: true, x: 900);
        ctx.ObserveCorpseRun(new BotEvent { EventType = "CORPSE_RUN", Data = "phase=no_path" });
        Assert.False(BotBrain.HearthsFromGrave(ctx, DateTime.UtcNow));   // first one has to be alive
        Sense(ctx, 1, x: 900);
        Assert.False(BotBrain.HearthsFromGrave(ctx, DateTime.UtcNow));   // and to have found no way itself
        ctx.NoWayUtc = DateTime.UtcNow;
        Assert.True(BotBrain.HearthsFromGrave(ctx, DateTime.UtcNow));
        Sense(ctx, 1, x: 2000);
        Assert.False(BotBrain.HearthsFromGrave(ctx, DateTime.UtcNow));
        Sense(ctx, 0, x: 900);
        Assert.False(BotBrain.HearthsFromGrave(ctx, DateTime.UtcNow));
        // The ghost got to its body on another way: no reason for the stone.
        Sense(ctx, 1, dead: true, x: 900);
        ctx.ObserveCorpseRun(new BotEvent { EventType = "CORPSE_RUN", Data = "phase=no_path" });
        ctx.ObserveCorpseRun(new BotEvent { EventType = "CORPSE_RUN", Data = "phase=reclaimed" });
        Sense(ctx, 1, x: 700);
        Assert.False(BotBrain.HearthsFromGrave(ctx, DateTime.UtcNow));
    }

    [Theory]
    [InlineData(1, "NormalRules")]
    [InlineData(0, "WedgeStreakBelowCap")]
    public void NobodyIsTakenOutOfAFightByCommand(int normalRules, string expected)
    {
        var ctx = Bot(normalRules);
        Assert.Equal(expected, BotBrain.ClassifyCombatStillResetGate(ctx, ctx.Identity!, Now).ToString());
    }

    [Theory]
    [InlineData(1, "grind:walk-on")]
    [InlineData(0, "grind:no-global-hub")]
    public void Barren_NormalRulesWalkOnInsteadOfAPort(int normalRules, string expected)
    {
        var planner = new GrindPlanner(NullLogger<GrindPlanner>.Instance, new ZoneSafetyMap(NoDb(), NullLogger<ZoneSafetyMap>.Instance));
        var ctx = Bot(normalRules);
        ctx.SetGoal(Goal.Grinding, "start");
        ctx.Grind = new GrindScratch();
        ctx.Failure = new WaitFailure { CommandType = "GRIND", Reason = "no_target", Utc = Now };
        var step = Assert.IsType<StepResult.Blocked>(planner.PlanNext(ctx, new BotStateSnapshot()));
        Assert.Equal(expected, step.Reason);
        Assert.Null(ctx.Grind);
        Assert.Equal(normalRules == 1, ctx.Identity!.GrindLockUntil > DateTime.UtcNow);   // opens the walk to the next camp
        Assert.True(ctx.Identity.WedgeBackoffUntil > DateTime.UtcNow);
    }

    [Fact]
    public void WhoeverComesWeakFromTheSpiritHealer_WaitsForItsEnd()
    {
        var planner = Maintenance();
        var ctx = Bot(1, level: 13);
        ctx.SetGoal(Goal.Maintenance, "dead");
        ctx.Maintenance = new MaintenanceScratch { RezSent = true, IdleFired = true, HealSinceUtc = DateTime.UtcNow.AddMinutes(-10) };
        void Now(int weak) => ctx.Sense(new BotStateSnapshot { BridgeSessionId = 5, Level = 13, Health = 100, MaxHealth = 100, NormalRules = true, Weak = weak, StateUtc = DateTime.UtcNow });
        Now(170);
        ctx.LastProgressUtc = DateTime.UtcNow.AddMinutes(-3);
        Assert.IsType<StepResult.Continue>(planner.PlanNext(ctx, new BotStateSnapshot()));
        Assert.Equal(("weak", false), (ctx.Step, ctx.Maintenance!.HealDone));            // full health is not enough, nor is a long time
        Assert.True(ctx.TimeSinceProgressSec < 5);                                       // no emergency brake
        Now(0);
        planner.PlanNext(ctx, new BotStateSnapshot());
        Assert.True(ctx.Maintenance.HealDone);
    }

    [Theory]
    [InlineData(true, 20)]          // walked here, empty too: on at once
    [InlineData(false, 200)]        // no other ground was found: the pause stays
    public void AnEmptyPlaceAfterAWalk_IsLeftAtOnce(bool walkedHere, int within)
    {
        var planner = new GrindPlanner(NullLogger<GrindPlanner>.Instance, new ZoneSafetyMap(NoDb(), NullLogger<ZoneSafetyMap>.Instance));
        var ctx = Bot(1);
        ctx.SetGoal(Goal.Grinding, "start");
        ctx.Grind = new GrindScratch();
        ctx.Identity!.GrindRelocateCooldownUntil = DateTime.UtcNow.AddMinutes(3);
        ctx.Identity.GrindRelocateArrived = walkedHere;
        ctx.Failure = new WaitFailure { CommandType = "GRIND", Reason = "no_target", Utc = Now };
        Assert.Equal("grind:walk-on", Assert.IsType<StepResult.Blocked>(planner.PlanNext(ctx, new BotStateSnapshot())).Reason);
        double pause = (ctx.Identity.WedgeBackoffUntil!.Value - DateTime.UtcNow).TotalSeconds;
        Assert.InRange(pause, within == 20 ? 1 : 60, within);
        Assert.Equal(walkedHere, ctx.Identity.GrindRelocateCooldownUntil == null);
        Assert.False(ctx.Identity.GrindRelocateArrived);        // once for each walk
    }

    // ── an NPC no road leads to ──

    [Theory]
    [InlineData(1, true, TeleportAssist.TpDecision.Retry)]
    [InlineData(2, true, TeleportAssist.TpDecision.GiveUp)]
    [InlineData(1, false, TeleportAssist.TpDecision.Retry)]
    [InlineData(2, false, TeleportAssist.TpDecision.Teleport)]
    public void NobodyIsCarriedTheLastYards(int failures, bool normalRules, TeleportAssist.TpDecision expected)
        => Assert.Equal(expected, TeleportAssist.Decide(failures, new Vec3(0, 0, 0), new Vec4(20, 0, 0, 0), 0, normalRules));

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public void Unreachable_TheNextTripGoesToAnotherSmith(int normalRules)
    {
        var planner = Maintenance(Zones(Shop(11, 30, 0, smith: true), Shop(12, 400, 0, smith: true)));
        var ctx = Bot(normalRules);
        ctx.SetGoal(Goal.Maintenance, "start");
        ctx.Durability = 10;
        Assert.Equal("MOVE_TO", Sent(planner.PlanNext(ctx, new BotStateSnapshot()))!.Type);
        Assert.Equal(11, ctx.Service!.TargetNpcEntry);
        var noPath = new WaitFailure { CommandType = "MOVE_TO", Reason = "no_path" };
        ctx.Failure = noPath;
        Assert.Equal("MOVE_TO", Sent(planner.PlanNext(ctx, new BotStateSnapshot()))!.Type);
        ctx.Failure = noPath;
        var step = planner.PlanNext(ctx, new BotStateSnapshot());
        if (normalRules == 0) { Assert.Equal("TELEPORT_TO", Sent(step)!.Type); return; }
        Assert.IsType<StepResult.Done>(step);
        Assert.Null(ctx.Teleport);
        ctx.Identity!.VendorCooldownUntil = null;
        planner.PlanNext(ctx, new BotStateSnapshot());
        Assert.Equal(12, ctx.Service!.TargetNpcEntry);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public void Unreachable_TheNextTrainerIsAsked(int normalRules)
    {
        var trainers = new SpellProgressionLoader(NoDb(), NullLogger<SpellProgressionLoader>.Instance);
        typeof(SpellProgressionLoader).GetField("_trainersByClass", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(trainers,
            new Dictionary<int, List<TrainerLocation>> { [1] = [new() { NpcEntry = 21, X = 30 }, new() { NpcEntry = 22, X = 300 }] });
        typeof(SpellProgressionLoader).GetProperty(nameof(SpellProgressionLoader.IsLoaded))!.SetValue(trainers, true);
        var planner = new TrainingPlanner(trainers, NullLogger<TrainingPlanner>.Instance);
        var ctx = Bot(normalRules);
        ctx.SetGoal(Goal.Training, "start");
        planner.PlanNext(ctx, new BotStateSnapshot());
        Assert.Equal(21, ctx.Train!.TrainerEntry);
        for (int i = 0; i < 2; i++)
        {
            ctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = "no_path" };
            var step = Sent(planner.PlanNext(ctx, new BotStateSnapshot()))!;
            Assert.Equal(i == 1 && normalRules == 0 ? "TELEPORT_TO" : "MOVE_TO", step.Type);
        }
        Assert.Equal(normalRules == 1 ? 22 : 21, ctx.Train!.TrainerEntry);
    }

    // ── money and supplies ──

    [Fact]
    public void ASmithThatWasPaidOrRefusedIsNotAskedAgainAtOnce()
    {
        var ctx = Bot(1);
        ctx.Durability = 20;
        ctx.Copper = 40;
        Assert.True(ctx.RepairDueBelow(30));
        ctx.RepairPaidOrRefused(40, DateTime.UtcNow);
        Assert.False(ctx.RepairDueBelow(30));
        ctx.Copper = 300;
        Assert.False(ctx.RepairDueBelow(30));
        ctx.Copper = 340;   // three silver more at level 10
        Assert.True(ctx.RepairDueBelow(30));
    }

    [Theory]
    [InlineData("REPAIR_ACK", "npc_entry=5|copper_total=12", 1, true)]
    [InlineData("REPAIR_FAIL", "reason=not_enough_gold|copper_total=12", 1, true)]
    [InlineData("REPAIR_ACK", "npc_entry=5", 0, false)]
    public void TheAnswerOfTheSmithIsRemembered(string type, string data, int normalRules, bool waits)
    {
        var ctx = Bot(normalRules);
        ctx.Durability = 20;
        ctx.Pending = new Outstanding { CorrelationId = 9, CommandType = "REPAIR_AT_NPC", ExpectedEvent = "REPAIR_ACK", SentUtc = Now, DeadlineUtc = Now.AddMinutes(1) };
        Assert.True(Executor().OnEvent(ctx, new BotEvent { EventType = type, Data = data, CorrelationId = 9 }));
        Assert.Null(ctx.Pending);
        Assert.Equal(!waits, ctx.RepairDueBelow(30));
        if (waits) Assert.Equal(12, ctx.RepairRefusedCopper);
    }

    [Fact]
    public void ASupplyTripEndsAtTheCounterAndDoesNotRepeat()
    {
        var zones = Zones(Shop(31, 200, 1), Shop(32, 260, 3), Shop(33, 40, 3, hostile: 2), Shop(34, 20, 3, price: 9000));
        var planner = Maintenance(zones);
        var ctx = Bot(1);
        Sense(ctx, 1, supplies: 3);
        ctx.SetGoal(Goal.Maintenance, "start");
        Assert.True(ctx.SupplyTripDue(DateTime.UtcNow));
        Assert.Equal("MOVE_TO", Sent(planner.PlanNext(ctx, new BotStateSnapshot()))!.Type);
        Assert.Equal(32, ctx.Service!.TargetNpcEntry);   // food and water in one place; not the enemy, not beyond the purse
        ctx.Pos = new Vec3(250, 0, 0);
        Assert.Equal("MOVE_TO", Sent(planner.PlanNext(ctx, new BotStateSnapshot()))!.Type);   // ten yards short of the counter
        Assert.Equal("SELL_ITEMS", Sent(planner.PlanNext(ctx, new BotStateSnapshot()))!.Type);
        Assert.IsType<StepResult.Continue>(planner.PlanNext(ctx, new BotStateSnapshot()));
        Assert.Equal(VendorPhase.Supply, ctx.Service!.Phase);
        Assert.IsType<StepResult.Continue>(planner.PlanNext(ctx, new BotStateSnapshot()));
        ctx.Service.SupplySinceUtc = Now.AddSeconds(-30);   // SUPPLY_FAILED, or the bags did not allow it
        Assert.IsType<StepResult.Done>(planner.PlanNext(ctx, new BotStateSnapshot()));
        Assert.Null(ctx.Service);
        Assert.False(ctx.SupplyTripDue(DateTime.UtcNow));
        Assert.True(ctx.SupplyTripDue(DateTime.UtcNow.AddMinutes(21)));
    }

    [Fact]
    public void WithoutAMerchantInReachTheSearchRests()
    {
        var planner = Maintenance(Zones(Shop(31, 5000, 3)));
        var ctx = Bot(1);
        Sense(ctx, 1, supplies: 3);
        ctx.SetGoal(Goal.Maintenance, "start");
        Assert.IsType<StepResult.Done>(planner.PlanNext(ctx, new BotStateSnapshot()));
        Assert.Null(ctx.Service);
        Assert.Null(ctx.Identity!.VendorCooldownUntil);   // a smith is still looked for if one is needed
        Assert.False(ctx.SupplyTripDue(DateTime.UtcNow));
    }

    [Fact]
    public void OnlyACharacterOfItsOwnGoesAlone()
    {
        var ctx = Bot(1);
        Sense(ctx, 1, supplies: 2);
        Assert.True(ctx.SupplyTripDue(DateTime.UtcNow));
        ctx.GroupId = 3;
        Assert.False(ctx.SupplyTripDue(DateTime.UtcNow));
        ctx.GroupId = null;
        Sense(ctx, 0, supplies: 2);
        Assert.False(ctx.SupplyTripDue(DateTime.UtcNow));
        Sense(ctx, 1, supplies: 32);
        Assert.False(ctx.SupplyTripDue(DateTime.UtcNow));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public void ThePartyGoesShoppingTogether(int normalRules)
    {
        var zones = Zones(Shop(41, 150, 3));
        var safety = new ZoneSafetyMap(NoDb(), NullLogger<ZoneSafetyMap>.Instance);
        var members = Enumerable.Range(1, 3).Select(g => { var m = Bot(normalRules, g); Sense(m, normalRules, supplies: 3); return m; }).ToList();
        var plan = new GroupPlan();
        GroupOrder order = default!;
        var stop = Record.Exception(() => { order = GroupCoordinator.DriveGroup(plan, members, 1, null!, safety, null!, null!, zones); });
        if (normalRules == 0)
        {
            Assert.False(plan.SupplyTrip);
            Assert.Equal(default, plan.NextSupplyTripUtc);
            return;
        }
        Assert.Null(stop);
        Assert.Equal(GroupPhase.GroupVendor, order.Phase);
        Assert.Equal(41, order.TargetNpcEntry);
        // It stands while somebody still lacks something this merchant sells ...
        Assert.Equal(41, GroupCoordinator.DriveGroup(plan, members, 1, null!, safety, null!, null!, zones).TargetNpcEntry);
        // ... and then the next one waits, although the last member could not buy.
        foreach (var m in members) m.SupplyNeed = 0;
        Record.Exception(() => { GroupCoordinator.DriveGroup(plan, members, 1, null!, safety, null!, null!, zones); });
        Assert.False(plan.SupplyTrip);
        Assert.True(plan.NextSupplyTripUtc > DateTime.UtcNow.AddMinutes(15));
    }

    [Fact]
    public void WhenTwoFindNoWay_ThePartyGivesTheTripUp()
    {
        var members = Enumerable.Range(1, 3).Select(g => { var m = Bot(1, g); Sense(m, 1); return m; }).ToList();
        members[0].NoWayTo = (100, 1, DateTime.UtcNow);
        Assert.Null(GroupCoordinator.NoWayThere(members, 100, 0, DateTime.UtcNow));         // one may stand badly
        members[1].NoWayTo = (500, 0, DateTime.UtcNow);
        Assert.Null(GroupCoordinator.NoWayThere(members, 100, 0, DateTime.UtcNow));         // that was another goal
        members[2].NoWayTo = (99, 2, DateTime.UtcNow);
        Assert.Equal("no_way", GroupCoordinator.NoWayThere(members, 100, 0, DateTime.UtcNow));
        Assert.Null(GroupCoordinator.NoWayThere(members, 100, 0, DateTime.UtcNow.AddMinutes(6)));
        members[1].DeadlyWayTo = members[2].DeadlyWayTo = (300, 0, DateTime.UtcNow);
        Assert.Equal("too_strong", GroupCoordinator.NoWayThere(members, 300, 5, DateTime.UtcNow));
    }

    // ── hunting grounds ──

    private static ZoneSafetyMap Grounds(params (float X, float Level, int Swim)[] cells) => GroundsOf(4, cells);
    private static ZoneSafetyMap GroundsOf(int nearest, params (float X, float Level, int Swim)[] cells)
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var map = new ZoneSafetyMap(NoDb(), NullLogger<ZoneSafetyMap>.Instance);
        var kind = typeof(ZoneSafetyMap).GetNestedType("CellData", BindingFlags.NonPublic)!;
        int dim = Convert.ToInt32(typeof(ZoneSafetyMap).GetField("GRID_DIM", hidden)!.GetValue(null));
        var grid = Array.CreateInstance(kind, dim, dim);
        foreach (var (x, level, swim) in cells)
        {
            object cell = Activator.CreateInstance(kind)!;
            void Put(string name, object v) => kind.GetField(name)!.SetValue(cell, v);
            Put("AvgLevel", level); Put("MaxLevel", (int)level); Put("AvgX", x); Put("SpawnCount", x == cells[0].X ? nearest : 4); Put("WaterCount", swim);
            var (ix, iy) = ((int, int))typeof(ZoneSafetyMap).GetMethod("WorldToGrid", hidden)!.Invoke(null, [x, 0f])!;
            grid.SetValue(cell, ix, iy);
        }
        var byTeam = (Array)typeof(ZoneSafetyMap).GetField("_gridsByTeam", hidden)!.GetValue(map)!;
        ((System.Collections.IDictionary)byTeam.GetValue((int)Team.Horde)!).Add(1, grid);
        typeof(ZoneSafetyMap).GetField("_loaded", hidden)!.SetValue(map, true);
        return map;
    }

    [Theory]
    [InlineData(0, 150f)]        // the nearest, two levels above
    [InlineData(1, 350f)]        // fallen once: one level above at most
    [InlineData(2, 550f)]
    [InlineData(9, 750f)]        // three levels at most, not the greys
    public void WhoeverFell_HuntsSomethingEasier(int deaths, float expected)
    {
        var id = Bot(1, 1, 16).Identity!;
        id.NormalRules = true;
        for (int i = 0; i < deaths; i++) id.RecordDeath(5000, 0, 1);
        int easier = id.EasierBy();
        var cell = Grounds((150, 18, 0), (350, 17, 0), (550, 16, 0), (750, 15, 0)).FindGrindCell(1, 0, 0, 16, 1000, Team.Horde,
            highOffset: 2 - easier, dangerCeil: 3 - easier, onLand: true);
        Assert.Equal(expected, cell!.Value.X);
        Assert.Equal(0, id.EasierBy(DateTime.UtcNow.AddHours(1)));
    }

    [Theory]
    [InlineData(4, 150f)]
    [InlineData(1, 700f)]        // a single creature is no hunting ground
    public void AHuntingGround_HasSeveralCreatures(int nearest, float expected)
    {
        var ctx = Bot(1, 1, 15);
        Sense(ctx, 1, level: 15, map: 1);
        ctx.SetGoal(Goal.Grinding, "start");
        ctx.Identity!.Faction = "Horde";
        ctx.Identity.GrindLockUntil = DateTime.UtcNow.AddMinutes(20);
        new GrindPlanner(NullLogger<GrindPlanner>.Instance, GroundsOf(nearest, (150, 15, 0), (700, 15, 0))).PlanNext(ctx, new BotStateSnapshot { MapId = 1, Level = 15 });
        Assert.Equal(expected, ctx.Identity.GrindRelocateX);
    }

    [Theory]
    [InlineData(700f, true)]
    [InlineData(2250f, true)]        // nothing within a thousand yards: the next land
    [InlineData(4650f, true)]
    [InlineData(6050f, false)]
    public void NothingToHuntNearby_FurtherOn(float ground, bool found)
    {
        var ctx = Bot(1, 1, 15);
        Sense(ctx, 1, level: 15, map: 1);
        ctx.SetGoal(Goal.Grinding, "start");
        ctx.Identity!.Faction = "Horde";
        ctx.Identity.GrindLockUntil = DateTime.UtcNow.AddMinutes(20);
        new GrindPlanner(NullLogger<GrindPlanner>.Instance, Grounds((150, 6, 0), (ground, 15, 0))).PlanNext(ctx, new BotStateSnapshot { MapId = 1, Level = 15 });
        Assert.Equal(found, ctx.Identity.GrindRelocating);
        if (found) Assert.Equal(ground, ctx.Identity.GrindRelocateX);
    }

    [Theory]
    [InlineData(true, 450f)]
    [InlineData(false, 150f)]
    public void GroundInTheSea_IsNoHuntingGround(bool onLand, float expected)
        => Assert.Equal(expected, Grounds((150, 15, 3), (450, 15, 0)).FindGrindCell(1, 0, 0, 15, 1000, Team.Horde, onLand: onLand)!.Value.X);

    // ── merchants ──

    [Fact]
    public void AMerchantOfTheOtherSideIsNoShopForUs()
    {
        var zones = Zones(Shop(51, 10, 0, hostile: 2, smith: true), Shop(52, 60, 0, hostile: 4, smith: true));
        Assert.Equal(52, zones.GetNearestVendor(0, 0, 0, 0, 20, true, BotIdentity.PlayerGroupMask(1))?.NpcEntry);
        Assert.Equal(51, zones.GetNearestVendor(0, 0, 0, 0, 20, true, BotIdentity.PlayerGroupMask(2))?.NpcEntry);
        Assert.Null(zones.GetNearestVendor(0, 0, 0, 0, 20, true, BotIdentity.PlayerGroupMask(1), avoidAlso: [new Vec4(60, 0, 0, 0)]));
    }

    [Fact]
    public void APrisonerAmongTheOtherSidesGuardsIsNoShopForUs()
    {
        var shop = new Vec3(323, 7840, 22);
        (Vec3, int) Soldier(float away, int mask) => (new Vec3(shop.X + away, shop.Y, shop.Z), mask);
        Assert.Equal(2, ZoneDataLoader.HeldBy(0, shop, [Soldier(10, 2), Soldier(30, 2), Soldier(55, 2)]));
        Assert.Equal(0, ZoneDataLoader.HeldBy(0, shop, [Soldier(10, 2), Soldier(30, 2)]));
        Assert.Equal(0, ZoneDataLoader.HeldBy(0, shop, [Soldier(61, 2), Soldier(70, 2), Soldier(80, 2)]));
        Assert.Equal(4, ZoneDataLoader.HeldBy(0, shop, [Soldier(10, 4), Soldier(30, 4), Soldier(55, 4)]));
        // Shared towns, wildlife and a side's own shops stay as they are.
        Assert.Equal(0, ZoneDataLoader.HeldBy(0, shop, [Soldier(10, 2), Soldier(12, 2), Soldier(14, 2), Soldier(20, 4)]));
        Assert.Equal(0, ZoneDataLoader.HeldBy(0, shop, [Soldier(10, 7), Soldier(12, 7), Soldier(14, 7)]));
        Assert.Equal(4, ZoneDataLoader.HeldBy(4, shop, [Soldier(10, 2), Soldier(12, 2), Soldier(14, 2)]));
    }

    // Dec 27, 2026: a party of five at level 1 took a level 4 quest and was wiped out.
    [Theory]
    [InlineData(1, 3)]
    [InlineData(4, 6)]
    [InlineData(5, 7)]
    [InlineData(9, 11)]
    [InlineData(10, 13)]
    [InlineData(40, 43)]
    public void TheHardestNewQuest_GrowsWithTheLevel(int level, int hardest)
        => Assert.Equal(hardest, level + QuestPlanner.RedMarginAt(level));

    // Dec 27, 2026: 45 of the first 63 visits to a trainer taught nothing.
    [Theory]
    [InlineData(1, 0, 500, false)]      // nothing to learn
    [InlineData(1, 100, 32, false)]     // cannot pay for it
    [InlineData(1, 100, 100, true)]
    [InlineData(1, -1, 0, true)]        // an older Core says nothing: as before
    [InlineData(0, 0, 0, true)]         // not under normal rules: as before
    public void OnlyWhoCanPayForALesson_GoesToTheTrainer(int normalRules, int lesson, int copper, bool goes)
    {
        var ctx = Bot(normalRules);
        ctx.Identity!.HasUnlearnedSpells = true;
        ctx.Sense(new BotStateSnapshot { NormalRules = normalRules == 1, TrainCost = lesson, Copper = (uint)copper, Level = 4 });
        Assert.Equal(goes, ctx.Identity.HasUnlearnedSpells);
    }

    // Dec 27, 2026: ten minutes of two orders a second about a quest that nobody of the party had.
    [Theory]
    [InlineData(false, true, true)]     // nobody holds it: out of the plan
    [InlineData(true, false, false)]    // somebody still owes it: go on
    [InlineData(true, true, false)]     // the one who owes it is dead and comes back: go on
    public void AQuestNobodyHolds_LeavesTheParty(bool held, bool dead, bool dropped)
    {
        var node = new QuestNode { QuestId = 794, Objectives = [new QuestObjective { Slot = 1, CreatureOrGOId = 3183, Count = 1 }] };
        var quest = new BatchQuest { QuestId = 794, Node = node, Accepted = true };
        var members = Enumerable.Range(1, 2).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); return m; }).ToList();
        if (held) { members[1].QuestLog[794] = new QuestLogEntry { Status = 3 }; members[1].Dead = dead; }
        var planner = Bot(1, -1);
        planner.Quest = new QuestScratch { Active = quest };
        planner.Quest.Batch.Add(quest);
        planner.Pending = new Outstanding { CommandType = "MOVE_TO", ExpectedEvent = "TASK_COMPLETE", IsObjectiveGrind = true };
        var plan = new GroupPlan { LastVirtualCommand = new BridgeCommand("MOVE_TO", new { mapId = 1, x = 1f, y = 2f, z = 3f, creature_entry = 3183, kill_count = 1 }) };
        bool resolved = GroupCoordinator.TryResolveVirtualWait(plan, planner, members, null!, 1, GroupPhase.Objective);
        Assert.Equal(dropped, resolved);
        Assert.Equal(dropped ? 0 : 1, planner.Quest.Batch.Count);
        Assert.Equal(dropped, planner.Identity!.DeferredQuestIds.ContainsKey(794));
    }

    [Fact]
    public void GiverAndEnderOfTheSameLandBelongTogether()
    {
        QuestNpcLocation At(int npc, float x, float y, int map = 1) => new() { NpcEntry = npc, X = x, Y = y, Map = map };
        var quest = new QuestNode { QuestId = 1517, Giver = At(5887, -628, -4202), TurnIn = At(5891, -3031, -721) };
        quest.GiverSpawns.Add(quest.Giver);
        quest.TurnInSpawns.AddRange([quest.TurnIn, At(5891, -878, -4290), At(5891, -630, -4200, map: 0)]);
        QuestGraphLoader.PairSpawns(quest);
        Assert.Equal(-878, quest.TurnIn.X);
        Assert.Equal(-628, quest.Giver.X);
        // On two continents nothing changes.
        var far = new QuestNode { Giver = At(1, 0, 0), TurnIn = At(2, 5, 5, map: 0) };
        far.GiverSpawns.Add(far.Giver);
        far.TurnInSpawns.AddRange([far.TurnIn, At(2, 1, 1, map: 0)]);
        QuestGraphLoader.PairSpawns(far);
        Assert.Equal(5, far.TurnIn.X);
    }

    // Dec 27, 2026: level 4 walked through a river of level 18, by order of the brain, and died there three times.
    [Theory]
    [InlineData(true, 1500, true)]
    [InlineData(true, 100, false)]    // the inn is next door: nothing gained
    [InlineData(false, 1500, false)]  // the stone is still cold
    public void OnlyDeadlyWaysOut_TheOwnStone(bool ready, float away, bool home)
    {
        var ctx = Bot(1);
        Sense(ctx, 1, supplies: 0);
        ctx.Inn = (ctx.MapId, ctx.Pos.X + away, ctx.Pos.Y);
        ctx.StoneReady = ready;
        Assert.False(BotBrain.HearthsFromDeadlyLand(ctx, DateTime.UtcNow));
        ctx.OnlyDeadlyWaysUtc = DateTime.UtcNow;
        Assert.Equal(home, BotBrain.HearthsFromDeadlyLand(ctx, DateTime.UtcNow));
        Assert.False(BotBrain.HearthsFromDeadlyLand(ctx, DateTime.UtcNow.AddMinutes(3)));
    }

    // 1463 "Earth Sapta" is a spare drink for those who are on 1517; the server refused it twenty times to a party (Dec 27, 2026).
    [Theory]
    [InlineData(new int[0], new int[0], false)]
    [InlineData(new[] { 1517 }, new int[0], true)]      // on the way: may take it
    [InlineData(new int[0], new[] { 1517 }, false)]     // done: no longer
    public void AQuestThatNeedsAnotherInProgress(int[] active, int[] done, bool offered)
    {
        var graph = new QuestGraphLoader(null!, NullLogger<QuestGraphLoader>.Instance);
        var sapta = new QuestNode { QuestId = 1463, Title = "Earth Sapta", MinLevel = 4, PrevQuestId = -1517, PrevQuests = [-1517], Giver = new() { Map = 1 } };
        typeof(QuestGraphLoader).GetField("_quests", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(graph, new Dictionary<int, QuestNode> { [1463] = sapta });
        Assert.Equal(offered, graph.GetAvailableQuests(2, 64, 5, [.. done], [.. active]).Any(q => q.QuestId == 1463));
    }

    // Dec 28, 2026: half an hour in a closed cave chamber, "in combat" all the time with a spider behind the rock.
    [Fact]
    public void ShutInByRock_TheStoneAlsoInAFight()
    {
        var ctx = Bot(1);
        Sense(ctx, 1, supplies: 0);
        ctx.StoneReady = true;
        ctx.InCombat = true;
        var now = DateTime.UtcNow;
        ctx.NoteShutIn(now);
        Assert.False(ctx.ShutIn(now));                                  // once is no proof
        Assert.False(BotBrain.MayHearth(ctx, now));                     // and an ordinary fight is no moment for it
        ctx.NoteShutIn(now.AddSeconds(60));
        Assert.True(BotBrain.MayHearth(ctx, now.AddSeconds(61)));
        Assert.False(BotBrain.MayHearth(ctx, now.AddMinutes(4)));       // not reported any more
        ctx.Pos = new Vec3(ctx.Pos.X + 100, ctx.Pos.Y, ctx.Pos.Z);
        Assert.False(ctx.ShutIn(now.AddSeconds(61)));                   // got out by itself
    }

    // Dec 28, 2026: level 7 with the sword of level 1 and the money for one three times as good.
    [Fact]
    public void ABetterWeaponIsWorthAWalk_ToTheOneWhoSellsIt()
    {
        var baker = Shop(61, 50, 1);
        var (near, _) = Shop(62, 80, 0);
        var (far, _) = Shop(63, 600, 0);
        var zones = Zones(baker,
            (near, [new ZoneDataLoader.Provision { Seller = 62, Need = 16, Entry = 2490, Price = 540, MinLevel = 4 }]),
            (far, [new ZoneDataLoader.Provision { Seller = 63, Need = 16, Entry = 2491, Price = 484, MinLevel = 3 }]));
        var ctx = Bot(1);
        Sense(ctx, 1, supplies: 0, copper: 1181);
        Assert.False(ctx.SupplyTripDue(DateTime.UtcNow));
        ctx.WeaponWish = 2491;
        Assert.True(ctx.SupplyTripDue(DateTime.UtcNow));
        Assert.Equal(63, zones.OwnSupplyVendor(ctx)?.NpcEntry);         // not the smith next door who has other things
        Assert.True(zones.Sells(63, ctx));
        Assert.False(zones.Sells(62, ctx));
        ctx.Copper = 400;                                              // spent on the way
        Assert.False(zones.Sells(63, ctx));
        Assert.True(ZoneDataLoader.SupplyRank(Rich(ctx), zones_Stock(2491), 300).Coverage >= 4);   // a party stops for it, too
        static BotContext Rich(BotContext c) { c.Copper = 1181; return c; }
        static ZoneDataLoader.Provision[] zones_Stock(int entry) => [new() { Need = 16, Entry = entry, Price = 484, MinLevel = 3 }];
    }

    [Fact]
    public void AQuestOneHasHandedIn_IsNotDoneForThePartyWhileAnotherCarriesIt()
    {
        var first = Bot(1); var second = Bot(1);
        first.Identity!.CompletedQuestIds.UnionWith([179, 183]);
        second.Identity!.CompletedQuestIds.Add(183);
        second.QuestLog[179] = new QuestLogEntry();
        second.QuestLog[183] = new QuestLogEntry();                     // the log lags behind the reward
        var done = new HashSet<int> { 179, 183 };
        GroupCoordinator.KeepWhatOthersStillCarry(done, [first, second]);
        Assert.Equal([183], done);
    }

    [Fact]
    public void TheMeatOfAWeakBoarIsWorthMoreThanThatOfAStrongOne()
    {
        static ItemDropSource Boar(float chance, int level) => new() { DropChance = chance, LevelMax = level };
        Assert.True(Boar(75.8f, 6).Worth(6) > Boar(97f, 11).Worth(6));
        Assert.True(Boar(97f, 8).Worth(6) > Boar(75.8f, 6).Worth(6));      // two above the quest is what it expects
        Assert.True(Boar(-80f, 11).Worth(6) > Boar(0.01f, 3).Worth(6));    // but not for one that hardly ever has any
    }

    [Fact]
    public void AWalkToTheMerchantThatTakesLongGoesOnAsLongAsItComesNearer()
    {
        var planner = Maintenance(Zones(Shop(31, 550, 1)));
        var ctx = Bot(1);
        Sense(ctx, 1, supplies: 1);
        ctx.SetGoal(Goal.Maintenance, "start");
        Assert.Equal("MOVE_TO", Sent(planner.PlanNext(ctx, new BotStateSnapshot()))!.Type);
        void TimeIsUpAt(float x)
        {
            ctx.Pos = new Vec3(x, 0, 0);
            ctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = "deadline", Utc = DateTime.UtcNow };
        }
        TimeIsUpAt(300);
        Assert.Equal("MOVE_TO", Sent(planner.PlanNext(ctx, new BotStateSnapshot()))!.Type);
        Assert.NotNull(ctx.Service);
        TimeIsUpAt(310);                                               // ten yards in two minutes: something holds this one up
        planner.PlanNext(ctx, new BotStateSnapshot());
        Assert.Null(ctx.Service);
    }

    // Dec 28, 2026: 794 follows 792 (all but warlocks) or 1499 (warlocks); both were asked of everybody, so nobody ever got it.
    [Theory]
    [InlineData(1, new int[0], new int[0], false)]        // its own one first
    [InlineData(1, new[] { 792 }, new int[0], false)]     // still in the log: the server refuses
    [InlineData(1, new int[0], new[] { 792 }, true)]
    [InlineData(256, new int[0], new[] { 1499 }, true)]
    [InlineData(256, new int[0], new int[0], false)]
    [InlineData(4, new int[0], new int[0], true)]         // neither is for this one: nothing to wait for
    public void OfSeveralPredecessorsOneIsEnough(int classBit, int[] active, int[] done, bool offered)
    {
        QuestNode Q(int id, int classes = 0) => new() { QuestId = id, Title = $"Q{id}", MinLevel = 1, QuestLevel = 5, ClassMask = classes, Giver = new() { Map = 1 }, Objectives = [new QuestObjective { Slot = 1, CreatureOrGOId = 3101, Count = 1 }] };
        var medallion = Q(794);
        medallion.PrevChainQuests.AddRange([792, 1499]);
        var graph = new QuestGraphLoader(null!, NullLogger<QuestGraphLoader>.Instance);
        typeof(QuestGraphLoader).GetField("_quests", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(graph, new[] { medallion, Q(792, 1), Q(1499, 256) }.ToDictionary(q => q.QuestId));
        Assert.Equal(offered, graph.GetAvailableQuests(2, classBit, 5, [.. done], [.. active]).Any(q => q.QuestId == 794));
    }

    // Dec 28, 2026: forty minutes on top of Tiragarde Keep, every failed walk from another corner of it.
    [Theory]
    [InlineData(1, 30, 3)]
    [InlineData(1, 80, 1)]      // that is another place
    [InlineData(0, 30, 1)]
    public void WalkingAboutOnATowerIsStillTheSameIsland(int normalRules, float apart, int streak)
    {
        var ctx = Bot(normalRules);
        foreach (float x in new[] { 0f, apart, 0f })
        {
            ctx.Pos = new Vec3(x, 0, 0);
            ctx.Pending = new Outstanding { CorrelationId = 9, CommandType = "MOVE_TO", ExpectedEvent = "TASK_COMPLETE", SentUtc = Now, DeadlineUtc = Now.AddMinutes(1) };
            Executor().OnEvent(ctx, new BotEvent { EventType = "MOVE_FAILED", CorrelationId = 9, Data = "dest_x=900|dest_y=0|dest_z=0|reason=no_path|start_isolated=1" });
        }
        Assert.Equal(streak, ctx.Identity!.IslandStreak);
    }

    [Fact]
    public void AQuestRestsAfterTheSecondDeath() => Assert.Equal((2, 3), (QuestPlanner.FailCap(Bot(1)), QuestPlanner.FailCap(Bot(0))));

    // Dec 28, 2026: of 311 finished quests seven were deliveries; the planner looked for a creature that drops the letter.
    [Theory]
    [InlineData(2806, 1, 2806, 0, true)]
    [InlineData(2806, 3, 2806, 1, false)]       // one is handed out, three are wanted
    [InlineData(2806, 1, 0, 0, false)]
    [InlineData(2806, 1, 2807, 1, false)]       // a tool for the work, the wanted thing is another
    public void WhatTheGiverHandsOutIsNotLooted(int item, int count, int src, int srcCount, bool carried)
        => Assert.Equal(carried, QuestNode.HandedOut(item, count, src, srcCount));

    // Dec 28, 2026: "The Fargodeep Mine" was finished 33 seconds after it was taken, without a step into the mine.
    [Theory]
    [InlineData(0, false, true, true)]          // talk and carry
    [InlineData(2, true, false, true)]          // a place to reach: has to be done, and can be
    [InlineData(2, false, false, false)]        // a scene nobody knows how to bring about: not taken
    public void AnEventQuestWantsItsEvent(int flags, bool deed, bool talkOnly, bool taken)
    {
        var quest = new QuestNode { QuestId = 62, Title = "Mine", MinLevel = 1, QuestLevel = 7, SpecialFlags = flags, Giver = new() { Map = 0 } };
        if (deed) quest.Deeds.Add(new QuestDeed { Map = 0, Places = [(10, 10, 0)] });
        Assert.Equal(talkOnly, quest.TalkOnly(true));
        Assert.True(quest.TalkOnly(false));     // everybody else as before
        var id = Bot(1).Identity!;
        id.Level = 7;
        Assert.Equal(taken, QuestPlanner.IsPickable(quest, id));
    }

    // Dec 28, 2026: a warlock of 13 without a demon. The book for the first one lies in a pile of books, and the quest is level 4 (FAULTS 154).
    [Theory]
    [InlineData(true, false, 256, true)]
    [InlineData(true, true, 256, false)]        // five want five books, and there is one pile
    [InlineData(false, false, 256, false)]      // everybody else as before
    [InlineData(true, false, 0, false)]         // level 4 for anybody: too easy
    public void ThingsInChests_AndTheQuestThatMakesTheClass(bool normalRules, bool party, int classMask, bool taken)
    {
        var quest = new QuestNode { QuestId = 1598, Title = "Tome", MinLevel = 1, QuestLevel = 4, ClassMask = classMask, TeachesSpell = true, Giver = new() { Map = 0 },
            ItemObjectives = [new QuestItemReq { Slot = 1, ItemId = 6785, Count = 1, GoSources = [new() { GoEntry = 83763, Map = 0, SpawnCount = 1, SpawnPositions = [(40, 10, 0)] }] }] };
        var id = Bot(normalRules ? 1 : 0).Identity!;
        (id.Level, id.NormalRules, id.GroupId) = (13, normalRules, party ? 3 : null);
        QuestPlanner.OpensObjects = true;
        Assert.Equal(taken, QuestPlanner.IsPickable(quest, id));
    }

    [Theory]
    [InlineData(0f, true, false)]        // the voidwalker has to be called first
    [InlineData(0f, false, true)]
    [InlineData(120f, true, true)]
    public void ACreatureThatStandsNowhere_IsNotLookedFor(float x, bool normalRules, bool taken)
    {
        var quest = new QuestNode { QuestId = 1471, Title = "Binding", MinLevel = 10, QuestLevel = 10, ClassMask = 256, Giver = new() { Map = 0 },
            Objectives = [new QuestObjective { CreatureOrGOId = 5676, Count = 1, GrindX = x }] };
        var id = Bot(normalRules ? 1 : 0).Identity!;
        (id.Level, id.NormalRules) = (13, normalRules);
        Assert.Equal(taken, QuestPlanner.IsPickable(quest, id));
        quest.Deeds.Add(new QuestDeed { ItemId = 6284, CreatureEntry = 5676, Calls = true, Map = 0, Places = [(1705, 42, -64)] });      // the circle where it can be called
        Assert.True(QuestPlanner.IsPickable(quest, id));
    }

    [Theory]
    [InlineData("Tame Large Crag Boar", "Large Crag Boar")]
    [InlineData("Tame ", null)]
    [InlineData("Tamed Pet Passive (DND)", null)]
    public void TheRodNamesItsBeast(string spell, string? beast) => Assert.Equal(beast, QuestGraphLoader.TamedName(spell));

    // Dec 28, 2026: a hunter of level 10 stood before the trainer who gives the taming quest and was sent to Ironforge for a referral to him.
    [Theory]
    [InlineData(new int[0], new int[0], true, true)]            // no letter needed; and a letter may be fetched
    [InlineData(new[] { 6064 }, new int[0], false, false)]      // on the taming quest: no more letters
    [InlineData(new int[0], new[] { 6064 }, false, false)]
    [InlineData(new[] { 6075 }, new int[0], false, false)]      // the letter is in the log: deliver it first
    public void AReferralIsNoStep(int[] active, int[] done, bool taming, bool letter)
    {
        var bear = new QuestNode { QuestId = 6064, Title = "Taming", MinLevel = 10, QuestLevel = 10, SpecialFlags = 2, Giver = new() { Map = 0 } };
        bear.PrevChainQuests.Add(6075);
        var path = new QuestNode { QuestId = 6075, Title = "Path", MinLevel = 10, QuestLevel = 10, NextQuestInChain = 6064, Giver = new() { Map = 0 } };
        var graph = new QuestGraphLoader(null!, NullLogger<QuestGraphLoader>.Instance);
        typeof(QuestGraphLoader).GetField("_quests", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(graph, new Dictionary<int, QuestNode> { [6064] = bear, [6075] = path });
        var offered = graph.GetAvailableQuests(4, 4, 10, [.. done], [.. active]).Select(q => q.QuestId).ToList();
        Assert.Equal((taming, letter), (offered.Contains(6064), offered.Contains(6075)));
    }

    // Dec 28, 2026: twelve things for each of five, and after eight minutes the quest was given up in the middle of the work.
    [Fact]
    public void APartyThatGainsGoesOn()
    {
        var plan = new GroupPlan();
        var leg = new Outstanding { CommandType = "MOVE_TO", SentUtc = Now, DeadlineUtc = Now.AddMinutes(8), IsObjectiveGrind = true };
        Assert.False(plan.GainLetsItGoOn(leg, 10, Now));                        // what they brought along is no gain
        Assert.False(plan.GainLetsItGoOn(leg, 12, Now.AddMinutes(1)));          // plenty of time left
        Assert.Equal(Now.AddMinutes(8), leg.DeadlineUtc);
        Assert.True(plan.GainLetsItGoOn(leg, 13, Now.AddMinutes(7)));
        Assert.Equal(Now.AddMinutes(11), leg.DeadlineUtc);
        Assert.False(plan.GainLetsItGoOn(leg, 13, Now.AddMinutes(10)));         // nothing more: it ends in a minute
        Assert.Equal(Now.AddMinutes(11), leg.DeadlineUtc);
        Assert.False(plan.GainLetsItGoOn(leg, 11, Now.AddMinutes(10.5)));       // somebody sold or lost a thing
    }

    [Theory]
    [InlineData(560f, 1, true)]
    [InlineData(20f, 1, false)]        // risen at the body: the same place
    [InlineData(20f, 0, true)]
    public void WhoRoseAtTheGraveyard_IsMetThere(float x, int map, bool elsewhere)
        => Assert.Equal(elsewhere, GroupCoordinator.RoseElsewhere(new Vec3(x, 0, 0), map, new Vec4(0, 0, 0, 1)));

    // Dec 28, 2026, 19:49: five deaths among raptors of 18, and the "safe" place was between them.
    [Theory]
    [InlineData(500f, 0, 300f)]        // fell at 500: back to the latest calm place two hundred yards off
    [InlineData(500f, 20, 400f)]       // that is twenty minutes ago and forgotten
    [InlineData(150f, 0, 400f)]
    public void AfterManyDeaths_WellAwayFromThem(float fell, int minutesAgo, float expected)
    {
        var plan = new GroupPlan();
        foreach (float x in new[] { 0f, 90f, 100f, 200f, 300f, 400f, 480f }) plan.Calm(new Vec4(x, 0, 0, 1));      // a hundred yards apart: 90 and 480 are not kept
        plan.LastSafePoint = new Vec4(480, 0, 0, 1);
        plan.Fell.Add((Now.AddMinutes(-minutesAgo), new Vec4(fell, 0, 0, 1)));
        Assert.Equal(expected, plan.FallBackTo(Now).X);
    }

    [Theory]
    [InlineData(true, 300f, 300f)]
    [InlineData(false, 560f, 560f)]      // nothing remembered: beside the one at the graveyard
    [InlineData(false, 40f, null)]       // everybody stands among them: as before
    public void ABeatenParty_WaitsWhereItIsQuiet(bool calm, float living, float? expected)
    {
        var plan = new GroupPlan();
        if (calm) { plan.Calm(new Vec4(300, 0, 0, 1)); plan.Calm(new Vec4(120, 0, 0, 1)); }
        plan.Fell.Add((Now, new Vec4(0, 0, 0, 1)));
        Assert.Equal(expected, plan.Refuge(Now, [new Vec4(30, 0, 0, 1), new Vec4(living, 0, 0, 1)])?.X);
        Assert.Equal(calm ? expected : 900f, plan.Refuge(Now, [new Vec4(30, 0, 0, 1)], new Vec4(900, 0, 0, 1))?.X);      // the next town, before anything else but a calm place
    }

    [Theory]
    [InlineData(12f, false, 0f)]        // something for the weakest right here
    [InlineData(17f, false, 700f)]      // five levels above the weakest: to the place that fits
    [InlineData(12f, true, 700f)]       // somebody fell here
    public void APartyWithoutAQuest_HuntsWhereItsWeakestCan(float hereLevel, bool fell, float expected)
    {
        var party = Party(0, 5, 10, 15, 20);
        foreach (var m in party) { Sense(m, 1, level: 11, map: 1); m.Identity!.Faction = "Horde"; }
        var plan = new GroupPlan();
        if (fell) plan.Fell.Add((DateTime.UtcNow, new Vec4(20, 0, 0, 1)));
        var at = GroupCoordinator.HuntingPlace(plan, party, party[0], GroundsOf(5, (60, hereLevel, 0), (700, 12, 0)));
        Assert.Equal(expected, MathF.Abs(at.X) < 30 ? 0f : at.X);
    }

    [Fact]
    public void ThePartyRemembersWhereItsMembersFell()
    {
        var id = new BotIdentity { Guid = -1, GroupId = 0 };
        id.Fallen.Add((0, 0, 1, DateTime.UtcNow));
        id.Fallen.Add((30, 0, 1, DateTime.UtcNow));
        Assert.True(id.FellHere(1, 40, 0, 2));
        Assert.False(id.FellHere(1, 400, 0, 2));
    }

    [Theory]
    [InlineData(1, -1526, true)]
    [InlineData(1, 1526, false)]
    [InlineData(0, -1526, false)]
    public void AReplacementIsNoErrand(int flags, int before, bool replacement)
        => Assert.Equal(replacement, new QuestNode { QuestId = 1464, SpecialFlags = flags, PrevQuestId = before }.OnlyAReplacement);

    [Fact]
    public void ATripThatComesNearerGoesOn()
    {
        var plan = new GroupPlan();
        var leg = new Outstanding { CommandType = "MOVE_TO", SentUtc = Now, DeadlineUtc = Now.AddMinutes(8) };
        Assert.False(plan.NearerLetsItGoOn(leg, 1500, Now));
        Assert.True(plan.NearerLetsItGoOn(leg, 700, Now.AddMinutes(7)));
        Assert.Equal(Now.AddMinutes(11), leg.DeadlineUtc);
        Assert.False(plan.NearerLetsItGoOn(leg, 740, Now.AddMinutes(8)));       // back again
        Assert.False(plan.NearerLetsItGoOn(leg, 690, Now.AddMinutes(10)));      // to and fro on the same spot is no way made
        Assert.Equal(Now.AddMinutes(11), leg.DeadlineUtc);
    }

    [Fact]
    public void TheClockOfALegStandsStill_WhileThePartyDoesSomethingElse()
    {
        var plan = new GroupPlan();
        var leg = new Outstanding { CommandType = "MOVE_TO", SentUtc = Now, DeadlineUtc = Now.AddMinutes(8) };
        plan.ClockStoodStill(leg, Now);
        plan.ClockStoodStill(leg, Now.AddSeconds(2));                           // asked again at once: it runs
        Assert.Equal(Now.AddMinutes(8), leg.DeadlineUtc);
        plan.ClockStoodStill(leg, Now.AddSeconds(2).AddMinutes(6));             // six minutes with the trainer
        Assert.Equal(Now.AddMinutes(14), leg.DeadlineUtc);
        plan.ClockStoodStill(null, Now.AddMinutes(20));
        var next = new Outstanding { CommandType = "MOVE_TO", SentUtc = Now.AddMinutes(24), DeadlineUtc = Now.AddMinutes(32) };
        Assert.Equal(TimeSpan.FromMinutes(1), plan.ClockStoodStill(next, Now.AddMinutes(25)));   // only since it was given
    }

    private static (QuestPlanner Planner, BatchQuest Quest) PriestsQuest()
    {
        var node = new QuestNode
        {
            QuestId = 5625, Title = "Garments", MinLevel = 4, QuestLevel = 5, Giver = new() { Map = 0 },
            Objectives = [new QuestObjective { Slot = 1, CreatureOrGOId = 12427, Count = 1, TargetFriendly = true }]
        };
        var graph = new QuestGraphLoader(null!, NullLogger<QuestGraphLoader>.Instance);
        typeof(QuestGraphLoader).GetField("_quests", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(graph, new Dictionary<int, QuestNode> { [5625] = node });
        return (new QuestPlanner(graph, null!, NullLogger<QuestPlanner>.Instance, new ZoneSafetyMap(null!, NullLogger<ZoneSafetyMap>.Instance)),
            new BatchQuest { QuestId = 5625, Node = node, Accepted = true });
    }

    // Dec 28, 2026: a party stood eight minutes on "hold" for the priest's quest, and again half an hour later.
    [Theory]
    [InlineData(3, false, "to_cast")]
    [InlineData(1, true, "plan")]
    public void AnErrandIsOverWhenNobodyOwesIt(int status, bool over, string step)
    {
        var (_, quest) = PriestsQuest();
        var members = Enumerable.Range(1, 3).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); return m; }).ToList();
        members[1].QuestLog[5625] = new QuestLogEntry { Status = status };
        var planner = Bot(1, -1);
        planner.Quest = new QuestScratch { Active = quest };
        planner.SetStep("to_cast");
        planner.Pending = new Outstanding { CommandType = "MOVE_TO", ExpectedEvent = "TASK_COMPLETE" };
        Assert.Equal(over, GroupCoordinator.TryResolveVirtualWait(new GroupPlan(), planner, members, null!, 1, GroupPhase.Errand));
        Assert.Equal(step, planner.Step);
        Assert.Equal(over, planner.Pending == null);
    }

    [Fact]
    public void WhoHoldsTheQuestDoesIt_TheOthersStandGuard()
    {
        var (planner, _) = PriestsQuest();
        BotContext Member(int guid, float x, bool holds)
        {
            var m = Bot(1, guid);
            Sense(m, 1, supplies: 0, x: x);
            if (holds) m.QuestLog[5625] = new QuestLogEntry { Status = 3 };
            m.GroupOrder = GroupOrder.Errand(1, 5625, 12427, new Vec4(0, 0, 0, 0));
            return m;
        }
        string? Order(BotContext m) => planner.PlanNext(m, new BotStateSnapshot()) is StepResult.Issue i
            ? i.Command.Type + (i.Command.Payload.TryGetValue("spell_id", out var spell) ? $" {spell}" : "") : null;
        Assert.Equal("MOVE_TO", Order(Member(2, 60, false)));
        Assert.Null(Order(Member(3, 12, false)));                   // beside them: stands guard
        var priest = Member(4, 1, true);
        Assert.Equal("QUEST_CAST 2052", Order(priest));             // the heal first
        Assert.Equal("QUEST_CAST 1243", Order(priest));             // acknowledged: the next one
        Assert.Null(Order(priest));                                 // and wait for the log
        var unlucky = Member(5, 1, true);
        Assert.Equal("QUEST_CAST 2052", Order(unlucky));
        unlucky.Failure = new WaitFailure { CommandType = "QUEST_CAST", Reason = "too_far", Utc = DateTime.UtcNow };
        Assert.Null(Order(unlucky));
        Assert.Equal("QUEST_CAST 2052", Order(unlucky));            // no acknowledgement: the same again
    }

    // Dec 28, 2026: at level 8 the ten party members had learned five lessons between them.
    [Theory]
    [InlineData(3, 0, 0, false, true)]     // half of them and more: go at once
    [InlineData(1, 0, 0, false, false)]    // one alone waits
    [InlineData(1, 16, 0, false, true)]    // ... but not for ever
    [InlineData(0, 60, 0, false, false)]
    [InlineData(5, 0, 36, false, false)]   // not out of a dungeon
    [InlineData(5, 0, 0, true, false)]     // not out of a fight
    public void APartyGoesToItsTrainers(int pupils, int minutes, int map, bool fighting, bool goes)
    {
        var now = DateTime.UtcNow;
        var members = Enumerable.Range(1, 5).Select(g =>
        {
            var m = Bot(1, g);
            m.Sense(new BotStateSnapshot { NormalRules = true, TrainCost = g <= pupils ? 50 : 0, Copper = 60, Level = 7, MapId = map, InCombat = fighting && g == 1, Health = 100, MaxHealth = 100, StateUtc = now });
            return m;
        }).ToList();
        var plan = new GroupPlan();
        GroupCoordinator.LessonsAreDue(plan, members, now.AddMinutes(-minutes));
        Assert.Equal(goes, GroupCoordinator.LessonsAreDue(plan, members, now));
    }

    [Theory]
    [InlineData(1, 10, 100f, false)]        // a moment ago
    [InlineData(1, 20, 100f, true)]         // the trainer is round the corner
    [InlineData(1, 20, 1000f, false)]       // Torhoof, from the Barrens back to Razor Hill
    [InlineData(1, 20, null, false)]        // nobody on this map
    [InlineData(1, 61, 1000f, true)]        // long enough
    [InlineData(3, 0, 1000f, true)]         // half of us and more: at once, as before
    public void ALonePupil_WaitsUntilATrainerIsNear(int pupils, int minutes, float? yards, bool goes)
    {
        var now = DateTime.UtcNow;
        var party = Party(0, 5, 10, 15, 20);
        foreach (var m in party.Take(pupils)) m.Identity!.HasUnlearnedSpells = true;
        var plan = new GroupPlan();
        GroupCoordinator.LessonsAreDue(plan, party, now.AddMinutes(-minutes), _ => yards);
        Assert.Equal(goes, GroupCoordinator.LessonsAreDue(plan, party, now, _ => yards));
    }

    [Fact]
    public void WhoHasNoTrainerInReach_IsNoPupil()
    {
        var now = DateTime.UtcNow;
        var party = Party(0, 5, 10, 15, 20);
        foreach (var m in party.Take(3)) m.Identity!.HasUnlearnedSpells = true;
        Assert.True(GroupCoordinator.LessonsAreDue(new GroupPlan(), party, now, _ => 1200f));                                      // three of five go at once
        Assert.False(GroupCoordinator.LessonsAreDue(new GroupPlan(), party, now, m => m.Guid == party[0].Guid ? 1200f : null));    // one alone waits
    }

    [Fact]
    public void ThePartyGoesToSchoolTogether_WhereMostOfItsPupilsHaveATrainer()
    {
        var now = DateTime.UtcNow;
        var party = Party(0, 5, 10, 15, 20);
        foreach (var m in party.Take(3)) m.Identity!.HasUnlearnedSpells = true;
        // The village at 900 teaches the second and the third, the city at 1900 all three.
        Vec4? Trainer(BotContext m, Vec4 from)
        {
            int nr = party.IndexOf(m);
            float[] places = nr == 0 ? [1900] : [900 + nr, 1900 + nr];
            return places.OrderBy(p => MathF.Abs(p - from.X)).Select(p => (Vec4?)new Vec4(p, 0, 0, 0)).First();
        }
        var plan = new GroupPlan();
        Assert.Equal((1900f, false), (GroupCoordinator.ToSchool(plan, party, now, Trainer) is var (town, open) ? town!.Value.X : 0, open));
        foreach (var m in party) Sense(m, 1, x: 1700);
        Assert.Equal(1900f, GroupCoordinator.ToSchool(plan, party, now.AddMinutes(3), Trainer).Town!.Value.X);      // the same town all the way
        Assert.All(party, m => Assert.True(m.TrainLeaveUntil < now));                                              // nobody runs ahead
        foreach (var m in party) Sense(m, 1, x: 1890);
        Assert.Equal((null, true), GroupCoordinator.ToSchool(plan, party, now.AddMinutes(5), Trainer));
        Assert.All(party.Take(3), m => Assert.True(m.TrainLeaveUntil > now.AddMinutes(5)));
    }

    [Fact]
    public void ATripToSchoolThatDoesNotArrive_IsGivenUp()
    {
        var now = DateTime.UtcNow;
        var party = Party(0, 5, 10, 15, 20);
        foreach (var m in party.Take(3)) m.Identity!.HasUnlearnedSpells = true;
        Vec4? Trainer(BotContext m, Vec4 from) => new Vec4(1500, 0, 0, 0);
        var plan = new GroupPlan();
        Assert.NotNull(GroupCoordinator.ToSchool(plan, party, now, Trainer).Town);
        Assert.Equal((null, false), GroupCoordinator.ToSchool(plan, party, now.AddMinutes(16), Trainer));
        Assert.Equal((null, false), GroupCoordinator.ToSchool(plan, party, now.AddMinutes(17), Trainer));
        Assert.NotNull(GroupCoordinator.ToSchool(plan, party, now.AddMinutes(50), Trainer).Town);
    }

    [Fact]
    public void WhoseTrainerIsRoundTheCorner_GoesAtOnce()
    {
        var now = DateTime.UtcNow;
        var party = Party(0, 5, 10, 15, 20);
        foreach (var m in party.Take(3)) m.Identity!.HasUnlearnedSpells = true;
        Vec4? Trainer(BotContext m, Vec4 from) => new Vec4(m == party[0] ? 200 : 1800, 0, 0, 0);
        Assert.Equal((null, true), GroupCoordinator.ToSchool(new GroupPlan(), party, now, Trainer));
        Assert.True(party[0].TrainLeaveUntil > now);
        Assert.True(party[1].TrainLeaveUntil < now);      // that one's trainer is far away: with all of us, later
    }

    [Theory]
    [InlineData("no_way", 60)]          // a giver behind the mountains stays there
    [InlineData("too_strong", 15)]
    public void WhatNobodyCanWalkTo_StaysOnTheShelfLonger(string reason, int minutes) =>
        Assert.Equal(minutes, QuestPlanner.ShelfMinutes(reason));

    [Theory]
    [InlineData(120f, 180)]
    [InlineData(1550f, 387)]        // seven yards a second and something in between
    [InlineData(9000f, 900)]
    public void ThePartyGetsTheTimeItNeedsToMeet(float yards, int seconds) =>
        Assert.Equal(seconds, (int)GroupCoordinator.TimeToMeet(yards).TotalSeconds);

    [Fact]
    public void WhereItFell_NobodyIsSentAgainForAWhile()
    {
        var id = new BotIdentity { NormalRules = true };
        var now = DateTime.UtcNow;
        id.RecordDeath(-27, -1928, 1);
        Assert.True(id.FellHere(1, 30, -1900, 1));           // no hunting ground for now
        Assert.False(id.FellHere(1, 30, -1900, 2));          // a quest gets a second try
        id.RecordDeath(-55, -1974, 1);
        Assert.True(id.FellHere(1, 30, -1900, 2));
        Assert.False(id.FellHere(1, 200, -1900, 2));         // the other end of the camp
        Assert.False(id.FellHere(0, 30, -1900, 2));
        var kept = new BotIdentity { NormalRules = true };
        BotMemory.Read(kept, BotMemory.Write(id), now);      // a restart does not wipe it out
        Assert.True(kept.FellHere(1, 30, -1900, 2));
        Assert.False(id.FellHere(1, 30, -1900, 1, now.AddMinutes(50)));
        id.GroupId = 7;                                 // a party decides for itself
        Assert.False(id.FellHere(1, 30, -1900, 1));
        var raider = new BotIdentity();
        raider.RecordDeath(0, 0, 1);
        Assert.False(raider.FellHere(1, 0, 0, 1));
    }

    [Fact]
    public void ThreeTimesTheSameLedge_IsProof()
    {
        var id = new BotIdentity();
        var t = DateTime.UtcNow;
        foreach (float x in new[] { 0f, 6f, 0f })
        {
            id.NoteWedge(new Vec4(x, 0, 0, 0), t = t.AddMinutes(2.5));
            id.WedgeStreak = 0;                 // a hop of six yards ends the streak, not the proof
        }
        Assert.Equal(3, id.WedgesHere);
        id.NoteWedge(new Vec4(300, 0, 0, 0), t = t.AddMinutes(2.5));
        Assert.Equal(1, id.WedgesHere);         // somewhere else
        id.NoteWedge(new Vec4(300, 0, 0, 0), t.AddMinutes(20));
        Assert.Equal(1, id.WedgesHere);         // long ago
    }

    [Fact]
    public void ThePartyWaits_AsLongAsTheOneOnAnErrandComesNearer()
    {
        var now = DateTime.UtcNow;
        var party = Party(0, 5, 10, 15, 20);
        var pupil = party[0];
        pupil.SetGoal(Goal.Training, "to_trainer");
        pupil.Train = new TrainScratch { TrainerPos = new Vec4(1000, 0, 0, 0) };
        pupil.LastProgressUtc = now.AddMinutes(-5);
        Assert.True(GroupCoordinator.AnyRecovering(party, now));
        Sense(pupil, 1, x: 500);
        Assert.True(GroupCoordinator.AnyRecovering(party, now.AddSeconds(80)));
        Assert.True(GroupCoordinator.AnyRecovering(party, now.AddSeconds(160)));       // stands since 80 seconds: a fight, a rest
        Assert.False(GroupCoordinator.AnyRecovering(party, now.AddSeconds(175)));      // no step nearer for a minute and a half
        pupil.SetGoal(Goal.Questing, "hold");
        Assert.False(GroupCoordinator.AnyRecovering(party, now.AddSeconds(180)));
        pupil.SetGoal(Goal.Training, "to_trainer");
        Assert.True(GroupCoordinator.AnyRecovering(party, now.AddSeconds(600)));       // the next trip to the same place
        Sense(pupil, 0, x: 700);
        Assert.False(GroupCoordinator.AnyRecovering(party, now.AddSeconds(176)));      // not one of ours: as before
    }

    [Theory]
    [InlineData(100, 0, true)]      // a hundred yards behind, nobody near
    [InlineData(100, 90, false)]    // one of us is with them
    [InlineData(20, 0, false)]      // in reach of the others
    public void WhoFightsAloneInADungeon_GetsHelp(float straggler, float second, bool help)
    {
        var (visit, party) = Chasm(389, 0);
        Sense(party[1], 1, level: 14, x: second, map: 389);
        Sense(party[0], 1, level: 14, x: straggler, map: 389);
        party[0].InCombat = true;
        var order = DungeonDriver.Decide(visit, party);
        Assert.Equal(help ? (DungeonStage.Help, straggler) : (DungeonStage.Rest, 0f), (order.Stage, order.At.X));
    }

    [Theory]
    [InlineData(30, true)]       // where the tank stood before the fight
    [InlineData(8, false)]       // a step aside
    public void InADungeonNobodyWalksOnToWhereTheTankStood(float moved, bool dropped)
    {
        var m = Bot(1, 10);
        Sense(m, 1, map: 389);
        m.SetGoal(Goal.Questing, "dgn_gather");
        m.GroupOrder = GroupOrder.Dungeon(3, DungeonStage.Gather, new Vec4(100, 0, 0, 389), 389);
        m.Pending = new Outstanding { CommandType = "MOVE_TO", Order = m.GroupOrder, DeadlineUtc = DateTime.UtcNow.AddMinutes(5) };
        m.GroupOrder = GroupOrder.Dungeon(3, DungeonStage.Rest, new Vec4(100 + moved, 0, 0, 389), 389);
        Assert.Equal(dropped, m.WalksForAnOldOrder(DateTime.UtcNow.AddSeconds(3)));
    }

    [Fact]
    public void AMeetingPlace_IsWhereSomebodyStands()
    {
        var party = Party(652.3f, 655, 640, 0, 60);
        var place = GroupCoordinator.RejoinAt(new GroupPlan(), party, DateTime.UtcNow);
        Assert.Contains(party, m => m.Pos.X == place!.Value.X);
    }

    [Fact]
    public void APartyThatIsTogetherAgain_DoesNotWalkOnToTheMeetingPlace()
    {
        var now = DateTime.UtcNow;
        var plan = new GroupPlan();
        Assert.NotNull(GroupCoordinator.RejoinAt(plan, Party(650, 655, 640, 0, 60), now));
        Assert.NotNull(GroupCoordinator.RejoinAt(plan, Party(400, 405, 390, 300, 310), now.AddSeconds(40)));
        Assert.Null(GroupCoordinator.RejoinAt(plan, Party(350, 355, 340, 330, 345), now.AddSeconds(50)));     // the few came towards the many
    }

    [Fact]
    public void WhoCouldNotLearn_DoesNotCallThePartyAgainAtOnce()
    {
        var m = Bot(1);
        m.Identity!.HasUnlearnedSpells = true;
        Assert.True(GroupCoordinator.CanLearn(m, DateTime.UtcNow));
        m.Identity.TrainCooldownUntil = DateTime.UtcNow.AddMinutes(5);
        Assert.False(GroupCoordinator.CanLearn(m, DateTime.UtcNow));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void TheGhostNamesItsBody(int normalRules, bool known)
    {
        var m = Bot(normalRules);
        m.Sense(new BotStateSnapshot { NormalRules = normalRules == 1, IsDead = true, MapId = 0, X = 500, Y = 500, Level = 7, StateUtc = DateTime.UtcNow });
        m.ObserveCorpseRun(new BotEvent { EventType = "CORPSE_RUN", Data = "phase=walk|x=10.0|y=20.0|z=30.0|gap=600" });
        Assert.Equal(known ? 10f : 500f, m.FallenAt.X);
    }

    // Dec 28, 2026, 03:43: a priest who had not learned the second rank of the heal tried it once a second.
    [Theory]
    [InlineData("reason=unknown_spell", true)]
    [InlineData("too_far", false)]
    public void ASpellNotLearnedYet_PutsTheQuestAsideAtOnce(string reason, bool aside)
    {
        var (planner, quest) = PriestsQuest();
        var ctx = Bot(1);
        Sense(ctx, 1, supplies: 0);
        ctx.QuestLog[5625] = new QuestLogEntry { Status = 3 };
        ctx.Quest = new QuestScratch { Active = quest };
        ctx.Quest.Batch.Add(quest);
        ctx.SetStep("casting");
        ctx.Failure = new WaitFailure { CommandType = "QUEST_CAST", Reason = reason, Utc = DateTime.UtcNow };
        planner.PlanNext(ctx, new BotStateSnapshot());
        Assert.Equal(aside, ctx.Identity!.DeferredQuestIds.ContainsKey(5625));

        var member = Bot(1, 4);
        Sense(member, 1, supplies: 0, x: 1);
        member.QuestLog[5625] = new QuestLogEntry { Status = 3 };
        member.GroupOrder = GroupOrder.Errand(1, 5625, 12427, new Vec4(0, 0, 0, 0));
        member.Failure = new WaitFailure { CommandType = "QUEST_CAST", Reason = reason, Utc = DateTime.UtcNow };
        planner.PlanNext(member, new BotStateSnapshot());
        Assert.Equal(aside, member.Failure != null);        // left there for the party's planner to read
    }

    // Dec 28, 2026: a club for five sleeping peons, and nobody knew that it was meant for them.
    [Fact]
    public void AThingHandedOutBelongsOnTheCreatureTheQuestNames()
    {
        var node = new QuestNode { QuestId = 5441, Objectives = [new QuestObjective { Slot = 1, CreatureOrGOId = 10556, Count = 5 }] };
        Assert.True(QuestGraphLoader.UseOnWhomTheQuestNames(node, 19938));
        Assert.True(node.Objectives[0].IsCastObjective);
        Assert.False(QuestGraphLoader.UseOnWhomTheQuestNames(node, 1));     // said once
    }

    [Fact]
    public void NobodyToCastOn_LeadsToTheNextPlace()
    {
        var (planner, quest) = PriestsQuest();
        var whom = quest.Node.Objectives[0];
        whom.Count = 5;
        whom.SpawnPositions.AddRange([(0f, 0f, 0f), (200f, 0f, 0f)]);
        var ctx = Bot(1);
        Sense(ctx, 1, supplies: 0);
        ctx.QuestLog[5625] = new QuestLogEntry { Status = 3 };
        ctx.Quest = new QuestScratch { Active = quest, ActiveSlot = 1, DeedPlace = (0, 0, 0, 0, 12427) };
        ctx.Quest.Batch.Add(quest);
        ctx.SetStep("casting");
        ctx.Failure = new WaitFailure { CommandType = "QUEST_CAST", Reason = "reason=target_not_found", Utc = DateTime.UtcNow };
        planner.PlanNext(ctx, new BotStateSnapshot());
        Assert.Single(ctx.Quest.DeedSeen);
        Assert.Empty(ctx.Identity!.DeferredQuestIds);
        Assert.Equal("plan", ctx.Step);
    }

    // Dec 28, 2026, 05:03: the world went down, and a minute later the brain had no parties any more.
    [Theory]
    [InlineData(new[] { 2, 3 }, true)]      // one is gone, the others play on
    [InlineData(new int[0], false)]         // everybody is gone: the party waits for them
    [InlineData(new[] { 1 }, false)]
    public void APartyOutlivesTheWorldGoingDown(int[] connected, bool goesOn)
        => Assert.Equal(goesOn, GroupManager.GoesOnWithout([1, 2, 3, 4, 5], 1, connected.Contains));

    // Dec 28, 2026: three of five took "Lazy Peons" while the others were with the trainer, and the party did it twice.
    [Theory]
    [InlineData(3, 200, 0, true)]       // one carries it, work is left, the giver is near
    [InlineData(1, 200, 0, false)]      // the holder is done: nothing to share any more
    [InlineData(3, 500, 0, false)]      // too far to go back
    [InlineData(3, 200, 4, false)]      // four minutes later nobody has taken it: the party goes on
    public void WhoLacksThePartysQuest_GetsItFirst(int status, int yards, int minutesLater, bool goes)
    {
        var graph = new QuestGraphLoader(null!, NullLogger<QuestGraphLoader>.Instance);
        typeof(QuestGraphLoader).GetField("_quests", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(graph, new Dictionary<int, QuestNode>
        {
            [5441] = new() { QuestId = 5441, Title = "Lazy", MinLevel = 1, QuestLevel = 4, Giver = new() { NpcEntry = 11378, X = yards, Map = 0 } }
        });
        typeof(QuestGraphLoader).GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(graph, true);
        var members = Enumerable.Range(1, 3).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); m.Identity!.Level = 4; return m; }).ToList();
        members[1].QuestLog[5441] = new QuestLogEntry { Status = status };
        var plan = new GroupPlan();
        var now = DateTime.UtcNow;
        var first = GroupCoordinator.GiverForTheLate(plan, members[0], members, graph, now);
        var then = minutesLater == 0 ? first : GroupCoordinator.GiverForTheLate(plan, members[0], members, graph, now.AddMinutes(minutesLater));
        Assert.Equal(goes, then != null);
        foreach (var m in members) m.QuestLog[5441] = new QuestLogEntry { Status = 3 };
        Assert.Null(GroupCoordinator.GiverForTheLate(plan, members[0], members, graph, now.AddSeconds(30)));
    }

    [Theory]
    [InlineData(20, 0, true)]       // the next quest is offered by whom we stand with
    [InlineData(90, 0, false)]      // somebody down the road: the planner decides
    [InlineData(20, 17, false)]     // the log is nearly full
    public void WhatIsOfferedRightHere_IsTakenBeforeWeLeave(int yards, int carried, bool takes)
    {
        var graph = new QuestGraphLoader(null!, NullLogger<QuestGraphLoader>.Instance);
        typeof(QuestGraphLoader).GetField("_quests", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(graph, new Dictionary<int, QuestNode>
        {
            [318] = new() { QuestId = 318, Title = "Next", MinLevel = 1, QuestLevel = 4, Giver = new() { NpcEntry = 1378, X = yards, Map = 0 } }
        });
        typeof(QuestGraphLoader).GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(graph, true);
        var members = Enumerable.Range(1, 3).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); m.Identity!.Level = 4; return m; }).ToList();
        foreach (var m in members)
            for (int i = 0; i < carried; i++) m.QuestLog[9000 + i] = new QuestLogEntry { Status = 1 };
        var plan = new GroupPlan();
        var now = DateTime.UtcNow;
        Assert.Equal(takes, GroupCoordinator.GiverForTheLate(plan, members[0], members, graph, now) != null);
        Assert.Null(GroupCoordinator.GiverForTheLate(plan, members[0], members, graph, now.AddMinutes(2)));      // asked once, then on with it
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(2, 3)]
    public void APartyDaresWhatTheCoreAllowsIt(int members, int levels) => Assert.Equal(levels, GroupCoordinator.NormalTravelMargin(members));

    // Dec 28, 2026: quest 38 was put aside for an hour after two deaths, the server restarted, and the next way led to quest 38.
    [Fact]
    public void WhatBeatThemIsRememberedAfterARestart()
    {
        var now = DateTime.UtcNow;
        var before = new BotIdentity { Guid = 215, Level = 13 };
        before.DeferQuest(38, TimeSpan.FromMinutes(60));
        before.DeferQuest(39, TimeSpan.FromMinutes(5));
        before.DeferQuestUntilLevel(12, 18);
        before.QuestFailStreak[102] = 1;
        before.PathBlacklist[(-9913, 1590)] = 18;

        var after = new BotIdentity { Guid = 215, Level = 13 };
        BotMemory.Read(after, BotMemory.Write(before), now.AddMinutes(10));
        Assert.True(after.DeferredQuestIds.ContainsKey(38));
        Assert.False(after.DeferredQuestIds.ContainsKey(39));           // its time has run out
        Assert.Equal(15, after.DeferredQuestIds[12].RequiredLevel);
        Assert.Equal(1, after.QuestFailStreak[102]);
        Assert.Equal(18, after.PathBlacklist[(-9913, 1590)]);
        Assert.False(after.DeferredQuestIds[38].IsExpired(now.AddMinutes(59), 13));
        Assert.True(after.DeferredQuestIds[38].IsExpired(now.AddMinutes(61), 13));

        var grown = new BotIdentity { Guid = 215, Level = 15 };
        BotMemory.Read(grown, BotMemory.Write(before), now);
        Assert.False(grown.DeferredQuestIds.ContainsKey(12));           // strong enough by now
        Assert.Equal(0, BotMemory.Read(new BotIdentity(), "not json", now));
    }

    [Theory]
    [InlineData("phase=no_floor|x=-44.2|y=-2200.7|z=69.6|land=91.7|floor=-1.0", true)]
    [InlineData("phase=no_floor|x=1.0|y=1.0|z=69.6|land=70.7|floor=-1.0", false)]
    [InlineData("phase=no_way|x=1.0|y=1.0|z=69.6|floor=69.6", false)]
    public void InsideAHill(string report, bool buried) => Assert.Equal(buried, BotContext.Buried(report));

    // Dec 28, 2026: a level 8 shaman walked 770 yards to the teacher of beginners, twice, and learned nothing.
    [Theory]
    [InlineData(6, 8, false)]
    [InlineData(6, 7, true)]        // nothing new at 7: the lessons of level 6 are what is left
    [InlineData(6, 6, true)]
    [InlineData(60, 8, true)]
    [InlineData(0, 8, true)]        // unknown what it teaches
    [InlineData(6, 0, true)]        // nobody asked for a level
    public void ATrainerNeedsTheLessonsOfOurLevel(int teaches, int level, bool can)
        => Assert.Equal(can, SpellProgressionLoader.CanTeach(teaches, new SortedSet<int> { 1, 4, 6, 8, 10 }, level));

    private static (DungeonVisit Visit, List<BotContext> Party) Chasm(int map, float x)
    {
        var party = Enumerable.Range(1, 5).Select(g => { var m = Bot(1, g, 14); Sense(m, 1, level: 14, x: x, map: map); m.Identity!.ClassId = g == 3 ? 1 : 5; return m; }).ToList();
        return (new DungeonVisit
        {
            Entry = new DungeonEntry(389, "Test", 13, 18, "Horde", [1, 2]), Door = new Vec4(0, 0, 0, 1), TankGuid = 3,
            Bosses = [(1, new Vec4(100, 0, 0, 389)), (2, new Vec4(200, 0, 0, 389))]
        }, party);
    }

    [Fact]
    public void APartyGoesIntoADungeon_TheTankFirst()
    {
        var (visit, party) = Chasm(1, 300);
        Assert.Equal(3, DungeonDriver.TankOf(party).Guid);
        Assert.Equal(DungeonStage.ToDoor, DungeonDriver.Decide(visit, party).Stage);
        foreach (var m in party) Sense(m, 1, level: 14, x: 5, map: 1);
        Assert.Equal(DungeonStage.LeaderIn, DungeonDriver.Decide(visit, party).Stage);
        Sense(party[2], 1, level: 14, map: 389);
        Assert.Equal(DungeonStage.AllIn, DungeonDriver.Decide(visit, party).Stage);
        foreach (var m in party) Sense(m, 1, level: 14, map: 389);
        var step = DungeonDriver.Decide(visit, party);
        Assert.Equal((DungeonStage.Step, 100f), (step.Stage, step.At.X));
    }

    [Theory]
    [InlineData(true, false, DungeonStage.Rest)]         // out on a pull, forty yards ahead: they wait at the camp
    [InlineData(true, true, DungeonStage.Rest)]          // already hit out there, and on the way back
    [InlineData(false, false, DungeonStage.Gather)]      // it has reported: to the tank
    [InlineData(false, true, DungeonStage.Help)]         // no pull, it is caught alone
    public void WhileTheTankIsOut_TheOthersStay(bool stepping, bool hit, object stage)
    {
        var (visit, party) = Chasm(389, 0);
        var tank = DungeonDriver.TankOf(party);
        visit.TankGuid = tank.Guid;
        Sense(tank, 1, level: 14, x: 40, map: 389);
        tank.InCombat = hit;
        if (stepping) tank.Pending = new Outstanding { CorrelationId = 9, CommandType = "DUNGEON_STEP", ExpectedEvent = "DUNGEON_STEP_ACK", SentUtc = Now, DeadlineUtc = Now.AddMinutes(1) };
        Assert.Equal((DungeonStage)stage, DungeonDriver.Decide(visit, party).Stage);
    }

    [Fact]
    public void WhoNeedsRest_RestsAtTheCamp()
    {
        var (visit, party) = Chasm(389, 40);                        // the fight has carried them forty yards on
        visit.TankGuid = DungeonDriver.TankOf(party).Guid;
        DungeonDriver.Report(visit, "phase=pull|x=0.0|y=0.0|z=0.0|left=77", 389, DateTime.UtcNow.AddMinutes(-1));
        visit.FoughtUtc = Now;
        Assert.Equal(DungeonStage.Step, DungeonDriver.Decide(visit, party, Now.AddSeconds(9)).Stage);       // all well: on
        Sense(party[0], 1, level: 14, x: 40, map: 389, hp: 0.5f);
        Assert.Equal(DungeonStage.Rest, DungeonDriver.Decide(visit, party, Now.AddSeconds(2)).Stage);       // the loot first
        var back = DungeonDriver.Decide(visit, party, Now.AddSeconds(9));
        Assert.Equal((DungeonStage.Back, 0f), (back.Stage, back.At.X));
        Assert.Equal(DungeonStage.Rest, DungeonDriver.Decide(visit, party, Now.AddSeconds(50)).Stage);      // somebody cannot get there
        visit.BackUtc = null;
        foreach (var m in party) Sense(m, 1, level: 14, x: 3, map: 389, hp: 0.5f);
        Assert.Equal(DungeonStage.Rest, DungeonDriver.Decide(visit, party, Now.AddSeconds(9)).Stage);       // there
    }

    [Fact]
    public void ACampThatMoved_IsReachedByAllBeforeTheNextPull()
    {
        var (visit, party) = Chasm(389, 0);
        var tank = DungeonDriver.TankOf(party);
        visit.TankGuid = tank.Guid;
        DungeonDriver.Report(visit, "phase=moved|x=23.0|y=0.0|z=0.0|left=77", 389, DateTime.UtcNow.AddSeconds(1));
        var next = DungeonDriver.Decide(visit, party);              // the last state still says that the tank stands among them
        Assert.Equal((DungeonStage.Gather, 23f), (next.Stage, next.At.X));
        visit.TankSaid = (visit.TankSaid!.Value.At, DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal(DungeonStage.Step, DungeonDriver.Decide(visit, party).Stage);      // a newer state counts again
    }

    [Theory]
    [InlineData(0.7f, 0, false, DungeonStage.Rest)]      // somebody hurt
    [InlineData(1f, 30, false, DungeonStage.Gather)]     // somebody far away
    [InlineData(1f, 0, true, DungeonStage.Rest)]         // somebody dead
    [InlineData(1f, 5, false, DungeonStage.Step)]
    public void NoStepBeforeEverybodyIsReady(float hp, float away, bool dead, object stage)
    {
        var (visit, party) = Chasm(389, 0);
        Sense(party[0], 1, dead: dead, level: 14, x: away, map: 389, hp: hp);
        Assert.Equal((DungeonStage)stage, DungeonDriver.Decide(visit, party).Stage);
    }

    private static List<BotContext> Party(params float[] xs) => xs.Select((x, i) =>
    {
        var m = Bot(1, 10 + i);
        Sense(m, 1, x: x);
        return m;
    }).ToList();

    [Fact]
    public void ATornParty_MeetsWhereTheFewStand()
    {
        var plan = new GroupPlan();
        var now = DateTime.UtcNow;
        Assert.Null(GroupCoordinator.RejoinAt(plan, Party(0, 20, 60, 90, 95), now));             // strung out, not torn
        plan.SetPhase(GroupPhase.Objective);
        Assert.Null(GroupCoordinator.RejoinAt(plan, Party(0, 20, 60, 90, 130), now));            // hunting we spread out
        plan.SetPhase(GroupPhase.TravelToGiver);
        var place = GroupCoordinator.RejoinAt(plan, Party(650, 655, 640, 0, 60), now);
        Assert.Equal(0f, place!.Value.X);                                                         // the two at the gate
        Assert.Equal(place, GroupCoordinator.RejoinAt(plan, Party(80, 60, 70, 10, 30), now.AddSeconds(80)));   // the same place all the way
        Assert.Null(GroupCoordinator.RejoinAt(plan, Party(30, 20, 10, 10, 30), now.AddSeconds(90)));
        Assert.Null(plan.Rejoin);
    }

    [Fact]
    public void AWalkForAnOldOrder_IsDropped_ButNotForAPassingWhim()
    {
        var m = Bot(1, 10);
        Sense(m, 1);
        m.SetGoal(Goal.Questing, "start");
        var before = GroupOrder.ToNpc(GroupPhase.TravelToGiver, 10, 5, new Vec4(600, 0, 0, 0));
        var meeting = GroupOrder.DefendAt(10, new Vec4(5, 0, 0, 0));
        m.GroupOrder = before;
        m.Pending = new Outstanding { CommandType = "MOVE_TO", Order = before, DeadlineUtc = DateTime.UtcNow.AddMinutes(5) };
        Assert.False(m.WalksForAnOldOrder(DateTime.UtcNow.AddSeconds(30)));       // the same order still
        m.GroupOrder = GroupOrder.ToNpc(GroupPhase.Accept, 10, 5, new Vec4(600, 0, 0, 0));
        Assert.False(m.WalksForAnOldOrder(DateTime.UtcNow.AddSeconds(30)));       // another phase, the same place
        m.GroupOrder = meeting;
        Assert.False(m.WalksForAnOldOrder(DateTime.UtcNow));                      // only just said
        Assert.True(m.WalksForAnOldOrder(DateTime.UtcNow.AddSeconds(3)));
        var since = m.GroupOrderSince;
        m.GroupOrder = GroupOrder.None;      // every tick of the coordinator: all orders back, then given anew
        m.GroupOrder = meeting;
        Assert.Equal(since, m.GroupOrderSince);
        m.GroupOrder = before;
        Assert.False(m.WalksForAnOldOrder(DateTime.UtcNow.AddSeconds(3)));        // back to the first one
        m.GroupOrder = meeting;
        Sense(m, 0);
        Assert.False(m.WalksForAnOldOrder(DateTime.UtcNow.AddSeconds(3)));        // raids as before
    }

    [Fact]
    public void WhoCannotBeReached_IsNotWaitedForForever()
    {
        var plan = new GroupPlan();
        var now = DateTime.UtcNow;
        var torn = Party(650, 655, 640, 645, 0);
        Assert.NotNull(GroupCoordinator.RejoinAt(plan, torn, now));
        var turned = GroupCoordinator.RejoinAt(plan, torn, now.AddMinutes(4));                 // the many could not get there: the few come to them
        Assert.True(torn.Count(m => MathF.Abs(m.Pos.X - turned!.Value.X) <= GroupCoordinator.TogetherYards) >= 2);
        Assert.Null(GroupCoordinator.RejoinAt(plan, torn, now.AddMinutes(8)));
        Assert.Null(GroupCoordinator.RejoinAt(plan, torn, now.AddMinutes(9)));
        Assert.NotNull(GroupCoordinator.RejoinAt(plan, torn, now.AddMinutes(14)));
    }

    [Fact]
    public void NobodyThere_IsNotArrived()
    {
        var npc = new QuestNpcLocation { NpcEntry = 1, X = 1500 };
        var party = Party(0, 5, 10);
        foreach (var m in party) m.LastProgressUtc = DateTime.UtcNow.AddMinutes(-5);   // a long walk: no kill, no quest
        Assert.False(GroupCoordinator.AllWithinReach(party, npc, 15));
        Sense(party[0], 1, x: 1495);
        Assert.True(GroupCoordinator.AllWithinReach(party, npc, 15));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(300, false)]        // five minutes: nobody runs for one quest among many
    [InlineData(2700, true)]
    public void AQuestInAHurry_IsLeftWithItsGiver(int seconds, bool taken)
    {
        var quest = new QuestNode { QuestId = 1, LimitSeconds = seconds };
        Assert.Equal(taken, quest.CanBeDone(true));
        Assert.True(quest.CanBeDone(false));     // everybody else as before
    }

    [Theory]
    [InlineData(11, true, true, true)]          // Vagash (11, elite) for a warrior of 11: eleven defeats out of eleven
    [InlineData(14, true, true, true)]          // a rogue of 14: twice out of twice
    [InlineData(16, true, true, true)]
    [InlineData(17, true, true, false)]
    [InlineData(11, false, true, false)]        // a party
    [InlineData(11, true, false, false)]        // raids as before
    public void AnElite_IsNothingForOneAlone(int level, bool alone, bool normalRules, bool tooMuch)
    {
        ItemDropSource From(int entry, float chance, bool elite) => new() { CreatureEntry = entry, DropChance = chance, LevelMax = 11, Elite = elite, SpawnCount = 1 };
        var fang = new QuestItemReq { ItemId = 3627, Count = 1, DropSources = [From(1388, 100, true)] };
        var quest = new QuestNode { QuestId = 314, ItemObjectives = [fang] };
        Assert.Equal(tooMuch, quest.TooMuchAlone(level, alone, normalRules));
        var target = new QuestNode { QuestId = 1, Objectives = [new QuestObjective { CreatureOrGOId = 1388, Count = 1, EliteLevel = 11 }] };
        Assert.Equal(tooMuch, target.TooMuchAlone(level, alone, normalRules));
        fang.DropSources.Add(From(1127, 60, false));                    // an ordinary one has it too: to that one
        Assert.Equal((1127, false), (fang.BestDropSource!.CreatureEntry, quest.TooMuchAlone(level, alone, normalRules)));
    }

    [Theory]
    [InlineData(1, 8, true)]        // the warriors' quest
    [InlineData(0, 8, false)]       // boars
    [InlineData(1, 17, false)]      // the log is nearly full
    public void EightQuestsAreEnough_ButNotForOurOwnClass(int classMask, int inLog, bool room) =>
        Assert.Equal(room, QuestPlanner.RoomForOurClass(new QuestNode { ClassMask = classMask }, true, inLog));

    [Theory]
    [InlineData(1, true, 1000f)]
    [InlineData(0, true, 100f)]
    [InlineData(1, false, 100f)]
    public void ForOurOwnClass_WeCrossTheTown(int classMask, bool normalRules, float yards) =>
        Assert.Equal(yards, QuestPlanner.LocalYards(new QuestNode { ClassMask = classMask }, normalRules));

    [Fact]
    public void AQuestFromSeveralGivers_ComesFromTheNearest()
    {
        QuestNpcLocation At(int npc, float x) => new() { NpcEntry = npc, Map = 1, X = x };
        var quest = new QuestNode { QuestId = 1505, Giver = At(3063, 0), TurnIn = At(5810, 2500) };
        Assert.Same(quest, quest.GivenNear((1, 5000, 0)));                // one giver only
        quest.OtherGivers.Add(At(3169, 3000));
        quest.OtherGivers.Add(At(3354, 5000));
        var orgrimmar = quest.GivenNear((1, 4900, 0));
        Assert.Equal((3354, 5810, 1505), (orgrimmar.Giver!.NpcEntry, orgrimmar.TurnIn!.NpcEntry, orgrimmar.QuestId));
        Assert.Same(orgrimmar, quest.GivenNear((1, 5100, 0)));            // always the same object
        Assert.Same(quest, quest.GivenNear((1, 100, 0)));
        Assert.Same(quest, quest.GivenNear(null));                        // raids as before
        Assert.Equal(3063, quest.Giver!.NpcEntry);
    }

    [Fact]
    public void APlaceWhereNobodyStands_IsTheNextBoss()
    {
        var (visit, _) = Chasm(389, 0);
        DungeonDriver.Report(visit, "phase=moved", 389, Now);
        DungeonDriver.Report(visit, "phase=pull", 389, Now);
        Assert.Equal((0, 1, 2), (visit.Next, visit.Pulls, visit.Steps));
        DungeonDriver.Report(visit, "phase=there", 389, Now);
        DungeonDriver.Report(visit, "phase=there", 389, Now);
        Assert.Equal("cleared", visit.Over);
    }

    private static (DungeonVisit Visit, List<BotContext> Party) Cleared()
    {
        var (visit, party) = Chasm(389, 200);
        var left = new DungeonVisit { Entry = visit.Entry, Door = visit.Door, TankGuid = 3, Bosses = visit.Bosses, Exit = new Vec4(1, 2, 3, 389) };
        DungeonDriver.Report(left, "phase=there", 389, Now);
        DungeonDriver.Report(left, "phase=there", 389, Now);
        return (left, party);
    }

    [Fact]
    public void AfterTheLastBoss_ThePartyGoesBackOutTogether()
    {
        var (visit, party) = Cleared();
        Assert.False(DungeonDriver.Finished(visit, party));
        var back = DungeonDriver.Decide(visit, party);
        Assert.Equal((DungeonStage.Step, 1f), (back.Stage, back.At.X));                  // step by step, as on the way in
        DungeonDriver.Report(visit, "phase=moved", 389, Now);
        Assert.False(visit.AtExit);
        DungeonDriver.Report(visit, "phase=there", 389, Now);
        Assert.Equal((DungeonStage.Out, 2), (DungeonDriver.Decide(visit, party).Stage, visit.Next));
        foreach (var m in party.Take(4)) Sense(m, 1, level: 14, map: 1);
        Assert.False(DungeonDriver.Finished(visit, party));                              // one is still inside
        Assert.Equal(DungeonStage.Out, DungeonDriver.Decide(visit, party).Stage);
        Sense(party[4], 1, level: 14, map: 1);
        Assert.True(DungeonDriver.Finished(visit, party));
        Assert.True(DungeonDriver.Finished(new DungeonVisit { Entry = visit.Entry, Door = visit.Door, TankGuid = 3, Bosses = visit.Bosses, Over = "cleared" }, party));   // no way out known
    }

    [Fact]
    public void AfterARestart_NobodyTakesAStepBeforeAllAreBack()
    {
        var (visit, party) = Chasm(389, 0);
        Assert.Equal(DungeonStage.Rest, DungeonDriver.Decide(visit, party.Take(1).ToList()).Stage);
        Assert.Equal(DungeonStage.Rest, DungeonDriver.Decide(visit, party.Where(m => m.Guid != 3).ToList()).Stage);     // the tank is missing
        Assert.Equal(DungeonStage.Step, DungeonDriver.Decide(visit, party).Stage);
    }

    [Fact]
    public void AVisitIsWrittenDown_AndGoesOnWhereItWas()
    {
        var (visit, _) = Chasm(389, 0);
        string before = DungeonVisit.Write(visit.Note(default));
        Assert.Equal(before, DungeonVisit.Write(visit.Note(default)));                   // the same text as long as nothing happens
        DungeonDriver.Report(visit, "phase=pull", 389, Now);
        DungeonDriver.Report(visit, "phase=there", 389, Now);
        (visit.Deaths, visit.Wipes) = (2, 1);
        visit.Down.Add(4);
        var page = System.Text.Json.JsonSerializer.Deserialize<DungeonVisit.Page>(DungeonVisit.Write(visit.Note(DateTime.UtcNow)))!;
        var (again, _) = Chasm(389, 0);
        again.Restore(page);
        Assert.Equal((1, 1, 2, 1, true), (again.Next, again.Pulls, again.Deaths, again.Wipes, again.Down.Contains(4)));
        Assert.Equal(visit.StartedUtc, again.StartedUtc);
        Assert.NotEqual(before, DungeonVisit.Write(again.Note(default)));
    }

    [Fact]
    public void APartyInsideWithoutAVisit_TakesItUp()
    {
        var (_, party) = Chasm(389, 0);
        Assert.Equal(389, DungeonDriver.StandsInside(party, 5));
        Assert.Equal(389, DungeonDriver.StandsInside(party.Take(1).ToList(), 5));       // the first one back is held already
        Assert.Null(DungeonDriver.StandsInside(party.Take(4).ToList(), 4));
        Assert.Null(DungeonDriver.StandsInside([], 5));
        foreach (var m in party) Sense(m, 1, level: 14, dead: true, map: 389);
        Assert.Null(DungeonDriver.StandsInside(party, 5));                               // only bodies in there
        foreach (var m in party) Sense(m, 1, level: 14, map: 1);
        Assert.Null(DungeonDriver.StandsInside(party, 5));
        foreach (var m in party) Sense(m, 0, level: 14, map: 389);
        Assert.Null(DungeonDriver.StandsInside(party, 5));                               // raids as before
    }
}

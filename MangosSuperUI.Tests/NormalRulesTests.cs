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
        ctx.LastProgressUtc = DateTime.UtcNow.AddMinutes(-5);
        ctx.ObserveCorpseRun(new BotEvent { EventType = "RESPAWN" });
        Assert.True(ctx.TimeSinceProgressSec < 10);          // the time as a ghost makes nobody "stuck"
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

    [Theory]
    [InlineData("phase=ship_tram_way", false)]          // still on foot
    [InlineData("phase=ship_tram_in", true)]
    [InlineData("phase=ship_tram_there", true)]         // out, but the others are not
    [InlineData("phase=ship_aboard|entry=5", true)]
    public void WhileSomeRide_TheLastOrderStands(string news, bool stands)
    {
        var here = Bot(1, guid: 1);
        var rider = Bot(1);
        Sense(here, 1);
        Sense(rider, 1, x: 5000);
        var plan = new GroupPlan { LastOrder = GroupOrder.DefendAt(1, new Vec4(7, 7, 7, 0)) };
        rider.ObserveRide(news, DateTime.UtcNow);
        Assert.Equal(stands, GroupCoordinator.Riding(plan, [here, rider], DateTime.UtcNow));
        if (stands) Assert.Equal(7, GroupCoordinator.DriveGroup(plan, [here, rider], 1, null!, null!, null!, null!, null!).TargetPos.X);
        rider.ObserveRide("phase=ship_tram_out", DateTime.UtcNow);
        Assert.False(GroupCoordinator.Riding(plan, [here, rider], DateTime.UtcNow.AddSeconds(10)));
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
    [InlineData(1, 60, 1)]          // dead sixty yards before the smith of Moonbrook
    [InlineData(1, 900, 0)]         // a wolf far away on the road is not his fault
    [InlineData(0, 60, 0)]
    public void ADeathBesideTheMerchant_SendsTheNextTripElsewhere(int normalRules, float away, int closed)
    {
        var ctx = Bot(normalRules);
        Sense(ctx, normalRules, dead: true, x: 0);
        ctx.SetGoal(Goal.Maintenance, "died");
        ctx.Service = new ServiceScratch { TargetNpcEntry = 1669, TargetPos = new Vec4(away, 0, 0, ctx.MapId) };
        Maintenance().PlanNext(ctx, new BotStateSnapshot());
        Assert.Null(ctx.Service);
        Assert.Equal(closed, ctx.Identity!.ClosedShops(DateTime.UtcNow).Count);
    }

    [Theory]
    [InlineData(1, true, true, true)]
    [InlineData(1, false, true, false)]     // alive: the walk goes on
    [InlineData(1, true, false, false)]     // running to the body, no errand any more
    [InlineData(0, true, true, false)]
    public void DeadOnTheWayToAMerchant_EndsTheWalk(int normalRules, bool dead, bool errand, bool ends)
    {
        var ctx = Bot(normalRules);
        Sense(ctx, normalRules, dead: dead);
        ctx.SetGoal(Goal.Maintenance, "vendor");
        if (errand) ctx.Service = new ServiceScratch { TargetNpcEntry = 1669, TargetPos = new Vec4(60, 0, 0, ctx.MapId), Phase = VendorPhase.Route };
        ctx.Pending = new Outstanding { CorrelationId = 4, CommandType = "MOVE_TO", ExpectedEvent = "TASK_COMPLETE", SentUtc = Now, DeadlineUtc = Now.AddMinutes(3) };
        Assert.Equal(ends, BotBrain.DiedOnAnErrand(ctx));
    }

    [Fact]
    public void AMerchantLeftOut_StaysSoOverARestart()
    {
        BotIdentity before = new(), after = new();
        before.ShopsBeyondReach.Add((new Vec4(-10957, 1495, 50, 0), Now.AddMinutes(40)));
        before.ShopsBeyondReach.Add((new Vec4(1, 2, 3, 1), Now.AddMinutes(5)));
        BotMemory.Read(after, BotMemory.Write(before), Now.AddMinutes(10));
        Assert.Equal(new Vec4(-10957, 1495, 50, 0), Assert.Single(after.ClosedShops(Now.AddMinutes(10))));
    }

    [Theory]
    [InlineData(1, "too_strong", 1, 5)]         // out of the choice: the next one at once
    [InlineData(1, "deadline", 0, 300)]
    [InlineData(0, "too_strong", 0, 300)]
    public void ARefusedRoadToTheMerchant_AsksTheNextOneSoon(int normalRules, string reason, int closed, int seconds)
    {
        var ctx = Bot(normalRules);
        Sense(ctx, normalRules);
        ctx.SetGoal(Goal.Maintenance, "vendor");
        ctx.Service = new ServiceScratch { TargetNpcEntry = 1669, TargetPos = new Vec4(400, 0, 0, ctx.MapId), Phase = VendorPhase.Route, StartedUtc = DateTime.UtcNow, Nearest = 100 };
        ctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = reason, Utc = DateTime.UtcNow };
        Maintenance().PlanNext(ctx, new BotStateSnapshot());
        Assert.Equal(closed, ctx.Identity!.ClosedShops(DateTime.UtcNow).Count);
        Assert.InRange((ctx.Identity.VendorCooldownUntil!.Value - DateTime.UtcNow).TotalSeconds, seconds - 5, seconds);
    }

    [Theory]
    [InlineData(1, 40, "PhysicalAdvanceFresh")]     // a fight and a meal on the road
    [InlineData(1, 90, "OutcomeStale")]
    [InlineData(0, 40, "OutcomeStale")]
    public void AFightOnTheRoad_IsNotStuck(int normalRules, int still, string expected)
    {
        var ctx = Bot(normalRules);
        ctx.LastProgressUtc = Now.AddMinutes(-7);
        ctx.LastPhysicalAdvanceUtc = Now.AddSeconds(-still);
        ctx.LastPhysicalAdvanceBridgeSessionId = ctx.BridgeSessionId;
        Assert.Equal(expected, BotBrain.ClassifyWedgeGate(ctx, Now).ToString());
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
        if (normalRules == 0) return;
        // "No way" is said once, after the whole way was searched; both are out of reach now, and nobody is sent there again (FAULTS 272).
        ctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = "no_way" };
        Assert.Null(Sent(planner.PlanNext(ctx, new BotStateSnapshot())));
        Assert.Equal(new[] { 21, 22 }, ctx.Identity!.TrainersBeyondReach.Order());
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
        members[1].DeadlyPlace = (300, 0, DateTime.UtcNow);
        Assert.Equal("too_strong_there", GroupCoordinator.NoWayThere(members, 300, 5, DateTime.UtcNow));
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

    [Fact]
    public void AQuestRefusedAgainAndAgain_IsAskedForLessAndLess()
    {
        var id = new BotIdentity();
        Assert.Equal([2, 20, 60, 240, 240], Enumerable.Range(0, 5).Select(_ => (int)id.AskAgainIn(1679).TotalMinutes));
        Assert.Equal(2, id.AskAgainIn(436).TotalMinutes);
    }

    [Theory]
    [InlineData(-10, -60, true)]        // died again since it set out
    [InlineData(-300, -20, false)]      // on its way
    [InlineData(-300, -60, true)]       // broken off, still there
    public void WhoeverFell_MaySetOutAgain(int died, int setOut, bool again)
        => Assert.Equal(again, GrindPlanner.StillWhereItFell(Now.AddSeconds(died), Now.AddSeconds(setOut), Now));

    [Fact]
    public void ANewHunt_IsNotCalledFruitlessForTheTimeBefore()
    {
        var ctx = Bot(1, 1, 15);
        Sense(ctx, 1, level: 15, map: 1);
        ctx.LastKillUtc = DateTime.UtcNow.AddMinutes(-5);
        Assert.True(GoalSelector.LockIdleSeconds(ctx, DateTime.UtcNow) > 290);
        ctx.Identity!.GrindLockUntil = DateTime.UtcNow.AddMinutes(20);
        Assert.True(GoalSelector.LockIdleSeconds(ctx, DateTime.UtcNow) < 10);
        ctx.Identity.GrindLockUntil = DateTime.UtcNow.AddMinutes(30);                       // the same one, only longer
        Assert.True(GoalSelector.LockIdleSeconds(ctx, DateTime.UtcNow.AddMinutes(5)) > 290);

        // On the way to a hunting ground nobody is called off, and a break for nothing is not repeated (FAULTS 273).
        var id = ctx.Identity!;
        var later = DateTime.UtcNow.AddMinutes(6);
        Assert.True(GoalSelector.MayBreakOff(ctx, later));
        id.GrindRelocateMoveIssued = true;
        ctx.Pending = new Outstanding { CommandType = "MOVE_TO", SentUtc = later, DeadlineUtc = later.AddMinutes(9) };
        Assert.False(GoalSelector.MayBreakOff(ctx, later));
        ctx.Pending = null;
        Assert.True(GoalSelector.MayBreakOff(ctx, later));
        id.NormalRules = true;
        Assert.False(id.FreedForNothing(later));
        id.GrindLockFreedUtc = later;
        id.GrindLockUntil = later.AddMinutes(20);
        Assert.True(id.FreedForNothing(later.AddSeconds(1)));
        Assert.False(GoalSelector.MayBreakOff(ctx, later.AddMinutes(19)));
        Assert.True(GoalSelector.MayBreakOff(ctx, later.AddMinutes(21)));
    }

    private static QuestNode Work(int id, int map, float x, int level) =>
        new() { QuestId = id, Title = "Work", MinLevel = 1, QuestLevel = level, Giver = new() { Map = map, X = x, Y = -2600, Z = 96 } };

    [Theory]
    [InlineData(2, 6, 15, 1)]            // two left here, six over there
    [InlineData(3, 6, 15, null)]         // enough left here
    [InlineData(0, 5, 15, null)]         // not worth the journey
    [InlineData(0, 6, 9, null)]          // far below us
    public void WhoHasFinishedALand_LooksOverTheSea(int here, int there, int level, int? expected)
    {
        var quests = Enumerable.Range(1, here).Select(i => Work(i, 0, 100 * i, 16)).Concat(Enumerable.Range(20, there).Select(i => Work(i, 1, -500 + 10 * i, level)))
            .Append(Work(90, 1, 5000, 16)).ToList();
        var land = QuestPlanner.LandOverTheSea(quests, 0, 17, (_, _, _) => false);
        Assert.Equal(expected, land?.Place.Map);
        if (land is { } l) Assert.Equal(there, l.Quests);
        Assert.Null(QuestPlanner.LandOverTheSea(quests, 0, 17, (_, _, _) => true));
        Assert.Equal(there >= 6 && level > 12, QuestPlanner.LandOverTheSea(quests, 0, 17, (_, _, _) => false, _ => false, out string _) != null);       // too far away does not count as here
    }

    [Theory]
    [InlineData(5, 4, false)]           // undead, and the giver is an enemy of the Horde
    [InlineData(5, 0, true)]
    [InlineData(1, 0, true)]
    public void AnEnemy_GivesNoQuest(int race, int foeOf, bool expected)
    {
        var id = new BotIdentity { Race = race, Level = 15, NormalRules = true };
        var quest = Work(12, 0, -10509, 14);
        quest.Giver!.HostileMask = foeOf == 0 ? 0 : 4;
        Assert.Equal(expected, QuestPlanner.IsPickable(quest, id));
        quest.Giver.HostileMask = foeOf == 0 ? 0 : 2;
        Assert.True(QuestPlanner.IsPickable(quest, id));
    }

    [Fact]
    public void TheJourneyOverTheSea_IsKeptUntilTheOtherShore()
    {
        var now = DateTime.UtcNow;
        var ctx = Bot(1, 1, 17);
        Sense(ctx, 1, level: 17, map: 0);
        ctx.Identity!.Overseas = (new Vec4(-450, -2650, 96, 1), now.AddMinutes(60), 0, null);
        var kept = new BotIdentity();
        BotMemory.Read(kept, BotMemory.Write(ctx.Identity), now);
        Assert.Equal(1, kept.Overseas?.To.Map);

        var planner = new GrindPlanner(NullLogger<GrindPlanner>.Instance, Grounds((150, 15, 0)));
        var leg = planner.Sail(ctx, new BotStateSnapshot { MapId = 0, X = -450, Y = -2650 }, now);         // the same numbers on the wrong map are no arrival
        Assert.Equal("MOVE_TO", Assert.IsType<StepResult.Issue>(leg).Command.Type);
        ctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = "path_unsafe", Utc = now };
        Assert.NotNull(planner.Sail(ctx, new BotStateSnapshot { MapId = 0 }, now));
        Assert.Equal(1, ctx.Identity.Overseas?.Fails);
        ctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = "no_ship", Pier = new Vec4(-3800, -600, 5, 0), Utc = now };
        planner.Sail(ctx, new BotStateSnapshot { MapId = 0 }, now);
        Assert.Equal(-3800f, Assert.IsType<StepResult.Issue>(planner.Sail(ctx, new BotStateSnapshot { MapId = 0 }, now)).Command.Payload["x"]);                      // the harbour first
        Assert.Equal(-450f, Assert.IsType<StepResult.Issue>(planner.Sail(ctx, new BotStateSnapshot { MapId = 0, X = -3790, Y = -600 }, now)).Command.Payload["x"]);   // there: aboard
        Assert.Null(planner.Sail(ctx, new BotStateSnapshot { MapId = 1, X = -440, Y = -2650 }, now));
        Assert.Null(ctx.Identity.Overseas);
        Assert.True(ctx.Identity.OverseasNotBefore > now);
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

    [Theory]
    [InlineData(1, "MOVE_TO", 900, 480)]      // on the way: the eight minutes stay
    [InlineData(1, "MOVE_TO", 60, 120)]       // there: two minutes without a kill are the end, as before
    [InlineData(1, "SET_TASK", 900, 120)]
    [InlineData(0, "MOVE_TO", 900, 120)]
    public void AKillOnTheWayTakesNoTimeFromTheWalk(int normalRules, string command, float left, int seconds)
    {
        var ctx = Bot(normalRules);
        Sense(ctx, normalRules, x: 0);
        ctx.Target = new Vec4(left, 0, 0, ctx.MapId);
        var now = DateTime.UtcNow;
        Assert.Equal(now.AddSeconds(seconds), BotExecutor.AfterAKill(ctx, new Outstanding { CommandType = command, IsObjectiveGrind = true, DeadlineUtc = now.AddMinutes(8) }, now));
    }

    [Theory]
    [InlineData(223, 1, 18, 100, 20, 10, false, true)]
    [InlineData(224, 1, 18, 100, 20, 10, false, false)]     // the even ones go on as before, to compare
    [InlineData(223, 0, 18, 100, 20, 10, false, false)]     // the raid's characters
    [InlineData(-1, 1, 18, 100, 20, 10, false, false)]      // the planner of a party
    [InlineData(223, 1, 14, 100, 20, 10, false, false)]     // six levels below: not worth it
    [InlineData(223, 1, 19, 100, 20, 10, false, false)]     // one below: 9.7 deaths an hour
    [InlineData(223, 1, 18, 20, 20, 10, false, false)]      // worn gear
    [InlineData(223, 1, 18, 100, 3, 10, false, false)]      // full bags
    [InlineData(223, 1, 18, 100, 20, 200, false, false)]    // nothing left here
    [InlineData(223, 1, 18, 100, 20, 10, true, false)]      // fell here twice
    public void WhereTheHuntIsGood_OneStaysAWhile(int guid, int normalRules, int level, int durability, int free, int secondsSinceAKill, bool fell, bool stays)
    {
        var ctx = Bot(normalRules, guid, level: 20);
        Sense(ctx, normalRules, level: 20);
        ctx.Durability = durability;
        ctx.FreeSlots = free;
        ctx.LastKillUtc = DateTime.UtcNow.AddSeconds(-secondsSinceAKill);
        ctx.Identity!.NormalRules = normalRules == 1;
        ctx.Identity.Fallen.Add((ctx.Pos.X, ctx.Pos.Y, ctx.MapId, DateTime.UtcNow));       // once says little: most fall where they hunt
        if (fell) ctx.Identity.Fallen.Add((ctx.Pos.X, ctx.Pos.Y, ctx.MapId, DateTime.UtcNow));
        Assert.Equal(stays, QuestPlanner.WorthStaying(ctx, level, DateTime.UtcNow, 2));
        Assert.Equal(stays, QuestPlanner.WorthStaying(ctx, level, DateTime.UtcNow));    // odd numbers since Dec 30, 10:21, to compare
        Assert.False(QuestPlanner.WorthStaying(ctx, level, DateTime.UtcNow, 0));
    }

    // Dec 30, 2026, 15:13:56: one of the party decided for itself before the party's first order (FAULTS 301).
    [Theory]
    [InlineData(true, 10, true)]
    [InlineData(true, 200, false)]      // nobody says anything: the others may be gone
    [InlineData(false, 10, false)]
    public void OneOfAPartyWaitsForItsWord(bool grouped, int secondsOld, bool waits)
    {
        var ctx = Bot(1, 210, level: 21);
        ctx.NormalRules = true;
        ctx.Identity!.GroupId = grouped ? 13 : null;
        ctx.BornUtc = DateTime.UtcNow.AddSeconds(-secondsOld);
        Assert.Equal(waits, ctx.AwaitsTheParty(DateTime.UtcNow));
    }

    // Dec 30, 2026, 13:28: 2,318 copper, gear at 40 %, a lesson for 2,000 (FAULTS 297).
    [Theory]
    [InlineData(40, 2318, 2000, false)]
    [InlineData(40, 2900, 2000, true)]
    [InlineData(80, 2318, 2000, true)]
    [InlineData(0, 3300, 2000, false)]
    [InlineData(100, 1999, 2000, false)]
    public void TheSmithIsPaidBeforeALesson(int durability, int copper, int cost, bool pupil)
    {
        var ctx = Bot(1, 220, level: 23);
        ctx.Sense(new BotStateSnapshot { NormalRules = true, TrainCost = cost, Copper = (uint)copper, Level = 23, Durability = (uint)durability, Health = 100, MaxHealth = 100, StateUtc = DateTime.UtcNow });
        Assert.Equal(pupil, ctx.Identity!.HasUnlearnedSpells);
    }

    // Dec 30, 2026: five stays in three hours for ten characters, and half of all time on foot (FAULTS 296).
    [Theory]
    [InlineData(5, 30, 0f, 0, false, true)]
    [InlineData(4, 60, 0f, 0, false, true)]
    [InlineData(3, 30, 0f, 0, false, false)]        // too few of them
    [InlineData(5, 75, 0f, 0, false, false)]        // too slow: the first are forgotten
    [InlineData(5, 30, 200f, 0, false, true)]       // a herd stands far apart
    [InlineData(5, 30, 300f, 0, false, false)]      // killed elsewhere
    [InlineData(5, 30, 0f, 41, false, false)]       // long enough
    [InlineData(5, 30, 0f, 120, false, true)]       // that was long ago
    [InlineData(5, 30, 0f, 20, false, true)]
    [InlineData(5, 30, 0f, 0, true, false)]         // found nothing here a moment ago
    public void BeforeALongWalk_OneHuntsOnWhereItIsGood(int kills, int secondsBetween, float away, int minutesHere, bool foundNothing, bool stays)
    {
        var now = DateTime.UtcNow;
        var ctx = Bot(1, 223, level: 20);
        Sense(ctx, 1, level: 20);
        ctx.Durability = 100;
        ctx.FreeSlots = 20;
        ctx.Identity!.NormalRules = true;
        ctx.LastKillUtc = now;
        for (int i = 0; i < kills; ++i) ctx.KillsLately.Add((now.AddSeconds(-i * secondsBetween - 25), 1000 + (i == 1 ? 1 : 0), ctx.Pos.X + away, ctx.Pos.Y, ctx.MapId));
        if (minutesHere > 0) ctx.Staying = (now.AddMinutes(-minutesHere), now.AddMinutes(minutesHere > 100 ? -26 : -5));
        if (foundNothing) ctx.NoStayBefore = now.AddMinutes(4);
        Assert.Equal(stays ? (1000, kills - 1) : ((int, int)?)null, QuestPlanner.GoodHunt(ctx, _ => 17, now, 1));
        Assert.Null(QuestPlanner.GoodHunt(ctx, _ => 12, now, 1));      // eight levels below
    }

    // Broken gear and the next smith 3,400 yards away: neither was the stone used nor the way walked (Dec 30, 2026, Berensteel, FAULTS 262).
    [Theory]
    [InlineData(0, true, null, true)]             // the own stone: the walk is not begun, the brain hearths next
    [InlineData(0, false, "MOVE_TO", false)]      // it is still cooling: on foot
    [InlineData(20, true, null, false)]           // worn, not broken: as before
    public void BrokenGearAndTheSmithFarAway(int durability, bool stone, string? sent, bool hearths)
    {
        var planner = Maintenance(Zones(Shop(31, 3400, 1, smith: true)));
        var ctx = Bot(1, level: 40);
        Sense(ctx, 1, level: 40);
        ctx.Inn = (ctx.MapId, 9000, 0);
        ctx.StoneReady = stone;
        ctx.Durability = durability;
        ctx.SetGoal(Goal.Maintenance, "start");
        Assert.Equal(sent, Sent(planner.PlanNext(ctx, new BotStateSnapshot()))?.Type);
        Assert.Equal(hearths, BotBrain.HearthsForTheSmith(ctx, DateTime.UtcNow));
    }

    // Broken gear, every way to a smith refused: home by the own stone, a town has a smith (Dec 29, 2026, Xanstrider, FAULTS 247).
    [Theory]
    [InlineData(0, 1500, false, true)]
    [InlineData(20, 1500, false, false)]   // worn, not broken
    [InlineData(0, 100, false, false)]     // the inn is next door
    [InlineData(0, 1500, true, false)]     // a party goes to the smith together
    public void BrokenGearAndNoWayToASmith_TheOwnStone(int durability, float away, bool grouped, bool home)
    {
        var ctx = Bot(1);
        Sense(ctx, 1, supplies: 0);
        ctx.Inn = (ctx.MapId, ctx.Pos.X + away, ctx.Pos.Y);
        ctx.StoneReady = true;
        ctx.Durability = durability;
        ctx.Identity!.GroupId = grouped ? 7 : null;
        Assert.False(BotBrain.HearthsForTheSmith(ctx, DateTime.UtcNow));
        ctx.NoWayToSmithUtc = DateTime.UtcNow;
        Assert.Equal(home, BotBrain.HearthsForTheSmith(ctx, DateTime.UtcNow));
        Assert.False(BotBrain.HearthsForTheSmith(ctx, DateTime.UtcNow.AddMinutes(3)));
    }

    // The walk to the smith came no nearer in its time (Dec 30, 2026, Forumsprime, FAULTS 300).
    [Theory]
    [InlineData(0, 0f, true)]
    [InlineData(20, 0f, false)]      // worn, not broken: again in five minutes, as before
    [InlineData(0, 100f, false)]     // it came nearer: the walk goes on
    public void AWalkToTheSmithThatComesNoNearer_TheOwnStone(int durability, float nearer, bool hearths)
    {
        var planner = Maintenance(Zones(Shop(31, 1800, 1, smith: true)));
        var ctx = Bot(1, level: 40);
        Sense(ctx, 1, level: 40);
        ctx.Inn = (ctx.MapId, 9000, 0);
        ctx.StoneReady = true;
        ctx.Durability = durability;
        ctx.SetGoal(Goal.Maintenance, "start");
        Assert.Equal("MOVE_TO", Sent(planner.PlanNext(ctx, new BotStateSnapshot()))?.Type);
        Assert.False(BotBrain.HearthsForTheSmith(ctx, DateTime.UtcNow));
        ctx.Pos = new Vec3(ctx.Pos.X + nearer, ctx.Pos.Y, ctx.Pos.Z);
        ctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = "deadline", Utc = DateTime.UtcNow };
        planner.PlanNext(ctx, new BotStateSnapshot());
        Assert.Equal(hearths, BotBrain.HearthsForTheSmith(ctx, DateTime.UtcNow));
    }

    // Home again by the stone: the smith beside the inn is open, the one far away stays closed.
    [Fact]
    public void AtTheInnTheOwnTownIsOpenAgain()
    {
        var ctx = Bot(1);
        ctx.Inn = (ctx.MapId, 5000, 100);
        ctx.Identity!.ShopsBeyondReach.Add((new Vec4(5030, 130, 0, ctx.MapId), DateTime.UtcNow.AddHours(1)));
        ctx.Identity.ShopsBeyondReach.Add((new Vec4(7000, 130, 0, ctx.MapId), DateTime.UtcNow.AddHours(1)));
        ctx.ObserveHearth("phase=refused|reason=state", DateTime.UtcNow);
        Assert.Equal(2, ctx.Identity.ClosedShops(DateTime.UtcNow).Count);
        ctx.ObserveHearth("phase=done", DateTime.UtcNow);
        Assert.Equal(7000, Assert.Single(ctx.Identity.ClosedShops(DateTime.UtcNow)).X);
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
    [InlineData(true, true, 256, true)]         // one pile for five, one after the other (FAULTS 311)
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

    [Fact]
    public void ThePlannerPutsEverythingForThatPlaceAside()
    {
        var (planner, _) = PriestsQuest();
        var ctx = Bot(1, 1); Sense(ctx, 1, supplies: 0, x: 0);
        var id = ctx.Identity!; id.GroupId = null; id.Level = 23;
        BatchQuest Carried(int quest, float x) => new() { QuestId = quest, Accepted = true, Node = new QuestNode { QuestId = quest, Title = "q", TurnIn = new() { X = x, Y = 0, Z = 0, Map = ctx.MapId },
            Objectives = [new QuestObjective { Slot = 1, CreatureOrGOId = 5, Count = 1 }] } };
        var first = Carried(1, 2000); var second = Carried(2, 2040); var elsewhere = Carried(3, 5000);
        foreach (var b in new[] { first, second, elsewhere }) ctx.QuestLog[b.QuestId] = new QuestLogEntry { Status = 1 };
        for (int time = 1; time <= 2; time++)
        {
            foreach (var b in new[] { first, second, elsewhere }) b.Failed = false;
            ctx.SetGoal(Goal.Questing, "to_turnin");
            ctx.Quest = new QuestScratch { Active = first };
            ctx.Quest.Batch.AddRange([first, second, elsewhere]);
            ctx.Pos = new Vec3(300 * time, 0, 0);
            ctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = "too_strong", Dest = new Vec4(2000, 0, 0, ctx.MapId), Utc = DateTime.UtcNow };
            planner.PlanNext(ctx, new BotStateSnapshot());
            Assert.True(first.Failed);
            Assert.Equal(time == 2, second.Failed);
            Assert.False(elsewhere.Failed);
        }
        Assert.Equal(new[] { 1, 2 }, id.GivenUp.Keys.OrderBy(q => q));
        Assert.All(id.GivenUp.Values, level => Assert.Equal(24, level));
    }

    // FAULTS 325, the parties: five times to Freewind Post, and turned back every time.
    [Fact]
    public void APartyTurnedBackTwiceWaitsForALevel()
    {
        var party = new List<BotContext> { Bot(1, 1, 24), Bot(1, 2, 24), Bot(1, 3, 23) };
        foreach (var m in party) m.Identity!.GroupId = 1;
        var freewind = new Vec4(-5455, -2443, 0, 1);
        Assert.False(GroupCoordinator.RefusedAgain(party, freewind, 4542));
        Assert.False(party[0].Identity!.DeferredQuestIds.ContainsKey(4542));
        Assert.False(GroupCoordinator.RefusedAgain(party, new Vec4(-900, -3700, 0, 1), 843));       // somewhere else: counted by itself
        Assert.True(GroupCoordinator.RefusedAgain(party, freewind, 4542));
        Assert.All(party, m => Assert.True(m.Identity!.DeferredQuestIds.ContainsKey(4542)));
        Assert.False(party[0].Identity!.CountRefusal(freewind));                                    // the rule for those alone does not count one of a party
    }

    // FAULTS 327: Gann Stonespire walks 650 yards, and the party stood before the place where his round begins.
    [Fact]
    public void WhoWalksARoundIsLookedForWhereTheyAre()
    {
        var gann = new QuestNpcLocation { NpcEntry = 993341, X = -3590, Y = -2028, Z = 92, Map = 1 };
        Assert.Same(gann, Strollers.Now(gann, Now));
        Strollers.Saw(993341, new Vec4(-4000, -2050, 95, 1), Now);
        var seen = Strollers.Now(gann, Now.AddMinutes(2));
        Assert.Equal((-4000f, -2050f, 95f), (seen.X, seen.Y, seen.Z));
        Assert.Equal(993341, seen.NpcEntry);
        Assert.Same(gann, Strollers.Now(gann, Now.AddMinutes(4)));                 // long ago: back to the place in the tables
        var elsewhere = new QuestNpcLocation { NpcEntry = 993341, X = 1, Y = 2, Z = 3, Map = 0 };
        Assert.Same(elsewhere, Strollers.Now(elsewhere, Now.AddMinutes(1)));
        var m = Bot(1, 1);
        Assert.True(m.GoesAfter(5, Now)); Assert.True(m.GoesAfter(5, Now)); Assert.True(m.GoesAfter(5, Now));
        Assert.False(m.GoesAfter(5, Now.AddMinutes(1)));
        Assert.True(m.GoesAfter(6, Now)); Assert.True(m.GoesAfter(5, Now));
    }

    // FAULTS 328: the first had sold, and the stop was over for all five.
    [Fact]
    public void ThePartyWaitsForThoseStillAtTheCounter()
    {
        var m = Bot(1, 1); Sense(m, 1, supplies: 0);
        var shop = new Vec4(m.Pos.X + 5, m.Pos.Y, m.Pos.Z, m.MapId);
        m.SetGoal(Goal.Questing, "grp_vendor_travel");
        Assert.True(GroupCoordinator.AtCounter(m, shop, smith: true));                                   // just arrived
        m.SetStep("grp_vendor_sell");
        m.Pending = new Outstanding { CommandType = "SELL_ITEMS", SentUtc = Now, DeadlineUtc = Now.AddSeconds(30) };
        Assert.True(GroupCoordinator.AtCounter(m, shop, smith: true));                                   // selling
        m.Pending = null;
        Assert.False(GroupCoordinator.AtCounter(m, shop, smith: true));                                  // sold, the gear is whole
        m.SetStep("grp_vendor_travel");
        Assert.False(GroupCoordinator.AtCounter(m, new Vec4(shop.X + 400, shop.Y, shop.Z, shop.Map), smith: true));   // who is far off holds nobody
        var plan = new GroupPlan();
        plan.SetVendorTarget(4884, shop);
        Assert.True(plan.Lingers(true, Now));
        Assert.True(plan.Lingers(true, Now.AddSeconds(29)));
        Assert.False(plan.Lingers(true, Now.AddSeconds(31)));
        Assert.False(plan.Lingers(false, Now.AddSeconds(5)));
        plan.SetVendorTarget(4885, shop);
        Assert.True(plan.Lingers(true, Now.AddSeconds(100)));                                            // another merchant, another half minute
    }

    // FAULTS 326: 190 minutes for two pieces of ore, at 0.27 percent.
    [Fact]
    public void AThingThatTakesThousandsOfKills_IsNotHunted()
    {
        QuestItemReq Item(int count, float chance, bool lies = false) => new() { ItemId = 3340, Count = count,
            DropSources = [new() { CreatureEntry = 4040, DropChance = chance, SpawnCount = 20 }],
            GoSources = lies ? [new() { GoEntry = 1610, SpawnCount = 5 }] : [] };
        Assert.Null(Item(6, 0.27f).BestDropSource);
        Assert.False(Item(6, 0.27f).OnlyInObjects);                              // the veins ask for a miner and are not read at all
        Assert.True(Item(10, 0.26f, lies: true).OnlyInObjects);                  // the crystals of Un'Goro lie about: picked up, not hunted for
        Assert.NotNull(Item(25, -17f).BestDropSource);                           // 147 kills, many, but that is the quest
        Assert.NotNull(Item(1, 0.36f).BestDropSource);                           // 278
        Assert.Null(Item(4, 1f).BestDropSource);                                 // 400
        Assert.NotNull(Item(6, 0f).BestDropSource);                              // a share of a group
        Assert.Contains(39, QuestGraphLoader.GatheringLocks);
        Assert.DoesNotContain(57, QuestGraphLoader.GatheringLocks);              // opens by hand
        var id = new BotIdentity { Guid = 1, Level = 25, NormalRules = true };
        Assert.True(QuestPlanner.LeftOut(new QuestNode { QuestId = 466, ItemObjectives = [Item(6, 0.27f)] }, id));      // whoever carries it leaves it alone
    }

    // FAULTS 325: twenty minutes to the same giver, seven times in a day.
    [Fact]
    public void TheWayRefusedTwice_RestsUntilTheNextLevel()
    {
        var one = Bot(1, 1); Sense(one, 1, supplies: 0);
        var id = one.Identity!; id.GroupId = null; id.Level = 23;
        var there = new Vec4(4608, -7, 70, 1);
        Assert.False(id.CountRefusal(there));
        Assert.False(id.CountRefusal(new Vec4(2653, 1435, 0, 1)));               // another place counts by itself
        Assert.False(id.CountRefusal(new Vec4(4608, -7, 70, 0)));
        var kept = Bot(1, 1).Identity!; kept.GroupId = null; kept.Level = 23;
        BotMemory.Read(kept, BotMemory.Write(id), DateTime.UtcNow);              // a restart does not wipe it out
        Assert.True(kept.CountRefusal(new Vec4(4640, -7, 70, 1)));
        id.Level = 24;                                                            // with the level it begins anew
        Assert.False(id.CountRefusal(there));
        id.RestsUntil(77, 25); id.PruneExpiredDeferrals(); Assert.True(id.DeferredQuestIds.ContainsKey(77));
        id.Level = 25; id.PruneExpiredDeferrals(); Assert.False(id.DeferredQuestIds.ContainsKey(77));
        id.GroupId = 7;
        Assert.False(id.CountRefusal(there)); Assert.False(id.CountRefusal(there));   // a party has its own reckoning
    }

    // FAULTS 323: eleven deaths while the only healer was at the smith.
    [Fact]
    public void WhereWeWereBeaten_NobodyHuntsWithoutTheHealer()
    {
        var members = Enumerable.Range(1, 5).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); m.Identity!.ClassId = g == 2 ? 7 : 1; return m; }).ToList();
        Assert.Equal(2, GroupCoordinator.HealerOf(members));
        var here = new Vec4(members[0].Pos.X, members[0].Pos.Y, members[0].Pos.Z, members[0].MapId);
        var fell = new[] { new Vec4(here.X + 100, here.Y, here.Z, here.Map) };
        Assert.False(GroupCoordinator.WithoutHealer(members, fell, here));       // it is here
        members[1].Pos = new Vec3(here.X + 900, here.Y, here.Z);
        Assert.True(GroupCoordinator.WithoutHealer(members, fell, here));
        Assert.False(GroupCoordinator.WithoutHealer(members, Array.Empty<Vec4>(), here));   // nobody fell here: hunt on
        members[1].Identity!.ClassId = 1;
        Assert.False(GroupCoordinator.WithoutHealer(members, fell, here));       // never had one
    }

    // FAULTS 322: fourteen minutes at the quiet place, and then two more for the retreat.
    [Fact]
    public void WhoHasWaitedAtTheQuietPlace_NeedsNoFurtherRetreat()
    {
        var now = DateTime.UtcNow;
        var members = Enumerable.Range(1, 5).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); return m; }).ToList();
        var here = members[0].Pos;
        var plan = new GroupPlan { RetreatTo = new Vec4(here.X + 20, here.Y, here.Z, members[0].MapId) };
        Assert.False(GroupCoordinator.RestedThere(plan, members, now));          // nobody has waited
        plan.WaitsSinceUtc = now.AddMinutes(-1);
        Assert.False(GroupCoordinator.RestedThere(plan, members, now));
        plan.WaitsSinceUtc = now.AddMinutes(-5);
        Assert.True(GroupCoordinator.RestedThere(plan, members, now));
        plan.RetreatTo = new Vec4(here.X + 300, here.Y, here.Z, members[0].MapId);
        Assert.False(GroupCoordinator.RestedThere(plan, members, now));          // still beside the camp
    }

    // FAULTS 321: 43 minutes in one hollow, 19 times a few steps out and back in, or one fight without end.
    [Fact]
    public void EightMinutesInOneHollow_CountAsShutIn()
    {
        var now = DateTime.UtcNow;
        BotContext Alone(int guid) { var m = Bot(1, guid); Sense(m, 1, supplies: 0); m.LastKillUtc = now.AddHours(-1); m.Identity!.GroupId = 7; m.NoteStay(now); m.Identity.GroupId = null; return m; }   // the clock begins anew
        void Stay(BotContext m, int minutes, int steps, bool fight)
        {
            m.InCombat = fight;
            m.NoteStay(now.AddMinutes(-minutes));
            for (int i = 0; i < steps; i++) m.NotePocket();
            m.NoteStay(now);
        }
        var hollow = Alone(3); Stay(hollow, 9, 3, false); Assert.True(hollow.ShutIn(now));
        var bear = Alone(4); Stay(bear, 9, 0, true); Assert.True(bear.ShutIn(now));
        var idle = Alone(5); Stay(idle, 9, 0, false); Assert.False(idle.ShutIn(now));          // waits for a ship or in an inn
        var soon = Alone(6); Stay(soon, 6, 9, true); Assert.False(soon.ShutIn(now));
        var hunter = Alone(7); hunter.InCombat = true; hunter.NoteStay(now.AddMinutes(-9)); hunter.LastKillUtc = now.AddMinutes(-1); hunter.NoteStay(now); Assert.False(hunter.ShutIn(now));
        var party = Alone(8); party.Identity!.GroupId = 7; Stay(party, 20, 9, true); Assert.False(party.ShutIn(now));
    }

    // FAULTS 320: back to the same empty spot, up to six times in a row.
    [Fact]
    public void HuntedOutPlace_IsLeftForFourMinutes_AndMoreThanHalfMustSaySo()
    {
        var now = DateTime.UtcNow;
        var id = new BotIdentity { Guid = 3 };
        id.NoteHuntedOut(1040, 0, -3154, -2589, now);
        Assert.True(id.IsHuntedOut(1040, 0, -3172, -2640, now.AddMinutes(3)));
        Assert.False(id.IsHuntedOut(1040, 0, -3051, -2363, now));                 // the next place
        Assert.False(id.IsHuntedOut(1041, 0, -3154, -2589, now));                 // other prey
        Assert.False(id.IsHuntedOut(1040, 0, -3154, -2589, now.AddMinutes(5)));   // grown back

        var plan = new GroupPlan();
        var members = Enumerable.Range(1, 5).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); return m; }).ToList();
        GroupCoordinator.FoundNobody(plan, 1, 1040, now);
        GroupCoordinator.FoundNobody(plan, 2, 1040, now);
        Assert.False(GroupCoordinator.AllFindNobody(plan, members, now));
        GroupCoordinator.FoundNobody(plan, 3, 1040, now);
        Assert.True(GroupCoordinator.AllFindNobody(plan, members, now));
        Assert.False(GroupCoordinator.AllFindNobody(plan, members, now.AddMinutes(2)));
        GroupCoordinator.FoundNobody(plan, 4, 1041, now);                         // other prey: counted anew
        Assert.False(GroupCoordinator.AllFindNobody(plan, members, now));
        GroupCoordinator.FoundNobody(plan, 4, 1041, now);                         // the same report, read a second time
        Assert.False(GroupCoordinator.AllFindNobody(plan, members, now));
        GroupCoordinator.FoundNobody(plan, 4, 1041, now.AddSeconds(50));          // the leader says it again
        Assert.True(GroupCoordinator.AllFindNobody(plan, members, now.AddSeconds(51)));
    }

    // FAULTS 319: the party gathers on its way to the merchant, and the one with full bags goes shopping alone.
    [Fact]
    public void WhilePartyShops_NobodyGoesShoppingAlone()
    {
        var now = DateTime.UtcNow;
        var m = Bot(1, 3); Sense(m, 1, supplies: 0);
        m.Identity!.GroupId = 7;
        Assert.True(GoalSelector.PartyShops(m, now));                 // FAULTS 323: together from the start
        m.MayShopAloneUtc = now.AddMinutes(-1);                       // given up, or no merchant known
        Assert.False(GoalSelector.PartyShops(m, now));
        m.PartyShopsUtc = now.AddMinutes(-1);
        Assert.True(GoalSelector.PartyShops(m, now));
        m.PartyShopsUtc = m.MayShopAloneUtc = null;
        m.NeedsShopSinceUtc = now.AddMinutes(-9);                     // nothing has come of it
        Assert.False(GoalSelector.PartyShops(m, now));
        m.NeedsShopSinceUtc = null;
        m.Identity.GroupId = null;
        Assert.False(GoalSelector.PartyShops(m, now));
    }

    // FAULTS 317: under the city, and the party sent off and called back for half an hour.
    [Fact]
    public void WhoAloneFindsNoPathToWhereAllGo_IsCutOff()
    {
        var now = DateTime.UtcNow;
        var members = Enumerable.Range(1, 5).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); return m; }).ToList();
        for (int i = 0; i < 4; i++) members[1].NoPathAgain(1464 + i, -4692, now.AddMinutes(-8 + i));
        Assert.False(GroupCoordinator.CutOff(members[1], members, now));                       // four times: may be a bad foothold
        members[1].NoPathAgain(1464, -4690, now);
        Assert.True(GroupCoordinator.CutOff(members[1], members, now));
        Assert.False(GroupCoordinator.CutOff(members[0], members, now));
        members[1].Inn = (1, -404, -2644);
        members[1].Identity!.GroupId = 7;
        members[1].StoneReady = true;
        members[1].CutOffUtc = now;
        Assert.True(BotBrain.HearthsCutOff(members[1], now));
        members[1].StoneReady = false;
        Assert.False(BotBrain.HearthsCutOff(members[1], now));
        members[2].NoPathAgain(1470, -4700, now.AddMinutes(-3));                               // nobody gets there: the place is at fault
        Assert.False(GroupCoordinator.CutOff(members[1], members, now));
    }

    [Theory]
    [InlineData(100f, 1, 1)]                 // been beside it, now three thousand yards off, a finished quest to hand in
    [InlineData(100f, 0, 2)]                 // nothing else to do: back for it after all
    [InlineData(2900f, 1, 2)]                // on the way there
    [InlineData(float.MaxValue, 1, 2)]       // chosen just now
    public void AGiverLeftBehind_IsNotWalkedBackTo(float nearest, int status, int left)
    {
        var planner = PriestsQuest().Planner;
        var m = Bot(1, 2);
        Sense(m, 1, supplies: 0, x: 3000);
        if (status == 1) m.QuestLog[277] = new QuestLogEntry { Status = 1 };
        var q = new QuestScratch();
        q.Batch.Add(new BatchQuest { QuestId = 277, Node = new QuestNode { QuestId = 277, Giver = new() { Map = 0 } }, Accepted = status == 1, Failed = status != 1 });
        q.Batch.Add(new BatchQuest { QuestId = 1880, Node = new QuestNode { QuestId = 1880, Giver = new() { Map = 0 } }, NearestToGiver = nearest });
        planner.DropLeftBehind(m, q);
        Assert.Equal(left, q.Batch.Count);
    }

    // FAULTS 316: back three thousand yards for an orb of level 10.
    [Fact]
    public void AClassQuestThatOnlyBringsGear_GetsTooEasyLikeAnyOther()
    {
        QuestNode Q(int id, int mask = 128, bool spell = false, int item = 0, int chain = 0, int prev = 0, int leads = 0)
            => new() { QuestId = id, ClassMask = mask, MinLevel = 10, QuestLevel = 10, TeachesSpell = spell, RewItemId1 = item, NextQuestInChain = chain, PrevQuestId = prev, BreadcrumbForQuestId = leads };
        var quests = new[] { Q(1879, leads: 1880), Q(1880, item: 7507), Q(1522, chain: 1523), Q(1523, chain: 1524), Q(1524, item: 5176), Q(1716), Q(1717, spell: true, prev: 1716), Q(5, mask: 0) }.ToDictionary(q => q.QuestId);
        QuestGraphLoader.MarkGearOnly(quests, new HashSet<int> { 5176 });          // the totem is not worn
        Assert.Equal([1879, 1880], quests.Values.Where(q => q.GearOnly).Select(q => q.QuestId));
        Assert.False(quests[1880].MakesTheClass);
        Assert.True(quests[1522].MakesTheClass);
        Assert.True(quests[1716].MakesTheClass);
        quests[1880].Giver = new() { Map = 0 };
        var id = Bot(1).Identity!;
        (id.Level, id.NormalRules) = (23, true);
        Assert.False(QuestPlanner.IsPickable(quests[1880], id));
        id.Level = 11;
        Assert.True(QuestPlanner.IsPickable(quests[1880], id));                    // for its own level it is a quest like any other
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

    // Dec 31, 2026, 12:59: Aeramar's body among elites of level 33 and 34 (FAULTS 333).
    [Theory]
    [InlineData("x=1.0|level=24|by=7874:33:100+7873:34:98", 34)]
    [InlineData("x=1.0|by=3238:22:81", 22)]
    [InlineData("x=1.0|by=", 0)]
    [InlineData("x=1.0", 0)]
    public void AFall_NamesTheStrongestOfThem(string data, int level) => Assert.Equal(level, BotContext.KillersLevel(data));

    [Theory]
    [InlineData("7873:34:98", true)]
    [InlineData("7873:30:98", false)]
    public void NobodyWalksToABody_BesideThoseFarAboveUs(string by, bool stays)
    {
        var members = Enumerable.Range(1, 5).Select(i => Bot(1, i, 24)).ToList();
        members[0].Dead = true;
        members[0].ObserveCorpseRun(new BotEvent { EventType = "DEATH", Data = $"x=-4491.3|y=-2011.3|z=85.2|map=1|by={by}" });
        Assert.Equal(stays, GroupCoordinator.TooStrongForUs(members));
    }

    // Dec 31, 2026, 11:47: one at the foot of the Great Lift, four at the graveyard 2,300 yards away (FAULTS 333).
    [Theory]
    [InlineData(3, 4, true)]
    [InlineData(2, 4, false)]       // not yet
    [InlineData(3, 2, false)]       // most of us are there: it stays
    public void ABeatenParty_DoesNotDieOnTheWayToTheMeetingPlace(int fell, int away, bool moves)
    {
        var plan = new GroupPlan { WaitAt = new Vec4(-4720, -1795, -42, 1), WaitsSinceUtc = Now.AddMinutes(-10) };
        plan.Fell.Add((Now.AddMinutes(-20), new Vec4(-4400, -1950, 87, 1)));        // before the wait
        for (int i = 0; i < fell; i++) plan.Fell.Add((Now.AddMinutes(-i), new Vec4(-4400, -1950, 87, 1)));
        var members = Enumerable.Range(1, 5).Select(i => Bot(1, i, 24)).ToList();
        for (int i = 0; i < 5; i++) { members[i].MapId = 1; members[i].Pos = i < away ? new Vec3(-2516, -1965, 92) : new Vec3(-4722, -1795, -42); }
        var town = new Vec4(-2370, -1950, 92, 1);
        Assert.Equal(moves ? town.X : (float?)null, GroupCoordinator.NearerRefuge(plan, members, p => p.X > -3000 ? town : null)?.X);
        Assert.Null(GroupCoordinator.NearerRefuge(plan, members, _ => plan.WaitAt));        // no other town
    }

    // Dec 30, 2026, 12:56: restarted inside the keep, the only calm place was the camp itself (FAULTS 295).
    [Fact]
    public void ABeatenParty_DoesNotFallBackIntoTheCamp()
    {
        var plan = new GroupPlan { LastSafePoint = new Vec4(20, 0, 0, 1), HasLastSafePoint = true };
        plan.Calm(plan.LastSafePoint);
        plan.Fell.Add((Now, new Vec4(0, 0, 0, 1)));
        Assert.Equal(900f, plan.Refuge(Now, [new Vec4(30, 0, 0, 1)], new Vec4(900, 0, 0, 1))?.X);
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

    [Theory]
    [InlineData(false, "grind")]            // hunting here is fine
    [InlineData(true, "grind-relocate")]    // died here a moment ago: elsewhere, though the last kill is fresh
    public void WhoDiedHere_HuntsElsewhere(bool fell, string step)
    {
        var ctx = Bot(1, 1, 15);
        Sense(ctx, 1, level: 15, map: 1);
        ctx.SetGoal(Goal.Grinding, "start");
        ctx.Identity!.Faction = "Horde";
        ctx.LastKillUtc = DateTime.UtcNow;
        if (fell) ctx.Identity.RecordDeath(0, 0, 1);
        new GrindPlanner(NullLogger<GrindPlanner>.Instance, GroundsOf(5, (100, 14, 0), (700, 14, 0))).PlanNext(ctx, new BotStateSnapshot { MapId = 1, Level = 15 });
        Assert.Equal(step, ctx.Step);
        if (fell) Assert.Equal(700f, ctx.Identity!.GrindRelocateX);
    }

    // Dec 31, 2026, 16:45 to 17:35: blood shards for a blessing, six times (FAULTS 347).
    [Theory]
    [InlineData(0, 1, 0, true)]
    [InlineData(1250, 0, 0, false)]     // the first one brings experience
    [InlineData(0, 1, 9363, false)]     // a thing
    [InlineData(0, 0, 0, false)]        // once only: what follows from it may be worth it
    public void AQuestThatBringsNothing_IsLeftAlone(int xp, int flags, int item, bool nothing)
    {
        var node = new QuestNode { QuestId = 5042, QuestLevel = 20, RewXP = xp, SpecialFlags = flags, RewItemId1 = item };
        Assert.Equal(nothing, node.BringsNothing);
        Assert.False(new QuestNode { QuestId = 1, ClassMask = 1, MinLevel = 10, SpecialFlags = 1 }.BringsNothing);      // a lost thing that makes the class
        Assert.Equal(!nothing, QuestPlanner.IsPickable(WithGiver(node), Bot(1, 1, 24).Identity!));
    }
    private static QuestNode WithGiver(QuestNode node) { node.Giver = new QuestNpcLocation { NpcEntry = 1, Map = 1 }; node.TurnIn = node.Giver; return node; }

    // Dec 31, 2026, 16:35 to 16:53: Vorthorn and Crazyreaper hunted where nothing lives, for the next ground had been refused (FAULTS 346).
    [Theory]
    [InlineData("too_strong", false, 700f)]
    [InlineData("no_way", false, 700f)]
    [InlineData("too_strong", true, 0f)]       // something falls here: on with it, and later not the same ground again
    [InlineData("deadline", false, 0f)]        // the way was open, only long
    public void ARefusedHuntingGround_IsFollowedByAnother(string reason, bool hunts, float next)
    {
        var ctx = Bot(1, 1, 15);
        Sense(ctx, 1, level: 15, map: 1);
        ctx.SetGoal(Goal.Grinding, "start");
        ctx.Identity!.Faction = "Horde";
        ctx.Identity.GrindLockUntil = DateTime.UtcNow.AddMinutes(20);
        var planner = new GrindPlanner(NullLogger<GrindPlanner>.Instance, GroundsOf(5, (150, 14, 0), (700, 14, 0)));
        var here = new BotStateSnapshot { MapId = 1, Level = 15 };
        planner.PlanNext(ctx, here);
        Assert.Equal(150f, ctx.Identity.GrindRelocateX);
        if (hunts) ctx.LastKillUtc = DateTime.UtcNow;
        ctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = reason, Utc = DateTime.UtcNow };
        planner.PlanNext(ctx, here);
        planner.PlanNext(ctx, here);
        Assert.Equal(next, ctx.Identity.GrindRelocating ? ctx.Identity.GrindRelocateX : 0f);
        Assert.Equal(reason != "deadline", ctx.IsRefusedGround(150, 0, DateTime.UtcNow));
        Assert.False(ctx.IsRefusedGround(150, 0, DateTime.UtcNow.AddMinutes(21)));
    }

    [Fact]
    public void FarAwayTheNeighboursLieAtTheSameRoad()
    {
        var ctx = Bot(1, 1, 30);
        Sense(ctx, 1, level: 30, map: 1);
        ctx.RecordRefusedGround(400, 0, Now);
        Assert.False(ctx.IsRefusedGround(600, 0, Now));
        ctx.RecordRefusedGround(4000, 0, Now);
        Assert.True(ctx.IsRefusedGround(4400, 0, Now));
        Assert.True(ctx.MayAskForAnother(Now));
        for (int i = 0; i < 2; i++) ctx.RecordRefusedGround(5000 + 600 * i, 0, Now);
        Assert.False(ctx.MayAskForAnother(Now));                    // four in five minutes
        Assert.True(ctx.MayAskForAnother(Now.AddMinutes(6)));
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
        // The way back is a new one: what had been reached before the trainer does not count any more (FAULTS 266).
        plan.NearestYards = 300;
        plan.ClockStoodStill(leg, Now.AddSeconds(5).AddMinutes(6));             // a few seconds change nothing
        Assert.Equal(300, plan.NearestYards);
        plan.ClockStoodStill(leg, Now.AddMinutes(12));
        Assert.False(plan.NearerLetsItGoOn(leg, 2100, Now.AddMinutes(12)));
        leg.DeadlineUtc = Now.AddMinutes(13);
        Assert.True(plan.NearerLetsItGoOn(leg, 1500, Now.AddMinutes(12.5)));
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

    // Dec 29, 2026: eight minutes were the end of every walk; 36 of 169 trips to hand something in broke off on the way (FAULTS 260).
    [Theory]
    [InlineData(1, "to_turnin", 900, true)]
    [InlineData(1, "to_turnin", 1980, false)]       // twenty yards in eight minutes: something holds this one up
    [InlineData(0, "to_turnin", 900, false)]        // the raid's characters as before
    public void ALongWalkGoesOnAsLongAsItComesNearer(int normalRules, string step, float left, bool goesOn)
    {
        var (planner, quest) = PriestsQuest();
        var ctx = Bot(normalRules);
        Sense(ctx, normalRules, x: 0);
        ctx.SetGoal(Goal.Questing, step);
        ctx.Quest = new QuestScratch { Active = quest };
        ctx.Quest.Batch.Add(quest);
        var to = new Vec4(2000, 0, 0, ctx.MapId);
        ctx.Target = to;
        ctx.WalkBegins(to);
        ctx.Pos = new Vec3(2000 - left, 0, 0);
        ctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = "deadline", Utc = DateTime.UtcNow };
        var next = planner.PlanNext(ctx, new BotStateSnapshot());
        Assert.Equal(!goesOn, quest.Failed);
        if (!goesOn) return;
        Assert.Equal("MOVE_TO", Sent(next)!.Type);
        ctx.WalkBegins(to);                                                       // the same place again
        Assert.False(ctx.WalkCameNearer());
        ctx.Pos = new Vec3(1500, 0, 0);
        Assert.True(ctx.WalkCameNearer());
    }

    // From the Barrens to Thunder Bluff the road leads 1,900 yards away from the goal first (Dec 30, 2026, FAULTS 270).
    [Fact]
    public void OnARoadAroundAMountain_TheRoadCounts()
    {
        var ctx = Bot(1);
        Sense(ctx, 1, x: 0);
        var to = new Vec4(1000, 0, 0, ctx.MapId);
        ctx.WalkBegins(to);
        ctx.ObserveRoad("phase=road|left=4745|dest_x=1003.0|dest_y=2.0", Now);
        Assert.Equal(4745, ctx.RoadTo(1000, 0, Now));
        Assert.Null(ctx.RoadTo(1000, 0, Now.AddMinutes(3)));                       // old news
        Assert.Null(ctx.RoadTo(500, 0, Now));                                      // another place
        ctx.Pos = new Vec3(-900, 0, 0);
        ctx.ObserveRoad("phase=road|left=4720|dest_x=1003.0|dest_y=2.0", DateTime.UtcNow);
        Assert.False(ctx.RoadCameNearer(1000, 0, DateTime.UtcNow));
        ctx = Bot(1);
        Sense(ctx, 1, x: 0);
        ctx.WalkBegins(to);
        ctx.ObserveRoad("phase=road|left=4745|dest_x=1003.0|dest_y=2.0", DateTime.UtcNow);
        ctx.Pos = new Vec3(-900, 0, 0);
        ctx.ObserveRoad("phase=road|left=2100|dest_x=1003.0|dest_y=2.0", DateTime.UtcNow);
        Assert.True(ctx.WalkCameNearer());
        Assert.False(ctx.WalkCameNearer());                                        // nothing more since
        var plan = new GroupPlan();
        var leg = new Outstanding { CommandType = "MOVE_TO", SentUtc = Now, DeadlineUtc = Now.AddMinutes(1) };
        Assert.False(plan.NearerLetsItGoOn(leg, 1000, Now, 4745));
        Assert.True(plan.NearerLetsItGoOn(leg, 1900, Now.AddSeconds(30), 2100));
        Assert.False(plan.NearerLetsItGoOn(leg, 1900, Now.AddSeconds(35), 2100));
        plan.NearestYards = -1;
        Assert.Equal(-1, plan.NearestRoad);
        Assert.Equal(2100, GroupCoordinator.RoadOfTheLast(new[] { ctx }, 1000, 0, DateTime.UtcNow));
        Assert.Equal(-1, GroupCoordinator.RoadOfTheLast(new[] { ctx, Bot(1) }, 1000, 0, DateTime.UtcNow));
    }

    // Dec 30, 2026: "Call of Fire", open on the server with the torch in the bag. Its holder asks, and until then the party stays (FAULTS 302).
    [Theory]
    [InlineData(1, false, false, true)]      // done: as ever
    [InlineData(3, false, false, true)]      // open, but only to be brought to somebody
    [InlineData(3, true, false, false)]      // something is still to be killed for it
    [InlineData(3, false, true, false)]      // asked, refused and put aside
    public void AQuestOnlyToBeBroughtIsHandedInByItsHolder(int status, bool kills, bool refused, bool owes)
    {
        var members = Enumerable.Range(1, 3).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); return m; }).ToList();
        members[1].QuestLog[1527] = new QuestLogEntry { Status = status };
        if (refused) members[1].Identity!.DeferQuest(1527, TimeSpan.FromMinutes(QuestPlanner.RefusedHandInMinutes));
        var node = new QuestNode { QuestId = 1527, Title = "Call of Fire", Objectives = kills ? [new QuestObjective { Slot = 1, CreatureOrGOId = 3183, Count = 1 }] : [] };
        Assert.Equal(owes, QuestPlanner.HandsIn(members[1], 1527, node));
        Assert.False(QuestPlanner.HandsIn(members[0], 1527, node));      // does not hold it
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

    // FAULTS 235: the hunter had given the quest back, nobody held it any more, and the party stood there with the same order 521 times.
    [Fact]
    public void AnErrandNobodyHoldsIsDropped()
    {
        var (_, quest) = PriestsQuest();
        var members = Enumerable.Range(1, 3).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); return m; }).ToList();
        var planner = Bot(1, -1);
        planner.Quest = new QuestScratch { Active = quest };
        planner.Quest.Batch.Add(quest);
        planner.SetStep("using");
        planner.Pending = new Outstanding { CommandType = "QUEST_USE", ExpectedEvent = "QUEST_USE_ACK" };
        var plan = new GroupPlan();
        Assert.False(GroupCoordinator.TryResolveVirtualWait(plan, planner, members, null!, 1, GroupPhase.Errand));       // its holder may only be away
        Assert.NotEmpty(planner.Quest.Batch);
        plan.NobodyHolds = (5625, DateTime.UtcNow.AddSeconds(-30));
        for (int g = 1; g <= 4; g++) plan.FellKnownFrom.Add(g);
        Assert.False(GroupCoordinator.TryResolveVirtualWait(plan, planner, members, null!, 1, GroupPhase.Errand));       // three of four are here
        plan.FellKnownFrom.Remove(4);
        Assert.True(GroupCoordinator.TryResolveVirtualWait(plan, planner, members, null!, 1, GroupPhase.Errand));
        Assert.Empty(planner.Quest.Batch);
        Assert.Null(planner.Quest.Active);
        Assert.True(planner.Identity!.DeferredQuestIds.ContainsKey(5625));
    }

    // FAULTS 311: party H carried six quests for things out of crates and nests and walked past all of them.
    private static (GroupPlan Plan, BotContext Planner, List<BotContext> Members, QuestNode Node) Crates(int crates, int each = 1)
    {
        var node = new QuestNode { QuestId = 5041, Title = "Supplies", Giver = new() { Map = 0 }, ItemObjectives = [new QuestItemReq { Slot = 1, ItemId = 12708, Count = each,
            GoSources = [new() { GoEntry = 175708, Map = 0, SpawnCount = crates, SpawnPositions = Enumerable.Range(0, crates).Select(i => (i * 10f, 0f, 0f)).ToList() }] }] };
        var members = Enumerable.Range(1, 5).Select(g =>
        {
            var m = Bot(1, g);
            Sense(m, 1, supplies: 0, x: g);
            m.QuestLog[5041] = new QuestLogEntry { Status = 3 };
            return m;
        }).ToList();
        var planner = Bot(1, -1);
        planner.Quest = new QuestScratch { Active = new BatchQuest { QuestId = 5041, Node = node, Accepted = true }, Deed = new QuestDeed { ObjectEntry = 175708, Map = 0 }, DeedPlace = (0, 0, 0, 0, 0) };
        planner.SetStep("to_open");
        planner.Pending = new Outstanding { CommandType = "MOVE_TO", ExpectedEvent = "TASK_COMPLETE" };
        return (new GroupPlan(), planner, members, node);
    }

    [Theory]
    [InlineData(false, 1, false)]
    [InlineData(true, 1, true)]
    [InlineData(true, 5, true)]
    [InlineData(true, 15, false)]        // 75 eggs for five
    public void APartyTakesQuestsForThingsInCrates(bool together, int each, bool taken)
    {
        var (_, _, _, node) = Crates(8, each);
        (node.MinLevel, node.QuestLevel) = (10, 14);
        var id = Bot(1).Identity!;
        (id.Level, id.NormalRules, id.GroupId) = (13, true, 3);
        (QuestPlanner.OpensObjects, bool before) = (true, QuestPlanner.OpensTogether);
        QuestPlanner.OpensTogether = together;
        try { Assert.Equal(taken, QuestPlanner.IsPickable(node, id)); }
        finally { QuestPlanner.OpensTogether = before; }
    }

    [Fact]
    public void EverybodyGetsACrateOfTheirOwn()
    {
        var now = DateTime.UtcNow;
        var (plan, planner, members, node) = Crates(8);
        members[4].Sense(new BotStateSnapshot { NormalRules = true, X = 300, Level = 13, Health = 100, MaxHealth = 100, StateUtc = now, QuestLog = new(members[4].QuestLog) });
        Assert.True(GroupCoordinator.HandOutBoxes(plan, planner, members, node, now));
        Assert.Equal(4, members.Count(m => m.Box != null));
        Assert.Equal(4, members.Select(m => m.Box).OfType<PartyBox>().Distinct().Count());
        Assert.Null(members[4].Box);                                                       // still on the way: with the others first
        var first = members[0].Box!.Value;
        (members[0].BoxDone, members[0].Box) = ((first, null), null);
        members[0].QuestLog[5041] = new QuestLogEntry { Status = 1 };
        Assert.True(GroupCoordinator.HandOutBoxes(plan, planner, members, node, now));
        Assert.Null(members[0].Box);                                                       // has theirs
        Assert.True(plan.BoxesShut.ContainsKey(first));
        Assert.True(planner.Pending!.DeadlineUtc > now.AddMinutes(2));
        foreach (var m in members) m.QuestLog[5041] = new QuestLogEntry { Status = 1 };
        Assert.False(GroupCoordinator.HandOutBoxes(plan, planner, members, node, now));    // everybody has theirs
        Assert.All(members, m => Assert.Null(m.Box));
    }

    [Fact]
    public void AnEmptyAreaIsLeft_AndWhatDoesNotOpenIsPutAside()
    {
        var now = DateTime.UtcNow;
        var (plan, planner, members, node) = Crates(12, each: 9);
        bool goesOn = true;
        for (int i = 0; i < 10 && goesOn; i++)
        {
            goesOn = GroupCoordinator.HandOutBoxes(plan, planner, members, node, now);
            foreach (var m in members) if (m.Box is { } b) (m.BoxDone, m.Box) = ((b, "not_found"), null);
        }
        Assert.False(goesOn);
        Assert.Equal(5, planner.Quest!.DeedSeen.Count);                                    // 0 to 40 yards, not the seven beyond
        Assert.Null(planner.Failure);
        (plan, planner, members, node) = Crates(12, each: 9);
        Assert.True(GroupCoordinator.HandOutBoxes(plan, planner, members, node, now));
        foreach (var m in members) (m.BoxDone, m.Box) = ((m.Box!.Value, "locked"), null);
        Assert.True(GroupCoordinator.TryResolveVirtualWait(plan, planner, members, null!, 1, GroupPhase.Errand));
        Assert.Equal("locked", planner.Failure!.Reason);
        Assert.Null(planner.Pending);
    }

    [Fact]
    public void TwoKindsOnOnePlace_AreOnePlace()
    {
        var now = DateTime.UtcNow;
        var (plan, planner, members, node) = Crates(4, each: 9);
        node.ItemObjectives[0].GoSources.Add(new() { GoEntry = 175709, Map = 0, SpawnCount = 4, SpawnPositions = [.. node.ItemObjectives[0].GoSources[0].SpawnPositions] });
        Assert.True(GroupCoordinator.HandOutBoxes(plan, planner, members, node, now));
        Assert.Equal(4, members.Count(m => m.Box != null));                                // four places, not eight
        var opener = members.First(m => m.Box is { X: 0 });
        (opener.BoxDone, opener.Box) = ((opener.Box!.Value, null), null);
        var other = members.First(m => m.Box is { X: 30 });
        int kind = other.Box!.Value.Entry;
        (other.BoxDone, other.Box) = ((other.Box!.Value, "reason=not_found"), null);       // the Core has looked thirty yards around
        Assert.True(GroupCoordinator.HandOutBoxes(plan, planner, members, node, now));
        Assert.Equal(2, plan.BoxesShut.Keys.Count(b => b.X == 0));
        Assert.Contains(members, m => m.Box is { X: 30 } b && b.Entry != kind);            // the other kind may be there
        Assert.DoesNotContain(members, m => m.Box is { X: 0 });
    }

    [Fact]
    public void OneCrateForAll_IsOpenedOneAfterTheOther()
    {
        var now = DateTime.UtcNow;
        var (plan, planner, members, node) = Crates(1);
        Assert.True(GroupCoordinator.HandOutBoxes(plan, planner, members, node, now));
        var one = Assert.Single(members, m => m.Box != null);
        (one.BoxDone, one.Box) = ((one.Box!.Value, null), null);
        one.QuestLog[5041] = new QuestLogEntry { Status = 1 };
        Assert.True(GroupCoordinator.HandOutBoxes(plan, planner, members, node, now));     // waits for it
        Assert.DoesNotContain(members, m => m.Box != null);
        Assert.True(GroupCoordinator.HandOutBoxes(plan, planner, members, node, now.AddSeconds(16)));
        Assert.Single(members, m => m.Box != null);
    }

    [Fact]
    public void AMemberOpensTheOwnCrate_AndSaysWhatCameOfIt()
    {
        var planner = PriestsQuest().Item1;
        var m = Bot(1, 2);
        Sense(m, 1, supplies: 0, x: 60);
        m.GroupOrder = GroupOrder.Errand(1, 5041, -175708, new Vec4(0, 0, 0, 0));
        string? Order() => planner.PlanNext(m, new BotStateSnapshot()) is StepResult.Issue i ? i.Command.Type : null;
        Assert.Equal("MOVE_TO", Order());                           // to the place, no crate named yet
        Sense(m, 1, supplies: 0, x: 10);
        Assert.Null(Order());                                       // stands by
        m.Box = new PartyBox(5041, 175708, 30, 0, 0, 0);
        Assert.Equal("MOVE_TO", Order());
        Sense(m, 1, supplies: 0, x: 26);
        Assert.Equal("OPEN_OBJECT", Order());
        Assert.Null(Order());                                       // acknowledged
        Assert.Equal((new PartyBox(5041, 175708, 30, 0, 0, 0), null), m.BoxDone);
        Assert.Null(m.Box);
        m.Box = new PartyBox(5041, 175708, 28, 0, 0, 0);
        Assert.Equal("OPEN_OBJECT", Order());
        m.Failure = new WaitFailure { CommandType = "OPEN_OBJECT", Reason = "not_found", Utc = DateTime.UtcNow };
        Assert.Null(Order());
        Assert.Equal("not_found", m.BoxDone!.Value.Failed);
        Assert.Null(m.Failure);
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
    [InlineData(2, 61, 1000f, false)]       // an hour for two of five: not yet (FAULTS 266)
    [InlineData(1, 151, 1000f, true)]       // long enough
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

    // Dec 30, 2026, 10:58: party A walked to Ironforge and back for two of five, 24 minutes; eleven such trips in 23 hours (FAULTS 283).
    [Theory]
    [InlineData(new[] { 1, 1, 1 }, 1600f, false)]       // three lessons of one level each, a quarter of an hour away
    [InlineData(new[] { 2, 2, 2 }, 1600f, true)]
    [InlineData(new[] { 2, 2, 2 }, 3500f, false)]
    [InlineData(new[] { 2, 2, 2, 2 }, 3500f, true)]
    [InlineData(new[] { 0, 1, 4 }, 4900f, true)]        // four levels behind: in any case
    [InlineData(new[] { 0, 0, 1 }, 300f, true)]         // round the corner, as before
    public void ALongWayToSchool_HasToPay(int[] behind, float yards, bool goes)
    {
        var now = DateTime.UtcNow;
        var party = Party(0, 5, 10, 15, 20);
        for (int i = 0; i < behind.Length; ++i)
        {
            party[i].Level = 20;
            party[i].Identity!.HasUnlearnedSpells = true;
            party[i].Identity!.TaughtAtLevel = 20 - behind[i];
        }
        Assert.Equal(goes, GroupCoordinator.LessonsAreDue(new GroupPlan(), party, now, _ => yards));
    }

    // Dec 30, 2026, 12:22: a lesson opened 570 yards before the merchant, and the shopping was forgotten with it (FAULTS 292).
    [Fact]
    public void ShoppingIsFinishedBeforeALesson()
    {
        var plan = new GroupPlan();
        plan.SetVendorTarget(5140, new Vec4(-4969, -1285, 510, 0));
        plan.SetPhase(GroupPhase.GroupVendor);
        Assert.True(GroupCoordinator.ShopsNow(GroupPhase.GroupVendor, plan));
        Assert.False(GroupCoordinator.ShopsNow(GroupPhase.Objective, plan));
        plan.ClearVendorTarget();
        Assert.False(GroupCoordinator.ShopsNow(GroupPhase.GroupVendor, plan));
    }

    // Dec 30, 2026, 15:07:57: 180 seconds from the call to the end, 163 of them on the way (FAULTS 306).
    [Fact]
    public void AShoppingStopStandsWhileThePartyIsStillComing()
    {
        var plan = new GroupPlan();
        var start = DateTime.UtcNow;
        plan.SetVendorTarget(1448, new Vec4(-3712, -834, 11, 0));
        Assert.True(plan.ShopStands(10, 700, start));
        Assert.True(plan.ShopStands(179, 60, start.AddSeconds(179)));
        Assert.True(plan.ShopStands(200, 3, start.AddSeconds(200)));      // just arrived: time to buy
        Assert.True(plan.ShopStands(240, 3, start.AddSeconds(240)));
        Assert.False(plan.ShopStands(250, 3, start.AddSeconds(250)));     // has stood there long enough
        plan.SetVendorTarget(1448, new Vec4(-3712, -834, 11, 0));
        Assert.True(plan.ShopStands(10, 700, start));
        Assert.True(plan.ShopStands(100, 700, start.AddSeconds(100)));
        Assert.False(plan.ShopStands(181, 698, start.AddSeconds(181)));   // one who does not get there holds nobody
        plan.SetVendorTarget(1448, new Vec4(-3712, -834, 11, 0));
        for (int s = 20; s < 900; s += 20) Assert.True(plan.ShopStands(s, 5000 - 5 * s, start.AddSeconds(s)));
        Assert.False(plan.ShopStands(901, 10, start.AddSeconds(901)));
    }

    [Fact]
    public void BrokenGearAndNoSmithNear_ThePartyGoesHomeTogether()
    {
        var now = DateTime.UtcNow;
        var plan = new GroupPlan();
        var party = Enumerable.Range(1, 5).Select(g => { var m = Bot(1, g); Sense(m, 1); m.StoneReady = true; m.Inn = (m.MapId, m.Pos.X + 3000, m.Pos.Y); m.Durability = 80; return m; }).ToList();
        bool Goes(float shop = 2985, float smith = 60) => GroupCoordinator.HomeForTheSmith(plan, party, shop, now, _ => smith);
        Assert.False(Goes());                                             // nothing broken
        party[4].Durability = 0;
        Assert.True(Goes());
        Assert.False(Goes(shop: 400));                                    // a smith is near
        Assert.False(Goes(smith: 900));                                   // none at home
        party[2].Inn = (party[2].MapId, party[2].Pos.X - 3000, party[2].Pos.Y);
        Assert.False(Goes());                                             // that one lives elsewhere
        party[2].Inn = party[0].Inn;
        plan.Belong = 6;
        Assert.False(Goes());                                             // one is away
        plan.Belong = 5;
        party[1].StoneReady = false;
        Assert.False(Goes());                                             // one would stay behind
        party[1].StoneReady = true;
        plan.HomeTogetherNotBefore = now.AddMinutes(5);
        Assert.False(Goes());
    }

    // Dec 30, 2026, 17:46 to 18:32: four times half way to the same smith behind the mountains (FAULTS 309).
    [Fact]
    public void AMerchantThePartyDidNotReach_IsNotAskedForAgain()
    {
        var plan = new GroupPlan();
        var now = DateTime.UtcNow;
        Assert.False(plan.NoteShopNotReached(900, now));                  // no window, nobody to remember
        plan.SetVendorTarget(10379, new Vec4(5096, -360, 357, 1));
        Assert.False(plan.NoteShopNotReached(12, now));                   // stood there, only did not get everything
        Assert.True(plan.NoteShopNotReached(1000, now));
        Assert.Single(plan.ShopsNotReached(now));
        Assert.Empty(plan.ShopsNotReached(now.AddHours(4)));
        plan.SetVendorTarget(12962, new Vec4(3362, 1025, 3, 1), repairs: false);
        Assert.False(plan.VendorRepairs);
    }

    [Fact]
    public void WhoHasNoTrainerInReach_IsNoPupil()
    {
        var now = DateTime.UtcNow;
        var party = Party(0, 5, 10, 15, 20);
        foreach (var m in party.Take(3)) m.Identity!.HasUnlearnedSpells = true;
        Assert.True(GroupCoordinator.LessonsAreDue(new GroupPlan(), party, now, _ => 1200f));                                      // three of five go at once
        Assert.False(GroupCoordinator.LessonsAreDue(new GroupPlan(), party, now, m => m.Guid == party[0].Guid ? 1200f : null));    // one alone waits
        Assert.Equal(2000f, SpellProgressionLoader.SchoolReach(null, now));                        // after an hour also a trainer far away
        Assert.Equal(2000f, SpellProgressionLoader.SchoolReach(now.AddMinutes(-59), now));
        Assert.Equal(5000f, SpellProgressionLoader.SchoolReach(now.AddMinutes(-60), now));
        // The time of one alone outlives a restart: a new plan, the identity out of bot_memory.
        var kept = new BotIdentity();
        party[0].Identity!.PupilSinceUtc = now.AddMinutes(-160);
        BotMemory.Read(kept, BotMemory.Write(party[0].Identity!), now);
        Assert.Equal(now.AddMinutes(-160), kept.PupilSinceUtc);
        Assert.True(GroupCoordinator.LessonsAreDue(new GroupPlan(), party, now, m => m.Guid == party[0].Guid ? 1200f : null));
        // Taught at this level already, only the money was short: no second trip of all five for that, but round the corner (FAULTS 243).
        party[0].Identity!.TaughtAtLevel = party[0].Level;
        BotMemory.Read(kept, BotMemory.Write(party[0].Identity!), now);
        Assert.Equal(party[0].Level, kept.TaughtAtLevel);
        Assert.False(GroupCoordinator.LessonsAreDue(new GroupPlan(), party, now, m => m.Guid == party[0].Guid ? 1200f : null));
        Assert.True(GroupCoordinator.LessonsAreDue(new GroupPlan(), party, now, m => m.Guid == party[0].Guid ? 200f : null));
        party[0].Identity!.TaughtAtLevel = party[0].Level - 1;
        Assert.False(GroupCoordinator.LessonsAreDue(new GroupPlan(), party, now, m => m.Guid == party[0].Guid ? 1200f : null));   // one level is worth 500 yards (FAULTS 283)
        party[0].Identity!.TaughtAtLevel = party[0].Level - 3;
        Assert.True(GroupCoordinator.LessonsAreDue(new GroupPlan(), party, now, m => m.Guid == party[0].Guid ? 1200f : null));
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

    // Dec 29, 2026, 23:47: party H landed 24 seconds after its quarter of an hour, 170 yards before the trainers, and flew back (FAULTS 259).
    [Fact]
    public void ATripToSchoolThatComesNearer_GoesOn()
    {
        var now = DateTime.UtcNow;
        var party = Party(0, 5, 10, 15, 20);
        foreach (var m in party.Take(3)) m.Identity!.HasUnlearnedSpells = true;
        Vec4? Trainer(BotContext m, Vec4 from) => new Vec4(3000, 0, 0, 0);
        var plan = new GroupPlan();
        Assert.NotNull(GroupCoordinator.ToSchool(plan, party, now, Trainer).Town);
        foreach (var m in party) Sense(m, 1, x: 900);
        Assert.NotNull(GroupCoordinator.ToSchool(plan, party, now.AddMinutes(14), Trainer).Town);
        foreach (var m in party) Sense(m, 1, x: 2700);
        Assert.NotNull(GroupCoordinator.ToSchool(plan, party, now.AddMinutes(18), Trainer).Town);        // late, but nearly there
        Assert.NotNull(GroupCoordinator.ToSchool(plan, party, now.AddMinutes(22), Trainer).Town);
        Assert.Equal((null, false), GroupCoordinator.ToSchool(plan, party, now.AddMinutes(24), Trainer)); // no nearer for five minutes
    }

    [Theory]
    [InlineData(true, Goal.Maintenance, 7, 7, true)]
    [InlineData(true, Goal.Training, 7, 7, true)]
    [InlineData(true, Goal.Questing, 7, 7, false)]          // the party's trip: two of them decide
    [InlineData(false, Goal.Maintenance, 7, 7, false)]      // alone the Core hands it back itself
    [InlineData(true, Goal.Maintenance, 7, 8, false)]       // word of an older order
    public void NoWayForAnOwnErrand_EndsIt(bool grouped, Goal goal, long sent, long heard, bool ends)
    {
        var ctx = new BotContext { Guid = 209, NormalRules = true, Identity = new BotIdentity { Guid = 209, NormalRules = true, GroupId = grouped ? 13 : null } };
        ctx.SetGoal(goal, "test");
        Assert.Equal(ends, BotExecutor.OnItsOwnErrand(ctx, new Outstanding { CorrelationId = sent, CommandType = "MOVE_TO" }, heard));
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

    [Fact]
    public void WhoTheTankCannotSee_ComesRightUpToIt()
    {
        var (visit, party) = Chasm(389, 0);
        var now = DateTime.UtcNow;
        Sense(party[1], 1, level: 14, x: 14, map: 389);
        Assert.Equal(DungeonStage.Step, DungeonDriver.Decide(visit, party, now).Stage);        // fourteen yards are together
        DungeonDriver.Report(visit, "phase=apart|x=0.0|y=0.0|z=0.0|left=30|unseen=Second|away=14", 389, now);
        Assert.Equal(DungeonStage.Gather, DungeonDriver.Decide(visit, party, now.AddSeconds(1)).Stage);
        Sense(party[1], 1, level: 14, x: 3, map: 389);
        Assert.Equal(DungeonStage.Step, DungeonDriver.Decide(visit, party, now.AddSeconds(4)).Stage);
        Sense(party[1], 1, level: 14, x: 14, map: 389);
        Assert.Equal(DungeonStage.Step, DungeonDriver.Decide(visit, party, now.AddSeconds(20)).Stage);     // no longer waited for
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

    // Dec 31, 2026, 13:56: a hand-in of one's own, planned before the party had formed again (FAULTS 338).
    [Theory]
    [InlineData(-10532f, true)]
    [InlineData(-3110f, false)]      // that is where the party goes anyway
    public void AWalkPlannedBeforeTheParty_EndsWithIt(float own, bool dropped)
    {
        var m = Bot(1, 10);
        Sense(m, 1, x: -3258);
        m.SetGoal(Goal.Questing, "to_turnin");
        m.Target = new Vec4(own, 0, 0, 0);
        m.Pending = new Outstanding { CommandType = "MOVE_TO", DeadlineUtc = DateTime.UtcNow.AddMinutes(5) };
        Assert.False(m.WalksForAnOldOrder(DateTime.UtcNow.AddSeconds(3)));       // alone: its own business
        m.GroupOrder = GroupOrder.DefendAt(3, new Vec4(-3102, 0, 0, 0));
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

    // Eight of ten places of quest 1491 lie behind a hole in the ground of the cave before the Wailing Caverns (Dec 30, 2026, FAULTS 271).
    [Theory]
    [InlineData(1, true, 2, true)]
    [InlineData(1, true, 1, false)]       // there is no other place: aside, as before
    [InlineData(1, false, 2, false)]      // over the sea or behind the mountains: that is said of the quest
    [InlineData(0, true, 2, false)]       // the raid's characters
    public void AShutOffPlace_LeadsToTheNextPlaceOfTheSameQuest(int normalRules, bool shut, int places, bool next)
    {
        var (planner, quest) = PriestsQuest();
        var prey = quest.Node.Objectives[0];
        prey.TargetFriendly = false;
        prey.Count = 5;
        prey.SpawnPositions.AddRange(new[] { (300f, 0f, 0f), (900f, 0f, 0f) }.Take(places));
        (prey.GrindX, prey.GrindY) = (300f, 0f);
        var ctx = Bot(normalRules);
        Sense(ctx, normalRules, x: 0);
        ctx.QuestLog[5625] = new QuestLogEntry { Status = 3 };
        ctx.Quest = new QuestScratch { Active = quest };
        ctx.Quest.Batch.Add(quest);
        ctx.SetGoal(Goal.Questing, "to_objective");
        ctx.Target = new Vec4(300, 0, 0, ctx.MapId);
        ctx.Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = "no_way", Shut = shut, Dest = new Vec4(302, 1, 0, ctx.MapId), Utc = DateTime.UtcNow };
        planner.PlanNext(ctx, new BotStateSnapshot());
        Assert.Equal(next, !quest.Failed && ctx.Step == "plan" && ctx.Identity!.DeferredQuestIds.Count == 0);
        if (!next) return;
        var walk = Sent(planner.PlanNext(ctx, new BotStateSnapshot()))!;
        Assert.Equal("MOVE_TO", walk.Type);
        Assert.Equal(900f, Convert.ToSingle(walk.Payload["x"]));
    }

    // Dec 30, 2026: fourteen dragonmaws were dead and the far end of the pass was missing; they killed on instead of walking there (FAULTS 282).
    [Theory]
    [InlineData(1, true, 600f)]
    [InlineData(1, false, 300f)]        // nothing but the counts: more of the same, as before
    [InlineData(0, true, 300f)]         // the raid's characters
    public void FullCountsAndAPlaceMissing_WalksThere(int normalRules, bool place, float goes)
    {
        var (planner, quest) = PriestsQuest();
        var prey = quest.Node.Objectives[0];
        (prey.TargetFriendly, prey.Count, prey.GrindX, prey.GrindY) = (false, 5, 300f, 0f);
        prey.SpawnPositions.Add((300f, 0f, 0f));
        var ctx = Bot(normalRules);
        Sense(ctx, normalRules, x: 0);
        if (place)
        {
            quest.Node.SpecialFlags = 2;
            quest.Node.Deeds.Add(new QuestDeed { Map = ctx.MapId, Places = [(600f, 0f, 0f)] });
        }
        ctx.QuestLog[5625] = new QuestLogEntry { Status = 3, MobCounts = [5, 5, 5, 5] };
        ctx.Quest = new QuestScratch();
        ctx.Quest.Batch.Add(quest);
        ctx.SetGoal(Goal.Questing, "plan");
        var walk = Sent(planner.PlanNext(ctx, new BotStateSnapshot()))!;
        Assert.Equal(goes, Convert.ToSingle(walk.Payload["x"]));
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

    // Dec 28, 2026: quest 38 was put aside for an hour after two deaths, the server restarted, and the next way led to quest 38.
    // Dec 29, 2026: the Horde party was wiped out three times at the same caves, twice right after a restart (FAULTS 229).
    [Theory]
    [InlineData(3, true)]     // still owed: everybody remembers it, longer the second time, and it outlives a restart
    [InlineData(1, false)]    // done and on the way to hand it in: stays open
    public void WhatBeatThePartyIsRememberedByEverybody(int status, bool remembered)
    {
        var node = new QuestNode { QuestId = 1486, Objectives = [new QuestObjective { Slot = 1, CreatureOrGOId = 3630, Count = 1 }] };
        var members = Enumerable.Range(1, 2).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); m.QuestLog[1486] = new QuestLogEntry { Status = status }; return m; }).ToList();
        var planner = Bot(1, -1);
        planner.Quest = new QuestScratch { Active = new BatchQuest { QuestId = 1486, Node = node, Accepted = true } };
        var plan = new GroupPlan { Virtual = planner };
        var now = DateTime.UtcNow;
        GroupCoordinator.RememberDefeat(plan, members);
        Assert.All(members, m => Assert.Equal(remembered, m.Identity!.DeferredQuestIds.ContainsKey(1486)));
        if (!remembered) return;
        var after = new BotIdentity { Guid = 1, Level = members[0].Identity!.Level };
        BotMemory.Read(after, BotMemory.Write(members[0].Identity!), now.AddMinutes(30));
        Assert.True(after.DeferredQuestIds[1486].IsExpired(now.AddMinutes(61), after.Level));
        Assert.False(after.DeferredQuestIds[1486].IsExpired(now.AddMinutes(59), after.Level));
        GroupCoordinator.RememberDefeat(plan, members);
        Assert.False(members[0].Identity!.DeferredQuestIds[1486].IsExpired(now.AddMinutes(119), after.Level));
        GroupCoordinator.RememberDefeat(new GroupPlan(), members);      // nothing to blame

        // The place itself is shunned for four hours, by whoever fell there, and that outlives a restart too (FAULTS 233).
        foreach (var m in members) { m.Dead = true; m.Pos = new Vec3(100f + m.Guid, 200f, 0); m.MapId = 1; }
        var beaten = new GroupPlan();
        foreach (var m in members) beaten.Fell.Add((now.AddMinutes(-2), m.FallenAt));
        GroupCoordinator.RememberDefeat(beaten, members);
        var later = new GroupPlan();
        foreach (var m in members)
        {
            var kept = new BotIdentity { Guid = m.Guid, Level = m.Identity!.Level };
            BotMemory.Read(kept, BotMemory.Write(m.Identity!), now.AddHours(3));
            foreach (var f in kept.Fallen) later.Fell.Add((f.Utc, new Vec4(f.X, f.Y, 0, f.Map)));
        }
        var party = new BotIdentity { Guid = -1 };
        foreach (var f in later.Fell) party.Fallen.Add((f.At.X, f.At.Y, f.At.Map, f.Utc));
        Assert.True(party.FellHere(1, 150f, 200f, 2, now.AddHours(3.9)));
        Assert.False(party.FellHere(1, 150f, 200f, 2, now.AddHours(4.1)));
        Assert.False(party.FellHere(1, 400f, 200f, 2, now.AddHours(1)));
        // And until the weakest is two levels higher, by all of them, over a restart: the four hours were over, and they fell there again (FAULTS 295).
        int then = members.Min(m => m.Level);
        foreach (var m in members)
        {
            var kept = new BotIdentity { Guid = -1, Level = then + 1 };
            BotMemory.Read(kept, BotMemory.Write(m.Identity!), now.AddHours(20));
            Assert.True(kept.FellHere(1, 150f, 200f, 2, now.AddHours(20)));
            Assert.False(kept.FellHere(1, 400f, 200f, 2, now.AddHours(20)));
            Assert.False(kept.FellHere(1, 150f, 200f, 2, now.AddDays(3.1)));
            kept.Level = then + 2;
            Assert.False(kept.FellHere(1, 150f, 200f, 2, now.AddHours(20)));
        }
        foreach (var m in members) { m.Dead = false; m.Identity!.Fallen.Clear(); }

        members[1].Identity!.Fallen.Add((-757f, -2066f, 1, now.AddMinutes(-5)));
        var fresh = new GroupPlan();                                    // after a restart
        GroupCoordinator.RecallTheFallen(fresh, members);
        GroupCoordinator.RecallTheFallen(fresh, members);
        Assert.Single(fresh.Fell);
        Assert.True(fresh.FellNear(1, -740f, -2060f, 150f));

        var early = new GroupPlan { Virtual = planner };                // planned before the second one was there
        GroupCoordinator.RecallTheFallen(early, [members[0]]);
        planner.Quest.Active = new BatchQuest { QuestId = 1486, Node = node, Accepted = true };
        planner.Pending = new Outstanding { CommandType = "MOVE_TO", ExpectedEvent = "TASK_COMPLETE", IsObjectiveGrind = true };
        GroupCoordinator.RecallTheFallen(early, [members[0]]);
        Assert.NotNull(planner.Quest.Active);                           // nobody new: the plan stands
        GroupCoordinator.RecallTheFallen(early, members);
        Assert.Null(planner.Quest.Active);
        Assert.Null(planner.Pending);
    }

    // Dec 29, 2026: the twenty alone carried 81 finished quests; any goal closer than the ender went first (FAULTS 252).
    [Theory]
    [InlineData(1350, 20, 2942, false, true)]       // "A Dark Threat Looms", seven minutes to walk
    [InlineData(680, 20, 5008, false, false)]       // twelve minutes for less than the enemies on the way would bring
    [InlineData(1350, 20, 2942, true, true)]        // each of a party gets it
    [InlineData(1350, 11, 2942, false, false)]      // nine levels above it a fifth is left
    public void AFinishedQuestThatPaysForItsWayGoesFirst(int xp, int questLevel, float yards, bool grouped, bool goes)
    {
        var ctx = new BotContext { Guid = 215, NormalRules = true, MapId = 0, Pos = new Vec3(0, 0, 0), Identity = new BotIdentity { Guid = 215, Level = 20, NormalRules = true, GroupId = grouped ? 7 : null } };
        var quest = new BatchQuest { QuestId = 161, Accepted = true, Node = new QuestNode { QuestId = 161, QuestLevel = questLevel, RewXP = xp, TurnIn = new() { Map = 0, X = yards } } };
        Assert.Equal(goes, QuestPlanner.HandInThatPays(ctx, [quest]) != null);
    }

    // Dec 30, 2026: seven times in three hours somebody left a goal near by for an ender many times farther, and walked back for it (FAULTS 278).
    [Theory]
    [InlineData(659, 2813, false, true)]
    [InlineData(659, 2813, true, false)]            // it has failed before: the reward first
    [InlineData(673, 1571, false, false)]           // not even half as far: as before
    [InlineData(390, 500, true, true)]              // the same neighbourhood
    public void AGoalMuchNearerThanTheEnderGoesFirst(float goal, float ender, bool failed, bool first)
    {
        var ctx = new BotContext { Guid = 215, NormalRules = true, Identity = new BotIdentity { Guid = 215, Level = 20, NormalRules = true } };
        if (failed) ctx.Identity.QuestFailStreak[91] = 1;
        Assert.Equal(first, QuestPlanner.GoalFirst(ctx, 91, goal, ender));
    }

    // Dec 30, 2026, 11:49: a crate 428 yards off, and Darbrook set out for an ender 2,744 yards away (FAULTS 287).
    [Theory]
    [InlineData(428, 2744, true, 4209, false, true)]
    [InlineData(428, 2744, true, 4209, true, false)]        // it has failed before, and it is no longer the same neighbourhood: the reward first
    [InlineData(900, 1500, true, null, false, false)]       // not three times nearer than one that pays
    [InlineData(900, 1500, false, null, false, true)]       // one that does not pay waits for anything nearer, as with hunting grounds
    [InlineData(390, 50, false, null, false, false)]        // the ender stands beside us
    [InlineData(428, 2744, true, 120, false, false)]        // the hunting ground is nearer still: its own rule decides
    public void ADeedNearByGoesBeforeAFarHandIn(float deed, float ender, bool pays, int? goal, bool failed, bool first)
    {
        var ctx = new BotContext { Guid = 221, NormalRules = true, Identity = new BotIdentity { Guid = 221, Level = 21, NormalRules = true } };
        if (failed) ctx.Identity.QuestFailStreak[2038] = 1;
        Assert.Equal(first, QuestPlanner.DeedFirst(ctx, 2038, deed, ender, pays, goal));
    }

    // Dec 30, 2026, 11:41: three finished quests for a druid 170 yards away, all "no way" from an hour before and far off (FAULTS 288).
    [Fact]
    public void WhatWasPutAsideForItsWay_CountsAgainNearThePlace()
    {
        var id = new BotIdentity { Guid = 222, Level = 21, NormalRules = true };
        Vec4 coast = new(6842, -677, 84, 1), moonglade = new(8020, -2679, 486, 1), there = new(7867, -2594, 487, 1);
        foreach (var quest in new[] { 26, 5921, 99, 100 }) id.DeferQuest(quest, TimeSpan.FromMinutes(60));
        id.DeferredQuestIds[26].Way = (coast, moonglade);
        id.DeferredQuestIds[5921].Way = (there, moonglade);                 // asked from beside it and refused: no second time
        id.DeferredQuestIds[99].Way = (coast, new Vec4(8020, -2679, 486, 0));  // over the sea
        Assert.Empty(id.LiftWhatIsNearNow(coast));
        Assert.Equal([26], id.NearNow(there));                              // only asked, nothing lifted yet
        var kept = new BotIdentity { Guid = 222, Level = 21, NormalRules = true };
        BotMemory.Read(kept, BotMemory.Write(id), DateTime.UtcNow);
        Assert.Equal([26], kept.NearNow(there));                            // and it outlives a restart
        Assert.Equal([26], id.LiftWhatIsNearNow(there));
        Assert.Equal([99, 100, 5921], id.DeferredQuestIds.Keys.Order());    // 100: aside for something else
        Assert.Empty(id.LiftWhatIsNearNow(there));
    }

    [Fact]
    public void SeveralHandInsAtOnePlacePayTogether()
    {
        BatchQuest At(int id, int xp, float x, int map = 0) => new() { QuestId = id, Accepted = true, Node = new QuestNode { QuestId = id, QuestLevel = 20, RewXP = xp, TurnIn = new() { Map = map, X = x } } };
        var ctx = new BotContext { Guid = 215, NormalRules = true, MapId = 0, Pos = new Vec3(0, 0, 0), Identity = new BotIdentity { Guid = 215, Level = 20, NormalRules = true } };
        Assert.Null(QuestPlanner.HandInThatPays(ctx, [At(1, 300, 3000)]));
        Assert.NotNull(QuestPlanner.HandInThatPays(ctx, [At(1, 300, 3000), At(2, 300, 3100)]));
        Assert.Null(QuestPlanner.HandInThatPays(ctx, [At(1, 300, 3000), At(2, 5000, 3100, map: 1)]));       // the other one lies over the sea
        Assert.Equal(4, QuestPlanner.HandInThatPays(ctx, [At(3, 200, 1000), At(4, 1250, 1800)])!.QuestId);  // not the nearest, the one worth most for its way
        Assert.Equal(270f, new QuestNode { QuestLevel = 20, RewXP = 1350 }.XpAt(29), 1);
        Assert.Equal(135f, new QuestNode { QuestLevel = 20, RewXP = 1350 }.XpAt(40), 1);
    }

    // Dec 29, 2026: one refused way put 144 quests aside "until level 21 to 52", finished ones among them (FAULTS 252).
    [Fact]
    public void ARefusedWayPutsAQuestAsideForAWhileOnly()
    {
        var id = new BotIdentity { Guid = 218, Level = 20, NormalRules = true };
        id.DeferQuestUntilLevel(1338, 47);
        Assert.False(id.DeferredQuestIds[1338].IsExpired(DateTime.UtcNow, 20));
        Assert.True(id.DeferredQuestIds[1338].IsExpired(DateTime.UtcNow.AddMinutes(46), 20));

        var old = new BotIdentity { Guid = 218, Level = 20, NormalRules = true };
        BotMemory.Read(old, """{"Aside":[{"Quest":237,"Until":null,"Level":21}],"Defeats":{},"Spots":[{"X":-9472,"Y":35,"Danger":25}]}""", DateTime.UtcNow);
        old.PruneExpiredDeferrals();
        Assert.Empty(old.DeferredQuestIds);
        Assert.False(old.IsPathBlacklisted(-9471.9f, 34.7f));       // Goldshire is not blocked because an ogre stands beside the road
    }

    // Dec 29, 2026: two solo characters picked Serpentbloom before the Wailing Caverns and died six times (FAULTS 257).
    [Fact]
    public void ThingsAmongElitesAreNotForOneAlone()
    {
        var elites = new Dictionary<(int, int, int), List<(float X, float Y, float Z, int Level)>>();
        foreach (var e in new[] { (X: -650f, Y: -2030f, Z: 66f, Level: 16), (X: -640f, Y: -2020f, Z: 65f, Level: 17), (X: -900f, Y: -2000f, Z: 90f, Level: 40) })
        {
            var cell = QuestNode.EliteCell(1, e.X, e.Y);
            if (!elites.TryGetValue(cell, out var here)) elites[cell] = here = new();
            here.Add(e);
        }
        Assert.Equal(17, QuestNode.ElitesAround([(1, -652f, -2003f, 66f), (1, -645f, -2035f, 66f)], elites));
        Assert.Equal(17, QuestNode.ElitesAround([(1, -645f, -2035f, 66f), (1, 100f, 100f, 0f)], elites));                             // half of the places
        Assert.Equal(0, QuestNode.ElitesAround([(1, -645f, -2035f, 66f), (1, 100f, 100f, 0f), (1, 200f, 100f, 0f)], elites));         // enough others
        Assert.Equal(0, QuestNode.ElitesAround([(1, -900f, -2000f, 90f)], elites));                                                  // a single one can be avoided
        Assert.Equal(0, QuestNode.ElitesAround([(1, -645f, -2035f, 100f)], elites));                                                 // they stand in the cave below

        var bloom = new QuestNode { QuestId = 962, ItemObjectives = [new QuestItemReq { ItemId = 5339, Count = 10, AmongElites = 17, GoSources = { new GameObjectDropSource { SpawnCount = 5 } } }] };
        Assert.True(bloom.TooMuchAlone(23, true, true));
        Assert.False(bloom.TooMuchAlone(27, true, true));
        Assert.False(bloom.TooMuchAlone(23, false, true));                                                                           // a party may
        Assert.False(bloom.TooMuchAlone(23, true, false));
    }

    [Fact]
    public void NoPathAgainAndAgainMeansNoWay()
    {
        var now = DateTime.UtcNow;
        BotContext[] members = [new() { Guid = 209 }, new() { Guid = 210 }, new() { Guid = 211 }];
        for (int i = 0; i < 3; i++) foreach (var m in members) m.NoPathAgain(-556, -2315 + i, now.AddSeconds(8 * i));
        Assert.Null(GroupCoordinator.NoWayThere(members, -556, -2315, now.AddSeconds(20)));                 // may be a bad foothold
        members[0].NoPathAgain(-556, -2315, now.AddSeconds(24));
        Assert.Null(GroupCoordinator.NoWayThere(members, -556, -2315, now.AddSeconds(25)));                 // one alone does not decide
        members[1].NoPathAgain(-900, -2315, now.AddSeconds(24));                                            // another place: counted anew
        Assert.Null(GroupCoordinator.NoWayThere(members, -556, -2315, now.AddSeconds(25)));
        members[2].NoPathAgain(-556, -2315, now.AddSeconds(26));
        Assert.Equal("no_way", GroupCoordinator.NoWayThere(members, -556, -2315, now.AddSeconds(27)));
    }

    [Fact]
    public void WhoIsHemmedInDoesNotBlameTheQuests()
    {
        var ctx = new BotContext { Guid = 219, NormalRules = true, MapId = 0, Pos = new Vec3(-8959, -2311, 132) };
        Assert.False(ctx.TheSpotIsAtFault(127, Now));                       // the first one may be too much for us
        Assert.True(ctx.TheSpotIsAtFault(1338, Now.AddSeconds(18)));
        Assert.True(ctx.TheSpotIsAtFault(2041, Now.AddSeconds(36)));
        Assert.False(ctx.TheSpotIsAtFault(2041, Now.AddSeconds(54)));       // the same one again: that one it is
        ctx.Pos = new Vec3(-8900, -2311, 132);
        Assert.False(ctx.TheSpotIsAtFault(13, Now.AddSeconds(70)));         // somewhere else
        Assert.False(ctx.TheSpotIsAtFault(263, Now.AddMinutes(6)));         // long ago
    }

    // Dec 29, 2026: nine characters spent 780 minutes on "The Guns of Northwatch", put aside for 15 minutes each time (FAULTS 253).
    [Fact]
    public void AQuestThatKeepsBeatingUsRestsLonger()
    {
        var id = new BotIdentity { Guid = 227, Level = 22, NormalRules = true };
        int Beaten(int gained = 10) { var r = id.RestAfter(891, TimeSpan.FromMinutes(15), gained); id.DeferQuest(891, r); return (int)r.TotalMinutes; }
        Assert.Equal([15, 15, 30, 60, 120, 240, 240], Enumerable.Range(0, 7).Select(_ => Beaten()));
        Assert.Equal(15, Beaten(11));                                    // one more of them counted: it goes on
        Assert.Equal(15, Beaten(11)); Assert.Equal(30, Beaten(11));

        var kept = new BotIdentity { Guid = 227, Level = 22, NormalRules = true };
        BotMemory.Read(kept, BotMemory.Write(id), DateTime.UtcNow);
        Assert.Equal((3, 22, 11), kept.Beaten[891]);                     // a restart does not wipe it out
        kept.PruneExpiredDeferrals();
        Assert.True(kept.DeferredQuestIds.ContainsKey(891));
        kept.Level = 23;                                                 // a level more: it is tried again at once
        kept.PruneExpiredDeferrals();
        Assert.Empty(kept.DeferredQuestIds);
        Assert.Equal(15, (int)kept.RestAfter(891, TimeSpan.FromMinutes(15), 11).TotalMinutes);

        Assert.Equal(20, (int)id.RestAfter(65, TimeSpan.FromMinutes(20), 0, finished: true).TotalMinutes);      // a finished one only waits for its way
        Assert.False(id.Beaten.ContainsKey(65));
        id.GroupId = 7;
        Assert.Equal(15, Beaten(11));                                    // a party has its own reckoning
    }

    // FAULTS 314: twice a level for eight levels, 155 deaths of nine characters in two days.
    [Fact]
    public void AQuestThatBeatUsFiveTimesRestsForThreeLevels()
    {
        var id = new BotIdentity { Guid = 230, Level = 20, NormalRules = true };
        for (int i = 1; i <= 5; i++)
        {
            id.DeferQuest(891, id.RestAfter(891, TimeSpan.FromMinutes(240), 0));
            Assert.Equal(i == 5, id.CountDefeat(891));
            if (i == 5) break;
            id.Level++;
            id.PruneExpiredDeferrals();
            Assert.Empty(id.DeferredQuestIds);                           // a level more: tried again
        }
        var kept = new BotIdentity { Guid = 230, Level = 24, NormalRules = true };
        BotMemory.Read(kept, BotMemory.Write(id), DateTime.UtcNow);
        foreach (int level in new[] { 24, 25, 26 })
        {
            kept.Level = level;
            kept.PruneExpiredDeferrals();
            Assert.True(kept.DeferredQuestIds.ContainsKey(891));
        }
        kept.Level = 27;
        kept.PruneExpiredDeferrals();
        Assert.Empty(kept.DeferredQuestIds);
        Assert.Empty(kept.GivenUp);
        id.GroupId = 7;
        Assert.False(id.CountDefeat(65));                                // a party has its own reckoning
    }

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
    public void ADeadBoss_NeedNotBeVisited()
    {
        var (visit, _) = Chasm(389, 0);
        Assert.False(DungeonDriver.Killed(visit, 77));               // one of the crew
        Assert.True(DungeonDriver.Killed(visit, 2));                 // the second before the first
        Assert.Equal(0, visit.Next);
        Assert.False(DungeonDriver.Killed(visit, 2));
        var kept = new DungeonVisit { Entry = visit.Entry, Door = visit.Door, TankGuid = 3, Bosses = visit.Bosses };
        kept.Restore(visit.Note(DateTime.UtcNow));
        Assert.True(DungeonDriver.Killed(kept, 1));
        Assert.Equal((2, "cleared"), (kept.Next, kept.Over));
        DungeonDriver.Report(visit, "phase=there|x=100.0|y=0.0|z=0.0|left=0", 389, DateTime.UtcNow);
        Assert.Equal("cleared", visit.Over);
    }

    [Fact]
    public void APartyGoesIntoADungeon_TheTankFirst()
    {
        var (visit, party) = Chasm(1, 300);
        Assert.Equal(3, DungeonDriver.TankOf(party).Guid);
        Assert.Equal(DungeonStage.Meet, DungeonDriver.Decide(visit, party).Stage);
        foreach (var m in party.Skip(1)) Sense(m, 1, level: 14, x: 200, map: 1);
        Assert.Equal(DungeonStage.Meet, DungeonDriver.Decide(visit, party).Stage);          // the first is not here yet
        Sense(party[0], 1, level: 14, x: 230, map: 1);
        Assert.Equal((DungeonStage.Gather, 200f), (DungeonDriver.Decide(visit, party).Stage, DungeonDriver.Decide(visit, party).At.X));
        Sense(party[0], 1, level: 14, x: 210, map: 1);
        var towards = DungeonDriver.Decide(visit, party);                                   // the same pace, the door is the goal
        Assert.Equal((DungeonStage.Step, 0f, 1), (towards.Stage, towards.At.X, towards.At.Map));
        DungeonDriver.Report(visit, "phase=there|x=9.0|y=0.0|z=0.0|left=0", 1, DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal(0, visit.Next);                                                        // no boss before the door
        foreach (var m in party) Sense(m, 1, level: 14, x: m.Guid == 3 ? 10 : 27, map: 1);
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
    public void WhoFightsCannotCome_TheOthersGoThere()
    {
        var plan = new GroupPlan();
        var now = DateTime.UtcNow;
        List<BotContext> Fighting(float[] xs, params int[] who)
        {
            var party = Party(xs);
            foreach (int i in who) party[i].InCombat = true;
            return party;
        }
        plan.SetPhase(GroupPhase.TravelToGiver);
        Assert.Equal(0f, GroupCoordinator.RejoinAt(plan, Fighting([0, 81, 47, 187, 61]), now)!.Value.X);                    // the tank stands alone there
        Assert.Equal(47f, GroupCoordinator.RejoinAt(plan, Fighting([0, 81, 47, 187, 61], 1, 2, 3, 4), now.AddSeconds(5))!.Value.X);   // three of them close together
        Assert.Equal(47f, GroupCoordinator.RejoinAt(plan, Fighting([20, 95, 90, 187, 92], 1, 2, 3, 4), now.AddSeconds(9))!.Value.X);  // not a new place every tick
        Assert.Equal(95f, GroupCoordinator.RejoinAt(plan, Fighting([20, 95, 90, 187, 92], 1), now.AddSeconds(25))!.Value.X);
        Assert.Equal(95f, GroupCoordinator.RejoinAt(plan, Fighting([20, 95, 90, 187, 92], 0, 1, 2, 3, 4), now.AddSeconds(45))!.Value.X);   // all of us have our hands full
        Assert.Equal(95f, GroupCoordinator.RejoinAt(plan, Fighting([95, 95, 95, 95, 2380], 4), now.AddSeconds(65))!.Value.X);              // half an hour away: whoever fights there comes afterwards
        var march = new GroupPlan();
        march.SetPhase(GroupPhase.TravelToGiver);
        Assert.Equal(0f, GroupCoordinator.RejoinAt(march, Fighting([600, 605, 610, 615, 0]), now)!.Value.X);
        Assert.Equal(0f, GroupCoordinator.RejoinAt(march, Fighting([500, 505, 510, 515, 0], 3), now.AddSeconds(30))!.Value.X);             // a wolf on the way: the march goes on
    }

    // Dec 31, 2026, 14:11: nothing left in the southern Barrens, fourteen quests in Ashenvale (FAULTS 340).
    [Fact]
    public void AParty_GoesOnToWhereTheWorkIs()
    {
        static (QuestNode, int) At(int id, float x, int xp, int level = 24, int takers = 5)
            => (new QuestNode { QuestId = id, QuestLevel = level, RewXP = xp, Giver = new QuestNpcLocation { NpcEntry = id, Map = 1, X = x } }, takers);
        var from = new Vec4(0, 0, 0, 1);
        var open = new List<(QuestNode, int)>
        {
            At(1, 2000, 2000), At(2, 2100, 2000),                                                   // two only: no journey for them
            At(13, 100, 5000), At(14, 100, 5000), At(15, 100, 5000),                                // where we stand: looked at already
            At(3, 6000, 2000), At(4, 6100, 2000), At(5, 6200, 2000), At(6, 6050, 2000),
            At(7, 9000, 2100), At(8, 9000, 2100), At(9, 9000, 2100),
            At(10, 3000, 9000, level: 30), At(11, 3000, 9000, takers: 2), At(12, 3000, 9000),       // too hard, not for most of us
        };
        var hub = GroupCoordinator.NextHub(open, from, 5, 24, []);
        Assert.InRange(hub!.Value.At.X, 6000, 6200);
        Assert.Equal(4, hub.Value.Quests);
        Assert.Equal(9000, GroupCoordinator.NextHub(open, from, 5, 24, [hub.Value.At])!.Value.At.X);
        Assert.Null(GroupCoordinator.NextHub(open, from, 5, 24, [hub.Value.At, new Vec4(9000, 0, 0, 1)]));
    }

    // Dec 31, 2026, 14:10: 35 seconds for 268 yards (FAULTS 339).
    [Fact]
    public void AParty_GetsTheTimeToGoAfterAWalkingGiver()
    {
        var now = DateTime.UtcNow;
        var gann = new QuestNpcLocation { NpcEntry = 993342, Map = 0, X = 0, Y = 0 };
        Assert.Null(GroupCoordinator.UntilMet(Party(0, 1, 2, 3, 4), gann, now));                  // stands where he stands
        Strollers.Saw(993342, new Vec4(268, 0, 0, 0), now);
        Assert.Equal(98, (int)(GroupCoordinator.UntilMet(Party(0, 1, 2, 3, 4), gann, now)!.Value - now).TotalSeconds);
        Assert.Null(GroupCoordinator.UntilMet(Party(0, 1, 2, 3, 4), gann, now.AddMinutes(4)));    // long ago
    }

    // Dec 31, 2026, 17:52: 5,300 yards for one quest, past nineteen (FAULTS 350).
    [Fact]
    public void AParty_LooksAroundOncePerPlace()
    {
        var plan = new GroupPlan();
        var here = new Vec4(900, 900, 100, 1);
        Assert.True(plan.MayLookAround(here, Now));
        plan.LookedAround(here, false, Now);
        Assert.False(plan.MayLookAround(new Vec4(1200, 900, 100, 1), Now.AddMinutes(19)));
        Assert.True(plan.MayLookAround(new Vec4(1500, 900, 100, 1), Now));
        Assert.True(plan.MayLookAround(new Vec4(900, 900, 100, 0), Now));
        Assert.True(plan.MayLookAround(here, Now.AddMinutes(20)));
        plan.LookedAround(here, true, Now.AddMinutes(30));
        Assert.True(plan.MayLookAround(here, Now.AddMinutes(33)));
    }

    [Theory]
    [InlineData(5000, new[] { 1000 }, 1)]                       // one quest a thousand yards off: first
    [InlineData(5000, new[] { 3000, 3050, 3100 }, 3)]           // a village on this side of the goal
    [InlineData(5000, new[] { 3000, 3050 }, 0)]                 // two are no village
    [InlineData(5000, new[] { 6000, 6050, 6100 }, 0)]           // farther than the goal
    [InlineData(1200, new[] { 1000 }, 0)]                       // no long trip
    public void BeforeALongTrip_ThePartyLooksForWorkNearer(int goal, int[] givers, int taken)
    {
        var graph = new QuestGraphLoader(null!, NullLogger<QuestGraphLoader>.Instance);
        typeof(QuestGraphLoader).GetField("_quests", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(graph, givers.Select((x, i) =>
            new QuestNode { QuestId = 100 + i, Title = "Work", MinLevel = 1, QuestLevel = 4, RewXP = 300, Giver = new() { NpcEntry = 10 + i, X = x, Map = 0 }, TurnIn = new() { NpcEntry = 10 + i, X = x, Map = 0 } }).ToDictionary(q => q.QuestId));
        typeof(QuestGraphLoader).GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(graph, true);
        var members = Enumerable.Range(1, 5).Select(g => { var m = Bot(1, g); Sense(m, 1, supplies: 0); m.Identity!.Level = 4; return m; }).ToList();
        var party = new BotContext { Guid = -1, Name = "party", Level = 4, Identity = new BotIdentity { Guid = -1, NormalRules = true, Level = 4 }, NormalRules = true, Quest = new QuestScratch() };
        var plan = new GroupPlan();
        var trip = new BridgeCommand("MOVE_TO", new { x = (float)goal, y = 0f, z = 0f, mapId = 0 });
        Assert.Equal(taken > 0, GroupCoordinator.LooksAround(plan, party, members, graph, trip, 1, GroupPhase.Objective));
        Assert.Equal(taken, party.Quest!.Batch.Count(b => !b.Accepted));
        Assert.Equal(taken > 1, plan.Hub != null);
        Assert.False(plan.WideReach);
        Assert.False(GroupCoordinator.LooksAround(plan, party, members, graph, trip, 1, GroupPhase.Objective));       // once
    }

    // Dec 31, 2026, 17:51: one at the innkeeper while four hand in (FAULTS 349).
    [Theory]
    [InlineData(82, 36, 1, true)]
    [InlineData(82, 121, 1, false)]      // long enough
    [InlineData(400, 36, 1, false)]      // not close by
    [InlineData(82, 36, 5, false)]       // nobody could: another matter
    public void OneOnTheWayToTheHandIn_IsWaitedFor(float yards, int seconds, int owing, bool waits)
    {
        var node = new QuestNode { QuestId = 6283, Giver = new QuestNpcLocation { NpcEntry = 11860, Map = 0 } };
        node.TurnIn = node.Giver;
        var party = Party(yards, 1, 2, 3, 4);
        foreach (var m in party.Take(owing)) m.QuestLog[6283] = new QuestLogEntry { Status = 1 };
        Assert.Equal(waits ? party[0] : null, GroupCoordinator.LateOne(party, 6283, node, node.TurnIn, Now, Now.AddSeconds(seconds)));
    }

    // Dec 31, 2026, 12:52 to 13:06: 1,587 yards for the crow, 6,300 by road (FAULTS 335).
    [Fact]
    public void WhoIsFarAway_GetsTimeForTheRoad()
    {
        var now = DateTime.UtcNow;
        var plan = new GroupPlan();
        List<BotContext> At(float road, int seconds)
        {
            var party = Party(0, 5, 1600, 10, 15);
            party[2].ObserveRoad($"phase=road|left={road:F0}|dest_x=0.0|dest_y=0.0", now.AddSeconds(seconds));
            return party;
        }
        Assert.Equal(0f, GroupCoordinator.RejoinAt(plan, At(6300, 0), now)!.Value.X);
        Assert.Equal(0f, GroupCoordinator.RejoinAt(plan, At(3700, 401), now.AddSeconds(401))!.Value.X);          // the time is up, but the road got shorter
        Assert.True(plan.OneComes);
        Assert.Equal(1600f, GroupCoordinator.RejoinAt(plan, At(3650, 1030), now.AddSeconds(1030))!.Value.X);     // no nearer since: the many go
        Assert.False(plan.OneComes);

        plan = new GroupPlan();
        Assert.Equal(0f, GroupCoordinator.RejoinAt(plan, Party(0, 5, 1600, 10, 15), now)!.Value.X);
        Assert.Equal(1600f, GroupCoordinator.RejoinAt(plan, Party(0, 5, 1600, 10, 15), now.AddSeconds(401))!.Value.X);   // nothing known of a road: as before
    }

    // Dec 31, 2026, 13:37:56 to 13:41:26: four fights on the way, the time up right before the last (FAULTS 335).
    [Fact]
    public void TheMany_GetMoreTime_WhenTheyAreNearlyThere()
    {
        var now = DateTime.UtcNow;
        var plan = new GroupPlan();
        Assert.Equal(650f, GroupCoordinator.RejoinAt(plan, Party(0, 5, 650, 10, 15), now)!.Value.X);
        Assert.False(plan.OneComes);
        Assert.Equal(650f, GroupCoordinator.RejoinAt(plan, Party(550, 555, 650, 560, 565), now.AddSeconds(181))!.Value.X);    // 100 yards to go
        Assert.False(plan.RejoinTurned);
        Assert.Null(GroupCoordinator.RejoinAt(plan, Party(630, 635, 650, 640, 645), now.AddSeconds(200)));                       // there

        plan = new GroupPlan();
        Assert.Equal(650f, GroupCoordinator.RejoinAt(plan, Party(0, 5, 650, 10, 15), now)!.Value.X);
        GroupCoordinator.RejoinAt(plan, Party(30, 35, 650, 40, 45), now.AddSeconds(181));                                        // hardly nearer: the other way round, as before
        Assert.True(plan.RejoinTurned);
    }

    // Dec 31, 2026, 13:33: all four set out for a body 1,700 yards away (FAULTS 336).
    [Theory]
    [InlineData(1700f, 1, false, true)]
    [InlineData(500f, 1, false, false)]     // near enough to help
    [InlineData(1700f, 2, false, false)]    // two down: that is another matter
    [InlineData(1700f, 1, true, false)]     // beaten: the retreat stays
    public void OneWhoFellFarAway_IsNotFetched(float body, int dead, bool beaten, bool stays)
    {
        var plan = new GroupPlan { RetreatPending = beaten };
        var party = Party(0, 5, body, 10, 15);
        party[2].Dead = true;
        if (dead > 1) party[1].Dead = true;
        Assert.Equal(stays ? 0f : null, GroupCoordinator.HuntsOn(plan, party, party[2])?.X);
        if (!stays) return;
        plan.GrindPoint = new Vec4(60, 0, 0, 0); plan.HasGrindPoint = true; plan.SetPhase(GroupPhase.GroupGrind);
        Assert.Equal(60f, GroupCoordinator.HuntsOn(plan, party, party[2])?.X);        // the place stays while we hunt around it
    }

    // Main world, Dec 29, 2026, 12:20: one home by Hearthstone, four walked 2100 yards to meet it.
    [Fact]
    public void WhoIsFarAway_ComesToTheOthers_WhoHuntOn()
    {
        var now = DateTime.UtcNow;
        var plan = new GroupPlan();
        Assert.Equal(0f, GroupCoordinator.RejoinAt(plan, Party(0, 5, 2100, 10, 15), now)!.Value.X);
        Assert.True(plan.OneComes);
        Assert.Equal(0f, GroupCoordinator.RejoinAt(plan, Party(60, 5, 900, 90, 15), now.AddSeconds(170))!.Value.X);       // spread out in the hunt, the place stays
        Assert.Null(GroupCoordinator.RejoinAt(plan, Party(60, 5, 80, 90, 15), now.AddSeconds(300)));                       // here
        Assert.False(plan.OneComes);

        plan = new GroupPlan();
        Assert.Equal(0f, GroupCoordinator.RejoinAt(plan, Party(0, 5, 2100, 10, 15), now)!.Value.X);
        var refused = Party(0, 5, 2100, 10, 15);
        refused[2].Failure = new WaitFailure { CommandType = "MOVE_TO", Reason = "too_strong", Utc = now.AddSeconds(20) };
        Assert.Equal(2100f, GroupCoordinator.RejoinAt(plan, refused, now.AddSeconds(21))!.Value.X);                         // too much for one: the many go after all
        Assert.False(plan.OneComes);

        plan = new GroupPlan();
        Assert.Equal(0f, GroupCoordinator.RejoinAt(plan, Party(0, 48, 46, 3347, 82), now)!.Value.X);                         // strung out on the road, and one far away
        Assert.True(plan.OneComes);

        plan = new GroupPlan();
        var two = Party(0, 5, 2100, 10, 15);
        Assert.Equal(0f, GroupCoordinator.RejoinAt(plan, [two[0], two[2]], now)!.Value.X);                                   // two of five have reported
        Assert.False(plan.OneComes);
        Assert.Equal(0f, GroupCoordinator.RejoinAt(plan, two, now.AddSeconds(2))!.Value.X);
        Assert.True(plan.OneComes);

        plan = new GroupPlan();
        Assert.Equal(1000f, GroupCoordinator.RejoinAt(plan, Party(0, 5, 2100, 2105, 1000), now)!.Value.X);                  // no three together: as before
        Assert.False(plan.OneComes);
    }

    // FAULTS 250: the walk to the meeting point was dropped for a friend's fight, the order stayed the same, and two stood 80 yards off for two minutes.
    [Fact]
    public void WhoStrayedFromTheMeetingPoint_IsCalledAgain()
    {
        var (planner, _) = PriestsQuest();
        var m = Bot(1, 10);
        Sense(m, 1);
        m.SetGoal(Goal.Questing, "start");
        m.GroupOrder = GroupOrder.DefendAt(10, new Vec4(m.Pos.X + 80, m.Pos.Y, m.Pos.Z, m.MapId));
        Assert.Equal("MOVE_TO", Assert.IsType<StepResult.Issue>(planner.PlanNext(m, new BotStateSnapshot())).Command.Type);       // a new order
        Assert.IsType<StepResult.Continue>(planner.PlanNext(m, new BotStateSnapshot()));                         // on the way
        m.ConvergeSentUtc = DateTime.UtcNow.AddSeconds(-10);
        m.InCombat = true;
        Assert.IsType<StepResult.Continue>(planner.PlanNext(m, new BotStateSnapshot()));                         // not out of a fight
        m.InCombat = false;
        Assert.Equal("MOVE_TO", Assert.IsType<StepResult.Issue>(planner.PlanNext(m, new BotStateSnapshot())).Command.Type);
        Assert.IsType<StepResult.Continue>(planner.PlanNext(m, new BotStateSnapshot()));                         // not every tick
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

    // Dec 31, 2026, 15:36 to 15:42: one dead, two at the merchant, and the time to meet was over (FAULTS 343).
    [Theory]
    [InlineData(5, false, 180)]         // the next tick
    [InlineData(40, false, 220)]        // a short stop: that much longer
    [InlineData(360, true, 0)]          // a long one: chosen anew
    public void TheTimeToMeet_DoesNotRunWhileSomebodyShops(int off, bool anew, int until)
    {
        var plan = new GroupPlan();
        Assert.False(plan.MeetsAnew(Now));
        plan.Rejoin = (new Vec4(1, 2, 3, 1), Now.AddSeconds(180));
        plan.RejoinTurned = true;
        Assert.Equal(anew, plan.MeetsAnew(Now.AddSeconds(off)));
        Assert.Equal(anew ? null : Now.AddSeconds(until), plan.Rejoin?.Until);
        Assert.Equal(!anew, plan.RejoinTurned);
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

    // Dec 30, 2026: 155 names a place, so it was taken for a walk; the giver walked off and it failed, eight times of eight (FAULTS 281).
    [Fact]
    public void AnEscort_IsLeftWithItsGiver_EvenIfItNamesAPlace()
    {
        var quest = new QuestNode { QuestId = 155, SpecialFlags = 2 };
        quest.Deeds.Add(new QuestDeed { Map = 0, Places = [(-11208f, 1685f, 24f)] });
        Assert.True(quest.CanBeDone(true));
        quest.Escort = true;
        Assert.False(quest.CanBeDone(true));
        Assert.True(quest.CanBeDone(false));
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
        orgrimmar.Giver!.HostileMask = 2;                                 // an enemy next door: the friend further off
        Assert.Equal(3169, quest.GivenNear((1, 4900, 0), 1 | 2).Giver!.NpcEntry);
        Assert.Same(orgrimmar, quest.GivenNear((1, 4900, 0), 1 | 4));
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

    // FAULTS 234: one of five finds the prey too strong, the others are beating it.
    [Fact]
    public void OneVoiceDoesNotEndThePartysQuest()
    {
        var now = DateTime.UtcNow;
        var five = Enumerable.Range(1, 5).Select(i => new BotContext { Guid = i, LastKillUtc = now }).ToList();
        var plan = new GroupPlan();
        Assert.False(GroupCoordinator.TooStrongForAll(plan, five, 1, 297, now));
        Assert.False(GroupCoordinator.TooStrongForAll(plan, five, 1, 297, now.AddSeconds(20)));       // the same one again
        Assert.False(GroupCoordinator.TooStrongForAll(plan, five, 2, 297, now.AddSeconds(30)));
        Assert.True(GroupCoordinator.TooStrongForAll(plan, five, 3, 297, now.AddSeconds(40)));        // three of five
        Assert.False(GroupCoordinator.TooStrongForAll(plan, five, 4, 297, now.AddSeconds(41)));       // used up: from the start

        plan = new GroupPlan();
        Assert.False(GroupCoordinator.TooStrongForAll(plan, five, 1, 297, now));
        Assert.False(GroupCoordinator.TooStrongForAll(plan, five, 2, 297, now.AddSeconds(100)));      // too long ago to count together
        Assert.False(GroupCoordinator.TooStrongForAll(plan, five, 3, 385, now.AddSeconds(110)));      // another quest

        plan = new GroupPlan();
        for (int s = 0; s < 150; s += 30) Assert.False(GroupCoordinator.TooStrongForAll(plan, five, 1, 297, now.AddSeconds(s)));
        Assert.True(GroupCoordinator.TooStrongForAll(plan, five, 1, 297, now.AddSeconds(150)));       // nobody has beaten anything meanwhile
        plan = new GroupPlan();
        for (int s = 0; s < 150; s += 30) GroupCoordinator.TooStrongForAll(plan, five, 1, 297, now.AddSeconds(s));
        five[3].LastKillUtc = now.AddSeconds(120);
        Assert.False(GroupCoordinator.TooStrongForAll(plan, five, 1, 297, now.AddSeconds(150)));      // somebody has

        five[3].Dead = five[4].Dead = true;
        plan = new GroupPlan();
        Assert.False(GroupCoordinator.TooStrongForAll(plan, five, 1, 297, now));
        Assert.True(GroupCoordinator.TooStrongForAll(plan, five, 2, 297, now.AddSeconds(5)));         // two of the three alive
    }

    // FAULTS 236: near before far, whatever the levels say; and on a long way the straight line says nothing.
    [Theory]
    [InlineData(false, false, 129f, 0)]
    [InlineData(false, false, 1199f, 0)]
    [InlineData(false, false, 1300f, 1)]
    [InlineData(false, false, 3788f, 2)]        // Redridge from Loch Modan ...
    [InlineData(false, false, 5560f, 3)]        // ... before Westfall
    [InlineData(true, false, 2300f, 0)]         // begun already
    [InlineData(false, true, 6540f, 0)]         // what our class teaches
    public void NearComesBeforeFar(bool started, bool ofOurClass, float yards, int reach) => Assert.Equal(reach, QuestPlanner.Reach(started, ofOurClass, yards));

    // FAULTS 239: the resume loop and the check before hunting must agree, or the planner turns in a circle.
    [Fact]
    public void AQuestWithAPartNobodyCanDoIsNotWorkable()
    {
        var pillager = new QuestObjective { Slot = 1, CreatureOrGOId = 589, Count = 15, GrindX = -10000f, GrindY = 1000f, SpawnPositions = [(-10000f, 1000f, 30f)] };
        var looter = new QuestObjective { Slot = 2, CreatureOrGOId = 590, Count = 15 };
        var node = new QuestNode { QuestId = 13, Title = "The People's Militia", QuestLevel = 14, Objectives = [pillager, looter] };
        var id = new BotIdentity { Guid = 1, Level = 17 };
        Assert.True(QuestPlanner.LeftOut(node, id));
        looter.GrindX = -10000f; looter.GrindY = 1000f; looter.SpawnPositions = [(-10000f, 1000f, 30f)];
        Assert.False(QuestPlanner.LeftOut(node, id));
    }

    // FAULTS 238: whom a quest wants talked to is no prey, though it has a place in the world; whom the quest wants beaten stays one.
    [Fact]
    public void WhoIsTalkedToIsNotHunted()
    {
        var body = new QuestObjective { Slot = 1, CreatureOrGOId = 10668, Count = 1, GrindX = -1787f, GrindY = -2376f };
        var node = new QuestNode { QuestId = 4921, Title = "Lost in Battle", QuestLevel = 20, Objectives = [body, new QuestObjective { Slot = 2, CreatureOrGOId = 3426, Count = 5, GrindX = 5f }] };
        Assert.False(QuestPlanner.ToBeCalled(body, node));
        node.Deeds.Add(new QuestDeed { CreatureEntry = 10668, Talks = true, Map = 1, Places = [(-1787f, -2376f, 92f)] });
        Assert.True(QuestPlanner.ToBeCalled(body, node));
        Assert.False(QuestPlanner.ToBeCalled(node.Objectives[1], node));
        Assert.True(node.NeedsEvent);       // so the planner goes there
        Assert.True(node.CanBeDone(true));
    }
}

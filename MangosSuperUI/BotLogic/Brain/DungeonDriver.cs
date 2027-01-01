using MangosSuperUI.BotLogic.Core;
using MangosSuperUI.BotLogic.Data;

namespace MangosSuperUI.BotLogic.Brain;

/// <summary>What the whole party does this moment in a dungeon.</summary>
public enum DungeonStage
{
    None = 0,
    ToDoor,         // together to the portal
    LeaderIn,       // the tank goes first: the instance is the party's
    AllIn,          // the others follow
    Gather,         // everybody to the tank
    Back,           // everybody, the tank too, to the last camp
    Rest,           // nobody opens anything
    Step,           // the tank looks along the next stretch: a pull or 25 yards on
    Out,            // through the door, back into the world
    Help,           // to the one who fights alone
    Meet            // in front of the door, where the pace begins: who is there waits, who is not comes
}

/// <summary>The pace of a party in a dungeon. General rules only; what stands in the way is seen by the Core at each step.</summary>
internal static class DungeonDriver
{
    internal const float DoorYards = 25f, TogetherYards = 18f, SightYards = 9f;
    internal const float AloneYards = 35f, CampYards = 12f;
    // The mine before the Deadmines has elites of its own; everybody walked through it as on a road, and twice the whole party died there one by one
    // (second world, Dec 29, 2026, 01:00 and 01:07, FAULTS 181). From here on the party goes at the pace of the dungeon.
    internal const float YardYards = 260f;
    internal const float HealthBeforePull = 0.80f, ManaBeforePull = 0.90f;   // 0.70 until FAULTS 178

    /// <summary>Who opens: warrior, bear, paladin, in this order; otherwise the first.</summary>
    internal static BotContext TankOf(IReadOnlyList<BotContext> members) =>
        members.OrderBy(m => m.Identity?.ClassId switch { 1 => 0, 11 => 1, 2 => 2, _ => 3 }).ThenByDescending(m => m.Level).ThenBy(m => m.Guid).First();

    internal static (DungeonStage Stage, Vec4 At, string Why) Decide(DungeonVisit v, IReadOnlyList<BotContext> members, DateTime? at = null)
    {
        var now = at ?? DateTime.UtcNow;
        var tank = members.FirstOrDefault(m => m.Guid == v.TankGuid) ?? TankOf(members);
        // Its report is there before its next state. By the old place all were together, the next pull began a second after the camp had moved, and
        // the others stood 23 yards behind it (Ragefire Chasm, Dec 28, 2026, 16:52, five of five dead, FAULTS 143).
        var tankAt = v.TankSaid is { } said && tank.LastStateReceivedUtc <= said.Utc && said.At.Map == tank.MapId ? said.At : Of(tank);
        bool Inside(BotContext m) => m.MapId == v.Entry.Map;

        // After a restart they come back one by one. Nobody begins anything before all are there: a party without its tank is none.
        if (members.Count < v.Party) return (DungeonStage.Rest, tankAt, $"{v.Party - members.Count} not here yet");
        // Everything is done and the tank stands at the way out: whoever is still inside goes through, alive.
        if (v.Over != null && v.AtExit && v.Exit is { } exit && !members.Any(m => m.InCombat || m.Dead)) return (DungeonStage.Out, exit, $"{members.Count(Inside)} still inside");
        bool outside = !members.Any(Inside);
        if (outside)
        {
            if (members.FirstOrDefault(m => m.Dead) is { } fallen) return (DungeonStage.Rest, v.Door, $"{fallen.Name} is dead outside");
            if (members.All(m => m.MapId == v.Door.Map && Yards(m, v.Door) <= DoorYards)) return (DungeonStage.LeaderIn, v.Door, "all at the door");
            if (members.Count(m => !InYard(m, v.Door)) is > 0 and var far) return (DungeonStage.Meet, v.Door, $"{far} on the way to the door");
        }
        else if (!Inside(tank)) return (DungeonStage.LeaderIn, v.Door, "the tank is outside");
        // The tank is out on a step or a pull and brings back what it finds: the others stay where they are until it has reported. They were called
        // to the tank instead, in 56 of 83 pulls, stood ahead of the camp among five enemies, and all five died (Dec 28, 2026, 15:08, FAULTS 139).
        bool stepping = tank.Pending is { CommandType: "DUNGEON_STEP" } && !tank.Dead;
        // Nobody waits while one of us fights alone out of reach: Malfury died a hundred yards behind four who stood and looked at the tank
        // (second world, Dec 28, 2026, 13:11).
        if (members.FirstOrDefault(m => m.InCombat && !m.Dead && (outside || Inside(m)) && !(stepping && m == tank) && !members.Any(o => o != m && !o.Dead && Yards(o, Of(m)) <= AloneYards)) is { } alone
            && members.Any(o => o != alone && !o.Dead && !o.InCombat && (outside || Inside(o)))) return (DungeonStage.Help, Of(alone), $"{alone.Name} fights alone");
        if (members.Any(m => m.InCombat)) { v.FoughtUtc = now; v.BackUtc = null; return (DungeonStage.Rest, tankAt, "fighting"); }   // cb:fold only the clock
        if (stepping) return (DungeonStage.Rest, tankAt, "the tank looks ahead");
        if (!outside && members.Any(m => !Inside(m))) return (DungeonStage.AllIn, v.Door, $"{members.Count(m => !Inside(m))} outside");
        if (members.FirstOrDefault(m => m.Dead) is { } dead) return (DungeonStage.Rest, tankAt, $"{dead.Name} is dead");
        // Nobody rests where the fight has carried them: the tank had run thirty yards after a caster, the next ones came 25 seconds later, the healer
        // had seven percent of its mana and the tank died (Ragefire Chasm, Dec 28, 2026, 18:20, FAULTS 149). Five seconds for the loot, half a minute
        // for the way; whoever does not get there rests where it stands.
        if (v.Camp is { } camp && camp.Map == tank.MapId && members.Any(m => m.HpPct < HealthBeforePull || m.Identity?.ClassId is not (1 or 4) && m.ManaPct < ManaBeforePull)
            && members.Any(m => Yards(m, camp) > CampYards) && now - v.FoughtUtc > TimeSpan.FromSeconds(5) && now - (v.BackUtc ?? now) < TimeSpan.FromSeconds(30))
        {
            v.BackUtc ??= now;
            return (DungeonStage.Back, camp, $"rest at the camp, {members.Max(m => Yards(m, camp)):F0} yd back");
        }
        if (members.FirstOrDefault(m => m.HpPct < HealthBeforePull) is { } hurt) return (DungeonStage.Rest, tankAt, $"{hurt.Name} health {hurt.HpPct * 100:F0}");
        if (members.FirstOrDefault(m => m.Identity?.ClassId is not (1 or 4) && m.ManaPct < ManaBeforePull) is { } dry) return (DungeonStage.Rest, tankAt, $"{dry.Name} mana {dry.ManaPct * 100:F0}");
        // Fourteen yards round a corner are near and yet not together: when the tank says so, right up to it (FAULTS 208).
        float near = now - v.ApartUtc < TimeSpan.FromSeconds(15) ? SightYards : TogetherYards;
        if (members.FirstOrDefault(m => Yards(m, tankAt) > near) is { } away) return (DungeonStage.Gather, tankAt, $"{away.Name} {Yards(away, tankAt):F0} yd off");
        // At the door those behind come up; before that it is the goal of the steps.
        if (outside) return (MathF.Abs(tankAt.X - v.Door.X) + MathF.Abs(tankAt.Y - v.Door.Y) < DoorYards ? DungeonStage.ToDoor : DungeonStage.Step, v.Door, "to the door");
        if (v.Over != null && v.Exit is { } back) return (DungeonStage.Step, back, "to the way out");
        return (DungeonStage.Step, v.Bosses[Math.Min(v.Next, v.Bosses.Count - 1)].Place, $"boss {v.Next + 1} of {v.Bosses.Count}");
    }

    /// <summary>What the tank reports about a step. The place of a boss reached with nobody there: the next one.</summary>
    internal static void Report(DungeonVisit v, string report, int map, DateTime now)
    {
        string? Field(string name) => report.Split('|').FirstOrDefault(f => f.StartsWith(name + "="))?[(name.Length + 1)..];
        string? phase = Field("phase");
        var number = System.Globalization.CultureInfo.InvariantCulture;
        if (float.TryParse(Field("x"), number, out float x) && float.TryParse(Field("y"), number, out float y) && float.TryParse(Field("z"), number, out float z))
        {
            v.TankSaid = (new Vec4(x, y, z, map), now);
            if (phase is "pull" or "moved") (v.Camp, v.BackUtc) = (new Vec4(x, y, z, map), null);
        }
        v.Steps++;
        if (phase == "pull") v.Pulls++;
        if (phase == "apart") v.ApartUtc = now;
        if (phase != "there" || map != v.Entry.Map) return;     // before the door no boss is reached
        if (v.Over != null) { v.AtExit = true; return; }
        v.Slain.Add(v.Next);
        MoveOn(v);
    }

    /// <summary>Somebody of the party has killed this. Mr. Smite fell four seconds after the tank; the party walked back through the whole mine to the place where
    /// he had stood, into the middle of his crew, and died there (second world, Dec 29, 2026, 05:13, FAULTS 200).</summary>
    internal static bool Killed(DungeonVisit v, int entry)
    {
        int boss = v.Bosses.FindIndex(b => b.Entry == entry);
        if (boss < 0 || v.Over != null || !v.Slain.Add(boss)) return false;
        MoveOn(v);
        return true;
    }

    private static void MoveOn(DungeonVisit v)
    {
        while (v.Next < v.Bosses.Count && v.Slain.Contains(v.Next)) v.Next++;
        if (v.Next >= v.Bosses.Count) v.Over ??= "cleared";
    }

    /// <summary>The dungeon of the book a leveling party of five is in without a visit. One of them alive in there is enough, whoever is not back
    /// yet: when the first two of five were here again the ordinary planner sent them hunting (second world, Dec 28, 11:39).</summary>
    internal static int? StandsInside(IReadOnlyList<BotContext> members, int partySize) =>
        partySize == 5 && members.Count > 0 && members.All(m => m.NormalRules) && members.FirstOrDefault(m => !m.Dead && DungeonBook.Knows(m.MapId)) is { } inside ? inside.MapId : null;

    /// <summary>The visit ends when nobody is inside any more, or at once when the book knows no way out.</summary>
    internal static bool Finished(DungeonVisit v, IReadOnlyList<BotContext> members) =>
        v.Over != null && (v.Exit == null || (members.Count >= v.Party && members.All(m => m.MapId != v.Entry.Map && !m.Dead)));

    /// <summary>So near the door that the party's pace holds.</summary>
    internal static bool InYard(BotContext m, Vec4 door) =>
        m.MapId == door.Map && MathF.Sqrt((m.Pos.X - door.X) * (m.Pos.X - door.X) + (m.Pos.Y - door.Y) * (m.Pos.Y - door.Y)) <= YardYards;

    private static Vec4 Of(BotContext m) => new(m.Pos.X, m.Pos.Y, m.Pos.Z, m.MapId);

    private static float Yards(BotContext m, Vec4 p) => MathF.Sqrt((m.Pos.X - p.X) * (m.Pos.X - p.X) + (m.Pos.Y - p.Y) * (m.Pos.Y - p.Y) + (m.Pos.Z - p.Z) * (m.Pos.Z - p.Z));
}

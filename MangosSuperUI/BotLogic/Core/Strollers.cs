using System.Collections.Concurrent;
using MangosSuperUI.BotLogic.Data;

namespace MangosSuperUI.BotLogic.Core;

/// <summary>
/// Quest givers that walk a round: the place in the world's tables is only where the round begins. Gann Stonespire (3341) walks 650 yards; party H stood two minutes before his empty
/// place five times in one morning, and 138 times in two days somebody asked an empty road (main world, Dec 31, 2026, FAULTS 327). The Core says in its refusal where they are just now;
/// for three minutes that place counts instead of the one in the tables, for everybody.
/// </summary>
public static class Strollers
{
    private static readonly ConcurrentDictionary<(int Map, int Entry), (Vec4 At, DateTime Utc)> Seen = new();
    internal static readonly TimeSpan Fresh = TimeSpan.FromMinutes(3);

    public static void Saw(int entry, Vec4 at, DateTime now) => Seen[(at.Map, entry)] = (at, now);

    /// <summary>Where and when the Core saw this one last, null = not lately.</summary>
    internal static (Vec4 At, DateTime Utc)? Sighting(QuestNpcLocation npc, DateTime now)
        => npc.NpcEntry > 0 && Seen.TryGetValue((npc.Map, npc.NpcEntry), out var s) && now - s.Utc < Fresh ? s : null;

    public static QuestNpcLocation Now(QuestNpcLocation npc) => Now(npc, DateTime.UtcNow);
    internal static QuestNpcLocation Now(QuestNpcLocation npc, DateTime now)
        => npc.NpcEntry > 0 && Seen.TryGetValue((npc.Map, npc.NpcEntry), out var s) && now - s.Utc < Fresh
            ? new QuestNpcLocation { NpcEntry = npc.NpcEntry, Name = npc.Name, HostileMask = npc.HostileMask, X = s.At.X, Y = s.At.Y, Z = s.At.Z, Map = npc.Map }
            : npc;
}

using System.Text.Json;
using MangosSuperUI.BotLogic.Core;

namespace MangosSuperUI.BotLogic.Data;

/// <summary>
/// What a leveling character has learned the hard way: quests put aside, defeats counted against a quest, spots out of its reach. It lived
/// in memory only and began empty at every login. On Dec 28, 2026 Mordcaller put quest 38 aside for an hour after two deaths; eight minutes
/// later the server was restarted for a new version, and the next way led to quest 38 and the third death.
/// Stored per guid in bot_memory; BotIdentityGuard clears it when the guid gets a new owner. Only characters under normal rules are written.
/// </summary>
public static class BotMemory
{
    public const string CreateTableSql = @"
        CREATE TABLE IF NOT EXISTS bot_memory (
            bot_guid    INT NOT NULL PRIMARY KEY,
            memory      MEDIUMTEXT NOT NULL,
            updated_at  DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4";

    private sealed record Aside(int Quest, DateTime? Until, int? Level);
    private sealed record Spot(int X, int Y, int Danger);
    private sealed record Fall(float X, float Y, int Map, DateTime Utc);
    private sealed record Page(List<Aside> Aside, Dictionary<int, int> Defeats, List<Spot> Spots, List<Fall>? Fallen = null);

    public static string Write(BotIdentity id) => JsonSerializer.Serialize(new Page(
        id.DeferredQuestIds.OrderBy(q => q.Key).Select(q => new Aside(q.Key, q.Value.ExpiresAt, q.Value.RequiredLevel)).ToList(),
        id.QuestFailStreak.Where(q => q.Value > 0).OrderBy(q => q.Key).ToDictionary(q => q.Key, q => q.Value),
        id.PathBlacklist.OrderBy(p => p.Key).Select(p => new Spot(p.Key.X, p.Key.Y, p.Value)).ToList(),
        id.Fallen.Select(f => new Fall(f.X, f.Y, f.Map, f.Utc)).ToList()));

    /// <summary>Puts a stored memory back. What has run out meanwhile stays away. Returns how many quests are still put aside.</summary>
    public static int Read(BotIdentity id, string? json, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0;
        Page? page;
        try { page = JsonSerializer.Deserialize<Page>(json); }
        catch (JsonException) { return 0; }
        if (page == null) return 0;
        foreach (var a in page.Aside ?? new())
        {
            var aside = new QuestDeferral { ExpiresAt = a.Until?.ToUniversalTime(), RequiredLevel = a.Level };
            if (!aside.IsExpired(now, id.Level)) id.DeferredQuestIds[a.Quest] = aside;
        }
        foreach (var (quest, count) in page.Defeats ?? new()) id.QuestFailStreak[quest] = count;
        foreach (var s in page.Spots ?? new()) id.PathBlacklist[(s.X, s.Y)] = s.Danger;
        id.PrunePathBlacklist();
        id.Fallen.Clear();
        foreach (var f in page.Fallen ?? new())
            if (now - f.Utc.ToUniversalTime() < BotIdentity.FallenFor) id.Fallen.Add((f.X, f.Y, f.Map, f.Utc.ToUniversalTime()));
        return id.DeferredQuestIds.Count;
    }
}

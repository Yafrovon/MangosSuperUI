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

    private sealed record Aside(int Quest, DateTime? Until, int? Level, float[]? Way = null);      // Way: from x, y, map, to x, y, map (FAULTS 288)
    private sealed record Spot(int X, int Y, int Danger);
    private sealed record Fall(float X, float Y, int Map, DateTime Utc);
    private sealed record Shop(float X, float Y, float Z, int Map, DateTime Until);      // a merchant no road leads to, or only a deadly one (FAULTS 184)
    private sealed record Page(List<Aside> Aside, Dictionary<int, int> Defeats, List<Spot> Spots, List<Fall>? Fallen = null, List<Shop>? Shops = null, Shop? Overseas = null, DateTime? Pupil = null, int Taught = 0, int Edition = 0, List<Lost>? Beaten = null, List<Closed>? Shunned = null, Dictionary<int, int>? Losses = null, Dictionary<int, int>? GivenUp = null, List<Refusal>? Refused = null);
    private sealed record Lost(int Quest, int Times, int Level, int Gained);
    private sealed record Refusal(float X, float Y, int Map, int Level, int Times);      // the way there was too dangerous (FAULTS 325)
    private sealed record Closed(float X, float Y, int Map, int Level, DateTime Until);      // a place that beat the party (FAULTS 295)

    public static string Write(BotIdentity id) => JsonSerializer.Serialize(new Page(
        id.DeferredQuestIds.OrderBy(q => q.Key).Select(q => new Aside(q.Key, q.Value.ExpiresAt, q.Value.RequiredLevel,
            q.Value.Way is { } w ? [w.From.X, w.From.Y, w.From.Map, w.To.X, w.To.Y, w.To.Map] : null)).ToList(),
        id.QuestFailStreak.Where(q => q.Value > 0).OrderBy(q => q.Key).ToDictionary(q => q.Key, q => q.Value),
        id.PathBlacklist.OrderBy(p => p.Key).Select(p => new Spot(p.Key.X, p.Key.Y, p.Value)).ToList(),
        id.Fallen.Select(f => new Fall(f.X, f.Y, f.Map, f.Utc)).ToList(),
        id.ShopsBeyondReach.Select(s => new Shop(s.At.X, s.At.Y, s.At.Z, s.At.Map, s.Until)).ToList(),
        id.Overseas is { } o ? new Shop(o.To.X, o.To.Y, o.To.Z, o.To.Map, o.Until) : null,      // a journey over the sea outlives a restart
        id.PupilSinceUtc, id.TaughtAtLevel, Edition: 2,
        Beaten: id.Beaten.OrderBy(b => b.Key).Select(b => new Lost(b.Key, b.Value.Times, b.Value.Level, b.Value.Gained)).ToList(),
        Shunned: id.Shunned.Select(s => new Closed(s.X, s.Y, s.Map, s.UntilLevel, s.Until)).ToList(),
        Losses: id.Defeats.OrderBy(d => d.Key).ToDictionary(d => d.Key, d => d.Value), GivenUp: id.GivenUp.OrderBy(d => d.Key).ToDictionary(d => d.Key, d => d.Value),
        Refused: id.RefusedPlaces.Select(r => new Refusal(r.X, r.Y, r.Map, r.Level, r.Times)).ToList()));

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
            var aside = new QuestDeferral { ExpiresAt = a.Until?.ToUniversalTime(), RequiredLevel = a.Level,
                Way = a.Way is { Length: 6 } w ? (new Vec4(w[0], w[1], 0, (int)w[2]), new Vec4(w[3], w[4], 0, (int)w[5])) : null };
            if (!aside.IsExpired(now, id.Level)) id.DeferredQuestIds[a.Quest] = aside;
        }
        foreach (var (quest, count) in page.Defeats ?? new()) id.QuestFailStreak[quest] = count;
        foreach (var b in page.Beaten ?? new()) id.Beaten[b.Quest] = (b.Times, b.Level, b.Gained);
        // A page from before the count over all levels: what this level knows of.
        foreach (var (quest, times) in page.Losses ?? (page.Beaten ?? new()).ToDictionary(b => b.Quest, b => Math.Min(b.Times, BotIdentity.DefeatsAtMost - 1))) id.Defeats[quest] = times;
        foreach (var (quest, level) in page.GivenUp ?? new())
            if (id.Level < level) id.RestsUntil(quest, level);
        // Pages from before edition 2 hold givers and enders as "spots" because a road to them was refused once; where one fell is remembered below as well.
        if (page.Edition >= 2)
            foreach (var s in page.Spots ?? new()) id.PathBlacklist[(s.X, s.Y)] = s.Danger;
        id.PrunePathBlacklist();
        id.Fallen.Clear();
        foreach (var f in page.Fallen ?? new())
            if (now - f.Utc.ToUniversalTime() < BotIdentity.FallenFor) id.Fallen.Add((f.X, f.Y, f.Map, f.Utc.ToUniversalTime()));
        id.RefusedPlaces.Clear();
        foreach (var r in page.Refused ?? new())
            if (r.Level == id.Level) id.RefusedPlaces.Add((r.X, r.Y, r.Map, r.Level, r.Times));
        id.Shunned.Clear();
        foreach (var s in page.Shunned ?? new())
            if (now < s.Until.ToUniversalTime()) id.Shunned.Add((s.X, s.Y, s.Map, s.Level, s.Until.ToUniversalTime()));
        // Dated ahead: a place that beat the party before there was a list of its own for them.
        foreach (var f in id.Fallen) if (f.Utc > now) id.Shun(new Vec4(f.X, f.Y, 0, f.Map), id.Level, now);
        id.ShopsBeyondReach.Clear();
        foreach (var s in page.Shops ?? new())
            if (now < s.Until.ToUniversalTime()) id.ShopsBeyondReach.Add((new Vec4(s.X, s.Y, s.Z, s.Map), s.Until.ToUniversalTime()));
        id.Overseas = page.Overseas is { } o && now < o.Until.ToUniversalTime() ? (new Vec4(o.X, o.Y, o.Z, o.Map), o.Until.ToUniversalTime(), 0, null) : null;
        id.PupilSinceUtc = page.Pupil?.ToUniversalTime();
        id.TaughtAtLevel = page.Taught;
        return id.DeferredQuestIds.Count;
    }
}

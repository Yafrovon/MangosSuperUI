using Dapper;
using MangosSuperUI.Models;

namespace MangosSuperUI.Services.QuestAtlas;

/// <summary>
/// Read-only world/characters facts the client's quest guardrails need (MSUIClient shared_docs/QUEST_TABLETOP.md §13.2):
/// is this creature/object spawned anywhere, does this quest exist and what does it require, who follows it, can this
/// item be obtained, and which characters hold this quest. Answers for the LIVE databases only; the client merges in
/// unpublished pack content itself. Never writes.
/// </summary>
public class QuestFactsService
{
    private const int MaxIds = 64;
    private const int MaxHolders = 50;
    private readonly ConnectionFactory _db;

    public QuestFactsService(ConnectionFactory db) => _db = db;

    public sealed record Named(uint Id, string Name, int Spawns, int QuestRoles = 0);
    public sealed record QuestFact(uint Id, string Title, int Level, int Prev, int NextInChain, int ExclusiveGroup, int SpawnedStarters, int SpawnedEnders);
    public sealed record Link(uint Id, string Title);
    public sealed record ItemFact(uint Id, string Name, int Sources, List<string> Kinds);
    public sealed record Holder(string Name, string State);

    public async Task<object> FactsAsync(IEnumerable<uint> creatures, IEnumerable<uint> objects, IEnumerable<uint> quests,
        IEnumerable<uint> items, IEnumerable<uint> holdersOf, IEnumerable<uint>? texts = null)
    {
        var textUse = await TextUsageAsync(texts ?? Array.Empty<uint>());
        static List<uint> Take(IEnumerable<uint> ids) => ids.Where(i => i != 0).Distinct().Take(MaxIds).ToList();
        var c = Take(creatures); var o = Take(objects); var q = Take(quests); var it = Take(items); var h = Take(holdersOf);
        using var world = _db.Mangos();
        await world.OpenAsync();

        var creatureFacts = new Dictionary<string, Named>();
        if (c.Count > 0)
        {
            var rows = await world.QueryAsync<(uint Id, string Name, long Spawns, long Roles)>(@"
                SELECT t.entry, t.name, (SELECT COUNT(*) FROM creature s WHERE s.id = t.entry),
                       (SELECT COUNT(*) FROM creature_questrelation r WHERE r.id = t.entry) + (SELECT COUNT(*) FROM creature_involvedrelation r WHERE r.id = t.entry)
                FROM creature_template t
                WHERE t.entry IN @Ids AND t.patch = (SELECT MAX(t2.patch) FROM creature_template t2 WHERE t2.entry = t.entry)", new { Ids = c });
            foreach (var r in rows) creatureFacts[r.Id.ToString()] = new Named(r.Id, r.Name, (int)r.Spawns, (int)r.Roles);
        }

        var objectFacts = new Dictionary<string, Named>();
        if (o.Count > 0)
        {
            var rows = await world.QueryAsync<(uint Id, string Name, long Spawns)>(@"
                SELECT t.entry, t.name, (SELECT COUNT(*) FROM gameobject s WHERE s.id = t.entry)
                FROM gameobject_template t
                WHERE t.entry IN @Ids AND t.patch = (SELECT MAX(t2.patch) FROM gameobject_template t2 WHERE t2.entry = t.entry)", new { Ids = o });
            foreach (var r in rows) objectFacts[r.Id.ToString()] = new Named(r.Id, r.Name, (int)r.Spawns);
        }

        var questFacts = new Dictionary<string, QuestFact>();
        var followers = new Dictionary<string, List<Link>>();
        if (q.Count > 0)
        {
            var rows = await world.QueryAsync<QuestRow>(@"
                SELECT t.entry AS Id, t.Title, t.QuestLevel AS Level, t.PrevQuestId AS Prev, t.NextQuestInChain, t.ExclusiveGroup,
                  (SELECT COUNT(*) FROM creature_questrelation r JOIN creature s ON s.id = r.id WHERE r.quest = t.entry)
                + (SELECT COUNT(*) FROM gameobject_questrelation r JOIN gameobject s ON s.id = r.id WHERE r.quest = t.entry) AS SpawnedStarters,
                  (SELECT COUNT(*) FROM creature_involvedrelation r JOIN creature s ON s.id = r.id WHERE r.quest = t.entry)
                + (SELECT COUNT(*) FROM gameobject_involvedrelation r JOIN gameobject s ON s.id = r.id WHERE r.quest = t.entry) AS SpawnedEnders
                FROM quest_template t
                WHERE t.entry IN @Ids AND t.patch = (SELECT MAX(t2.patch) FROM quest_template t2 WHERE t2.entry = t.entry)", new { Ids = q });
            foreach (var r in rows)
                questFacts[r.Id.ToString()] = new QuestFact(r.Id, r.Title ?? "", r.Level, r.Prev, r.NextInChain, r.ExclusiveGroup, (int)r.SpawnedStarters, (int)r.SpawnedEnders);
            var after = await world.QueryAsync<FollowerRow>(@"
                SELECT t.entry AS Id, t.Title, t.PrevQuestId AS Prev FROM quest_template t
                WHERE ABS(t.PrevQuestId) IN @Ids AND t.patch = (SELECT MAX(t2.patch) FROM quest_template t2 WHERE t2.entry = t.entry)", new { Ids = q });
            foreach (var r in after)
            {
                string key = ((uint)Math.Abs(r.Prev)).ToString();
                if (!followers.TryGetValue(key, out var list)) followers[key] = list = new();
                list.Add(new Link(r.Id, r.Title ?? ""));
            }
        }

        var itemFacts = new Dictionary<string, ItemFact>();
        foreach (uint id in it)
        {
            var src = await ItemSourceResolver.ResolveAsync(world, (int)id);
            if (!src.Success) continue;
            var kinds = new List<string>();
            void K(string k, int n) { if (n > 0) kinds.Add($"{k} {n}"); }
            K("creatures", src.Creatures.Count); K("objects", src.Objects.Count); K("containers", src.Containers.Count);
            K("vendors", src.Vendors.Count); K("crafted", src.Crafted.Count); K("disenchant", src.Disenchant.Count); K("other", src.Other.Count);
            int sources = src.Creatures.Count + src.Objects.Count + src.Containers.Count + src.Vendors.Count + src.Crafted.Count
                        + src.Disenchant.Count + src.Other.Count;
            string name = await world.QueryFirstOrDefaultAsync<string>(
                "SELECT name FROM item_template WHERE entry = @id ORDER BY patch DESC LIMIT 1", new { id }) ?? "";
            itemFacts[id.ToString()] = new ItemFact(id, name, sources, kinds);
        }

        var holders = new Dictionary<string, List<Holder>>();
        if (h.Count > 0)
        {
            using var chars = _db.Characters();
            var rows = await chars.QueryAsync<HolderRow>(@"
                SELECT s.quest AS Quest, c.name AS Name, s.status AS Status, s.rewarded AS Rewarded
                FROM character_queststatus s JOIN characters c ON c.guid = s.guid
                WHERE s.quest IN @Ids ORDER BY s.quest, c.name", new { Ids = h });
            foreach (var r in rows)
            {
                string key = r.Quest.ToString();
                if (!holders.TryGetValue(key, out var list)) holders[key] = list = new();
                if (list.Count >= MaxHolders) continue;
                // QuestStatus: 1 complete, 3 incomplete, 4 available, 5 failed; rewarded = turned in.
                string state = r.Rewarded != 0 ? "turned in" : r.Status switch { 1 => "complete, not turned in", 3 => "in the quest log", 5 => "failed", _ => "status " + r.Status };
                list.Add(new Holder(r.Name, state));
            }
        }

        return new { creatures = creatureFacts, objects = objectFacts, quests = questFacts, followers, items = itemFacts, holders, texts = textUse };
    }

    /// <summary>Where each broadcast_text line is spoken: every *_scripts table's talk commands (all four text slots),
    /// npc_text pages and gossip options - so a rewrite knows how many places it changes (slice 5).</summary>
    private async Task<Dictionary<string, int>> TextUsageAsync(IEnumerable<uint> texts)
    {
        var ids = texts.Where(t => t != 0).Distinct().Take(MaxIds).ToList();
        var result = new Dictionary<string, int>();
        if (ids.Count == 0) return result;
        using var world = _db.Mangos();
        await world.OpenAsync();
        var scriptTables = (await world.QueryAsync<string>(@"
            SELECT TABLE_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND COLUMN_NAME = 'dataint4'
            AND TABLE_NAME LIKE '%scripts'")).ToList();
        foreach (uint id in ids)
        {
            int n = 0;
            foreach (string t in scriptTables)
                n += await world.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM `{t}` WHERE command = 0 AND (dataint = @id OR dataint2 = @id OR dataint3 = @id OR dataint4 = @id)", new { id });
            try { n += await world.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM npc_text WHERE @id IN (BroadcastTextID0, BroadcastTextID1, BroadcastTextID2, BroadcastTextID3, BroadcastTextID4, BroadcastTextID5, BroadcastTextID6, BroadcastTextID7)", new { id }); }
            catch (MySqlConnector.MySqlException) { }
            try { n += await world.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM gossip_menu_option WHERE option_broadcast_text = @id OR box_broadcast_text = @id", new { id }); }
            catch (MySqlConnector.MySqlException) { }
            result[id.ToString()] = n;
        }
        return result;
    }

    /// <summary>
    /// A stock quest as the editor loads it (QUEST_TABLETOP.md §13 slice 3): the STOCK row (the highest patch row that is
    /// not a pack override), its givers/enders, and whether an override can be installed (no stock row at the override
    /// patch). Read-only.
    /// </summary>
    public async Task<object?> StockQuestAsync(uint entry)
    {
        using var world = _db.Mangos();
        await world.OpenAsync();
        bool ours;
        using (var admin = _db.Admin())
        {
            try { ours = await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM wp_quest_override WHERE entry = @entry", new { entry }) > 0; }
            catch (MySqlConnector.MySqlException) { ours = false; }   // table not created yet: no override was ever installed
        }
        byte op = MangosSuperUI.Services.WorldPacks.WorldPackQuestOverrides.OverridePatch;
        var patches = (await world.QueryAsync<int>("SELECT patch FROM quest_template WHERE entry = @entry", new { entry })).ToList();
        if (patches.Count == 0) return null;
        int stockPatch = patches.Where(p => !(ours && p == op)).DefaultIfEmpty(-1).Max();
        if (stockPatch < 0) return null;
        var row = (IDictionary<string, object?>)await world.QueryFirstAsync("SELECT * FROM quest_template WHERE entry = @entry AND patch = @stockPatch", new { entry, stockPatch });
        async Task<List<uint>> Ids(string table) => (await world.QueryAsync<uint>($"SELECT id FROM {table} WHERE quest = @entry", new { entry })).ToList();
        return new
        {
            entry,
            stockPatch,
            overridePatch = op,
            overrideInstalled = ours,
            overridePossible = ours || !patches.Contains(op),
            row,
            givers = await Ids("creature_questrelation"), enders = await Ids("creature_involvedrelation"),
            objectGivers = await Ids("gameobject_questrelation"), objectEnders = await Ids("gameobject_involvedrelation"),
            exploreTriggers = await Ids("areatrigger_involvedrelation"),
        };
    }

    /// <summary>Spawns of one creature/gameobject entry on a map, with their guids (the board shows places; a move
    /// needs the row). Read-only.</summary>
    public async Task<List<object>> SpawnsAsync(string table, uint entry, int map)
    {
        if (table is not ("creature" or "gameobject")) throw new ArgumentException("table must be creature or gameobject");
        using var world = _db.Mangos();
        string movement = table == "creature" ? "movement_type" : "0";
        var rows = await world.QueryAsync<SpawnInfo>(
            $"SELECT guid AS Guid, position_x AS X, position_y AS Y, position_z AS Z, orientation AS O, {movement} AS Movement FROM {table} WHERE id = @entry AND map = @map LIMIT 300",
            new { entry, map });
        return rows.Select(r => (object)new { guid = r.Guid, x = r.X, y = r.Y, z = r.Z, o = r.O, movement = r.Movement }).ToList();
    }

    private sealed class SpawnInfo { public uint Guid { get; set; } public double X { get; set; } public double Y { get; set; } public double Z { get; set; } public double O { get; set; } public long Movement { get; set; } }

    private sealed class HolderRow { public uint Quest { get; set; } public string Name { get; set; } = ""; public long Status { get; set; } public long Rewarded { get; set; } }
    private sealed class FollowerRow { public uint Id { get; set; } public string? Title { get; set; } public long Prev { get; set; } }

    private sealed class QuestRow
    {
        public uint Id { get; set; }
        public string? Title { get; set; }
        public int Level { get; set; }
        public int Prev { get; set; }
        public int NextQuestInChain { get; set; }
        public int ExclusiveGroup { get; set; }
        public long SpawnedStarters { get; set; }
        public long SpawnedEnders { get; set; }
        public int NextInChain => NextQuestInChain;
    }
}

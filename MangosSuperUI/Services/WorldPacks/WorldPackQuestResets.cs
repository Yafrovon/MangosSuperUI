using System.Text.Json.Nodes;
using Dapper;
using MySqlConnector;

namespace MangosSuperUI.Services.WorldPacks;

/// <summary>
/// "Reset their quest state on publish" (MSUIClient shared_docs/QUEST_TABLETOP.md §13.2, owner 2026-11-15): when a changed
/// quest is held by characters, the author may choose - instead of accepting their current progress - to reset it for them
/// at the next publish:
///
///   scope "log": the quest leaves every quest log it is in (in progress, complete-not-turned-in, failed); characters who
///                already turned it in keep it as done;
///   scope "all": every row goes, turned-in ones included - everyone can take it again (rewards included).
///
/// A reset is a one-time REQUEST, not a lasting state: doc kind "quest-reset", key = quest entry, body = { entry, scope,
/// requestId }. Each requestId runs once and is recorded in wp_quest_reset_log (rows removed, build). It only runs during a
/// publish that restarts mangosd, between the stop and the start: the running server keeps quest progress in memory and
/// would write it back over a reset made while holders are online. A publish without a restart leaves it pending (logged).
/// Quest items already in bags are not touched.
/// </summary>
public static class WorldPackQuestResets
{
    public sealed record Request(uint Entry, string Scope, string RequestId, int PackId);

    public static Request Parse(string key, JsonObject body, int packId = 0)
    {
        uint entry = body["entry"] is { } e && uint.TryParse(WorldPackContent.Scalar(e), out uint v) ? v : 0;
        string scope = (string?)body["scope"] ?? "";
        string id = (string?)body["requestId"] ?? "";
        if (entry == 0 || key != entry.ToString()) throw new ArgumentException("a quest reset's key must be its quest entry");
        if (scope is not ("log" or "all")) throw new ArgumentException("a quest reset's scope is 'log' (drop it from quest logs) or 'all' (everyone may take it again)");
        if (id.Length is < 8 or > 64) throw new ArgumentException("a quest reset needs a requestId (8-64 characters)");
        return new Request(entry, scope, id, packId);
    }

    /// <summary>Requests of the enabled packs that have not run yet.</summary>
    public static async Task<List<Request>> PendingAsync(MySqlConnection admin, IReadOnlyList<DocRow> docs)
    {
        var done = (await admin.QueryAsync<string>("SELECT request_id FROM wp_quest_reset_log")).ToHashSet();
        var pending = docs.Where(d => d.Kind == "quest-reset" && !string.IsNullOrEmpty(d.Body))
            .Select(d => Parse(d.DocKey, JsonNode.Parse(d.Body)!.AsObject(), d.PackId))
            .Where(r => !done.Contains(r.RequestId)).ToList();
        foreach (var r in pending) CheckOwned(r, docs);
        return pending;
    }

    /// <summary>A pack resets only a quest it changes: its own quest, or its override of a Blizzard quest.</summary>
    public static void CheckOwned(Request r, IReadOnlyList<DocRow> docs)
    {
        bool owned = docs.Any(d => d.PackId == r.PackId && (
            d.Kind == "quest-override" && d.DocKey == r.Entry.ToString() ||
            d.Kind == "dbrow:quest_template" && d.DocKey.StartsWith(r.Entry + "|", StringComparison.Ordinal)));
        if (!owned) throw new InvalidOperationException($"quest reset {r.Entry}: pack {r.PackId} does not change that quest, so it cannot reset players' progress on it.");
    }

    /// <summary>The rows a request removes (pure; the SQL below uses the same rule).</summary>
    public static string Where(string scope) => scope == "all" ? "quest = @Entry" : "quest = @Entry AND rewarded = 0";

    /// <summary>Run the requests. Call ONLY while mangosd is stopped. Records each request with the rows it removed.</summary>
    public static async Task<int> ApplyAsync(MySqlConnection characters, MySqlConnection admin, IEnumerable<Request> requests, int buildId)
    {
        int total = 0;
        foreach (var r in requests)
        {
            int rows = await characters.ExecuteAsync($"DELETE FROM character_queststatus WHERE {Where(r.Scope)}", r);
            await admin.ExecuteAsync(@"INSERT INTO wp_quest_reset_log (request_id, entry, scope, pack_id, build_id, rows_removed)
VALUES (@RequestId, @Entry, @Scope, @PackId, @build, @rows)", new { r.RequestId, r.Entry, r.Scope, r.PackId, build = buildId, rows });
            total += rows;
        }
        return total;
    }
}

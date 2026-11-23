using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using MySqlConnector;

namespace MangosSuperUI.Services.WorldPacks;

/// <summary>
/// Stock quest overrides (MSUIClient shared_docs/QUEST_TABLETOP.md §13, slice 3): a pack replaces a stock (Blizzard) quest
/// under the SAME quest id without touching the stock rows.
///
/// quest_template is keyed (entry, patch) and mangosd loads the highest patch row &lt;= its WowPatch (10 on these
/// servers). Only 21 of 4,433 stock quests have a patch-10 row, so an override is installed as a NEW row at
/// <see cref="OverridePatch"/>: purely additive, preferred by the server, and removed exactly (the stock row underneath
/// comes back) when the pack is disabled or the override deleted. A quest that already HAS a stock patch-10 row cannot be
/// overridden this way (that would be an in-place edit, which needs the owner's sign-off) - refused, never forced.
///
/// Doc kind "quest-override", key = the stock entry, body = the whole quest_template row (no "patch"), optionally
/// "retired": true (the installed row then carries MinLevel 255: the quest is never offered again; characters holding it
/// keep it). One enabled pack per stock quest. Installed rows are recorded in wp_quest_override first, so a crash
/// mid-publish never leaves a row the next publish does not know to remove.
/// </summary>
public static class WorldPackQuestOverrides
{
    public const byte OverridePatch = 10;
    public const int RetiredMinLevel = 255;

    public sealed record Override(uint Entry, int PackId, JsonObject Row, bool Retired);
    public sealed record Plan(List<Override> Install, List<uint> Remove);

    public static Override Parse(string key, JsonObject body, int packId = 0)
    {
        if (!uint.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint entry) || entry == 0 || entry >= WorldPackContent.TemplateBase)
            throw new ArgumentException($"a quest override's key must be a stock quest entry below {WorldPackContent.TemplateBase}");
        var row = (JsonObject)body.DeepClone();
        bool retired = row["retired"] is JsonValue r && r.TryGetValue<bool>(out bool b) && b;
        row.Remove("retired");
        row.Remove("patch");
        if (row["entry"] is { } e && WorldPackContent.Scalar(e) != entry.ToString(CultureInfo.InvariantCulture))
            throw new ArgumentException($"quest override {entry}: the row's entry must match its key");
        row["entry"] = entry;
        if (string.IsNullOrWhiteSpace(row["Title"]?.ToString())) throw new ArgumentException($"quest override {entry}: the row needs its Title");
        foreach (var (col, _) in row)
            if (!System.Text.RegularExpressions.Regex.IsMatch(col, "^[A-Za-z0-9_]+$")) throw new ArgumentException($"quest override {entry}: bad column '{col}'");
        return new(entry, packId, row, retired);
    }

    /// <summary>The overrides the enabled packs want; refuses two packs on one stock quest.</summary>
    public static List<Override> ReadDesired(IReadOnlyList<DocRow> docs)
    {
        var result = new List<Override>();
        foreach (var doc in docs.Where(d => d.Kind == "quest-override" && !string.IsNullOrEmpty(d.Body)))
        {
            var o = Parse(doc.DocKey, JsonNode.Parse(doc.Body)!.AsObject(), doc.PackId);
            if (result.FirstOrDefault(r => r.Entry == o.Entry) is { } other)
                throw new ArgumentException($"More than one enabled pack overrides stock quest {o.Entry} (packs {other.PackId} and {o.PackId}).");
            result.Add(o);
        }
        return result;
    }

    /// <summary>The row as installed: the override's columns at <see cref="OverridePatch"/>, retired = never offered.</summary>
    public static JsonObject InstalledRow(Override o)
    {
        var row = (JsonObject)o.Row.DeepClone();
        row["patch"] = OverridePatch;
        if (o.Retired) row["MinLevel"] = RetiredMinLevel;
        return row;
    }

    public static async Task<Plan> PrepareAsync(MySqlConnection world, MySqlConnection admin, IReadOnlyList<DocRow> docs)
    {
        var desired = ReadDesired(docs);
        var installed = (await admin.QueryAsync<uint>("SELECT entry FROM wp_quest_override")).ToHashSet();
        foreach (var o in desired)
        {
            var patches = (await world.QueryAsync<int>("SELECT patch FROM quest_template WHERE entry = @Entry", new { o.Entry })).ToList();
            if (patches.Count == 0) throw new InvalidOperationException($"quest override {o.Entry}: no such stock quest.");
            if (patches.Contains(OverridePatch) && !installed.Contains(o.Entry))
                throw new InvalidOperationException($"quest override {o.Entry}: the stock quest already has a patch-{OverridePatch} row, so an override would edit stock data in place (needs the owner's sign-off). Not applied.");
        }
        return new Plan(desired, installed.Where(e => desired.All(o => o.Entry != e)).ToList());
    }

    /// <summary>Remove what is no longer wanted, then (re)install the desired rows. Records before every write.</summary>
    public static async Task<int> ApplyAsync(MySqlConnection world, MySqlConnection admin, Plan plan)
    {
        int changed = 0;
        foreach (uint entry in plan.Remove)
        {
            changed += await world.ExecuteAsync("DELETE FROM quest_template WHERE entry = @entry AND patch = @patch", new { entry, patch = OverridePatch });
            await admin.ExecuteAsync("DELETE FROM wp_quest_override WHERE entry = @entry", new { entry });
        }
        foreach (var o in plan.Install)
        {
            await admin.ExecuteAsync(@"INSERT INTO wp_quest_override (entry, pack_id, patch) VALUES (@Entry, @PackId, @patch)
ON DUPLICATE KEY UPDATE pack_id = VALUES(pack_id)", new { o.Entry, o.PackId, patch = OverridePatch });
            await world.ExecuteAsync("DELETE FROM quest_template WHERE entry = @Entry AND patch = @patch", new { o.Entry, patch = OverridePatch });
            var row = InstalledRow(o);
            var cols = row.Select(kv => kv.Key).ToList();
            var p = new DynamicParameters();
            for (int i = 0; i < cols.Count; i++) p.Add("v" + i, Scalar(row[cols[i]]));
            changed += await world.ExecuteAsync(
                $"INSERT INTO quest_template ({string.Join(", ", cols.Select(c => $"`{c}`"))}) VALUES ({string.Join(", ", cols.Select((_, i) => "@v" + i))})", p);
        }
        return changed;
    }

    private static object? Scalar(JsonNode? n) => n switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<long>(out var l) => l,
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        JsonValue v when v.TryGetValue<bool>(out var b) => b ? 1 : 0,
        _ => n.ToJsonString(),
    };
}

using System.Text.Json.Nodes;
using Dapper;
using MySqlConnector;

namespace MangosSuperUI.Services.WorldPacks;

/// <summary>
/// What a Blizzard NPC says around a quest (MSUIClient shared_docs/QUEST_TABLETOP.md §13, slice 5: "text lines yes, script
/// actions later"): a pack rewrites one stock line - a quest greeting (quest_greeting.content_default) or a line a quest
/// start/end script speaks (broadcast_text.male_text, female_text when it was the same line) - and the original comes back
/// when the rewrite is removed or the pack disabled. Pack NPCs' greetings and pack lines are ordinary pack rows; this is
/// for stock rows only.
///
/// Same discipline as <see cref="WorldPackSpawnOverrides"/>: one row changed in place, a durable baseline written BEFORE the
/// change (original texts + the target text), and every write a compare-and-swap on the current text, so a line changed
/// outside the pack refuses the publish instead of being overwritten. One enabled pack per line.
///
/// Doc kind "text-override", key = "broadcast_text:&lt;entry&gt;" or "quest_greeting:&lt;entry&gt;:&lt;type&gt;",
/// body = { table, entry, type?, text }.
/// </summary>
public static class WorldPackTextOverrides
{
    public const int MaxText = 4000;

    public sealed record Rewrite(string Table, uint Entry, int Type, string Text, int PackId)
    {
        public string Key => Table == "quest_greeting" ? $"quest_greeting:{Entry}:{Type}" : $"broadcast_text:{Entry}";
    }

    public sealed class Baseline
    {
        public string RowKey { get; set; } = "";
        public string? OriginalMale { get; set; }
        public string? OriginalFemale { get; set; }
        public string? Installed { get; set; }
        public int PackId { get; set; }
    }

    public sealed class Current { public string? Male { get; set; } public string? Female { get; set; } }

    public sealed record Change(Rewrite? Desired, Baseline? Saved, string Table, uint Entry, int Type, Current Now, bool Restore);

    public static Rewrite Parse(string key, JsonObject body, int packId = 0)
    {
        string table = (string?)body["table"] ?? "";
        if (table is not ("broadcast_text" or "quest_greeting")) throw new ArgumentException("a text rewrite is for broadcast_text or quest_greeting");
        uint entry = body["entry"] is { } e && uint.TryParse(WorldPackContent.Scalar(e), out uint v) ? v : 0;
        int type = body["type"] is { } t && int.TryParse(WorldPackContent.Scalar(t), out int tv) ? tv : 0;
        string text = (string?)body["text"] ?? throw new ArgumentException("a text rewrite needs its text");
        if (entry == 0 || entry >= WorldPackContent.TemplateBase) throw new ArgumentException("a text rewrite is for a stock row (pack rows are edited directly)");
        if (table == "quest_greeting" && type is not (0 or 1)) throw new ArgumentException("a quest greeting's type is 0 (creature) or 1 (gameobject)");
        if (text.Length > MaxText) throw new ArgumentException($"a line is at most {MaxText} characters");
        var r = new Rewrite(table, entry, type, text, packId);
        if (key != r.Key) throw new ArgumentException($"a text rewrite's key must be '{r.Key}'");
        return r;
    }

    public static List<Rewrite> ReadDesired(IReadOnlyList<DocRow> docs)
    {
        var result = new List<Rewrite>();
        foreach (var doc in docs.Where(d => d.Kind == "text-override" && !string.IsNullOrEmpty(d.Body)))
        {
            var r = Parse(doc.DocKey, JsonNode.Parse(doc.Body)!.AsObject(), doc.PackId);
            if (result.Any(x => x.Key == r.Key)) throw new ArgumentException($"More than one enabled pack rewrites {r.Key}.");
            result.Add(r);
        }
        return result;
    }

    /// <summary>Pure CAS rule on the current text.</summary>
    public static void CheckCurrent(string key, Current now, Baseline? saved)
    {
        if (saved is null) return;
        bool atOriginal = now.Male == saved.OriginalMale;
        bool atOurs = saved.Installed is not null && now.Male == saved.Installed;
        if (!atOriginal && !atOurs) throw new InvalidOperationException($"{key} was changed outside this pack since its baseline was recorded; not applied.");
    }

    private static (string table, uint entry, int type) Split(string key)
    {
        var p = key.Split(':');
        return p[0] == "quest_greeting" ? (p[0], uint.Parse(p[1]), int.Parse(p[2])) : (p[0], uint.Parse(p[1]), 0);
    }

    private static Task<Current?> ReadAsync(MySqlConnection world, string table, uint entry, int type) => table == "quest_greeting"
        ? world.QuerySingleOrDefaultAsync<Current>("SELECT content_default AS Male, NULL AS Female FROM quest_greeting WHERE entry = @entry AND type = @type", new { entry, type })
        : world.QuerySingleOrDefaultAsync<Current>("SELECT male_text AS Male, female_text AS Female FROM broadcast_text WHERE entry = @entry", new { entry });

    public static async Task<List<Change>> PrepareAsync(MySqlConnection world, MySqlConnection admin, IReadOnlyList<DocRow> docs)
    {
        var desired = ReadDesired(docs).ToDictionary(r => r.Key);
        var saved = (await admin.QueryAsync<Baseline>(@"SELECT row_key AS RowKey, original_male AS OriginalMale, original_female AS OriginalFemale,
installed AS Installed, pack_id AS PackId FROM wp_text_baseline")).ToDictionary(b => b.RowKey);
        var plan = new List<Change>();
        foreach (string key in desired.Keys.Concat(saved.Keys).Distinct())
        {
            var (table, entry, type) = Split(key);
            var now = await ReadAsync(world, table, entry, type) ?? throw new InvalidOperationException($"{key} no longer exists.");
            var base0 = saved.GetValueOrDefault(key);
            CheckCurrent(key, now, base0);
            var want = desired.GetValueOrDefault(key);
            plan.Add(new Change(want, base0, table, entry, type, now, want is null));
        }
        return plan;
    }

    public static async Task<int> ApplyAsync(MySqlConnection world, MySqlConnection admin, IEnumerable<Change> changes)
    {
        int count = 0;
        foreach (var c in changes)
        {
            string key = c.Desired?.Key ?? c.Saved!.RowKey;
            if (c.Restore)
            {
                var b = c.Saved!;
                count += c.Table == "quest_greeting"
                    ? await world.ExecuteAsync("UPDATE quest_greeting SET content_default = @m WHERE entry = @e AND type = @t", new { m = b.OriginalMale, e = c.Entry, t = c.Type })
                    : await world.ExecuteAsync("UPDATE broadcast_text SET male_text = @m, female_text = @f WHERE entry = @e", new { m = b.OriginalMale, f = b.OriginalFemale, e = c.Entry });
                await admin.ExecuteAsync("DELETE FROM wp_text_baseline WHERE row_key = @key", new { key });
                continue;
            }
            var r = c.Desired!;
            // The originals and the target are durable before the world write (a crash on either side is recognised).
            if (c.Saved is null)
                await admin.ExecuteAsync(@"INSERT INTO wp_text_baseline (row_key, original_male, original_female, installed, pack_id)
VALUES (@key, @m, @f, @text, @pack)", new { key, m = c.Now.Male, f = c.Now.Female, text = r.Text, pack = r.PackId });
            else
                await admin.ExecuteAsync("UPDATE wp_text_baseline SET installed = @text, pack_id = @pack WHERE row_key = @key", new { key, text = r.Text, pack = r.PackId });
            string? originalMale = c.Saved?.OriginalMale ?? c.Now.Male;
            string? originalFemale = c.Saved?.OriginalFemale ?? c.Now.Female;
            // The female line follows when it was the same line (or empty); a distinct female line is left as written.
            string? female = string.IsNullOrEmpty(originalFemale) || originalFemale == originalMale ? r.Text : c.Now.Female;
            count += c.Table == "quest_greeting"
                ? await world.ExecuteAsync("UPDATE quest_greeting SET content_default = @text WHERE entry = @e AND type = @t", new { text = r.Text, e = c.Entry, t = c.Type })
                : await world.ExecuteAsync("UPDATE broadcast_text SET male_text = @text, female_text = @female WHERE entry = @e", new { text = r.Text, female, e = c.Entry });
        }
        return count;
    }
}

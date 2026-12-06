using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using MySqlConnector;

namespace MangosSuperUI.Services.WorldPacks;

/// <summary>
/// Stock spawn moves (MSUIClient shared_docs/QUEST_TABLETOP.md §13, slice 4): a pack moves one EXISTING (stock) creature
/// or gameobject spawn - a quest giver dragged across the board - and the original place comes back when the move is
/// removed or the pack disabled. The owner chose this as an override kind beside <see cref="WorldPackNpcReplacements"/>
/// (2026-11-15), with the same discipline: a spawn row has no patch key, so a move is an in-place update of that one
/// row, made safe by a durable baseline:
///
///   * wp_spawn_baseline records the ORIGINAL place before the first write, and our last installed place;
///   * every write is a compare-and-swap on the position: it only moves a spawn standing at the original place (first
///     move) or at our last installed place - a spawn changed outside the pack refuses the publish, never overwritten;
///   * one enabled pack per spawn; the move stays on the spawn's own map.
///
/// Doc kind "spawn-override", key = "creature:&lt;guid&gt;" or "gameobject:&lt;guid&gt;",
/// body = { table, guid, entry, map, x, y, z, o } (the new place; entry = the template expected at that guid).
/// </summary>
public static class WorldPackSpawnOverrides
{
    public sealed record Move(string Table, uint Guid, uint Entry, int Map, double X, double Y, double Z, double O, int PackId)
    {
        public string Key => $"{Table}:{Guid}";
    }

    public sealed class Baseline
    {
        public string Tbl { get; set; } = "";
        public uint Guid { get; set; }
        public int Map { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; }
        public double O { get; set; }
        public double? Ix { get; set; }
        public double? Iy { get; set; }
        public double? Iz { get; set; }
        public int PackId { get; set; }
        public bool Installed => Ix is not null;
    }

    public sealed class SpawnRow
    {
        public uint Id { get; set; }
        public int Map { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; }
        public double O { get; set; }
    }

    public sealed record Change(Move? Desired, Baseline? Saved, bool Restore);

    public static Move Parse(string key, JsonObject body, int packId = 0)
    {
        string table = (string?)body["table"] ?? key.Split(':')[0];
        if (table is not ("creature" or "gameobject")) throw new ArgumentException("a spawn move is for a creature or gameobject spawn");
        double D(string k) => body[k] is { } n && double.TryParse(WorldPackContent.Scalar(n), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN;
        uint U(string k) => body[k] is { } n && uint.TryParse(WorldPackContent.Scalar(n), out uint v) ? v : 0;
        var m = new Move(table, U("guid"), U("entry"), (int)U("map"), D("x"), D("y"), D("z"), double.IsNaN(D("o")) ? 0 : D("o"), packId);
        if (m.Guid == 0 || m.Guid >= WorldPackContent.SpawnGuidBase) throw new ArgumentException("a spawn move needs an existing stock spawn guid (pack spawns are moved by editing them)");
        if (m.Entry == 0) throw new ArgumentException("a spawn move needs the spawn's template entry");
        if (!double.IsFinite(m.X) || !double.IsFinite(m.Y) || !double.IsFinite(m.Z)) throw new ArgumentException("a spawn move needs finite x, y, z");
        if (key != m.Key) throw new ArgumentException($"a spawn move's key must be '{m.Key}'");
        return m;
    }

    public static List<Move> ReadDesired(IReadOnlyList<DocRow> docs)
    {
        var result = new List<Move>();
        foreach (var doc in docs.Where(d => d.Kind == "spawn-override" && !string.IsNullOrEmpty(d.Body)))
        {
            var m = Parse(doc.DocKey, JsonNode.Parse(doc.Body)!.AsObject(), doc.PackId);
            if (result.Any(r => r.Key == m.Key)) throw new ArgumentException($"More than one enabled pack moves {m.Key}.");
            result.Add(m);
        }
        return result;
    }

    private const double Eps = 0.05;
    public static bool At(SpawnRow r, double x, double y, double z) => Math.Abs(r.X - x) < Eps && Math.Abs(r.Y - y) < Eps && Math.Abs(r.Z - z) < Eps;

    /// <summary>Pure CAS rule: may a write proceed with the spawn standing at <paramref name="current"/>?</summary>
    public static void CheckCurrent(string key, SpawnRow current, Move? want, Baseline? saved)
    {
        if (want is not null && current.Id != want.Entry)
            throw new InvalidOperationException($"spawn {key} is now template {current.Id}, not {want.Entry}: refresh the move before publishing; not applied.");
        if (want is not null && current.Map != want.Map)
            throw new InvalidOperationException($"spawn {key} is on map {current.Map}; a move cannot change its map.");
        if (saved is null) return;   // the first move: the current place becomes the recorded original
        bool atOriginal = At(current, saved.X, saved.Y, saved.Z);
        bool atOurs = saved.Installed && At(current, saved.Ix!.Value, saved.Iy!.Value, saved.Iz!.Value);
        if (!atOriginal && !atOurs)
            throw new InvalidOperationException($"spawn {key} was moved outside this pack since its baseline was recorded; not applied.");
    }

    private static Task<SpawnRow?> ReadAsync(MySqlConnection world, string table, uint guid) =>
        world.QuerySingleOrDefaultAsync<SpawnRow>(
            $"SELECT id AS Id, map AS Map, position_x AS X, position_y AS Y, position_z AS Z, orientation AS O FROM {table} WHERE guid = @guid", new { guid });

    public static async Task<List<Change>> PrepareAsync(MySqlConnection world, MySqlConnection admin, IReadOnlyList<DocRow> docs)
    {
        var desired = ReadDesired(docs).ToDictionary(m => m.Key);
        var saved = (await admin.QueryAsync<Baseline>(@"SELECT tbl AS Tbl, guid AS Guid, map AS Map, x AS X, y AS Y, z AS Z, o AS O,
ix AS Ix, iy AS Iy, iz AS Iz, pack_id AS PackId FROM wp_spawn_baseline")).ToDictionary(b => $"{b.Tbl}:{b.Guid}");
        var plan = new List<Change>();
        foreach (string key in desired.Keys.Concat(saved.Keys).Distinct())
        {
            var want = desired.GetValueOrDefault(key);
            var base0 = saved.GetValueOrDefault(key);
            string table = want?.Table ?? base0!.Tbl;
            uint guid = want?.Guid ?? base0!.Guid;
            var row = await ReadAsync(world, table, guid) ?? throw new InvalidOperationException($"spawn {key} no longer exists.");
            CheckCurrent(key, row, want, base0);
            plan.Add(new Change(want, base0, want is null));
        }
        return plan;
    }

    public static async Task<int> ApplyAsync(MySqlConnection world, MySqlConnection admin, IEnumerable<Change> changes)
    {
        int count = 0;
        foreach (var c in changes)
        {
            if (c.Restore)
            {
                var b = c.Saved!;
                count += await world.ExecuteAsync($"UPDATE {b.Tbl} SET position_x = @X, position_y = @Y, position_z = @Z, orientation = @O WHERE guid = @Guid", b);
                await admin.ExecuteAsync("DELETE FROM wp_spawn_baseline WHERE tbl = @Tbl AND guid = @Guid", b);
                continue;
            }
            var m = c.Desired!;
            // The original and the TARGET are durable before the world write: a crash on either side of the update leaves
            // the spawn at a place the next publish recognises (original, or ix = the target).
            if (c.Saved is null)
            {
                var row = (await ReadAsync(world, m.Table, m.Guid))!;
                await admin.ExecuteAsync(@"INSERT INTO wp_spawn_baseline (tbl, guid, map, x, y, z, o, ix, iy, iz, pack_id)
VALUES (@tbl, @guid, @map, @x, @y, @z, @o, @ix, @iy, @iz, @pack)",
                    new { tbl = m.Table, guid = m.Guid, map = row.Map, x = row.X, y = row.Y, z = row.Z, o = row.O, ix = m.X, iy = m.Y, iz = m.Z, pack = m.PackId });
            }
            else
                await admin.ExecuteAsync("UPDATE wp_spawn_baseline SET ix = @X, iy = @Y, iz = @Z, pack_id = @PackId WHERE tbl = @Table AND guid = @Guid", m);
            count += await world.ExecuteAsync($"UPDATE {m.Table} SET position_x = @X, position_y = @Y, position_z = @Z, orientation = @O WHERE guid = @Guid AND id = @Entry", m);
        }
        return count;
    }
}

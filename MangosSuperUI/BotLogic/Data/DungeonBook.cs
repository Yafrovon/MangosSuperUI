using System.Text.Json;
using Dapper;
using MangosSuperUI.BotLogic.Core;
using MangosSuperUI.Models;

namespace MangosSuperUI.BotLogic.Data;

/// <summary>What a dungeon is to a party of leveling characters: data only, no script for any fight. The order of the bosses is the
/// order of the way. Design: docs/vanilla-leveling/dungeons/DESIGN.md.</summary>
public sealed record DungeonEntry(int Map, string Name, int MinLevel, int MaxLevel, string? Faction, int[] Bosses);

/// <summary>Doors and boss places come from the world's own tables, once at start.</summary>
public sealed class DungeonBook
{
    public static readonly DungeonEntry[] All =
    [
        new(389, "Ragefire Chasm", 13, 18, "Horde", [11517, 11520, 11518, 11519]),
        // The first three open their doors when they die; the iron door before the ship still needs gunpowder and the cannon (dungeons/DESIGN.md).
        new(36, "The Deadmines", 17, 24, "Alliance", [644, 642, 1763, 646, 647, 639]),
    ];

    private readonly ConnectionFactory _db;
    private readonly ILogger<DungeonBook> _log;
    private readonly Dictionary<int, List<Vec4>> _doors = new();
    private readonly Dictionary<int, Dictionary<int, Vec4>> _bosses = new();
    private readonly Dictionary<(int Map, int Outside), Vec4> _exits = new();

    public DungeonBook(ConnectionFactory db, ILogger<DungeonBook> log) { _db = db; _log = log; }

    public async Task LoadAsync()
    {
        try
        {
            using var conn = _db.Mangos();
            var maps = All.Select(d => d.Map).ToArray();
            foreach (var row in await conn.QueryAsync<dynamic>(@"
                SELECT DISTINCT a.target_map AS Target, t.map_id AS Map, t.x AS X, t.y AS Y, t.z AS Z
                FROM areatrigger_teleport a INNER JOIN areatrigger_template t ON t.id = a.id WHERE a.target_map IN @maps AND t.map_id <> a.target_map", new { maps }))
            {
                int target = Convert.ToInt32(row.Target);
                if (!_doors.TryGetValue(target, out var list)) _doors[target] = list = [];
                list.Add(new Vec4(Convert.ToSingle(row.X), Convert.ToSingle(row.Y), Convert.ToSingle(row.Z), Convert.ToInt32(row.Map)));
            }
            foreach (var row in await conn.QueryAsync<dynamic>(@"
                SELECT a.target_map AS Target, t.map_id AS Map, t.x AS X, t.y AS Y, t.z AS Z
                FROM areatrigger_teleport a INNER JOIN areatrigger_template t ON t.id = a.id WHERE t.map_id IN @maps AND t.map_id <> a.target_map", new { maps }))
            {
                int inside = Convert.ToInt32(row.Map);
                _exits.TryAdd((inside, Convert.ToInt32(row.Target)), new Vec4(Convert.ToSingle(row.X), Convert.ToSingle(row.Y), Convert.ToSingle(row.Z), inside));
            }
            foreach (var row in await conn.QueryAsync<dynamic>(@"
                SELECT id AS Entry, map AS Map, position_x AS X, position_y AS Y, position_z AS Z FROM creature WHERE id IN @bosses AND map IN @maps",
                new { bosses = All.SelectMany(d => d.Bosses).ToArray(), maps }))
            {
                int map = Convert.ToInt32(row.Map);
                if (!_bosses.TryGetValue(map, out var known)) _bosses[map] = known = new();
                known.TryAdd(Convert.ToInt32(row.Entry), new Vec4(Convert.ToSingle(row.X), Convert.ToSingle(row.Y), Convert.ToSingle(row.Z), map));
            }
            _log.LogInformation("[DUNGEON] {Count} dungeons in the book, doors for {Doors}", All.Length, _doors.Count);
        }
        catch (Exception ex) { _log.LogError(ex, "[DUNGEON] the book could not be loaded"); }
    }

    /// <summary>A visit of this party, or null with the reason.</summary>
    public DungeonVisit? Open(int map, int tankGuid, Vec4 from, out string why)
    {
        why = "";
        var entry = All.FirstOrDefault(d => d.Map == map);
        if (entry == null) { why = "not_in_the_book"; return null; }
        if (!_doors.TryGetValue(map, out var doors)) { why = "no_door"; return null; }
        var bosses = entry.Bosses.Where(b => _bosses.TryGetValue(map, out var k) && k.ContainsKey(b)).Select(b => (b, _bosses[map][b])).ToList();
        if (bosses.Count == 0) { why = "no_boss_places"; return null; }
        var door = doors.OrderBy(d => d.Map == from.Map ? MathF.Sqrt((d.X - from.X) * (d.X - from.X) + (d.Y - from.Y) * (d.Y - from.Y)) : 1e6f).First();
        return new DungeonVisit { Entry = entry, Door = door, Bosses = bosses, TankGuid = tankGuid, Exit = _exits.TryGetValue((map, door.Map), out var exit) ? exit : null };
    }

    /// <summary>Is this the map of a dungeon in the book?</summary>
    public static bool Knows(int map) => All.Any(d => d.Map == map);

    /// <summary>A visit as it was written down before a restart, or null when it is too old or the book has changed.</summary>
    public DungeonVisit? Reopen(string? json, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        DungeonVisit.Page? page;
        try { page = JsonSerializer.Deserialize<DungeonVisit.Page>(json); }
        catch (JsonException) { return null; }
        if (page == null || now - page.SavedUtc.ToUniversalTime() > DungeonVisit.KeptFor) return null;
        var visit = Open(page.Map, page.Tank, new Vec4(0, 0, 0, page.Outside), out _);
        visit?.Restore(page);
        return visit;
    }
}

/// <summary>One party's visit to a dungeon, from the door over the last boss back out of the door. Lives on the GroupPlan while it lasts, and is
/// written down (dungeon_visit): on Dec 28, 2026 a restart of the web app made a party forget that it was in Ragefire Chasm, the ordinary
/// planner sent it hunting in there, and four of five were dead in the lava eight seconds later (FAULTS 119).</summary>
public sealed class DungeonVisit
{
    public required DungeonEntry Entry { get; init; }
    public required Vec4 Door { get; init; }
    public required List<(int Entry, Vec4 Place)> Bosses { get; init; }
    public required int TankGuid { get; set; }
    /// <summary>Where the way out begins, on the dungeon's own map; null = the book knows none.</summary>
    public Vec4? Exit { get; init; }
    public int Party { get; init; } = 5;
    /// <summary>Taken up inside without a record: what happened before is not known, so it can never count as a clean clear.</summary>
    public bool Unknown { get; set; }
    public DateTime StartedUtc { get; private set; } = DateTime.UtcNow;
    public int Next { get; set; }
    public int Deaths { get; set; }
    public int Wipes { get; set; }
    public int Steps { get; set; }
    public int Pulls { get; set; }
    public HashSet<int> Down { get; } = new();
    /// <summary>Which of Bosses (by place in the list) are dead.</summary>
    public HashSet<int> Slain { get; } = new();
    /// <summary>How it ended. The visit itself lasts until everybody is outside again.</summary>
    public string? Over { get; set; }
    public bool Told { get; set; }
    /// <summary>The tank stands at the way out.</summary>
    public bool AtExit { get; set; }
    /// <summary>Where the tank stood when it last reported, and when: newer than what its last state said.</summary>
    public (Vec4 At, DateTime Utc)? TankSaid { get; set; }
    /// <summary>The last ground the party held: there it eats and drinks. When it last fought, and since when it is on the way back.</summary>
    public Vec4? Camp { get; set; }
    public DateTime FoughtUtc { get; set; }
    public DateTime? BackUtc { get; set; }

    /// <summary>The tank wanted to pull and somebody could not see it: until then the others come right up to it.</summary>
    public DateTime? ApartUtc { get; set; }

    internal static readonly TimeSpan KeptFor = TimeSpan.FromHours(6);

    public const string CreateTableSql = @"
        CREATE TABLE IF NOT EXISTS dungeon_visit (
            tank_guid   INT NOT NULL PRIMARY KEY,
            visit       TEXT NOT NULL,
            updated_at  DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4";

    public sealed record Page(int Map, int Outside, int Tank, int Next, int Deaths, int Wipes, int Steps, int Pulls, List<int> Down, DateTime StartedUtc,
        string? Over, bool Told, bool AtExit, bool Unknown, DateTime SavedUtc, List<int>? Slain = null);

    /// <summary>What has to be written down; the same text as long as nothing has happened.</summary>
    public Page Note(DateTime now) => new(Entry.Map, Door.Map, TankGuid, Next, Deaths, Wipes, Steps, Pulls, Down.OrderBy(g => g).ToList(), StartedUtc, Over, Told, AtExit, Unknown, now, Slain.OrderBy(i => i).ToList());

    public static string Write(Page page) => JsonSerializer.Serialize(page);

    internal void Restore(Page p)
    {
        (Next, Deaths, Wipes, Steps, Pulls) = (p.Next, p.Deaths, p.Wipes, p.Steps, p.Pulls);
        (Over, Told, AtExit, Unknown, StartedUtc) = (p.Over, p.Told, p.AtExit, p.Unknown, p.StartedUtc.ToUniversalTime());
        Down.Clear();
        foreach (int g in p.Down ?? new()) Down.Add(g);
        Slain.Clear();
        foreach (int i in p.Slain ?? new()) Slain.Add(i);
    }
}

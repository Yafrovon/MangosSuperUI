using Dapper;
using MangosSuperUI.Models;
using MangosSuperUI.Services;

namespace MangosSuperUI.BotLogic.Data;

/// <summary>
/// Loads class trainer locations from mangos DB at startup.
/// Used by TrainingDomain to find nearest trainer for MOVE_TO.
/// C++ handles actual spell learning via TRAIN_AT_NPC bridge command —
/// we only need to know WHERE the trainers are and WHICH class they serve.
/// </summary>
public class SpellProgressionLoader
{
    private readonly ConnectionFactory _db;
    private readonly ILogger<SpellProgressionLoader> _logger;

    private Dictionary<int, List<TrainerLocation>> _trainersByClass = new();
    private Dictionary<int, SortedSet<int>> _lessonLevels = new();      // class -> the levels at which it has something to learn

    public bool IsLoaded { get; private set; }

    public SpellProgressionLoader(ConnectionFactory db, ILogger<SpellProgressionLoader> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task LoadAsync()
    {
        try
        {
            using var conn = _db.Mangos();

            var rows = await conn.QueryAsync<dynamic>(@"
                SELECT ct.entry AS NpcEntry, ct.name AS NpcName,
                       ct.trainer_class AS TrainerClass,
                       c.map AS Map, c.position_x AS X, c.position_y AS Y, c.position_z AS Z,
                       COALESCE(ft.hostile_mask, 0) AS HostileMask,
                       GREATEST(IFNULL((SELECT MAX(x.reqlevel) FROM npc_trainer_template x WHERE x.entry = ct.trainer_id), 0),
                                IFNULL((SELECT MAX(n.reqlevel) FROM npc_trainer n WHERE n.entry = ct.entry), 0)) AS Teaches
                FROM creature_template ct
                INNER JOIN creature c ON c.id = ct.entry
                LEFT JOIN faction_template ft ON ft.id = ct.faction
                  AND ft.build = (SELECT MAX(ft2.build) FROM faction_template ft2 WHERE ft2.id = ft.id)
                WHERE ct.trainer_type = 0
                  AND ct.trainer_class > 0
                  AND (ct.npc_flags & 16) != 0
                  AND ct.patch = 0
                  -- a teacher of the class begins at level 1; the portal trainers begin at 20, and a party walked a quarter of an hour to one for nothing (FAULTS 243)
                  AND IFNULL((SELECT MIN(x.reqlevel) FROM npc_trainer_template x WHERE x.entry = ct.trainer_id), 0) < 20
                ORDER BY ct.trainer_class, ct.entry");

            var lessons = await conn.QueryAsync<dynamic>(@"
                SELECT DISTINCT ct.trainer_class AS TrainerClass, x.reqlevel AS Level
                FROM creature_template ct INNER JOIN npc_trainer_template x ON x.entry = ct.trainer_id
                WHERE ct.trainer_type = 0 AND ct.trainer_class > 0 AND x.reqlevel > 0");
            _lessonLevels = lessons.GroupBy(l => (int)Convert.ToInt32(l.TrainerClass))
                .ToDictionary(g => g.Key, g => new SortedSet<int>(g.Select(l => (int)Convert.ToInt32(l.Level))));

            _trainersByClass = new Dictionary<int, List<TrainerLocation>>();
            int total = 0;

            foreach (var row in rows)
            {
                int classId = Convert.ToInt32(row.TrainerClass);
                if (!_trainersByClass.ContainsKey(classId))
                    _trainersByClass[classId] = new List<TrainerLocation>();

                _trainersByClass[classId].Add(new TrainerLocation
                {
                    NpcEntry = Convert.ToInt32(row.NpcEntry),
                    NpcName = (string)(row.NpcName ?? "Unknown"),
                    Map = Convert.ToInt32(row.Map),
                    X = Convert.ToSingle(row.X),
                    Y = Convert.ToSingle(row.Y),
                    Z = Convert.ToSingle(row.Z),
                    Teaches = Convert.ToInt32(row.Teaches), HostileMask = Convert.ToInt32(row.HostileMask)
                });
                total++;
            }

            IsLoaded = true;
            _logger.LogInformation(
                "[SpellProgression] Loaded {Count} trainer spawns across {Classes} classes",
                total, _trainersByClass.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SpellProgression] Failed to load trainer data");
            IsLoaded = false;
        }
    }

    /// <summary>Has this one the lessons of that level? Every seventh class trainer stands where a race begins and stops at level 6; until
    /// Dec 28, 2026 the nearest was asked whatever it could teach, and one visit in four was for nothing. Unknown on either side: yes.</summary>
    internal static bool CanTeach(int teaches, IEnumerable<int>? lessonLevels, int level) =>
        level <= 0 || teaches <= 0 || lessonLevels == null || teaches >= lessonLevels.Where(l => l <= level).DefaultIfEmpty(0).Max();

    /// <summary>How far one goes for a lesson: 2000 yards, and after an hour with one that can be paid 5000. No trainer of shamans who teaches more than level 6
    /// stands within 2000 yards of the Barrens; Torhoof, who heals party H, could not raise the dead at level 15 (main world, Dec 29, 2026, FAULTS 218).</summary>
    internal static float SchoolReach(DateTime? lessonSince, DateTime now) => lessonSince is { } since && now - since >= TimeSpan.FromMinutes(60) ? 5000f : 2000f;

    /// <param name="level">Only trainers who have the lessons of this level (0: any).</param>
    /// <param name="playerGroups">Only trainers not hostile to these (0: any), as with the merchants. Judgeraven, a tauren, set out for a night
    /// elf's trainer (second world, Dec 28, 2026).</param>
    public TrainerLocation? GetNearestTrainer(int classId, int mapId, float botX, float botY, float maxDistance = 2000f,
        IReadOnlySet<int>? beyondReach = null, int level = 0, int playerGroups = 0)
    {
        if (!_trainersByClass.TryGetValue(classId, out var trainers))
            return null;
        _lessonLevels.TryGetValue(classId, out var lessons);

        TrainerLocation? nearest = null;
        float nearestDist = float.MaxValue;

        foreach (var t in trainers)
        {
            if (t.Map != mapId || (t.HostileMask & playerGroups) != 0 || beyondReach?.Contains(t.NpcEntry) == true || !CanTeach(t.Teaches, lessons, level)) continue;
            float dx = t.X - botX, dy = t.Y - botY;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist < nearestDist && dist <= maxDistance)
            {
                nearestDist = dist;
                nearest = t;
            }
        }

        return nearest;
    }
}

public class TrainerLocation
{
    public int NpcEntry { get; set; }
    public string NpcName { get; set; } = "";
    public int Map { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    /// <summary>The highest level this one has a lesson for (0 = unknown).</summary>
    public int Teaches { get; set; }
    public int HostileMask { get; set; }
}
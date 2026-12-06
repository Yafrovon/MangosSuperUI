using Microsoft.AspNetCore.Mvc;
using MangosSuperUI.Services.QuestAtlas;

namespace MangosSuperUI.Controllers;

/// <summary>
/// Quest Atlas — every quest on a tabletop relief model of its zone. Read-only for now.
/// Design guiderail: QUEST_ATLAS.md at the repo root.
/// </summary>
public class QuestAtlasController : Controller
{
    private readonly QuestAtlasService _atlas;
    private readonly ReliefService _relief;
    private readonly QuestFactsService _facts;

    public QuestAtlasController(QuestAtlasService atlas, ReliefService relief, QuestFactsService facts)
    {
        _atlas = atlas;
        _relief = relief;
        _facts = facts;
    }

    public IActionResult Index() => View();

    /// <summary>GET /QuestAtlas/Zones — top-level zones that own quests (subzones folded in).</summary>
    [HttpGet]
    public async Task<IActionResult> Zones() => Json(await _atlas.ZonesAsync());

    /// <summary>
    /// GET /QuestAtlas/Facts?creatures=1,2&amp;objects=..&amp;quests=..&amp;items=..&amp;holders=.. — read-only live facts for the
    /// client's quest guardrails (spawn counts, quest existence/requirements/followers, item sources, characters holding a
    /// quest). Comma-separated ids, at most 64 per list.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Facts(string? creatures, string? objects, string? quests, string? items, string? holders, string? texts)
    {
        static IEnumerable<uint> Ids(string? csv) => (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => uint.TryParse(s, out uint v) ? v : 0u).Where(v => v != 0);
        try { return Json(new { success = true, facts = await _facts.FactsAsync(Ids(creatures), Ids(objects), Ids(quests), Ids(items), Ids(holders), Ids(texts)) }); }
        catch (Exception ex) { return Json(new { success = false, error = ex.Message }); }
    }

    /// <summary>GET /QuestAtlas/StockQuest?entry=12 — a stock quest's own row, givers/enders and whether a pack may
    /// override it (QUEST_TABLETOP.md §13, slice 3). Read-only.</summary>
    [HttpGet]
    public async Task<IActionResult> StockQuest(uint entry)
    {
        try
        {
            var q = await _facts.StockQuestAsync(entry);
            return q is null ? Json(new { success = false, error = $"no stock quest {entry}" }) : Json(new { success = true, quest = q });
        }
        catch (Exception ex) { return Json(new { success = false, error = ex.Message }); }
    }

    /// <summary>GET /QuestAtlas/Spawns?table=creature&amp;entry=234&amp;map=0 — spawn guids and places of one entry (slice 4:
    /// moving a stock spawn needs its guid). Read-only.</summary>
    [HttpGet]
    public async Task<IActionResult> Spawns(string table, uint entry, int map)
    {
        try { return Json(new { success = true, spawns = await _facts.SpawnsAsync(table ?? "creature", entry, map) }); }
        catch (Exception ex) { return Json(new { success = false, error = ex.Message }); }
    }

    /// <summary>GET /QuestAtlas/Zone?areaId=40 — the full bundle for one zone's table.</summary>
    [HttpGet]
    public async Task<IActionResult> Zone(int areaId)
    {
        var bundle = await _atlas.ZoneAsync(areaId);
        return bundle == null ? NotFound(new { error = $"area {areaId} not in area_template" }) : Json(bundle);
    }

    /// <summary>
    /// GET /QuestAtlas/Relief?mapId=0&gx=51&gy=29 — one tile of the compiled relief.
    /// heights = base64 little-endian float32[33*33], row-major north→south, west→east.
    /// The matching paint is /WorldMap/Tile?map=Azeroth&row={gy}&col={gx}.
    /// </summary>
    [HttpGet]
    public IActionResult Relief(int mapId, int gx, int gy)
    {
        var t = _relief.GetTile(mapId, gx, gy);
        if (t == null) return Json(new { exists = false, mapId, gx, gy });

        var bytes = new byte[t.Heights.Length * 4];
        Buffer.BlockCopy(t.Heights, 0, bytes, 0, bytes.Length);
        Response.Headers["Cache-Control"] = "public, max-age=3600";
        return Json(new
        {
            exists = true,
            mapId, gx, gy,
            mapName = ReliefService.MapName(mapId),
            samples = ReliefService.Samples,
            tileYards = ReliefService.TileYards,
            northX = t.NorthX,
            westY = t.WestY,
            minZ = t.MinZ,
            maxZ = t.MaxZ,
            heights = Convert.ToBase64String(bytes),
            water = t.Water
        });
    }

    /// <summary>
    /// GET /QuestAtlas/Objects?mapId=0&gx=51&gy=29 — buildings and props the ADT places on one tile,
    /// in world coordinates. Geometry comes from /WorldEditor/WmoModel and /WorldEditor/DoodadModel.
    /// </summary>
    [HttpGet]
    public IActionResult Objects(int mapId, int gx, int gy)
    {
        var t = _relief.GetTile(mapId, gx, gy);
        if (t == null) return Json(new { exists = false, mapId, gx, gy });
        Response.Headers["Cache-Control"] = "public, max-age=3600";
        static object Row(ReliefService.Placement p) => new
        {
            m = p.Model, x = MathF.Round(p.X, 2), y = MathF.Round(p.Y, 2), z = MathF.Round(p.Z, 2),
            r = MathF.Round(p.RotY, 2), s = MathF.Round(p.Scale, 3), k = p.Kind
        };
        return Json(new
        {
            exists = true, mapId, gx, gy,
            wmos = t.Wmos.Select(Row),
            doodads = t.Doodads.Select(Row)
        });
    }

    /// <summary>
    /// GET /QuestAtlas/Creatures?mapId=0&top=..&bottom=..&left=..&right=.. — every creature spawn
    /// standing on a board rectangle, for the figurine layer.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Creatures(int mapId, float top, float bottom, float left, float right)
        => Json(await _atlas.CreaturesOnBoardAsync(mapId, top, bottom, left, right));

    /// <summary>
    /// GET /QuestAtlas/CreatureCatalogue — every creature template as the MSUIClient's creator-creatures.tsv
    /// (entry, name, subname, levels, rank, type, display id, scale; highest patch, no-model entries dropped).
    /// The client downloads it itself, so no machine needs a hand-made copy.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> CreatureCatalogue()
        => Content(await _atlas.CreatureCatalogueTsvAsync(), "text/tab-separated-values; charset=utf-8");
}

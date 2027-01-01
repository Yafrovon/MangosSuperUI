using Microsoft.AspNetCore.Mvc;
using MangosSuperUI.Models;
using MangosSuperUI.Services;
using Dapper;

namespace MangosSuperUI.Controllers;

public class WorldMapController : Controller
{
    private readonly ConnectionFactory _db;
    private readonly IWebHostEnvironment _env;
    private readonly HeightMapService _heightMap;
    private readonly MinimapTileService _minimap;

    private const int CUSTOM_RANGE_START = 900000;

    public WorldMapController(ConnectionFactory db, IWebHostEnvironment env,
        HeightMapService heightMap, MinimapTileService minimap)
    {
        _db = db;
        _env = env;
        _heightMap = heightMap;
        _minimap = minimap;
    }

    public IActionResult Index()
    {
        return View();
    }

    // ===================== TILE AVAILABILITY =====================

    /// <summary>
    /// GET /WorldMap/TileIndex?map=Azeroth
    /// Returns which mapXX_YY tiles exist on disk so the client knows what to request.
    /// </summary>
    [HttpGet]
    public IActionResult TileIndex(string map = "Azeroth")
    {
        map = SanitizeMapName(map);

        // Tile index comes from the client MPQs' md5translate.trs — no
        // extracted tiles needed. Fall back to scanning the legacy disk
        // directory only if the MPQs aren't available.
        if (_minimap.IsAvailable)
        {
            var tiles = _minimap.GetTileIndex(map)
                .Select(t => new[] { t.Row, t.Col })
                .ToList();
            return Json(new { map, tiles });
        }

        var tilesDir = Path.Combine(_env.WebRootPath, "minimap", map);
        if (!Directory.Exists(tilesDir))
            return Json(new { map, tiles = Array.Empty<int[]>() });

        var diskTiles = new List<int[]>();
        foreach (var file in Directory.GetFiles(tilesDir, "map*.png"))
        {
            var name = Path.GetFileNameWithoutExtension(file); // "map27_30"
            var parts = name.Replace("map", "").Split('_');
            if (parts.Length == 2 && int.TryParse(parts[0], out int row) && int.TryParse(parts[1], out int col))
            {
                diskTiles.Add(new[] { row, col });
            }
        }

        return Json(new { map, tiles = diskTiles });
    }

    /// <summary>
    /// GET /WorldMap/Tile?map=Azeroth&row=27&col=30
    /// Serves one minimap tile PNG, decoding it from the client MPQs on
    /// first request (then disk-cached under wwwroot/minimap).
    /// </summary>
    [HttpGet]
    public IActionResult Tile(string map, int row, int col)
    {
        map = SanitizeMapName(map);
        var png = _minimap.GetTilePng(map, row, col);
        if (png == null) return NotFound();

        Response.Headers["Cache-Control"] = "public, max-age=86400";
        return File(png, "image/png");
    }

    /// <summary>
    /// GET /WorldMap/AvailableMaps
    /// Returns list of maps that have minimap tiles.
    /// </summary>
    [HttpGet]
    public IActionResult AvailableMaps()
    {
        if (_minimap.IsAvailable)
        {
            return Json(new
            {
                maps = _minimap.GetAvailableMaps()
                    .Select(m => new { name = m.Name, tileCount = m.TileCount })
                    .ToList()
            });
        }

        var minimapRoot = Path.Combine(_env.WebRootPath, "minimap");
        if (!Directory.Exists(minimapRoot))
            return Json(new { maps = Array.Empty<object>() });

        var maps = new List<object>();
        foreach (var dir in Directory.GetDirectories(minimapRoot).OrderBy(d => d))
        {
            var name = Path.GetFileName(dir);
            var tileCount = Directory.GetFiles(dir, "map*.png").Length;
            if (tileCount > 0)
                maps.Add(new { name, tileCount });
        }

        return Json(new { maps });
    }

    // ===================== HEIGHT LOOKUP =====================

    /// <summary>
    /// GET /WorldMap/GetHeight?map=0&x=...&y=...
    /// Returns terrain Z height from pre-extracted .map files.
    /// </summary>
    [HttpGet]
    public IActionResult GetHeight(int map = 0, float x = 0, float y = 0)
    {
        if (!_heightMap.IsAvailable)
            return Json(new { z = (float?)null, error = "MapsDataPath not configured" });

        var z = _heightMap.GetHeight(map, x, y);
        return Json(new { z, available = true });
    }

    // ===================== GAMEOBJECT SPAWNS =====================

    /// <summary>
    /// GET /WorldMap/Spawns?map=0&minX=-5000&maxX=5000&minY=-5000&maxY=5000
    /// Returns gameobject spawns within a bounding box for overlay markers.
    /// map: 0=Eastern Kingdoms, 1=Kalimdor
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Spawns(int map = 0, float minX = -99999, float maxX = 99999,
                                             float minY = -99999, float maxY = 99999, bool customOnly = false)
    {
        using var conn = _db.Mangos();

        var sql = @"
            SELECT g.guid, g.id AS entry, g.map, g.position_x AS x, g.position_y AS y, g.position_z AS z,
                   g.orientation, gt.name, gt.type
            FROM gameobject g
            JOIN gameobject_template gt ON gt.entry = g.id
                AND gt.patch = (SELECT MAX(patch) FROM gameobject_template gt2 WHERE gt2.entry = g.id)
            WHERE g.map = @Map
              AND g.position_x BETWEEN @MinX AND @MaxX
              AND g.position_y BETWEEN @MinY AND @MaxY";

        if (customOnly)
            sql += " AND g.id >= @CustomStart";

        sql += " ORDER BY g.id LIMIT 5000";

        var spawns = await conn.QueryAsync<dynamic>(sql, new
        {
            Map = map,
            MinX = minX,
            MaxX = maxX,
            MinY = minY,
            MaxY = maxY,
            CustomStart = CUSTOM_RANGE_START
        });

        return Json(new { spawns });
    }

    /// <summary>
    /// DELETE /WorldMap/DeleteSpawn?guid=12345
    /// Removes a gameobject spawn.
    /// </summary>
    [HttpDelete]
    public async Task<IActionResult> DeleteSpawn(int guid)
    {
        using var conn = _db.Mangos();
        var rows = await conn.ExecuteAsync("DELETE FROM gameobject WHERE guid = @Guid", new { Guid = guid });

        return Json(new { success = rows > 0, deleted = rows });
    }

    // ── Helpers ──

    private static string SanitizeMapName(string name)
    {
        // Prevent path traversal
        return Path.GetFileName(name ?? "Azeroth");
    }
}

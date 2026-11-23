using System.Numerics;
using System.Text.Json.Nodes;

namespace MangosSuperUI.Services.WorldPacks;

/// <summary>
/// A graded path (doc kind "path"): a polyline of (x, y, z) world points. Within half the width the ground
/// takes the path's height (linear between the waypoints); beyond it blends back over the falloff
/// (smoothstep). A pass through a ridge, a land bridge across a strait, a road. Applied by the build after
/// seams are stitched, so the result is exact and the same on both sides of every tile border it crosses.
/// Clear (default on): the props standing IN the lane (half the width) are removed - a road has no tree in it
/// (2026-09-27 live: the first walk of greymane-pass stopped at a trunk the grading had left standing).
/// </summary>
/// <remarks>
/// 2026-10-14 road surfaces: <c>grade</c> (default true, so every older doc still grades) turns the height grading off for
/// a road that follows the land; <c>surface {texture, width, softEdge, strength}</c> paints a stock Tileset texture along
/// the polyline with <see cref="TerrainPaint"/> - the rule MSUIClient previews with.
/// 2026-11-15 road looks: <c>surface</c> also takes <c>ragged</c> (yards the edge wanders), <c>patchy</c> (0..1),
/// <c>seed</c> and <c>shoulder {texture, extra, softEdge, strength, patchy}</c> - a second texture laid first, wider.
/// Surfaces paint in path-name order (ordinal), the order the client preview uses.
/// </remarks>
public sealed record GradedPath(string Name, int Map, List<Vector3> Points, float Width, float Falloff, bool Clear = true,
    bool Grade = true, PathSurface? Surface = null)
{
    public static GradedPath Parse(string name, string body)
    {
        var b = JsonNode.Parse(body)!.AsObject();
        var pts = b["points"]!.AsArray().Select(p => new Vector3((float)p![0]!, (float)p[1]!, (float)p[2]!)).ToList();
        PathSurface? surface = null;
        if (b["surface"] is JsonObject s && s["texture"]?.GetValue<string>() is { Length: > 0 } texture)
        {
            PathShoulder? shoulder = null;
            if (s["shoulder"] is JsonObject sh && sh["texture"]?.GetValue<string>() is { Length: > 0 } shoulderTexture &&
                ((float?)sh["extra"] ?? 0f) > 0f)
                shoulder = new PathShoulder(shoulderTexture, (float)sh["extra"]!, MathF.Max(0f, (float?)sh["softEdge"] ?? 2f),
                    Math.Clamp((float?)sh["strength"] ?? 1f, 0f, 1f), Math.Clamp((float?)sh["patchy"] ?? 0f, 0f, 1f));
            surface = new PathSurface(texture, (float?)s["width"] ?? (float)b["width"]!, (float?)s["softEdge"] ?? 1.5f,
                Math.Clamp((float?)s["strength"] ?? 1f, 0f, 1f), MathF.Max(0f, (float?)s["ragged"] ?? 0f),
                Math.Clamp((float?)s["patchy"] ?? 0f, 0f, 1f), (int?)s["seed"] ?? 0, shoulder);
        }
        return new GradedPath(name, (int)b["map"]!, pts, (float)b["width"]!, (float?)b["falloff"] ?? 20f, (bool?)b["clear"] ?? true,
            (bool?)b["grade"] ?? true, surface);
    }

    /// <summary>Tiles the build must touch: the grading reach when graded, the painted reach when surfaced.</summary>
    public IEnumerable<(int col, int row)> TouchedTiles() =>
        (Grade ? Tiles() : Enumerable.Empty<(int, int)>())
            .Concat(Surface is { } s ? TilesWithin(s.Reach) : Enumerable.Empty<(int, int)>())
            .Distinct();

    /// <summary>Paint this path's surface into one built tile - the shoulder first, then the road over it; returns the
    /// chunks changed (0 without a surface). MSUIClient's preview paints the same two looks in the same order.</summary>
    public int PaintSurface(AdtDocument doc)
    {
        if (Surface is not { } s) return 0;
        int changed = 0;
        if (s.ShoulderLook is { } shoulderLook)
            changed += PaintLook(doc, s.Shoulder!.Texture, shoulderLook, null);
        // The road must not evict the shoulder it was just laid on when a full chunk needs a free layer.
        changed += PaintLook(doc, s.Texture, s.Look, s.Shoulder?.Texture);
        return changed;
    }

    private int PaintLook(AdtDocument doc, string texture, TerrainPaint.RoadLook look, string? keep)
    {
        float reach = look.Reach;
        return doc.PaintTexture(texture,
            (cx, cy) => Nearest(new Vector2(cx, cy)).Distance <= reach + TerrainPaint.ChunkSize * 0.75f,
            (x, y) => TerrainPaint.RoadAmountAt(new Vector2(x, y), Nearest(new Vector2(x, y)).Distance, look), keep);
    }

    public float Reach => Width / 2f + Falloff;

    /// <summary>A placement-space prop position stands in the lane (within half the width of the polyline).</summary>
    public bool InLane(Vector3 placement)
    {
        var w = WorldCoords.PlacementToWorld(placement);
        return Nearest(new Vector2(w.X, w.Y)).Distance < Width / 2f;
    }

    /// <summary>Distance in the ground plane to the polyline, and the path's height at the closest point.</summary>
    public (float Distance, float Z) Nearest(Vector2 p)
    {
        float best = float.MaxValue, z = Points[0].Z;
        for (int i = 0; i + 1 < Points.Count; i++)
        {
            var a = new Vector2(Points[i].X, Points[i].Y);
            var ab = new Vector2(Points[i + 1].X, Points[i + 1].Y) - a;
            float len2 = ab.LengthSquared();
            float t = len2 < 1e-6f ? 0f : Math.Clamp(Vector2.Dot(p - a, ab) / len2, 0f, 1f);
            float d = Vector2.Distance(p, a + ab * t);
            if (d < best) { best = d; z = Points[i].Z + (Points[i + 1].Z - Points[i].Z) * t; }
        }
        return (best, z);
    }

    /// <summary>Tiles the path can reach.</summary>
    public IEnumerable<(int col, int row)> Tiles() => TilesWithin(Reach);

    private IEnumerable<(int col, int row)> TilesWithin(float reach)
    {
        float minX = Points.Min(p => p.X) - reach, maxX = Points.Max(p => p.X) + reach;
        float minY = Points.Min(p => p.Y) - reach, maxY = Points.Max(p => p.Y) + reach;
        for (int col = WorldCoords.TileCol(maxY); col <= WorldCoords.TileCol(minY); col++)
            for (int row = WorldCoords.TileRow(maxX); row <= WorldCoords.TileRow(minX); row++)
                yield return (col, row);
    }

    /// <summary>Sculpt deltas (129x129 outer grid) that grade one tile whose current heights are given.</summary>
    public Dictionary<int, float> Deltas(int col, int row, float[] heights)
    {
        var deltas = new Dictionary<int, float>();
        float unit = WorldCoords.Tile / 128f, half = Width / 2f;
        float x0 = (32 - row) * WorldCoords.Tile, y0 = (32 - col) * WorldCoords.Tile;
        for (int gr = 0; gr <= 128; gr++)
            for (int gc = 0; gc <= 128; gc++)
            {
                var (d, z) = Nearest(new Vector2(x0 - gr * unit, y0 - gc * unit));
                if (d >= Reach) continue;
                float t = d <= half ? 0f : (d - half) / Math.Max(Falloff, 0.001f), w = 1f - t * t * (3f - 2f * t);
                float delta = (z - heights[gr * 129 + gc]) * w;
                if (MathF.Abs(delta) > 0.001f) deltas[gr * 129 + gc] = delta;
            }
        return deltas;
    }
}

/// <summary>A road surface: a stock ground texture (Tileset\Zone\Name.blp) painted along a path, with an optional ragged
/// edge, patchiness and a shoulder texture laid under it (MSUIClient TerrainPaintLaw.RoadLook; 2026-11-15).</summary>
public sealed record PathSurface(string Texture, float Width, float SoftEdge, float Strength, float Ragged = 0f, float Patchy = 0f,
    int Seed = 0, PathShoulder? Shoulder = null)
{
    public TerrainPaint.RoadLook Look => new(Width, SoftEdge, Strength, Ragged, Patchy, Seed);

    /// <summary>The shoulder's look: the road's width plus <c>extra</c> on each side, the road's wobble, its own pattern.</summary>
    public TerrainPaint.RoadLook? ShoulderLook => Shoulder is { } sh
        ? new(Width + 2f * sh.Extra, sh.SoftEdge, sh.Strength, Ragged, sh.Patchy, unchecked(Seed + 101))
        : null;

    public float Reach => MathF.Max(Look.Reach, ShoulderLook?.Reach ?? 0f);
}

/// <summary>A second texture (usually dirt) under the road, <c>Extra</c> yards wider on each side.</summary>
public sealed record PathShoulder(string Texture, float Extra, float SoftEdge, float Strength, float Patchy);

using MangosSuperUI.BotLogic.Core;
using Dapper;
using MangosSuperUI.Models;
using MangosSuperUI.Services;

namespace MangosSuperUI.BotLogic.Data;

/// <summary>
/// Zone metadata, NPC positions (vendors, trainers, flight masters),
/// and grind spot data from the mangos DB.
/// All data is cached after first load — zone geometry doesn't change at runtime.
///
/// Session 8 fix: VMaNGOS creature table has no 'zone' column. Vendors and
/// innkeepers are now indexed by map ID, and lookups use map + distance instead
/// of zone. GetNearestVendor searches all vendors on the same map within range.
///
/// 2026-06-22 (vendor_not_found fix): some cached vendors carry the vendor flag and
/// have a 'creature' spawn row, but the WORLD only materializes them while a game
/// event runs (Darkmoon Faire — Flik entry=14860, Professor Thaddeus Paleo entry=14847,
/// both gated by game_event_creature event 4/5). With the faire down, those creatures
/// are NOT in the world, so the C++ SELL handler finds no live creature near the bot
/// and emits SELL_FAIL reason=vendor_not_found. The planner WAITs on SELL_ACK, so that
/// mismatch just burns the 30s deadline — a wasted trip every time the phantom is the
/// nearest vendor. We now LEFT JOIN game_event_creature at load and tag each spawn's
/// EventGated; GetNearestVendor skips event-gated spawns when routing. The data stays
/// cached (not deleted) — only the routing pool excludes them. game_event_creature.event
/// is SIGNED: a POSITIVE event = "spawns only while the event is active" (the phantom
/// case); a NEGATIVE event = "present normally, despawns DURING the event" — those are
/// normally-present and MUST stay routable, so the gate is event > 0 only.
/// </summary>
public class ZoneDataLoader
{
    private readonly ConnectionFactory _db;
    private readonly ILogger<ZoneDataLoader> _logger;

    // Cache: mapId → vendor NPC locations
    private readonly Dictionary<int, List<NpcLocation>> _vendorsByMap = new();
    private ILookup<int, Provision>? _stock;

    // Food and drink by the item's spell category, ammunition by its projectile subclass.
    // Stock is only a routing hint. Live item eligibility, funds and payment
    // stay with the ordinary in-range server vendor interaction.
    internal sealed class Provision
    {
        public int Seller { get; set; }
        public int Need { get; set; }
        public int MinLevel { get; set; }
        public long Price { get; set; }
        public int FoodType { get; set; }
        public int ItemLevel { get; set; }
        public int Entry { get; set; }
    }

    // VMaNGOS schema: food and drink are class 0 subclass 0 here, told apart by spell category
    // 11 (food) and 59 (drink); unlimited stock is maxcount 0; the newest patch row counts.
    internal const string ProvisionSql = @"
        SELECT DISTINCT s.Seller,
            CASE WHEN i.class=2 THEN 16
                 WHEN i.class=6 AND i.subclass=2 THEN 4
                 WHEN i.class=6 AND i.subclass=3 THEN 8
                 WHEN i.spellcategory_1=59 THEN 2 ELSE 1 END AS Need,
            i.required_level AS MinLevel, i.buy_price AS Price, i.food_type AS FoodType, i.item_level AS ItemLevel, i.entry AS Entry
        FROM (
          SELECT v.entry AS Seller, v.item FROM npc_vendor v
          WHERE v.maxcount=0 AND v.condition_id=0
          UNION ALL
          SELECT ct.entry AS Seller, t.item FROM npc_vendor_template t
          JOIN creature_template ct ON ct.vendor_id=t.entry
            AND ct.patch=(SELECT MAX(ct2.patch) FROM creature_template ct2 WHERE ct2.entry=ct.entry)
          WHERE t.maxcount=0 AND t.condition_id=0
        ) s JOIN item_template i ON i.entry=s.item
            AND i.patch=(SELECT MAX(i2.patch) FROM item_template i2 WHERE i2.entry=i.entry)
        WHERE i.buy_price>0 AND i.buy_count>0 AND i.required_reputation_faction=0 AND
          ((i.class=0 AND i.subclass=0 AND i.spellcategory_1 IN (11,59) AND i.buy_count<=5)
           OR (i.class=6 AND i.subclass IN (2,3) AND i.buy_count<=200)
           OR (i.class=2 AND i.subclass NOT IN (14,16,19,20)))";

    // Cache: mapId → innkeeper/flight master locations (town anchors)
    private readonly Dictionary<int, List<NpcLocation>> _townAnchorsByMap = new();

    private bool _loaded = false;

    public ZoneDataLoader(ConnectionFactory db, ILogger<ZoneDataLoader> logger)
    {
        _db = db;
        _logger = logger;
    }

    /// <summary>
    /// Preload zone and NPC data. Called once at startup.
    /// </summary>
    public async Task LoadAsync()
    {
        if (_loaded) return;

        try
        {
            using var conn = _db.Mangos();

            // Load vendor NPC locations (npc_flags & 4 = vendor, UNIT_NPC_FLAG_VENDOR in the Core's
            // UnitDefines.h). Until 2026-12-27 this asked for 128, which is the innkeeper flag of the
            // 1.12 layout. Most shopkeepers carry both, but the trainers and innkeepers who have only
            // 128 refuse every sale (the Core looks for 4), and the few with only 4 were never found.
            // VMaNGOS creature table has: map, position_x/y/z but NO zone column.
            // We index by map and do distance-based lookups.
            //
            // LEFT JOIN game_event_creature (keyed by creature.guid, one row per gated
            // spawn) to learn whether THIS spawn is conditional. gec.event is signed:
            //   > 0  → spawns only while that event is active (Darkmoon vendors when the
            //          faire is DOWN are not in the world → phantom). Tag EventGated.
            //   < 0  → present normally, despawns DURING the event → still routable.
            //   NULL → no gate → routable.
            // We carry the raw event value through as event_gate and derive EventGated below.
            var vendors = (await conn.QueryAsync<NpcLocationRow>(@"
                SELECT c.guid, c.map, c.position_x, c.position_y, c.position_z,
                       c.movement_type, c.wander_distance AS spawn_distance,
                       ct.entry AS npc_entry, ct.name AS npc_name, ct.npc_flags,
                       COALESCE(ft.hostile_mask, 0) AS hostile_mask,
                       gec.event AS event_gate
                FROM creature c
                INNER JOIN creature_template ct ON c.id = ct.entry
                LEFT JOIN faction_template ft ON ft.id = ct.faction
                  AND ft.build = (SELECT MAX(ft2.build) FROM faction_template ft2 WHERE ft2.id = ft.id)
                LEFT JOIN game_event_creature gec ON gec.guid = c.guid
                WHERE ct.npc_flags & 4 = 4
                  AND ct.patch = (SELECT MAX(patch) FROM creature_template ct2 WHERE ct2.entry = ct.entry)")).ToList();

            // The Core prefers a spawn-specific patrol over the template path (WaypointManager.GetDefaultPath).
            // Load both in bulk for waypoint vendors only.
            var patrols = vendors.Where(v => v.movement_type == 2).ToList();
            var bySpawn = (await conn.QueryAsync<(int Id, float X, float Y, float Z)>(@"
                SELECT id, position_x, position_y, position_z FROM creature_movement
                WHERE id IN @ids ORDER BY id, point", new { ids = patrols.Select(v => v.guid).Distinct().ToArray() }))
                .ToLookup(p => p.Id, p => new Vec3(p.X, p.Y, p.Z));
            var byEntry = (await conn.QueryAsync<(int Id, float X, float Y, float Z)>(@"
                SELECT entry, position_x, position_y, position_z FROM creature_movement_template
                WHERE path_id = 0 AND entry IN @ids ORDER BY entry, point",
                new { ids = patrols.Select(v => v.npc_entry).Distinct().ToArray() }))
                .ToLookup(p => p.Id, p => new Vec3(p.X, p.Y, p.Z));

            int vendorCount = 0;
            int vendorGated = 0;
            foreach (var v in vendors)
            {
                if (!_vendorsByMap.ContainsKey(v.map))
                    _vendorsByMap[v.map] = new List<NpcLocation>();

                // Positive event id = spawn-only-when-active → phantom while the event is down.
                bool gated = v.event_gate.HasValue && v.event_gate.Value > 0;
                if (gated) vendorGated++;

                var stop = new Vec3(v.position_x, v.position_y, v.position_z);
                float radius = v.movement_type == 1 ? v.spawn_distance : 0;
                bool roaming = v.movement_type != 0 && (v.movement_type != 1 || radius > 5);
                if (v.movement_type == 2)
                {
                    var path = bySpawn.Contains(v.guid) ? bySpawn[v.guid] : byEntry[v.npc_entry];
                    if (VendorStop(path.ToArray()) is { } anchor)
                    {
                        (stop, radius) = anchor;
                        roaming = false;
                    }
                }
                _vendorsByMap[v.map].Add(new NpcLocation
                {
                    MapId = v.map,
                    ZoneId = 0, // not available from creature table
                    X = stop.X,
                    Y = stop.Y,
                    Z = stop.Z,
                    ServiceRadius = radius,
                    NpcEntry = v.npc_entry,
                    HostileMask = v.hostile_mask,
                    NpcName = v.npc_name,
                    // VMaNGOS / 1.12-client npc_flags layout: REPAIR (armorer) = 0x4000 (16384).
                    // 0x1000 (4096) is AUCTIONEER in vanilla — the "repair = 4096" value is the
                    // TBC/WotLK convention and is WRONG here. Using 4096 tagged auctioneers as
                    // repair-capable and EVERY real armorer as CanRepair=false, so no bot ever
                    // repaired fleet-wide (durability latched <30 and looped the vendor errand).
                    CanRepair = (v.npc_flags & 0x4000) != 0, // UNIT_NPC_FLAG_REPAIR (16384)
                    // Event-gated spawn (positive game_event_creature.event) — cached for
                    // visibility but excluded from GetNearestVendor routing (phantom while
                    // the event is down). See the class note + the 2026-06-22 vendor fix.
                    Roaming = roaming,
                    EventGated = gated
                });
                vendorCount++;
            }

            // A neutral shopkeeper in the middle of the other side's soldiers is no shop for us.
            try
            {
                var soldiers = (await conn.QueryAsync<(int Map, float X, float Y, float Z, int Mask)>(@"
                    SELECT c.map, c.position_x, c.position_y, c.position_z, ft.hostile_mask
                    FROM creature c
                    JOIN creature_template ct ON ct.entry = c.id
                      AND ct.patch = (SELECT MAX(ct2.patch) FROM creature_template ct2 WHERE ct2.entry = ct.entry)
                    JOIN faction_template ft ON ft.id = ct.faction
                      AND ft.build = (SELECT MAX(ft2.build) FROM faction_template ft2 WHERE ft2.id = ft.id)
                    WHERE c.map IN (0, 1) AND (ft.hostile_mask & 7) IN (2, 4)"))
                    .Select(c => (c.Map, At: new Vec3(c.X, c.Y, c.Z), c.Mask))
                    .Where(c => (c.Mask & 7) is 2 or 4).ToLookup(c => c.Map, c => (c.At, c.Mask));
                var shut = new List<string>();
                foreach (var (map, shops) in _vendorsByMap)
                    foreach (var shop in shops)
                    {
                        int mask = HeldBy(shop.HostileMask, new Vec3(shop.X, shop.Y, shop.Z), soldiers[map]);
                        if (mask == shop.HostileMask) continue;
                        shop.HostileMask = mask;
                        shut.Add($"{shop.NpcName} ({shop.NpcEntry}) mask={mask & 7}");
                    }
                _logger.LogInformation("ZoneDataLoader: {N} neutral shops stand among one side's soldiers: {Shops}", shut.Count, string.Join(", ", shut));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Soldiers around shops unavailable, only the shopkeeper's own side counts");
            }

            // Load innkeepers (npc_flags & 65536 = innkeeper) as town anchors.
            // Same event-gate join: a faire/event innkeeper would be a phantom town anchor.
            var innkeepers = await conn.QueryAsync<NpcLocationRow>(@"
                SELECT c.map, c.position_x, c.position_y, c.position_z,
                       ct.entry AS npc_entry, ct.name AS npc_name, ct.npc_flags,
                       gec.event AS event_gate
                FROM creature c
                INNER JOIN creature_template ct ON c.id = ct.entry
                LEFT JOIN game_event_creature gec ON gec.guid = c.guid
                WHERE ct.npc_flags & 65536 = 65536
                  AND ct.patch = (SELECT MAX(patch) FROM creature_template ct2 WHERE ct2.entry = ct.entry)");

            int innkeeperCount = 0;
            foreach (var i in innkeepers)
            {
                bool gated = i.event_gate.HasValue && i.event_gate.Value > 0;

                if (!_townAnchorsByMap.ContainsKey(i.map))
                    _townAnchorsByMap[i.map] = new List<NpcLocation>();

                _townAnchorsByMap[i.map].Add(new NpcLocation
                {
                    MapId = i.map,
                    ZoneId = 0,
                    X = i.position_x,
                    Y = i.position_y,
                    Z = i.position_z,
                    NpcEntry = i.npc_entry,
                    NpcName = i.npc_name,
                    EventGated = gated
                });
                innkeeperCount++;
            }

            try
            {
                _stock = (await conn.QueryAsync<Provision>(ProvisionSql)).ToLookup(p => p.Seller);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Provision stock unavailable, keeping normal vendor routing");
            }
            _loaded = true;
            _logger.LogInformation(
                "ZoneDataLoader: cached {VCount} vendors ({VGated} event-gated, skipped when routing) across {VMaps} maps, {ICount} innkeepers across {IMaps} maps",
                vendorCount, vendorGated, _vendorsByMap.Count, innkeeperCount, _townAnchorsByMap.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ZoneDataLoader: failed to load NPC data");
        }
    }

    // At normal run speed this leaves about a minute of the existing
    // four-minute travel budget for path detours and interruptions.
    private const float LocalStock = 400, GroupStock = 650, WaterFallback = 1250, CombinedFallback = 1650;

    internal static (int Coverage, int Grade) SupplyRank(BotContext m, IEnumerable<Provision> stock,
        float distance, float range = LocalStock)
    {
        if (distance > range || m.FreeSlots < 1 || m.SupplyNeed == 0 && m.WeaponWish == 0) return default;
        int fills = 0, ammo = 0, water = 0, food = 0;
        foreach (var p in stock)
        {
            // A better weapon the Core has chosen and priced (Dec 28, 2026).
            if (p.Need == 16) { if (p.Entry == m.WeaponWish && p.Price <= m.Copper) fills |= 16; continue; }
            // Food for the companion: what it eats, and not too poor for its level (the server's own rule).
            if (p.Need == 1 && (m.SupplyNeed & 32) != 0 && p.FoodType > 0 && (m.PetDiet >> (p.FoodType - 1) & 1) != 0 &&
                p.ItemLevel + 14 >= m.Level && p.MinLevel <= m.Level && p.Price > 0 && p.Price * 3 <= m.Copper) fills |= 32;
            // Same limits as the Core's own purchase. A compatible ammunition
            // bundle can use half the purse, food and water one third.
            if (p.Price <= 0 || p.Price > m.Copper / ((p.Need & 12) != 0 ? 2 : 3) || p.MinLevel > m.Level ||
                (p.Need & m.SupplyNeed) == 0) continue;
            // Whoever can pay for proper food or drink is not served by a starter
            // counter, and the Core still reports them short after it.
            if (p.Need is 1 or 2 && m.Copper >= 17000 && p.MinLevel < m.Level - 15) continue;
            // Keep cheap water available locally. A long detour needs a
            // drink within roughly two vendor tiers of the drinker's level.
            if (p.Need == 2 && distance > LocalStock && p.MinLevel < m.Level - 15) continue;
            fills |= p.Need;
            if (p.Need == 2) water = Math.Max(water,p.MinLevel);
            if (p.Need == 1 && distance <= 150) food = Math.Max(food,p.MinLevel);
            if ((p.Need & 12) != 0) ammo = Math.Max(ammo,p.MinLevel);
        }
        // Prefer ammunition and water. Food alone warrants only a short detour.
        int coverage = ((fills & 60) != 0 ? 4 : 0) + ((fills & 2) != 0 ? 2 : 0) +
            ((fills & 1) != 0 && distance <= 150 ? 1 : 0);
        return (coverage, ammo + water + food);
    }

    internal static (int Coverage, int Grade) GroupSupplyRank(List<BotContext> members,
        IEnumerable<Provision> stock, float distance, bool includeEmergency = true)
    {
        if (distance > CombinedFallback) return default;
        int coverage=0, grade=0, drinks=0, depleted=0, combinedBuyers=0;
        bool ammunition=false;
        foreach (var member in members)
        {
            // Rank useful local supplies before emergency water. Otherwise two
            // empty purses can send a whole party to a starter drink seller
            // even when a nearby supplier has affordable level-appropriate water.
            var eligible = includeEmergency || distance > LocalStock ? stock :
                stock.Where(p => p.Need != 2 || p.MinLevel >= member.Level - 15);
            var rank=SupplyRank(member,eligible,distance,CombinedFallback);
            if ((rank.Coverage & 2) != 0)
            {
                ++drinks;
            }
            bool low=(rank.Coverage & 2)!=0 && member.ManaPct<=.25f;
            bool ammo=(rank.Coverage & 4)!=0;
            if (low) ++depleted;
            if (ammo) ammunition=true;
            if (low || ammo) ++combinedBuyers;
            coverage+=rank.Coverage;
            grade+=rank.Grade;
        }
        // A remote supplier is worth the trip only for a real group
        // shortage. Count members able to buy water, never ammo points.
        // A combined stop can serve a depleted water pair and a distinct
        // ammunition buyer whose purse cannot also cover useful drinks.
        // Require actual affordable stock for a majority at the same shop.
        bool combined = depleted>=2 && ammunition && combinedBuyers>=3 && combinedBuyers*2>members.Count;
        // A hunter's ammunition is the weapon itself: one empty quiver is a party
        // shortage, and the stop fills it with several stacks.
        // Most of the party has run out of food or drink altogether: that is the
        // moment to go shopping, whatever mix of the two each one is missing.
        int bare = members.Count(m => m.FreeSlots > 0 && stock.Any(p => (p.Need & 3 & m.SupplyNeed) != 0 &&
            p.Price > 0 && p.Price <= m.Copper / 3 && p.MinLevel <= m.Level && p.MinLevel >= m.Level - 15));
        // Warriors and rogues never drink. Two of three who do are most of them (2026-12-26).
        int dry = members.Count(m => m.Identity?.ClassId is 1 or 4);
        bool thirsty = dry > 0 && drinks >= 2 && drinks*2 > members.Count - dry;
        bool restock = distance <= WaterFallback && (thirsty || bare >= 3 && bare*2 > members.Count);
        if (distance>GroupStock && !combined && !ammunition && !restock &&
            (distance>WaterFallback || drinks<3 || drinks*2<=members.Count)) return default;
        // Beyond the local search, require affordable compatible ammunition
        // or water for at least two members. Food scores only within 150 yd.
        if (restock) coverage = Math.Max(coverage, 4);
        return distance > LocalStock && coverage < 4 ? default : (coverage,grade);
    }

    internal NpcLocation? SupplyVendor(BotContext anchor, List<BotContext> members, Func<NpcLocation,bool> safe)
    {
        if (_stock == null || !_vendorsByMap.TryGetValue(anchor.MapId, out var vendors)) return null;
        int mask = members.Aggregate(0, (value,m) => value | BotIdentity.PlayerGroupMask(m.Identity?.Race));
        return vendors.Where(v => !v.EventGated && !v.Roaming && v.ServiceRadius == 0 &&
                (v.HostileMask & mask) == 0 && _stock.Contains(v.NpcEntry))
            .Select(v => (v, distance: anchor.Pos.Dist3D(new Vec3(v.X,v.Y,v.Z))))
            .Where(c => c.distance <= CombinedFallback)
            .Select(c => {
                var (coverage,grade)=GroupSupplyRank(members,_stock[c.v.NpcEntry],c.distance);
                var useful = c.distance <= LocalStock && coverage > 0
                    ? GroupSupplyRank(members,_stock[c.v.NpcEntry],c.distance,includeEmergency:false).Coverage
                    : coverage;
                return (c.v, c.distance, coverage, grade, useful);
            })
            .Where(c => c.coverage > 0)
            .OrderBy(c => c.distance > GroupStock)
            .ThenBy(c => c.distance > GroupStock ? c.distance : 0)
            .ThenByDescending(c => c.useful)
            .ThenByDescending(c => c.coverage)
            .ThenBy(c => c.distance > LocalStock).ThenByDescending(c => c.grade).ThenBy(c => c.distance)
            .ThenBy(c => c.v.NpcEntry).ThenBy(c => c.v.X).ThenBy(c => c.v.Y)
            .Select(c => c.v).FirstOrDefault(safe);
    }

    // What this one lacks, may use and can pay for. The limits are those of the Core's own purchase: half the
    // purse for ammunition, a third for food and drink; provisions far below its level hardly help.
    internal static int Buys(BotContext m, IEnumerable<Provision> stock)
    {
        int needs = 0;
        if (m.FreeSlots < 1) return 0;   // cb:fold pure stock filter, every caller probes the outcome
        foreach (var p in stock)
            if ((p.Need & m.SupplyNeed & 15) != 0 && p.Price > 0 && p.Price <= m.Copper / ((p.Need & 12) != 0 ? 2 : 3) &&
                p.MinLevel <= m.Level && (p.Need is not (1 or 2) || p.MinLevel >= m.Level - 15)) needs |= p.Need;
            else if (p.Need == 16 && m.WeaponWish != 0 && p.Entry == m.WeaponWish && p.Price <= m.Copper) needs |= 16;
        return needs;
    }
    internal bool Sells(int npcEntry, BotContext m) => _stock != null && Buys(m, _stock[npcEntry]) != 0;

    /// <summary>The merchant a character without a party goes to when its own supplies run low (2026-12-27): near, and
    /// a little farther for one who has more of what is missing.</summary>
    internal const float OwnSupplyTrip = 1200, WorthPerNeed = 250;
    internal List<Vec4> ShopsAround(Vec4 at, float yards) => !_vendorsByMap.TryGetValue(at.Map, out var all) ? new()
        : all.Where(v => { float d = DistSq(v.X, v.Y, at.X, at.Y); return d > 1f && d <= yards * yards; }).Select(v => new Vec4(v.X, v.Y, v.Z, v.MapId)).ToList();
    internal NpcLocation? OwnSupplyVendor(BotContext m, IReadOnlyCollection<Vec4>? closed = null)
    {
        if (_stock == null || !_vendorsByMap.TryGetValue(m.MapId, out var vendors)) return null;   // cb:fold no data yet, the caller probes the missing merchant
        int mask = BotIdentity.PlayerGroupMask(m.Identity?.Race);
        return vendors.Where(v => !v.EventGated && !v.Roaming && v.ServiceRadius == 0 && (v.HostileMask & mask) == 0 &&
                (closed == null || closed.All(c => c.Map != v.MapId || new Vec3(v.X, v.Y, v.Z).Dist3D(c.Pos) > 30)))
            .Select(v => (v, cost: MathF.Sqrt(ShopCostSq(DistSq(v.X, v.Y, m.Pos.X, m.Pos.Y), v.Z - m.Pos.Z)), needs: Buys(m, _stock[v.NpcEntry])))
            .Where(c => c.needs != 0 && c.cost <= OwnSupplyTrip && ZoneSafetyMap.SameLandmass(m.MapId, m.Pos.X, m.Pos.Y, m.MapId, c.v.X, c.v.Y))
            .OrderBy(c => c.cost - WorthPerNeed * System.Numerics.BitOperations.PopCount((uint)c.needs)).ThenBy(c => c.v.NpcEntry)
            .Select(c => c.v).FirstOrDefault();
    }

    // Three or more soldiers hostile to one side only, around a shopkeeper hostile to neither
    // (measured 2026-12-24: a prisoner who sells and repairs inside the other side's camp, seven elite guards at 60 yards).
    internal const float SoldierReach = 60;
    internal static int HeldBy(int mask, Vec3 shop, IEnumerable<(Vec3 At, int Mask)> soldiers)
    {
        if ((mask & 7) != 0) return mask;
        int alliance = 0, horde = 0;
        foreach (var s in soldiers)
        {
            if (s.At.Dist3D(shop) > SoldierReach) continue;
            if ((s.Mask & 7) == 2) alliance++;
            else if ((s.Mask & 7) == 4) horde++;
        }
        // Both sides' people share a neutral town: nobody holds it.
        return alliance >= 3 && horde == 0 ? mask | 2 : horde >= 3 && alliance == 0 ? mask | 4 : mask;
    }

    internal static float ShopCostSq(float distSq, float rise)
    {
        float d = MathF.Sqrt(distSq) + MathF.Max(0f, MathF.Abs(rise) - 20f) * 4f;
        return d * d;
    }

    /// <summary>
    /// Get the nearest vendor to a position on the same map, within a level-appropriate
    /// distance cap. Prefers repair-capable vendors when one is available within 1.5x
    /// the distance of the absolute nearest vendor — this way bots get their gear
    /// repaired as part of normal vendoring without traveling much further.
    ///
    /// When <paramref name="requireRepair"/> is true the lookup is HARD-FILTERED to
    /// repair-capable vendors only (the 1.5x convenience preference is bypassed) and
    /// returns null if none are in range. Used by the durability errand: below a
    /// durability floor a sell-only vendor is useless, so a soft 1.5x preference (which
    /// loses whenever the bot is standing next to a closer food vendor) is not enough —
    /// the bot must be sent to an armorer or not vendor at all. Repair NPCs that are
    /// cached carry the vendor flag too, so selling greys still works at the chosen one.
    ///
    /// Session 26 fix: previously returned ANY vendor on same map with no distance cap.
    /// Session 32: repair vendor preference added.
    /// 2026-06-20: requireRepair hard-filter added (the 1.5x window never reached the
    /// armorer when a food vendor was closer; durability latched and looped the errand).
    /// 2026-06-22: event-gated spawns excluded from routing (Darkmoon phantoms — Flik /
    /// Thaddeus — that emit SELL_FAIL vendor_not_found and burn the 30s SELL_ACK deadline).
    /// </summary>
    public NpcLocation? GetNearestVendor(int zoneId, int mapId, float x, float y, int botLevel, bool requireRepair, int playerGroups, Vec4? avoid = null,
        IReadOnlyCollection<Vec4>? avoidAlso = null, float? fromZ = null)
    {
        // A shop far above or below is a longer walk than the map shows, if there is one at all.
        float Cost(NpcLocation v) => fromZ is float z ? ShopCostSq(DistSq(v.X, v.Y, x, y), v.Z - z) : DistSq(v.X, v.Y, x, y);
        if (!_vendorsByMap.TryGetValue(mapId, out var allVendors) || allVendors.Count == 0)
        {
            _logger.LogWarning("[VENDOR] lookup z={Zone} map={Map} lvl={Lvl} → NULL: no vendors loaded on this map", zoneId, mapId, botLevel);
            return null;
        }

        // Event-gated spawns are cached for visibility but the world only materializes them
        // while their game event runs. Routing to one that isn't spawned wastes the trip and
        // eats a 30s SELL_ACK deadline on vendor_not_found. Drop them from the routing pool —
        // the faire camp is no loss against the ~490 always-on vendors.
        var vendors = allVendors.Where(v => !v.EventGated && !v.Roaming && (v.HostileMask & playerGroups) == 0 &&
            (avoid is not { } blocked || mapId != blocked.Map ||
             new Vec3(v.X,v.Y,v.Z).Dist3D(blocked.Pos) > 30) &&
            (avoidAlso == null || avoidAlso.All(r => r.Map != mapId || new Vec3(v.X,v.Y,v.Z).Dist3D(r.Pos) > 30))).ToList();
        if (vendors.Count == 0)
        {
            _logger.LogWarning("[VENDOR] lookup z={Zone} map={Map} lvl={Lvl} → NULL: {Total} vendors on map but all filtered out",
                zoneId, mapId, botLevel, allVendors.Count);
            return null;
        }

        float maxDist = ZoneSafetyMap.GetMaxTravelDistance(botLevel, zoneId);
        float maxDistSq = maxDist * maxDist;

        // Absolute closest on the map regardless of cap — so a cap-driven null can SAY how far
        // the nearest vendor actually was vs the cap that rejected it (the candidate-1 tell).
        NpcLocation? closest = null;
        float closestDistSq = float.MaxValue;
        foreach (var v in vendors)
        {
            if (!ZoneSafetyMap.SameLandmass(mapId, x, y, mapId, v.X, v.Y)) continue;
            float dsq = DistSq(v.X, v.Y, x, y);
            if (dsq < closestDistSq) { closestDistSq = dsq; closest = v; }
        }

        var inRange = vendors
            .Where(v => DistSq(v.X, v.Y, x, y) <= maxDistSq && ZoneSafetyMap.SameLandmass(mapId, x, y, mapId, v.X, v.Y))
            .OrderBy(Cost)
            .ToList();

        if (inRange.Count == 0)
        {
            _logger.LogWarning(
                "[VENDOR] lookup z={Zone} map={Map} lvl={Lvl} cap={Cap:F0}yd mapVendors={N} → NULL: nothing in range; CLOSEST {Name} (entry={Entry}) @ {Dist:F0}yd > cap",
                zoneId, mapId, botLevel, maxDist, vendors.Count,
                closest?.NpcName ?? "?", closest?.NpcEntry ?? 0,
                closest != null ? MathF.Sqrt(closestDistSq) : -1f);
            return null;
        }

        // Durability-forced repair: a sell-only vendor can't fix cratered gear, so when the
        // caller demands repair we ignore the convenience preference entirely and hard-filter
        // to repair-capable vendors. inRange is already nearest-first, so the first CanRepair
        // is the nearest armorer; if there is none in range we return null (the errand gives up
        // and re-tries later rather than looping a vendor that can never repair).
        if (requireRepair)
        {
            var nearestRepairOnly = inRange.FirstOrDefault(v => v.CanRepair);
            if (nearestRepairOnly == null)
            {
                _logger.LogWarning(
                    "[VENDOR] lookup z={Zone} map={Map} lvl={Lvl} cap={Cap:F0}yd mapVendors={N} inRange={R} requireRepair → NULL: no repair-capable vendor in range",
                    zoneId, mapId, botLevel, maxDist, vendors.Count, inRange.Count);
                return null;
            }
            _logger.LogInformation(
                "[VENDOR] lookup z={Zone} map={Map} lvl={Lvl} cap={Cap:F0}yd mapVendors={N} inRange={R} requireRepair → {Name} (entry={Entry}) @ {Dist:F0}yd repair=Y",
                zoneId, mapId, botLevel, maxDist, vendors.Count, inRange.Count,
                nearestRepairOnly.NpcName, nearestRepairOnly.NpcEntry,
                MathF.Sqrt(DistSq(nearestRepairOnly.X, nearestRepairOnly.Y, x, y)));
            return nearestRepairOnly;
        }

        var nearest = inRange[0];
        float nearestDistSq = Cost(nearest);

        // If nearest can already repair, perfect
        if (nearest.CanRepair)
        {
            _logger.LogInformation(
                "[VENDOR] lookup z={Zone} map={Map} lvl={Lvl} cap={Cap:F0}yd mapVendors={N} inRange={R} → {Name} (entry={Entry}) @ {Dist:F0}yd repair=Y",
                zoneId, mapId, botLevel, maxDist, vendors.Count, inRange.Count,
                nearest.NpcName, nearest.NpcEntry, MathF.Sqrt(nearestDistSq));
            return nearest;
        }

        // Look for a repair vendor within 1.5x the distance of the nearest vendor.
        // A bot shouldn't walk 3x as far just for repair, but a small detour is worth it.
        float repairThresholdSq = nearestDistSq * 2.25f; // 1.5x distance → 2.25x squared
        var nearestRepair = inRange.FirstOrDefault(v => v.CanRepair && Cost(v) <= repairThresholdSq);
        var chosen = nearestRepair ?? nearest;

        _logger.LogInformation(
            "[VENDOR] lookup z={Zone} map={Map} lvl={Lvl} cap={Cap:F0}yd mapVendors={N} inRange={R} → {Name} (entry={Entry}) @ {Dist:F0}yd repair={Rep}",
            zoneId, mapId, botLevel, maxDist, vendors.Count, inRange.Count,
            chosen.NpcName, chosen.NpcEntry, MathF.Sqrt(DistSq(chosen.X, chosen.Y, x, y)), chosen.CanRepair ? "Y" : "N");
        return chosen;
    }

    /// <summary>The nearest inn with somebody beside it who deals with us: a town where a beaten party is safe.</summary>
    public Vec4? NearestTown(int mapId, float x, float y, int playerGroups)
    {
        if (!_townAnchorsByMap.TryGetValue(mapId, out var inns) || !_vendorsByMap.TryGetValue(mapId, out var shops)) return null;
        var town = inns.Where(i => !i.EventGated && ZoneSafetyMap.SameLandmass(mapId, x, y, mapId, i.X, i.Y)
                && shops.Any(v => !v.EventGated && !v.Roaming && (v.HostileMask & playerGroups) == 0 && DistSq(v.X, v.Y, i.X, i.Y) < 40f * 40f))
            .OrderBy(i => DistSq(i.X, i.Y, x, y)).FirstOrDefault();
        return town == null ? null : new Vec4(town.X, town.Y, town.Z, mapId);
    }

    /// <summary>
    /// Is the bot near a town? (Within 150 yards of an innkeeper on same map.)
    /// Event-gated innkeepers (phantom town anchors) are excluded.
    /// </summary>
    public bool IsNearTown(int zoneId, int mapId, float x, float y)
    {
        if (!_townAnchorsByMap.TryGetValue(mapId, out var anchors))
            return false;

        float nearRange = 150f * 150f; // 150 yards squared
        return anchors.Any(a => !a.EventGated && DistSq(a.X, a.Y, x, y) < nearRange);
    }

    /// <summary>
    /// Get a random interesting point near the bot's current position.
    /// Uses vendor/innkeeper locations on the same map as POIs.
    /// Falls back to all map POIs if mapId has entries.
    /// Event-gated spawns are excluded (a phantom POI sends the bot nowhere useful).
    /// </summary>
    public NpcLocation? GetRandomPointOfInterest(int zoneId, int mapId = -1)
    {
        var candidates = new List<NpcLocation>();

        if (mapId >= 0)
        {
            // Prefer same-map POIs
            if (_vendorsByMap.TryGetValue(mapId, out var vendors))
                candidates.AddRange(vendors.Where(v => !v.EventGated));
            if (_townAnchorsByMap.TryGetValue(mapId, out var anchors))
                candidates.AddRange(anchors.Where(a => !a.EventGated));
        }

        // Fallback: try all maps (original behavior for callers without mapId)
        if (candidates.Count == 0)
        {
            foreach (var list in _vendorsByMap.Values)
                candidates.AddRange(list.Where(v => !v.EventGated));
            foreach (var list in _townAnchorsByMap.Values)
                candidates.AddRange(list.Where(a => !a.EventGated));
        }

        if (candidates.Count == 0) return null;

        return candidates[Core.WeightedRoller.RangeInt(0, candidates.Count - 1)];
    }

    private static float DistSq(float x1, float y1, float x2, float y2)
    {
        float dx = x1 - x2, dy = y1 - y2;
        return dx * dx + dy * dy;
    }

    // Pick a point the NPC actually walks on. A geometric centroid can be
    // inside a wall. Reserve at least 5 yd of the core's 15 yd search for
    // the bot's arrival error. Unknown and long paths stay unroutable.
    internal static (Vec3 Stop, float Radius)? VendorStop(Vec3[] path)
    {
        (Vec3 Stop, float Radius)? best = null;
        foreach (var candidate in path)
        {
            float radius = 0;
            foreach (var point in path)
            {
                radius = MathF.Max(radius, candidate.Dist3D(point));
                if (radius > 10) break;
            }
            if (radius <= 10 && (best == null || radius < best.Value.Radius))
                best = (candidate, radius);
        }
        return best;
    }
}

// Internal row DTO for Dapper
internal class NpcLocationRow
{
    public int guid { get; set; }
    public int map { get; set; }
    public float position_x { get; set; }
    public float position_y { get; set; }
    public float position_z { get; set; }
    public int npc_entry { get; set; }
    public string npc_name { get; set; } = "";
    public int hostile_mask { get; set; }
    public int npc_flags { get; set; }
    public int movement_type { get; set; }
    public float spawn_distance { get; set; }
    // game_event_creature.event for this spawn's guid (NULL = no gate). Signed:
    // > 0 = spawn-only-when-active (phantom while down); < 0 = despawn-during-event.
    public int? event_gate { get; set; }
}

public class NpcLocation
{
    public int MapId { get; set; }
    public int ZoneId { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public int NpcEntry { get; set; }
    public string NpcName { get; set; } = "";
    public int HostileMask { get; set; }
    public bool CanRepair { get; set; }
    // True when this spawn only exists while a game event runs (positive
    // game_event_creature.event). Cached but excluded from routing so the bot is
    // never sent to a creature the world hasn't materialized (the vendor_not_found
    // phantom — Darkmoon Flik/Thaddeus while the faire is down).
    public bool EventGated { get; set; }
    public float ServiceRadius { get; set; }
    public bool Roaming { get; set; }
}

public class ZoneInfo
{
    public int ZoneId { get; set; }
    public string Name { get; set; } = "";
    public int MapId { get; set; }
    public int MinLevel { get; set; }
    public int MaxLevel { get; set; }
}
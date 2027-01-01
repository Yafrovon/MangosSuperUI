namespace MangosSuperUI.BotLogic.Data;

// =============================================================================
// Quest Graph Data Models
// Used by QuestGraphLoader to hold the in-memory quest dependency graph.
// All data loaded once at startup from the mangos DB — no per-bot queries.
// =============================================================================

/// <summary>
/// A single quest node in the dependency graph. Populated from quest_template
/// with resolved giver/turnin NPC positions and objective grind coordinates.
/// </summary>
public class QuestNode
{
    // ── Identity ──
    public int QuestId { get; set; }
    public string Title { get; set; } = "";
    public int QuestLevel { get; set; }
    public int MinLevel { get; set; }
    public int ZoneId { get; set; }          // ZoneOrSort — negative = class/race sort

    // ── Gates ──
    public int RaceMask { get; set; }        // 0 = any race
    public int ClassMask { get; set; }       // 0 = any class
    /// <summary>Hands out a lost thing once more while another quest runs ("Fire Sapta"). Torhoof asked for it 37 times with the thing in the bags
    /// (Dec 28, 2026, 20:32, FAULTS 164).</summary>
    public bool OnlyAReplacement => (SpecialFlags & 1) != 0 && PrevQuestId < 0 && Objectives.Length == 0 && ItemObjectives.Length == 0;
    /// <summary>May be done again and again and brings neither experience nor a thing, a blessing at best. Party H ran for six of them (blood shards for Mangletooth, 889 and 5042 to 5046) for 50
    /// minutes and had 1,000 experience in 40 (main world, Dec 31, 2026, 16:45 to 17:35, FAULTS 347).</summary>
    public bool BringsNothing => RewXP <= 0 && (SpecialFlags & 1) != 0 && !MakesTheClass && RewItemId1 + RewItemId2 + RewItemId3 + RewItemId4 + RewChoiceItemId1 + RewChoiceItemId2 == 0;
    public bool TeachesSpell { get; set; }
    /// <summary>What makes a class whole: a demon, a stance, a form. Never too easy: a warlock of 13 had no demon at all, the quest for the first one was
    /// level 4 (Ravaris, Dec 28, 2026, FAULTS 154).</summary>
    public bool MakesTheClass => ClassMask != 0 && (TeachesSpell || MinLevel >= 10 && !GearOnly);
    /// <summary>All that a class quest and what follows from it bring in the end is something to wear, or nothing: too easy one day, like any other quest. Party A was sent back three thousand yards
    /// to Ironforge for "Mage-tastic Gizmonitor", an orb of level 10 for a mage of 23 (main world, Dec 30, 2026, 21:23, FAULTS 316).</summary>
    public bool GearOnly { get; set; }
    public int QuestFlags { get; set; }
    public int SpecialFlags { get; set; }
    /// <summary>Seconds until the quest fails, 0 = no hurry.</summary>
    public int LimitSeconds { get; set; }

    // ── Chain edges ──
    public int PrevQuestId { get; set; }     // >0: must complete first. <0: must NOT have completed
    public int NextQuestId { get; set; }
    public int NextQuestInChain { get; set; }
    public int ExclusiveGroup { get; set; }  // nonzero: only one quest from this group
    public int BreadcrumbForQuestId { get; set; }

    // ── Objectives (up to 4 kill/interact + 4 item slots) ──
    public QuestObjective[] Objectives { get; set; } = Array.Empty<QuestObjective>();
    public QuestItemReq[] ItemObjectives { get; set; } = Array.Empty<QuestItemReq>();

    // ── Source item (given on accept) ──
    public int SrcItemId { get; set; }

    // ── Rewards ──
    public int RewXP { get; set; }
    /// <summary>What handing it in brings at this level: all of it up to five levels above the quest, then a fifth less with each level, a tenth in the end.</summary>
    public float XpAt(int level) => QuestLevel <= 0 || level <= QuestLevel + 5 ? RewXP : RewXP * Math.Max(0.1f, 1f - 0.2f * (level - QuestLevel - 5));
    public int RewMoney { get; set; }        // copper; negative = required money

    // Session 33: Reward item IDs (for frustration-abandon evaluation)
    public int RewChoiceItemId1 { get; set; }
    public int RewChoiceItemId2 { get; set; }
    public int RewChoiceItemId3 { get; set; }
    public int RewChoiceItemId4 { get; set; }
    public int RewChoiceItemId5 { get; set; }
    public int RewChoiceItemId6 { get; set; }
    public int RewItemId1 { get; set; }
    public int RewItemId2 { get; set; }
    public int RewItemId3 { get; set; }
    public int RewItemId4 { get; set; }

    // ── Resolved world data (populated by loader from DB joins) ──
    public QuestNpcLocation? Giver { get; set; }
    public QuestNpcLocation? TurnIn { get; set; }
    /// <summary>All places where the giver and the ender stand; the loader keeps the pair that stands closest together.</summary>
    public List<QuestNpcLocation> GiverSpawns { get; } = new();
    /// <summary>The same quest from somebody else: "Veteran Uzzek" is given by the trainers of Bloodhoof, Razor Hill and Orgrimmar. Only the first in the
    /// database counted, and no orc ever heard of the warriors' quest (Dec 28, 2026, FAULTS 111).</summary>
    public List<QuestNpcLocation> OtherGivers { get; } = new();
    private Dictionary<QuestNpcLocation, QuestNode>? _from;

    /// <summary>This quest as the nearest of its givers has it. Always the same object for the same giver. <paramref name="us"/>: who we are, as in
    /// QuestNpcLocation.HostileMask; an enemy is asked only when there is nobody else (the class quests of 10 and 20 have givers on both sides, FAULTS 199).</summary>
    public QuestNode GivenNear((int Map, float X, float Y)? at, int us = 0)
    {
        if (OtherGivers.Count == 0 || at is not { } here || Giver == null) return this;
        double Far(QuestNpcLocation g, (int Map, float X, float Y) h) =>
            (g.HostileMask & us) != 0 ? double.MaxValue : g.Map != h.Map ? 1e12 : Math.Pow(g.X - h.X, 2) + Math.Pow(g.Y - h.Y, 2);
        var best = OtherGivers.MinBy(g => Far(g, here))!;
        if (Far(best, here) >= Far(Giver, here)) return this;
        lock (OtherGivers)
        {
            _from ??= new();
            if (_from.TryGetValue(best, out var known)) return known;
            var node = (QuestNode)MemberwiseClone();
            node.Giver = best;
            return _from[best] = node;
        }
    }
    public List<QuestNpcLocation> TurnInSpawns { get; } = new();

    // ── Helpers ──
    public bool HasKillObjectives => Objectives.Length > 0;
    public bool HasItemObjectives => ItemObjectives.Length > 0;
    public bool HasObjectives => HasKillObjectives || HasItemObjectives;

    /// <summary>The server finishes this quest only when something happens (a place is reached, a thing is used, a scene is played), not when
    /// a count is full. SpecialFlags 2; places of exploration set it on the server as well.</summary>
    public bool NeedsEvent => (SpecialFlags & 2) != 0 || Deeds.Any(d => d.ItemId == 0);
    /// <summary>What we know how to do for such a quest (QuestGraphLoader.LoadDeedsAsync). Empty = we do not know (escorts, scenes).</summary>
    public List<QuestDeed> Deeds { get; } = new();
    /// <summary>Nothing to do but talk and carry. Until Dec 28, 2026 the Core finished every quest without a count at once, also those that
    /// ask for a mine to be explored; a character that lives by a player's rules has to do it (FAULTS 61).</summary>
    public bool TalkOnly(bool normalRules) => !HasObjectives && !(normalRules && NeedsEvent);
    public bool CanBeDone(bool normalRules) => !normalRules || (!NeedsEvent || Deeds.Count > 0) && !Hurries && !Escort;
    /// <summary>Who gives it walks off as soon as it is taken (command 60 in its start script), and it fails when we do not keep beside him; nobody can do that yet. "The Defias Brotherhood"
    /// (155) names a place on top of it, so it was taken for a walk: eight times, failed eight times, and party A flew back to Westfall for it (Dec 30, 2026, 09:32, FAULTS 281).</summary>
    public bool Escort { get; set; }
    /// <summary>We gather several quests and do them in the order of the way, nobody runs for one of them. A mug of hot brew with 367 yards to go and
    /// five minutes of time went cold in the bags of a whole party, which then walked ten minutes back for the same mug (FAULTS 106).</summary>
    public bool Hurries => LimitSeconds is > 0 and < 1800;
    /// <summary>Level of the strongest elite this quest cannot do without, 0 = none.</summary>
    public int EliteLevel => Math.Max(Objectives.Select(o => o.EliteLevel).DefaultIfEmpty(0).Max(),
        ItemObjectives.Select(i => i.BestDropSource is { Elite: true } s ? s.LevelMax : 0).DefaultIfEmpty(0).Max());
    /// <summary>One alone is no match for an elite until six levels above it (Weigh in SuiNormalWalk.inl). Vagash (elite, 11) beat a warrior and a
    /// mage of 11 and 12 eleven times out of eleven, and a rogue of 14 twice, with half his health left (Dec 28, 2026; FAULTS 116, 133).</summary>
    public bool TooMuchAlone(int level, bool alone, bool normalRules) => normalRules && alone && (EliteLevel > 0 && level < EliteLevel + 6 || AmongElites > 0 && level < AmongElites + 10);
    /// <summary>Level of the elites among whom the things of this quest lie, 0 = none: two or more within 30 yards of at least half the places. That is what lies before a
    /// dungeon. One by one they are for somebody six levels above them, there they come in twos and fours: "Serpentbloom" before the Wailing Caverns cost Haldguard
    /// (23) and Valgrim (20) six deaths in half an hour (main world, Dec 29, 2026, 21:58 to 22:23, FAULTS 257).</summary>
    public int AmongElites => ItemObjectives.Where(i => i.OnlyInObjects).Select(i => i.AmongElites).DefaultIfEmpty(0).Max();
    internal static int ElitesAround(IEnumerable<(int Map, float X, float Y, float Z)> places, IReadOnlyDictionary<(int, int, int), List<(float X, float Y, float Z, int Level)>> elites)
    {
        var found = new List<int>(); int all = 0;
        foreach (var p in places)
        {
            all++;
            var near = new List<int>(); var c = EliteCell(p.Map, p.X, p.Y);
            for (int i = -1; i <= 1; i++)
                for (int j = -1; j <= 1; j++)
                    if (elites.TryGetValue((c.Item1, c.Item2 + i, c.Item3 + j), out var here))
                        near.AddRange(here.Where(e => (e.X - p.X) * (e.X - p.X) + (e.Y - p.Y) * (e.Y - p.Y) <= 900f && MathF.Abs(e.Z - p.Z) <= 15f).Select(e => e.Level));
            if (near.Count >= 2) found.Add(near.Max());
        }
        found.Sort();
        return all > 0 && found.Count * 2 >= all ? found[found.Count / 2] : 0;
    }
    internal static (int, int, int) EliteCell(int map, float x, float y) => (map, (int)MathF.Floor(x / 30f), (int)MathF.Floor(y / 30f));
    /// <summary>What the giver hands out is carried, not looted: no creature drops it, and 678 deliveries were never taken (FAULTS 60).</summary>
    public static bool HandedOut(int itemId, int count, int srcItemId, int srcCount)
        => itemId > 0 && itemId == srcItemId && count <= Math.Max(1, srcCount);

    public bool HasCastObjectives => Objectives.Any(o => o.IsCastObjective);
    public bool IsAvailableToRace(int raceBit) => RaceMask == 0 || (RaceMask & raceBit) != 0;
    public bool IsAvailableToClass(int classBit) => ClassMask == 0 || (ClassMask & classBit) != 0;

    /// <summary>
    /// Session 33: True if quest gives item rewards (choice or fixed).
    /// Quests with item rewards are considered "valuable" — bots won't abandon them
    /// even after repeated failures. They'll keep deferring and retrying.
    /// </summary>
    public bool HasItemReward =>
        RewChoiceItemId1 != 0 || RewChoiceItemId2 != 0 || RewChoiceItemId3 != 0 ||
        RewChoiceItemId4 != 0 || RewChoiceItemId5 != 0 || RewChoiceItemId6 != 0 ||
        RewItemId1 != 0 || RewItemId2 != 0 || RewItemId3 != 0 || RewItemId4 != 0;

    /// <summary>
    /// Session 33: True if quest is part of a chain (has prerequisites or leads to
    /// follow-up quests). Chain quests are never abandoned — they unlock future content.
    /// </summary>
    public bool IsPartOfChain =>
        PrevQuestId > 0 || NextQuestInChain > 0 || NextQuestId > 0 || ExclusiveGroup != 0;

    /// <summary>
    /// Runtime-built prerequisite list mirroring VMaNGOS prevQuests.
    /// Populated from PrevQuestId (direct) + reverse NextQuestId edges.
    /// Positive = must be rewarded. Negative = must be active (in progress).
    /// If ANY positive entry is rewarded, the check passes (one-from-all).
    /// </summary>
    public List<int> PrevQuests { get; set; } = new();

    /// <summary>
    /// Runtime-built PREV-CHAIN list mirroring VMaNGOS Quest::prevChainQuests
    /// (ObjectMgr.cpp: for each quest with NextQuestInChain=X, push its own id into X's
    /// prevChainQuests). This is a SEPARATE list from PrevQuests and a SEPARATE gate: it
    /// mirrors Player::SatisfyQuestPrevChain, which requires EVERY entry to be REWARDED
    /// (a strict AND across all predecessors), NOT the one-from-all OR that PrevQuests uses.
    /// Kept apart precisely so a branching chain resolves like the server instead of passing
    /// on any single rewarded predecessor. Empty for the vast majority of quests.
    ///
    /// Why it exists (2026-07-03): the 5623 "In Favor of the Light" -> 5624 "Garments of the
    /// Light" priest chain links ONLY via NextQuestInChain (PrevQuestId=0, NextQuestId=0), so
    /// with only PrevQuests built, 5624 had NO prereq and read as available before 5623 was
    /// turned in. The god bot stamped the accept, the server refused requirements_not_met, and
    /// the union accept gate livelocked the whole group (guid 6, ~1/s for 5h).
    /// </summary>
    public List<int> PrevChainQuests { get; set; } = new();
}

/// <summary>
/// A kill or interact objective (ReqCreatureOrGOId slots 1-4).
/// Positive CreatureOrGOId = creature entry, negative = gameobject entry.
/// </summary>
public class QuestObjective
{
    public int Slot { get; set; }            // 1-4
    public int CreatureOrGOId { get; set; }  // positive = creature, negative = gameobject
    public int Count { get; set; }
    public string? TargetName { get; set; }

    // Cast objective (quest_template ReqSpellCast). When non-zero, this objective is credited by
    // CASTING this spell on the target creature (CreatureOrGOId, positive) — the priest heal-an-NPC
    // class quests and the like — NOT by killing it. Populated by QuestGraphLoader.LoadCastSpellsAsync.
    // 0 = a normal kill/interact objective.
    public int RequiredSpellId { get; set; }

    // Resolved from creature spawn data (avg position of all spawns)
    public float GrindX { get; set; }
    public float GrindY { get; set; }
    public float GrindZ { get; set; }
    public int GrindMap { get; set; }
    public float GrindRadius { get; set; }   // derived from spawn spread, clamped [20, 80]

    /// <summary>
    /// Individual spawn positions within the grind cluster. Used by SendGrindTask
    /// to fan out bots — each bot picks a deterministic spawn as its personal grind
    /// center instead of all bots converging on the centroid.
    /// Session 31: Spawn Fan-Out.
    /// </summary>
    public List<(float X, float Y, float Z)> SpawnPositions { get; set; } = new();

    /// <summary>
    /// Fix 5 (2026-07-04): the target creature is FRIENDLY to the quest's eligible side, so a
    /// bot can never land the kill the objective encodes — real credit is a scripted spellcast /
    /// event (e.g. 5624 "Garments of the Light": ReqCreatureOrGOId=12423 John Turner, an
    /// Alliance-friendly civilian). Flagged by QuestGraphLoader.FlagFriendlyKillTargetsAsync from
    /// creature_template.faction -> faction_template friend/hostile masks vs the quest's RaceMask
    /// side. The planner treats a quest with any such objective as UNWORKABLE: BuildBatch skips it
    /// (unworkable-obj), IsPickable refuses it, WorkableInLog ignores the slot — so it can never
    /// become the eternal active pick (the 2026-07-04 group-A immortal-WAIT trigger).
    /// </summary>
    public bool TargetFriendly { get; set; }
    /// <summary>Its level if the target is an elite, otherwise 0.</summary>
    public int EliteLevel { get; set; }

    public bool IsCreature => CreatureOrGOId > 0;
    public bool IsGameObject => CreatureOrGOId < 0;
    public int CreatureEntry => Math.Max(0, CreatureOrGOId);
    public int GameObjectEntry => CreatureOrGOId < 0 ? Math.Abs(CreatureOrGOId) : 0;

    /// <summary>A "cast spell S on creature C" objective (positive creature + a required spell),
    /// driven by the QUEST_CAST bridge command rather than a grind. Friendliness is irrelevant here
    /// (you may be HEALING a friendly), so these must never be treated as unkillable-friendly kill
    /// targets.</summary>
    public bool IsCastObjective => CreatureOrGOId > 0 && RequiredSpellId != 0;

    /// <summary>A plain kill objective: a creature target with no required spell.</summary>
    public bool IsKillObjective => CreatureOrGOId > 0 && RequiredSpellId == 0;
}

/// <summary>
/// One thing to do for a quest besides killing and fetching: walk to a place (ItemId 0), or use what the giver handed out on a creature.
/// Built from the world's own tables, never from a list of quests.
/// </summary>
public sealed class QuestDeed
{
    public int ItemId { get; init; }
    public int CreatureEntry { get; init; }
    /// <summary>An object to be opened at that place, 0 = none (chests, crates, piles of books; FAULTS 154).</summary>
    public int ObjectEntry { get; init; }
    /// <summary>The thing calls that creature at this place, and then it has to be beaten ("The Binding", FAULTS 156).</summary>
    public bool Calls { get; init; }
    /// <summary>That creature is talked to, not beaten; the Core does it for whoever stands beside it (FAULTS 238).</summary>
    public bool Talks { get; init; }
    public int Map { get; init; }
    public List<(float X, float Y, float Z)> Places { get; init; } = new();
}

/// <summary>
/// An item-gather objective (ReqItemId slots 1-4).
/// </summary>
public class QuestItemReq
{
    public int Slot { get; set; }            // 1-4
    public int ItemId { get; set; }
    public int Count { get; set; }
    public string? ItemName { get; set; }

    // Which creatures drop this item (from creature_loot_template)
    public List<ItemDropSource> DropSources { get; set; } = new();

    // Which game objects provide this item (from gameobject_loot_template)
    public List<GameObjectDropSource> GoSources { get; set; } = new();

    /// <summary>More kills than this for one's own share, and the creature is no source of the thing. "Search for Incendicite" wants ore out of veins; the stalkers of that cave carry it at 0.27 %, 2,200
    /// kills for six pieces. Party A went there nine times in two days, 190 minutes for two pieces, and ten of the thirty carried the quest (main world, Dec 29 to 31, 2026, FAULTS 326). In the
    /// whole world 12 quests ask for more than a thousand, five for 327 to 410, all others for less than 300. A chance of 0 is a share of a group, not none.</summary>
    internal const int KillsAtMost = 300;
    internal bool WorthKilling(ItemDropSource d) => d.DropChance == 0 || Count * 100f <= KillsAtMost * Math.Abs(d.DropChance);

    /// <summary>Best creature to grind for this item (highest drop chance with spawns).</summary>
    public ItemDropSource? BestDropSource => DropSources
        .Where(d => d.SpawnCount > 0 && WorthKilling(d))
        .OrderByDescending(d => Math.Abs(d.DropChance) * (d.Elite ? 0.3f : 1f))
        .ThenByDescending(d => d.SpawnCount)
        .FirstOrDefault();

    /// <summary>
    /// Other creature entries TIED with BestDropSource on drop chance for this item (2026-06-30:
    /// the wolf-meat fix). BestDropSource's selection (highest drop chance among same-map
    /// creatures) has no distance tiebreak — when two+ creatures tie on chance, picking ONE
    /// makes its siblings invisible everywhere downstream (the C++ approach scan, the grind
    /// target picker, kill-credit), even when they're standing in the SAME field as the chosen
    /// one. Computed once by QuestGraphLoader alongside BestDropSource (LoadItemDropSourcesAsync)
    /// from creatures that tied on chance AND have a spawn on the giver's map. Capped to 3
    /// (mirrors AiBotTaskData::MAX_ALT_ENTRIES on the C++ side). Empty for every item where one
    /// creature clearly wins, and ALWAYS empty for kill objectives (QuestObjective) — a kill
    /// quest names one specific creature and the server only credits that exact entry, so this
    /// is deliberately item-drop-only.
    /// </summary>
    public List<int> AltDropEntries { get; set; } = new();

    /// <summary>No creature carries it, but it lies in something that can be opened.</summary>
    public bool OnlyInObjects => BestDropSource == null && GoSources.Any(g => g.SpawnCount > 0);
    public int AmongElites { get; set; }

    /// <summary>Best game object to interact with for this item (most spawns).</summary>
    public GameObjectDropSource? BestGoSource => GoSources
        .Where(g => g.SpawnCount > 0)
        .OrderByDescending(g => g.SpawnCount)
        .FirstOrDefault();
}

/// <summary>
/// A game object (chest, barrel, herb, etc.) that provides a quest-required item.
/// </summary>
public class GameObjectDropSource
{
    public int GoEntry { get; set; }
    public string? GoName { get; set; }
    public int SpawnCount { get; set; }

    // Interaction center resolved from gameobject spawn positions
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public int Map { get; set; }
    public float Radius { get; set; }

    /// <summary>Individual spawn positions for walk-to-each interaction pattern.</summary>
    public List<(float X, float Y, float Z)> SpawnPositions { get; set; } = new();
}

/// <summary>
/// A creature that drops a quest-required item.
/// </summary>
public class ItemDropSource
{
    public int CreatureEntry { get; set; }
    public string? CreatureName { get; set; }
    public float DropChance { get; set; }    // ChanceOrQuestChance (negative = quest-only drop)
    public int SpawnCount { get; set; }
    public int LevelMax { get; set; }
    public bool Elite { get; set; }

    /// <summary>Drop chance, less for one far above the quest: the quest for boar meat (level 6) sent everybody to the level 11
    /// boars, which give a little more of it than those of level 5 beside them (Dec 28, 2026).</summary>
    internal float Worth(int questLevel) => Math.Abs(DropChance) * (questLevel > 0 && LevelMax > questLevel + 2 ? 0.4f : 1f) * (Elite ? 0.3f : 1f);

    // Grind center resolved from creature spawn positions
    public float GrindX { get; set; }
    public float GrindY { get; set; }
    public float GrindZ { get; set; }
    public int GrindMap { get; set; }
    public float GrindRadius { get; set; }

    /// <summary>Individual spawn positions within the grind cluster (Session 31: Spawn Fan-Out).</summary>
    public List<(float X, float Y, float Z)> SpawnPositions { get; set; } = new();
}

/// <summary>
/// A resolved NPC world location (for quest givers and turn-in NPCs).
/// </summary>
public class QuestNpcLocation
{
    /// <summary>To which players this one is an enemy (1 all, 2 Alliance, 4 Horde). The quest itself does not say: those of Westfall are open to all races
    /// in the data, and the undead of Tirisfal counted them as work for themselves (Dec 29, 2026, FAULTS 199).</summary>
    public int HostileMask { get; set; }
    public int NpcEntry { get; set; }
    public string Name { get; set; } = "";
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public int Map { get; set; }
}
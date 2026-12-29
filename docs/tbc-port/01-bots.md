# MSUI-TBC port — Workstream 01: Bots end-to-end

Planning inventory, 2026-12-11. Research only; nothing was changed on the box or in code.
Tags: **[M]** measured this session (ssh/grep/wc/git on the box, grep in this repo) · **[A]** assumed
(from general knowledge of the cores or inferred; verify before relying on it).

Working assumptions (owner answers pending): MSUI-TBC = hard fork of this web app, converted in place to
TBC-only (no `IEmulatorProfile` seam); MSUI-TBC-Core = fork of `cmangos/mangos-tbc` (stock checkout
`~/cmangos/source`, `4f2ce18`, 2026-06-22); no client port yet.

## 1. Summary

1. The bot stack is **two halves joined by a core-agnostic wire**: C++ `AiBotAI` (33.7K LOC [M]) talks plain
   non-blocking TCP + hand-rolled JSON to C# on `127.0.0.1:3444` [M]. The transport and envelope port untouched.
2. `AiBotAI` **derives from VMaNGOS `CombatBotBaseAI`** and uses its `m_spells.<class>.p<Spell>` table 813 times,
   `PlayerBotEntry` 18 times [M]. None of `PlayerBotMgr` / `PlayerBotAI` / `CombatBotBaseAI` exists in CMaNGOS [M].
3. **Recommendation: option (a)** — raw-port the VMaNGOS bot base (≈7.3K LOC: `PlayerBotAI`, `PlayerBotMgr`,
   `CombatBotBaseAI`; drop BattleBot/PartyBot) into MSUI-TBC-Core and port SuiBots on top, behind a thin
   `SuiCoreCompat.h` shim. CMaNGOS already has socketless-session and `Player::UpdateAI` hook *sites* (under
   `ENABLE_PLAYERBOTS`, 30 files [M]) that mark exactly where our hooks go.
4. True fork point of `~/vmangos`: **`20389e730` (2026-04-03, upstream "Use new ClientPackets in PlayerBots
   code")**, 95 fork commits (91 Yafrovon, 4 Nun Ya), no later upstream merges [M]. The earlier "14 commits" figure
   only counted commits after a merged PR.
5. Fork delta vs base: **74 new files / 62.2K LOC in `SuperUiContent`**, plus **101 stock files touched** [M]
   (two of them, `Unit.cpp` and `Chat.cpp`, are whole-file churn — almost certainly line endings).
6. Spell knowledge is mostly **name-resolved, not id-coded** (5 numeric spell-id literals in cast/aura calls in
   all of SuiBots [M]) — TBC ranks come free once `PopulateSpellData` is ported; TBC-new spells need authoring.
7. Raid tactics are heavily **vanilla-content-coupled**: 560 MC/BWL/Onyxia references in 9 SuiBots files,
   273 in `AiBotAICombat.cpp`, 181 in `SuiTacticScope.h` [M]. They are dead weight on TBC, not blockers.
8. C# side (≈50K LOC incl. views [M]) is mostly engine; the coupling is in data: `patch`/`build` predicates
   (271 hits / 20 files), race/home tables, zone tables, talent/loadout services [M].
9. Everything through "bots level 1–60 in old-world on the TBC core, driven by the brain" is verifiable
   **without a client** (bridge STATE/EVENT, DB, RA). Visual acceptance needs a 2.4.3 client.
10. Biggest unknowns: effort of the API shim on combat/threat/aura code (CMaNGOS diverged far from the shared
    MaNGOS ancestor), and how much of SuiWorld (17.4K LOC of it is `#include`d by SuiBots) must come along.

## 2. Inventory

### 2.1 C++ — `~/vmangos/src/game/SuperUiContent/SuiBots` (30 files, 33,743 LOC) [M]

| File | LOC | Role | Leans on (VMaNGOS) | Port class |
|---|---:|---|---|---|
| `AiBotAIMain.h` | 1338 | `class AiBotAI : public CombatBotBaseAI`; task data, nav boundary, combat directive structs; `BRIDGE_HOST/PORT` defines | CombatBotBaseAI, PlayerBotEntry | shim |
| `AiBotAIMain.cpp` | 4462 | Lifecycle, `UpdateAI` phase stagger, state machine, session/login hooks, death/corpse | PlayerBotMgr, Player, Group, Map, CharacterDatabase | shim + rework login |
| `AiBotAIBridge.cpp` | 4586 | TCP transport, JSON extract helpers, HELLO/STATE/EVENT senders, 30 inbound `Handle*` command handlers [M] | sockets, Player, Quest, Item, Channel, typed ClientPackets | transport unchanged; handlers = shim + packet rewrite |
| `AiBotAICombat.cpp` | 9776 | Target selection, pull/retreat, stalemate, per-class combat, raid encounter tactics (273 raid refs) | m_spells, Spell, SpellAuraHolder, ThreatManager, grid visitors, PathFinder | shim (bulk) + strip vanilla raid blocks |
| `AiBotAISpecCombat.cpp` | 4289 | Spec-aware rotations, forms, role duties | m_spells, FORM_*, POWER_*, talents | shim + TBC authoring |
| `AiBotAIMovement.cpp` | 1931 | MOVE_TO execution, navmesh validation, remesh step, sidestep | MotionMaster, PathInfo, MMapFactory, dtNavMeshQuery, MoveSplineInit | rework (PathFinder/MotionMaster API differ) |
| `AiBotAILoot.cpp` | 920 | Looting, stat weights, auto-equip | Loot, Item, Bag, `AutoStoreLoot` (absent in CMaNGOS) | rework loot calls; stat weights need TBC stats |
| `AiBotAIGrind.cpp` | 690 | Autonomous grind loop | grid visitors, Creature | shim |
| `AiBotAIRaidPlan.cpp` | 326 | LOAD_RAID_PLAN handling | RaidPlanLaw | unchanged |
| `RaidPlanLaw.{h,cpp}` | 421 | Raid plan parser/doctrine structs | none (pure) | unchanged |
| `SuiTacticScope.h` | 449 | Scopes tactics to raid/boss/pack (181 raid refs) | map/creature ids | vanilla data → TBC table |
| `AiBotDoctrine*.{h,cpp}` (7) | 3,083 | `IEngagementDoctrine` + Solo/Team/Directed/Encounter/PlayerParty | Group, Unit, SuiPossess/SuiCompanion | shim; PlayerParty has MC/Ony specifics |
| `AiBotTalents.{h,cpp}` | 754 | Talent plan apply/reset, spec tab | sTalentStore, TalentEntry, Player::LearnTalent | mechanical (TBC talent DBC, 5-rank layout same; trees differ) |
| `AiBotCircuit.{h,cpp}` | 368 | Circuit probe macros → CIRCUIT_SITE/BATCH | Player guid only | unchanged |
| `AiBotAITeamPlay.{h,cpp}` | 49 | Focus-fire resolver entry | Group | shim |
| `Movement/AiBotMovementGenerators.*` | 92 | `AiBotSmoothedPointMovementGenerator : PointMovementGenerator<Player>` | MotionMaster internals | rework |
| `Movement/AiBotPathSmoothing.*` | 292 | Corner smoothing on `PointsArray` | G3D Vector3 only | unchanged |
| `AiBotAI.h` | 17 | umbrella include | — | unchanged |

SuiBots also `#include`s SuiWorld headers [M]: `SuiAutopilot` (11,786 LOC), `SuiCommanderRaid` (3,634),
`SuiPossess` (3,368), `SuiRaidTelemetry` (1,361), `SuiCompanion` (746), `SuiHero` (605), `SuiRaidPlaybook` (474),
`SuiRaidPrepare` (465), `SuiKarting` (98). These belong to the SuiWorld/CRPG/RTS workstream; the bot port needs
either those modules or stub headers first (see WP-B4).

### 2.2 C++ — stock VMaNGOS bot base (`src/game/PlayerBots`, 17,042 LOC) [M]

| File | LOC | Needed by AiBotAI? | Fork edits (base..HEAD) |
|---|---:|---|---|
| `CombatBotBaseAI.{h,cpp}` | 4470 | **Yes** — base class; `PopulateSpellData`, `m_spells` union, heal/buff/dispel selection, `DoCastSpell`, `CanTryToCastSpell`, gear/talent premades, totems, trinkets | +558/−84, +23/−2 |
| `PlayerBotAI.{h,cpp}` | 517 | **Yes** — `PlayerBotAI : PlayerAI`; `OnSessionLoaded`, `OnPacketReceived`, `SpawnNewPlayer`, delayed teleport | +53/−7 |
| `PlayerBotMgr.{h,cpp}` | 2418 | **Yes (subset)** — `PlayerBotEntry`, socketless `WorldSession(account, nullptr, …)` + `SetBot`, `AddBot`, `AddCompanion`, login/logout, `.bot addai` | +225/−5, +37/−3 |
| `PartyBotAI.*`, `BattleBotAI.*`, `BattleBotWaypoints.*` | 9,227 | No (unless SuiWorld uses them) [A] | 0 |

### 2.3 C++ — stock-file hooks (101 files touched since `20389e730`) [M]

Files with SuperUI markers, by hit count (bot **and** possess/CRPG/RTS hooks are interleaved; the split per hook
is not yet done — WP-B1):

| Area | Files (marker count) |
|---|---|
| Handlers | NPCHandler 75, ItemHandler 74, TradeHandler 42, MailHandler 41, PetHandler 36, QuestHandler 31, LootHandler 28, SpellHandler 27, AuctionHouseHandler 27, TaxiHandler 22, GroupHandler 19, MiscHandler 18, BattleGroundHandler 16, SkillHandler 12, CombatHandler 11, MovementHandler 7, CharacterHandler 6, LFGHandler 5, DuelHandler 4, GuildHandler 3, ChatHandler 3 |
| Session/protocol | WorldSession.h 44, Opcodes.cpp 25, WorldSession.cpp 5, Opcodes_1_12_1.h 4 (+86 lines), `Server/Packets/SuiControl.h` (559), `SuiPortalPackets.h` (77), `SuiRts.h` (44) |
| Entities | Player.cpp 29 (+489/−112), Unit.cpp 25, Creature 6, SpellCaster 6, Object 4, Totem 3, Pet 2, GameObject 2, DynamicObject 2, TemporarySummon 2, Corpse 1 |
| Spells | Spell.cpp 15 (+104), SpellEffects 11 (+81), SpellDefines 1 |
| World/maps/movement | World.cpp 14, Map.cpp 6, GridNotifiersImpl 4, MapPersistentStateMgr 2, MotionMaster.h 2, TargetedMovementGenerator (+31/−4), WaypointManager (+40), PathFinder.cpp (+7), Transport 2, ObjectAccessor 2 |
| Group/chat/commands | Group.cpp 8, Chat.cpp 9, Chat.h 6, `Commands/SpecCommands.cpp` (775 new), `RaidQaCheckpoint.cpp` (943 new), `RaidQaCommands.cpp` (258 new), CreatureCommands (+77), ServerCommands 2 |
| Misc | HonorMgr (+20), ObjectGuid (+19), ObjectMgr (+24), DBCStores (+14), `shared/Database/DBCStore.h` (+52), AuctionHouseMgr 3, BattleGround 3, QuestDef 1, ScriptLoader 2, `instance_blackwing_lair.cpp` 2 |
| Config/data | `mangosd.conf.dist.in` (+48), `sui-raid-route/playbook/supply.json.dist` (1,178 lines), `sql/superui/*` (3 files), `sql/migrations` (2), `characters.sql` (playerbot +8 cols, see `docs/DB_DIVERGENCE.md`) |

Housekeeping found in the fork tree (not ported): `Map.cpp.previs`, `PathFinder.cpp.bak-slopefix`,
`TargetedMovementGenerator.cpp.prebotclip`, `PlayerBotAI.cpp.pretpfix`, `UpdateData.cpp.bak-msui-20260812`,
committed `build-cxx20/` logs [M].

### 2.4 C# — this repo (bot stack ≈ 50K LOC incl. views) [M]

| Piece | LOC | What | Class |
|---|---:|---|---|
| `Services/BotBridgeService.cs` | 3128 | TCP listener :3444, envelope, per-bot connection, command send | **unchanged** except 14 `patch` predicate hits → mechanical |
| `Hubs/BotBridgeHub.cs` | 186 | SignalR fan-out | unchanged |
| `Services/BotBrainService.cs`, `BotStateUpdateBuffer`, `BotLogBuffer`, `BrainLoopMetrics`, `BotDiagnosticsService` | 2,532 | Brain host loop, buffers, metrics | unchanged |
| `Services/BotSpawnService.cs` | 457 | Batch `.bot addai <cls> <race> <name>` over RA | mechanical (race/class list; needs the command ported, WP-B3) |
| `BotLogic/Brain` (6) | 4581 | BotBrain, GroupCoordinator, BotExecutor, Supervisor, FleetReport | engine unchanged; `BotBrain.cs` home-town/starter-zone tables (lines ~545, ~1087) vanilla-coupled; 13+5 `patch` hits |
| `BotLogic/Core` (12) | 4059 | BotContext, BotIdentity, GroupManager, GroupPlan, BridgeContracts, Objective… | `BridgeContracts` unchanged; `BotIdentity.cs:596-660` `RacialStart`/`HomeFor`/`FactionForRace`, `WowRace` enum (`:732`) vanilla-coupled → add Draenei (11) / Blood Elf (10), level bands 61–70 |
| `BotLogic/Core/Chat` (23) | 5609 | LLM chat engine, personas, voices, budget | unchanged; `ZoneNames.cs` (EK/Kalimdor only) + `chat_era_pack`/`SwearTables`/`VoiceTables` flavor → TBC authoring (optional) |
| `BotLogic/Data` (9) | 3689 | QuestGraphLoader, ZoneSafetyMap, ZoneDataLoader, CreatureSpawnLoader, SpellProgressionLoader, BotBrainDbInit | **mechanical-heavy**: raw SQL on `creature_template.level_max/type`, `creature`, `quest_template`, `faction_template` (DBC-only on TBC — see CMANGOS_PORT.md §1.2), `game_event_creature`; `patch` predicates; `ZoneSafetyMap.cs:317-341` hand-authored per-team safe hubs (EK/Kalimdor) → TBC authoring; `:522` `build = 4222` |
| `BotLogic/Planners` (7) | 5411 | QuestPlanner (2586; 59 `patch` hits), Maintenance, HubErrand, Grind, Training, GoalSelector, TeleportAssist | engine unchanged; SQL mechanical; quest semantics need TBC checks (flying-required quests, Outland map 530, daily quests) |
| `BotLogic/Tracking` (6) | 3588 | CircuitTrace, timeline, fall recorder, state tracker | unchanged |
| `Services/SuperUiBots/BotCombatLoadoutQueueService.cs` + `BotCombatLoadoutService.cs` | 2322 | Talent/gear loadout queue, `APPLY_COMBAT_LOADOUT` | mechanical (111 `patch` hits) + **vanilla-content**: talent trees, 51-point budget → 61, TBC trees |
| `Services/SuperUiBots/BotTalentVisibilityService.cs`, `BotSpellbookVisibilityService.cs` | 1487 | Talent/spell visibility from DBC + `character_spell` | mechanical on DBC layout (2.4.3 Talent/Spell.dbc) — depends on the DBC workstream |
| `Services/SuperUiBots/RotationService.cs`, `RaidPlanService.cs` | 1136 | Rotation and raid-plan documents → `LOAD_ROTATION` / `LOAD_RAID_PLAN` | engine unchanged; documents are vanilla content. `Rotations/` and `RaidPlans/` are **empty in the repo** [M] — content lives at runtime on the box (location not verified) |
| `Controllers/Bots*.cs` (5) | 2369 | Fleet/Map/Delete/Fusion endpoints; 24 `patch` hits | mechanical |
| `Controllers/RotationController`, `RaidPlanController`, `ChatSettingsController`, `CircuitTraceController` | 1209 | CRUD/hosts | unchanged |
| `Services/CircuitTraceSourceService.cs` | 706 | Reads C++ source for circuit sites (via SourceMap) | mechanical (source root path) |
| Views `Bots/*` (4), `BotChat/*` (2), `CircuitTrace/Index` | 7302 | UI | unchanged except race/class pickers, level sliders (cap 60→70), bot map (needs Outland map 530 tiles) |
| `wwwroot/js/bots.js`, `botmap.js`, `circuittrace.js`, `raid-weapon-review.js` | n/m | UI | botmap: continent set vanilla-coupled |

App-owned tables used by the bot stack (admin DB) [M]: `bot_combat_loadout_queue`, `bot_persona`,
`bot_personality`, `bot_settings`, `bot_groups`, `chat_*` (voice, settings, relationship, preset, log,
inference_profile, era_pack). Core tables: `characters.playerbot` (+8 fork cols), `characters`,
`character_spell`, `character_queststatus`, `character_inventory`, `item_instance`, `realmd.account`.
Note `tbccharacters` already contains a stock `playerbot_saved_data` table (deprecated in-tree bot) [M]; our
`playerbot` table does not exist there.

## 3. VMaNGOS → CMaNGOS-TBC API mapping

Counts = occurrences in SuiBots [M]. "CM" column verified by grep in `~/cmangos/source/src/game` [M] unless [A].

| Concern | VMaNGOS (as used) | Uses | CMaNGOS-TBC equivalent | Gap |
|---|---|---:|---|---|
| Bot base class | `CombatBotBaseAI : PlayerBotAI : PlayerAI` | 15 | **absent**; `AI/PlayerAI/PlayerAI.h` (`PlayerAI : UnitAI`, charm-only use) exists | port base (WP-B2) |
| Bot registry | `PlayerBotMgr`, `PlayerBotEntry`, `WorldSession::SetBot/GetBot` | 18 | **absent** (`PlayerbotMgr` of the deprecated/module bots is unrelated) | port |
| Socketless session | `new WorldSession(acct, nullptr, sec, 0, LOCALE)` + `sWorld.AddSession` | — | ctor takes `WorldSocket*` + expansion/accountName/flags…; null-socket paths exist under `BUILD_DEPRECATED_PLAYERBOT || ENABLE_PLAYERBOTS` (`GetRemoteAddress`, `SetNoAnticheat`, `HandleBotPackets`) | reuse sites under our own define |
| Player AI tick | `Player::i_AI` / `PlayerAI::UpdateAI` | — | `Player::UpdateAI(diff, minimal)` only under `ENABLE_PLAYERBOTS` (`Player.h:2232`) | add hook |
| Spell table | `m_spells.<class>.p<Spell>` (201 distinct members) | 813 | absent — comes with CombatBotBaseAI | port + extend for TBC spells |
| Spell lookup | `sSpellMgr.GetSpellEntry(id)` | 24 | `sSpellTemplate.LookupEntry<SpellEntry>(id)` [A] | shim |
| SpellEntry fields | vanilla names (`School`, `rangeIndex`…) | 95 | TBC DBC names (`SchoolMask`, `EffectApplyAuraName[]`…) | shim accessors; audit each field |
| Cast | `me->CastSpell(target, id/entry, bool triggered)`; `DoCastSpell` | 446 | `CastSpell(Unit*, id/entry, uint32 triggeredFlags/TriggerCastFlags, …)` returns `SpellCastResult` | bool→flags compiles silently — audit |
| Cooldowns | `IsSpellReady(entry)` | 18 | `WorldObject::IsSpellReady(SpellEntry const&, ItemPrototype*)` (ref, not ptr) | shim |
| Casting state | `IsNonMeleeSpellCasted`, `GetCurrentSpell`, `InterruptSpell` | 54/32/11 | present, extra params | compat |
| Auras | `HasAura`, `HasAuraType`, `SpellAuraHolder`, `GetAura` | 75/18/22/10 | present (`HasAura(id, effIndex)`, holders exist) | signature audit |
| Threat | `GetThreatManager()`, `GetHostileRefManager()` | 37/5 | `getThreatManager()`, `getHostileRefManager()` (via `GetCombatData()`) | rename shim |
| Attackers | `GetAttackers()` | 41 | `getAttackers()` | rename |
| Melee reach | `CanReachWithMeleeAutoAttack` | 22 | `CanReachWithMeleeAttack(victim, flat_mod)` | rename + semantics check |
| Hostility | `IsHostileTo`, `IsValidAttackTarget` | 15/4 | `IsEnemy`, `IsFriend`, `CanAttack` | semantic remap |
| Identity | `GetClass()`, `GetRace()`, `GetLevel()` | 76/6/28 | `getClass()`, `getRace()`, `GetLevel()` | rename |
| Guids | `GetGUIDLow()`, `GetObjectGuid()` | 1010/259 | present | none |
| Vitals | `GetHealthPercent`, `GetPowerPercent`, `IsAlive`, `IsInCombat`, `GetVictim` | 213/44/276/183/231 | present | none |
| Forms | `GetShapeshiftForm`, `FORM_*` | 26/70 | present; TBC adds `FORM_TREE`, `FORM_FLIGHT`, `FORM_FLIGHT_EPIC`, `FORM_MOONKIN` behaviours | authoring |
| Movement | `MovePoint(id,x,y,z,uint32 options,speed,finalO)` | 85 | `MovePoint(id,x,y,z,ForcedMovement,bool generatePath)` / `Position` overload | rework call sites |
| | `MoveChase(t,dist,angle)`, `MoveFollow(t,dist,angle)` | 9/10 | same prefix + extra defaulted params | compat |
| | `PointMovementGenerator<Player>` subclass | 1 | `PointMovementGenerator` is non-template in CMaNGOS [A] | rework |
| | `MoveSplineInit` | 9 | present (`Movement::MoveSplineInit`) | compat [A] |
| Pathfinding | `PathInfo` + `PATHFIND_DEST_FORCED/FLYPATH/UNDERWATER/CASTER` | 22/22 | `PathFinder`; flags stop at `PATHFIND_SHORT`; no CASTER/FLYPATH/UNDERWATER/DEST_FORCED | rework; `PathFinder.cpp` has 23 `ENABLE_PLAYERBOTS` blocks worth reading |
| Navmesh | `MMAP::MMapFactory`, `GetNavMesh`, `dtNavMeshQuery` | 2/1/1 | `MMAP::MMapFactory::createOrGetMMapManager()`, per-thread query; **MMAP_VERSION 8 vs 6** | API check; maps regenerated (done on box) |
| Grid search | `Cell::VisitAllObjects/VisitGridObjects`, `MaNGOS::` checks | 30/6/79 | present, same namespace | check individual `*Check` class names |
| Group | `GetGroup()`, group iteration, raid | 130 | present | minor |
| Client packet handlers | typed `WorldPackets::…`, `NullClientPacket` (base commit introduced them) | 3+ | all handlers take `WorldPacket&` | build WorldPackets by opcode (2.4.3 layouts) |
| Opcode constants | `SMSG_/CMSG_` | 13 | present; numeric values/layouts are 2.4.3 | audit `OnPacketReceived` parsers |
| Loot | `AutoStoreLoot`, `SendLoot` | 3/2 | `AutoStoreLoot` absent; CMaNGOS loot is `Loot` object based (`Loot/LootMgr.h`) | rework |
| Items | `GetItemByPos`, `EquipItem`, `StoreNewItem` | 33/6/2 | present | none |
| Talents | `sTalentStore`, `LearnTalent` | 3/3 | present | none (data differs) |
| Teleport/resurrect | `TeleportTo`, `ResurrectPlayer`, `BuildPlayerRepop` | 43/4/1 | present | none |
| DB | `CharacterDatabase.PExecute/Query`, `LoginDatabase` | 8/1 | present (same MaNGOS API family) | none [A] |
| Config | `sConfig` direct, `sWorld.getConfig` in base | 4 | `sConfig.Get*Default`, `sWorld.getConfig` | add keys to `mangosd.conf.dist.in` |
| Logging | `sLog.Out(LOG_BASIC, LOG_LVL_*, fmt…)` | 461 | `sLog.outString/outBasic/outDetail/outDebug/outError` | variadic macro shim |
| BG | `BattleGround`, `GetBattleGround` | 10/3 | present (`BattleGround/`), plus `Arena/` | minor |
| Commands | `ChatHandler::HandleBotAddAiCommand`, `.spec`, RaidQa | — | CMaNGOS `ChatCommand` tables in `Chat/Chat.cpp` (same family) | port commands |

## 4. Vanilla coupling

### 4.1 C++ [M]
- `AiBotAICombat.cpp:75` `GetLevel() >= 60`; 72 raw `60` literals in 11 files, most are timings/percent in comments (sampled) — full classification is part of WP-B5.
- Raid encounter code: `AiBotAICombat.cpp` (273 refs to MC/BWL/Onyxia names), `SuiTacticScope.h` (181), `AiBotAIMain.cpp` (42), `AiBotAISpecCombat.cpp` (31), `AiBotDoctrinePlayerParty.cpp` (28; e.g. `:853` Ragnaros Submerge aura 21859).
- Numeric spell ids in calls (complete list): `AiBotAICombat.cpp:7088,8268` Taunt `355`; `AiBotAISpecCombat.cpp:1952` `25780` (Righteous Fury), `:2518` `25771` (Forbearance); `AiBotDoctrinePlayerParty.cpp:853` `21859`. All five ids still exist in 2.4.3 [A].
- Class coverage is the nine vanilla classes (`m_spells.{druid,hunter,mage,paladin,priest,rogue,shaman,warlock,warrior}`); `RACE_` 34 hits / 4 files assume 8 races; faction-exclusive paladin/shaman assumptions need a sweep (TBC gives both to both factions).
- `FORM_*` 70 hits / 3 files: no tree/flight/epic-flight handling.
- `CombatBotBaseAI` (stock): premade gear/spec templates, `UpdateVisualHonorRankBasedOnItems`, `AddHunterAmmo`, reagent lists, totem set — all vanilla data.
- `src/mangosd/sui-raid-route/playbook/supply.json.dist` (1,178 lines): MC/BWL/Onyxia routes — vanilla content.
- `instance_blackwing_lair.cpp` hook: vanilla script; CMaNGOS BWL script is a different codebase.

### 4.2 C# [M]
- Schema predicates: `patch`/`5875` — `BotCombatLoadoutQueueService.cs` 111, `QuestPlanner.cs` 59, `BotsController.cs` 24, `BotBridgeService.cs` 14, `BotBrain.cs` 13, `QuestGraphLoader.cs` 11, + 8 more files (271 hits / 20 files; some are English "patch" in comments).
- vmangos column names in bot SQL: `creature_template.level_max/level_min/type` (`ZoneSafetyMap.cs:677,810`), `faction_template` table (DBC-only on TBC), `creature_questrelation`/`creature_involvedrelation` (CMaNGOS: `creature_questrelation`/`creature_involvedrelation` exist [A]), `game_event_creature`, `playerbot`.
- Race/home data: `BotIdentity.cs:596-612` `RacialStart`, `:620-650` `HomeFor`, `:655` `FactionForRace`, `:732` `WowRace`.
- Zones: `ZoneSafetyMap.cs:317-341` safe-hub table; `BotBrain.cs:545,1087` home-town and starter-zone lists; `Chat/ZoneNames.cs` (EK + Kalimdor); `ZoneDataLoader.cs`.
- Continents: logic speaks of "the other continent" (`ZoneSafetyMap.cs:239-240`, `BotIdentity.cs:365`) — assumes exactly maps 0 and 1; Outland (530) and the map-530 starter zones (Azuremyst/Eversong are on 530) break that.
- Level cap: no single constant found; cap is implicit in data tables and UI sliders (50 raw `60` hits / 23 files — to classify).
- Talents/loadouts: `BotCombatLoadoutService`, `BotTalentVisibilityService`, `BotCombatLoadoutQueueService` (329 `talent` hits / 8 files) — tree ids, point budget, 1.12 DBC layout.
- Rotations / raid plans: documents are vanilla (MC/BWL/Ony); the repo folders are empty, runtime store not located this session.

## 5. Bot-base options

| | (a) Raw-port VMaNGOS base | (b) `cmangos/playerbots` module (`BUILD_PLAYERBOTS`) | (c) in-tree deprecated `src/game/PlayerBot` |
|---|---|---|---|
| What it is | Bring `PlayerBotAI`/`PlayerBotMgr`/`CombatBotBaseAI` (≈7.4K LOC [M]) into the fork, then SuiBots on top | External repo fetched by CMake into `src/modules/PlayerBots` [M]; strategy/trigger/action engine, own random-bot manager, own DB tables [A]; not present on the box [M] | 22.3K LOC [M]; `PlayerbotAI.cpp` is an 11.7K monolith; bots owned by a master's session and driven by whispers |
| Fit with `AiBotAI` | Exact: same base class, same `m_spells`, same `PlayerBotEntry` | None: no `CombatBotBaseAI`, no `m_spells`; our 34K LOC would be re-expressed as its strategies/actions or bolted beside it | None: different lifecycle (no independent sessions), per-class AI files |
| Wire protocol unchanged? | **Yes** — HELLO/STATE/EVENT and all 30 command handlers are our code and move with it | Only if we write a new adapter emitting our STATE and mapping our commands onto its action queue; behavioural parity (stalemate, pull-retreat, loadout ACK) not guaranteed | Same adapter problem, on a base upstream marks deprecated |
| Core hook cost | Add ~10 hook sites; CMaNGOS already shows where (30 files carry `ENABLE_PLAYERBOTS` blocks [M]) | Zero new sites (upstream-maintained) | 17 files of existing `BUILD_DEPRECATED_PLAYERBOT` blocks [M] |
| TBC knowledge gained | None (we author 61–70, new spells) | Large: TBC rotations, travel, Outland, flying [A] | Some TBC class AI |
| Upstream merge risk | Low — our files, few stock edits | High coupling to a moving module API | Removal announced in CMake (`TO DO: Remove this if when old playerbots get removed`) [M] |
| C# impact | None structural | Brain would be fighting a second decision-maker unless its strategies are disabled | Large |

**Recommendation: (a).** Evidence: `AiBotAI : public CombatBotBaseAI` (`AiBotAIMain.h:434`), 813 `m_spells.`
uses, 18 `PlayerBotEntry` uses, zero references to any CMaNGOS bot type; the bridge is self-contained TCP/JSON.
Keep (b) as a **reference tree, not a dependency**: read its `ENABLE_PLAYERBOTS` core hooks (PathFinder 23,
Player 13, Map 11, WorldSession 10) for how CMaNGOS wants socketless players handled, and mine its TBC class
logic/travel data when authoring WP-B9/B10. Use our own define (`MSUI_BOTS`) so `BUILD_PLAYERBOTS` stays off and
upstream merges stay clean. Owner call needed only if the goal shifts to "get TBC bot behaviour fast and accept a
new brain contract" — then (b) wins.

## 6. TBC mechanics the stack must absorb

| Topic | Impact | Where |
|---|---|---|
| Spell system (CMaNGOS) | `SpellEntry` field names, `TriggerCastFlags`, `SpellCastArgs`, cooldowns via `IsSpellReady(const&)`; spell families shared but TBC adds ~10 core spells per class (Lifebloom, Steady Shot, Shadowfiend, Water Shield, Victory Rush, Spellsteal, …) not in `m_spells` | CombatBotBaseAI port, SpecCombat |
| Levels 61–70 | new ranks (name-resolved → free), talent budget 61, 41-point talents, stat weights for new ratings (hit/crit/haste rating, resilience, spell damage per school, sockets/gems) | AiBotTalents, AiBotAILoot stat weights, loadout services |
| Races/classes | Draenei (11), Blood Elf (10); Alliance shaman, Horde paladin; starting zones on map 530 | BotSpawn, BotIdentity, `.bot addai`, `SpawnNewPlayer` |
| Threat/combat | `GetCombatData()` owned managers; TBC threat modifiers (Misdirection, Salvation variants), no more vanilla crushing/weapon-skill assumptions | Combat, TeamPlay |
| Packets when bots act as sessions | VMaNGOS typed `ClientPackets` → CMaNGOS raw `WorldPacket`; 2.4.3 layouts for group accept/decline, quest accept, channel join, BG join/port, area trigger; `OnPacketReceived` parses SMSG (7 SMSG / 6 CMSG constants in SuiBots [M]) | AiBotAIBridge, CombatBotBaseAI |
| Movement | TBC flying (flight forms/mounts, `PATHFIND_NOT_USING_PATH`), Outland terrain, movement-flag set differs (`MOVEFLAG_FLYING` etc.), spline API | AiBotAIMovement, generators |
| mmaps | v8 files, already generated (72 maps [per CMANGOS_PORT.md]); Detour query API/params differ; `TryRemeshStep`/nearest-poly code must be re-proven | AiBotAIMovement |
| Loot | group loot objects, `Loot` class per corpse, need/greed roll packets | AiBotAILoot |
| Arena / BG | Arena system + new BGs (EotS); stock VMaNGOS BattleBot not ported, so impact is only `BattleGroundHandler`/`BattleGround.cpp` hooks | hooks |
| Instances | heroic difficulty, instance binds/reset, 10/25-man raid sizes (Kara 10, others 25) vs 40 | Group logic, RaidPlanLaw sizes, GroupCoordinator |
| Quests | daily quests, flying-gated quests, `RewHonorableKills`, reputation-gated hubs | QuestPlanner/QuestGraphLoader |
| Anticheat | CMaNGOS has `Anticheat/`; socketless sessions must opt out (`SetNoAnticheat` exists under the bot defines) | session hook |

## 7. Work packages (suggested order)

Size: S ≤ 2 d · M ≤ 1 wk · L ≤ 3 wk · XL > 3 wk (single focused agent+owner; [A] estimates).

| ID | Description | Size | Depends | Exit criterion (verifiable) | No client? |
|---|---|---|---|---|---|
| B0 | Fork hygiene: create MSUI-TBC-Core from `4f2ce18`; `src/game/SuperUiContent/` skeleton in CMake behind `MSUI_BOTS`; build green with it empty | S | owner creates repo | `mangosd` builds and boots on a scratch port with the define on | y |
| B1 | Hook ledger: classify every SuperUI marker in the 101 touched stock files as bot / possess-CRPG / RTS / lootifier / other, with the CMaNGOS target file | M | — | `docs/tbc-port/hook-ledger.md` lists 100% of markers (count matches grep) | y |
| B2 | Port bot base: `PlayerBotAI`, `PlayerBotMgr` (subset), `CombatBotBaseAI` + `SuiCoreCompat.h` (log, rename, spell lookup shims); socketless session + `Player` AI tick hooks | L | B0 | a stub AI bot logs in via command, appears in `characters` online, survives 10 min, logs out cleanly | y |
| B3 | `.bot addai <class> <race> <name>` + `playerbot` table (+8 cols) + account generation on `tbcrealmd` | S | B2 | `BotSpawnService` batch of 10 over RA yields 10 online bots | y |
| B4 | SuiWorld dependency cut: stub or port the 9 headers SuiBots includes (decide per header with the SuiWorld workstream) | M | B1 | SuiBots translation units reach the compiler without missing includes | y |
| B5 | Port SuiBots core (Main, Bridge, Circuit, Doctrine*, TeamPlay, RaidPlanLaw, Grind) through the shim; strip/`#if 0` vanilla raid blocks into a parked file | XL | B2, B4 | builds; bot sends HELLO + STATE to an unmodified `BotBridgeService`; protocol version string unchanged | y |
| B6 | Movement port: `AiBotAIMovement`, generators, path smoothing on CMaNGOS `PathFinder`/mmaps v8 | L | B5 | MOVE_TO across Elwynn and a long cross-zone leg reaches target; remesh/nearest-poly unit probes pass; no fall-through-world in a 1 h soak (BotFallRecorder) | y |
| B7 | Combat port: `AiBotAICombat` + `AiBotAISpecCombat` (generic paths), threat/aura/cast audits | XL | B5 | each of 9 classes solo-kills an equal-level mob at 10/30/60; CircuitTrace shows no stalemate sites firing in a 1 h grind soak | y |
| B8 | Bridge command parity: all 30 inbound handlers + packet-built handlers (group, quest, channel, loot, train, flight, vendor/repair) | L | B5 | scripted C# harness sends each command, receives the documented EVENT/ACK per `docs/WIRE_PROTOCOL.md` | y |
| W1 | C# mechanical: `patch`/`build` predicates and vmangos column names in bot SQL (shared with the web-app DB workstream — do it there, verify here) | M | web DB workstream | brain boots against `tbc*` DBs; QuestGraph/ZoneSafetyMap load with non-zero counts | y |
| W2 | C# data: races/classes/homes/zones tables for old world on TBC (Draenei, Blood Elf, map 530 starter zones, continent logic generalized beyond {0,1}) | M | W1 | bots of all 10 races spawn, pick a home, start questing; no "other continent" ping-pong in CircuitTrace | y |
| B9 | TBC authoring I — levels 61–70: new class spells in `m_spells`, talent plans, stat weights/ratings, loadout services, level cap 70 in UI | L | B7, W2 | a level-70 bot of each class runs a rotation using ≥1 TBC-only spell; `APPLY_COMBAT_LOADOUT` ACKs a 61-point plan | y |
| W3 | TBC authoring II — Outland: zone safety hubs, quest graph validation on 530, flying policy (ground-only first), Dark Portal transition | L | W2, B6 | a 58+ bot crosses to Hellfire and completes ≥10 quests unattended | y (map view needs tiles) |
| B10 | Dungeon/raid: generalize RaidPlanLaw sizes (5/10/25), heroic flag; author first TBC plan (Karazhan); new `sui-raid-*.json` | XL | B7, B8 | 10 bots clear Attumen via a loaded raid plan | y, client strongly preferred |
| B11 | Parked: vanilla raid tactics (MC/BWL/Ony) — keep in VMaNGOS only, or port for TBC-era old raids | — | owner decision | — | — |

Critical path: B0 → B2 → (B3, B4) → B5 → B6 ∥ B7 ∥ B8 → B9 → B10; W1/W2 run in parallel from day one.

## 8. Risks

| # | Risk | Mitigation |
|---|---|---|
| 1 | Silent semantic drift in the shim (e.g. `CastSpell(…, bool)` binding to `uint32 triggeredFlags`; `IsHostileTo`≠`IsEnemy`; melee reach math) compiles but changes behaviour | Shim uses distinct wrapper names, no implicit conversions; per-class kill probes in B7 |
| 2 | SuiBots ⇄ SuiWorld entanglement (17.4K LOC of included modules) drags the CRPG/RTS port onto the bot critical path | B4 stubs first; B1 ledger decides order with that workstream |
| 3 | CMaNGOS player movement for server-driven players (MotionMaster on a `Player` without a client) is less exercised than VMaNGOS's | Read module hooks in `TargetedMovementGenerator.cpp`/`MovementHandler.cpp`/`PathFinder.cpp`; soak in B6 |
| 4 | 9.8K-line `AiBotAICombat.cpp` mixes generic combat with 273 raid references; stripping may break generic paths | Park raid blocks behind `#if MSUI_VANILLA_RAIDS` instead of deleting; diff-test behaviour with CircuitTrace |
| 5 | Hardcoded bridge `127.0.0.1:3444` on both sides: a TBC core + TBC app next to the vanilla pair on the same box collide | Make port a conf key in both forks (protocol unchanged) |
| 6 | No client: visual/animation/packet-to-client defects (bot seen by a human) stay undetected until the client port | Use a stock 2.4.3 client for spot checks; keep exit criteria server-observable |
| 7 | Fork base is April-2026 VMaNGOS with typed ClientPackets; handlers we call directly have no typed equivalent in CMaNGOS | Build raw `WorldPacket`s; table of 2.4.3 layouts in B8 |
| 8 | Upstream CMaNGOS churn in files we hook | Few, marked hooks under `MSUI_BOTS`; hook ledger doubles as merge checklist |
| 9 | `Unit.cpp`/`Chat.cpp` whole-file churn hides real hook lines in the VMaNGOS delta | B1 diffs with `-w --ignore-cr-at-eol` |

## 9. Open questions for the owner

1. Confirm bot-base option (a), with `cmangos/playerbots` as read-only reference — or is fast TBC behaviour worth a new brain contract (b)?
2. Are MC/BWL/Onyxia tactics wanted on TBC (level-60 raids still exist), or parked in the VMaNGOS line only (B11)?
3. Will the TBC stack run **beside** the vanilla stack on .2 (then bridge port, admin DB, RA port must all be per-stack), or replace it?
4. First acceptance target: old-world 1–60 parity on the TBC core, or straight to 60–70/Outland?
5. Flying: ground-only bots initially acceptable?
6. Where do rotation and raid-plan documents live at runtime (repo `Rotations/`, `RaidPlans/` are empty)? They must be carried or re-authored.
7. SuiWorld modules included by SuiBots (Possess, Companion, Autopilot, CommanderRaid…): port with bots, or stub until the CRPG/RTS workstream lands?
8. Is a stock 2.4.3 client acceptable for spot checks before the MSUIClient port?

## 10. Method notes

- Locator (`127.0.0.1:5077`) was started this session; `core` index ready, `web` still extracting, so the web-side
  inventory used file-scoped `wc`/`grep` on the known bot folders, and the CMaNGOS tree (not indexed) used ssh grep.
- Not done: per-hook classification of the 101 stock files (B1), reading `cmangos/playerbots` source (not on the
  box), verifying [A] items, classifying every raw `60` literal.

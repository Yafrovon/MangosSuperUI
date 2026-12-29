# MSUI-TBC port — 03 · Web app: database, schema dialect, server ops, page classification

Planning fork 3 of 4. Research only (2026-12-11). Nothing was changed on the box or in the code.

**Working assumption (owner answer pending, see §9 Q1):** MSUI-TBC is a **hard fork** of this repo,
converted in place to CMaNGOS-TBC only. This replaces the dual-profile `IEmulatorProfile` design of
`CMANGOS_PORT.md` (2026-08-18): no profile seam, no vmangos regression gate, SQL rewritten directly
to the `tbc*` schema.

Marks: **(M)** measured today (code scan of the working tree, or read-only `information_schema` /
`ss` / file reads on 192.168.0.2). **(A)** assumed or inferred. **(Aug)** carried from the August
research pack (`tools/port/`), not re-measured.

---

## 1. Summary

- The web app's emulator coupling grew about 50 % since August: **83 emulator tables touched (51 in
  August)**, **505 `ConnectionFactory` call sites in 90 files (≈330 in 40)**, `vmangos_admin` at
  **68 live tables (45)**. (M)
- Schema shape is unchanged in kind: of the 83 tables, **45 have column deltas, 24 are missing on
  TBC, 14 are identical**. Of the 24 missing, 11 are SuperUI's own (`playerbot` extension,
  `superui_*`, `custom_spell_meta`) and come back with MSUI-TBC-Core or app provisioning; 13 need a
  real strategy (DBC read, a differently named cmangos table, or drop). (M)
- Three tables carry most of the work: `item_template` (201 sites / 27 files), `spell_template`
  (124 / 18; every used column is renamed), `creature_template` (87 / 22). (M)
- A hard fork removes the largest August task classes (T1 factory roles, T2 `QualifiedName`, T8
  capability gating) and the dual-stack verifier. What stays is the per-query rewrite, now 1 pass
  instead of 2 dialects. (A)
- **Port collision:** the August plan gave TBC the app port `:5001`. That port, bridge `3445`, RA
  `3447` and world `8087` are now held by a second vmangos stack (`*_bwl` databases). TBC needs
  new numbers; §6.3 proposes `:5002` / bridge `3448`. (M for the collision, A for the proposal)
- 55 controller groups classify as: 17 schema-rewrite only (A), 9 ops-dialect (B), 10 blocked on
  MSUI-TBC-Core (C), 13 dominated by the 2.4.3 client pipeline (D, fork 4), 6 with a vanilla-only
  concept to redesign (E). Many carry two tags; §4 has the table.

---

## 2. Refreshed coupling numbers (then vs now)

Method today: regex scan of `MangosSuperUI/**/*.cs` excluding `bin/obj/wwwroot/lib` (376 files,
190 k lines). The SQL-literal count only sees statements that start on the line of the opening
quote, so it is a lower bound; August's 965 used an unrecorded method. Compare the file counts.

| Surface | Aug 2026 | Today (M) | Top files today |
|---|---|---|---|
| SQL statement literals | 965 / 73 files | ≥ 951 / **93 files** | LootifierController 60, SpellCreatorService 52, BaselineController 46, CustomArmorBuildService 43, PatchController 32, BotsController.Delete 29 |
| `ConnectionFactory` call sites | ~330 / 40 files | **505 / 90 files** — Mangos 218, Admin 225, Characters 40, Realmd 12, Logs 10 | SpellCreatorService 29, CraftingLootifier 27, Baseline 26, CustomArmorBuildService 22, QuestLootifier 21, WorldPackStore 19 |
| Cross-DB qualified literals (`mangos.x`, `characters.x`…) | ~25 | **35 / 17 files** | NpcDevBaselineService 9, BotBrainService 6, DatabaseController 3, ArmoryController 2 |
| `vmangos_admin` literal | n/a | **59 / 19 files** | NpcDevBaselineService 12, WorldStateService 12, HomeController 8 |
| `MAX(patch)` | 57 | **80 / 21 files** | Lootifier 16, CraftingLootifier 8, QuestLootifier 7, QuestAtlasService 7 |
| `ORDER BY patch DESC` | 32 | **47 / 11 files** | Baseline 8, GameObjects 8, Instances 6, Items 6, CustomArmorBuildService 6 |
| `patch = 0` | 17 | **24 / 10 files** | QuestGraphLoader 9, BotsController 5 |
| `patch_min` / `patch_max` | 38 | **81 / 8 files** | Lootifier 32, Instances 20, LootTuner 8 |
| Any `patch` predicate in SQL context | ~145 | **227 / 35 files** | Lootifier 34, CustomArmorBuildService 23, CraftingLootifier 16 |
| `build` predicates (`build = 5875`, `<=`) | 34 | **40 / 11 files** | PatchController 12, SpellCreatorService 7, SpellCompleter 6, ProfessionTuning 5 |
| Literal `5875` | 10+ | **72 / 26 files** | SpellCreatorService 12, SpellCompleter 8, PatchController 6, PatchBuilderService 6, BotTalentVisibility 5 |
| Literal `4222` (`faction_template` build) | 1 | 4 / 2 files | ZoneSafetyMap, ProfessionTuningController |
| `/home/wowvmangos` fallbacks | ~40 | **51 / 21 files** | ServerDataService 5, Settings 5, VisualLab 4, WorldStateService 4, WorldPackBuildService 3, WorldPackVerifier 3 |
| RA prompt `mangos>` | RaService only | 9, RaService only | unchanged |
| `systemctl` + unit names | ProcessManagerService | 14 / 3 files; units still hardcoded `"mangosd"`/`"realmd"` (`ProcessManagerService.cs:34-43`) | unchanged |
| `account_access` reads | 2 | 4 / 2 files (HomeController diagnose now joins on `RealmID`) | grew |
| `spell_template` references | ~84 sites | 237 refs / 31 files | PatchController 44, PatchBuilderService 37, SpellCreatorService 33 |
| RA commands sent from C# | 6 families | 45 distinct literals: `.reload item_template` ×10 (both forges, Items), `.reload config`, `.reload reputation_reward_rate`, `.sui rates`, `.bot add/addai/add_all/delete/stop/reload`, the StateCapture reverse set | grew |
| `mangosd.conf` keys | 446 mapped / vmangos ~601 | vmangos conf **602** keys, TBC conf **360** keys | `config-metadata.json` 25 sections |
| Console catalog | ~128 commands | `commands.json` unchanged in shape; `tbcmangos.command` has **318 rows** to generate from | — |
| `vmangos_admin` tables | 45 | **68** | §5 |
| Emulator tables touched | 51 | **83** | §3 |

### 2.1 Added since August (all new coupling)

| Feature | Files | New coupling (M) |
|---|---|---|
| Rates (XP / Reputation / Honor) | `RatesController`, `RatesService`, `RatesCatalog`, 3 views, 3 js | `mangosd.conf` rate keys via `MangosdConfigDocument`; `.reload config`; **`.sui rates` core read-back**; `reputation_reward_rate`, `player_xp_for_level` (both identical on TBC); `Faction.dbc` field indexes |
| Quest Atlas / tabletop | `Services/QuestAtlas/*`, `QuestAtlasController`, `QuestDataController`, `js/questatlas/*` | `quest_template` (8+6 sites), `area_template`, `areatrigger_template`, `quest_greeting`, `broadcast_text`, `npc_text`, `gossip_menu_option`, `*_questrelation`; relief from map/ADT data |
| World Packs | `Services/WorldPacks/*` (23 files), `WorldPacksController`, `WorldPackNpcsController` | 11 `wp_*` admin tables; `creature_ai_events`, `gossip_menu*`, `npc_text`, `broadcast_text`, `quest_greeting`; ADT/minimap/navmesh writers; 6 path fallbacks |
| Armory | `ArmoryController`, view | `characters` appearance columns, `character_inventory`, `item_instance`, `guild*`, 2 cross-DB literals |
| Weapon / Armor Forge DB side | `CustomWeaponBuildService*`, `CustomArmorBuildService`, `WeaponIdReservationService`, `VanillaItemSpellCatalog` | 10 `custom_weapon_*` / `custom_armor_*` / `custom_id_*` admin tables; 43 + ~20 SQL literals; `item_template` writes with `patch`; `og_item_template` reads; `.reload item_template` |
| Itemization engine | `Services/Itemization/*`, `VanillaItemBuildConfiguration` | vanilla stat budgets and honor-rank requirements baked into generated `item_template` rows |
| Bot combat loadouts, raid plans, rotations | `Services/SuperUiBots/*`, `RaidPlanController`, `RotationController`, `RaidPlans/`, `Rotations/` | `bot_combat_loadout_queue` admin table; bridge messages; `playerbot` |
| Circuit Trace | `CircuitTraceController`, `CircuitTraceSourceService` | core source path + bridge trace stream |
| Changes graph / Divergence | `ChangeGraphService`, `DivergenceService`, `ChangesController` | `audit_log` + `og_*` joins, all admin-side |
| Privileged ops, resource samplers | `PrivilegedOpsService`, `Process*Sampler`, `superui-privileged.sh` | `/proc` names (`mangosd-main`, `realmd-main`), sudoers script |
| Second vmangos stack on the box | databases `mangos_bwl`, `characters_bwl`, `logs_bwl`, `vmangos_admin_bwl` | proves a second instance already runs from `server-config.json` alone; see §6.3 |

---

## 3. Schema strategy

Source: fresh `information_schema.COLUMNS` dump of all live DBs (2026-12-11, read-only) joined
against every table name that appears after `FROM/JOIN/INTO/UPDATE/TABLE` in the C#. "Used cols" is
a file-level heuristic (column name appears in a file that touches the table), so it can overcount
slightly. The dump and scripts are in the session scratchpad, not in the repo; W0.2 makes them a
checked-in tool.

Totals (M): **83 tables — 45 COL-DELTAS · 24 TBC-MISSING · 14 IDENTICAL.** TBC `spell_template` is
**InnoDB** (vmangos: MyISAM), so the snapshot-instead-of-transaction workaround can go. TBC
`item_template` is MyISAM.

### 3.1 Strategy classes

| Class | Meaning | Mechanism in a hard fork |
|---|---|---|
| S0 identical | same columns | none |
| S1 auto-rename | `lower()+strip('_')` matches | mechanical rewrite from a generated `column_map.yaml` |
| S2 curated map | semantic rename or reshape | hand-written map entry, reviewed |
| S3 drop predicate | `patch`, `build`, `patch_min/max`, `build_min/max` | delete the predicate; PK collapses to `(entry)` |
| S4 missing, replace | table absent; cmangos has an equivalent | per-feature rewrite |
| S5 DBC-only on TBC | table absent; data lives in 2.4.3 server DBC | route through `DbcService` (layouts are fork 4's) |
| S6 SuperUI-owned | absent because SuperUI created it | provision from the app or MSUI-TBC-Core |
| S7 drop / redesign | vanilla-only concept | see §4 class E |

### 3.2 World DB (`mangos` → `tbcmangos`)

| Table | Sites / files | Class | Notes (M unless marked) |
|---|---|---|---|
| `item_template` | 201 / 27 | S1+S2+S3 | 130 cols used: 83 same, 39 case-rename, 8 curated: `patch`→drop, `range_mod`→`RangedModRange`, `page_language`→`LanguageID`, `set_id`→`itemset`, `area_bound`→`area`, `map_bound`→`Map`, `wrapped_gift`, `other_team_entry` (no TBC column, drop). 19 TBC-new columns: `socketColor_1-3`, `socketContent_1-3`, `socketBonus`, `GemProperties`, `RandomSuffix`, `TotemCategory`, `RequiredDisenchantSkill`, `ArmorDamageModifier`, … |
| `spell_template` | 124 / 18 | S2+S3 | 128 cols used, **0 same-name**: 110 case-rename, 18 curated (`entry`→`Id`, `build`→drop, `school`→`SchoolMask` (value→bitmask), `name`→`SpellName`, `nameSubtext`→`Rank1`, `description`, `auraDescription`, `spellVisual1/2`→`SpellVisual`, `manCostPerLevel`, `modelNextSpell`). 53 TBC-new (`AttributesEx5/6`, `EffectMiscValueB1-3`, `TotemCategory`, …). 151 → 186 columns |
| `creature_template` | 87 / 22 | S2+S3 | 41 used: 20 case-rename, 21 curated (`level_min/max`→`Min/MaxLevel`, `type`→`CreatureType`, `display_scale*`/`display_probability*`→`Scale`/`DisplayIdProbability*`, `detection_range`→`Detection`, `spell_id1..`→`creature_template_spells`, …). 66 TBC-new incl. `HeroicEntry`, `Expansion` |
| `creature` | 42 / 23 | S2+S3 | `id2..id5`, `spawn_flags`, `patch_min/max` gone; `wander_distance`→`spawndist`; `spawnMask` new. Multi-entry spawns live in `creature_spawn_entry` / `spawn_group*` |
| `gameobject_template` | 40 / 9 | S1+S3 | `patch` drop, `icon`→`IconName` |
| `gameobject` | 18 / 8 | S2+S3 | `animprogress`, `state`, `spawn_flags`, `patch_min/max` gone; `spawnMask` new |
| `quest_template` | 37 / 12 | S1+S3 | 67 of 69 used cols identical; `patch` drop; `RewXP` absent (computed from `RewMoneyMaxLevel`/level tables on cmangos). TBC-new: `CharTitleId`, `RewHonorableKills`, `RewMaxRepValue1-5` |
| `creature_loot_template`, `reference_`, `gameobject_`, `disenchant_`, `fishing_`, `pickpocketing_`, `skinning_loot_template` | 37, 23, 4, 1, 1, 1, 1 | S3 | only `patch_min/max` differ; `comments` new |
| `spell_chain` | 17 / 3 | S3 | `build_min/max` drop |
| `npc_trainer`, `npc_trainer_template` | 7, 8 | S3 | `build_min/max` drop; `ReqAbility1-3`, `condition_id` new |
| `npc_vendor`, `npc_vendor_template` | 1, 1 | S0 used cols | `ExtendedCost` new (class F) |
| `creature_movement`, `creature_movement_template` | 5, 1 | S2 | cols case-renamed (`Point`, `PositionX`…); `wander_distance`, `path_id` gone |
| `creature_questrelation`, `creature_involvedrelation`, `gameobject_questrelation`, `gameobject_involvedrelation` | 6, 5, 3, 2 | S0 used cols | 4 → 2 columns (patch cols gone) |
| `broadcast_text` | 4 / 2 | S2 | `entry`→`Id`, `male_text`→`Text`, `female_text`→`Text1`, `chat_type`→`ChatTypeID` |
| `npc_text` | 1 | S2 | vmangos `BroadcastTextID0-7` vs cmangos inline `text0_0…` (81 cols); QuestFactsService reads differently |
| `skill_line_ability` | 14 / 3 | **S5** | absent; read/patch `SkillLineAbility.dbc`. Hits Spell Creator trainer flow, Spell Completer, id allocator |
| `faction_template` | 2 / 2 | **S5** | absent; `FactionTemplate.dbc`. ZoneSafetyMap, QuestGraphLoader |
| `area_template` | 5 / 1 | **S5** | absent; `AreaTable.dbc`. QuestAtlasService |
| `areatrigger_template` | 1 | **S5** | absent; `AreaTrigger.dbc` |
| `creature_groups` | 5 / 2 | S4 | absent; cmangos uses `creature_linking` / `spawn_group_formation`. NpcDev |
| `creature_ai_events` | 1 | S4 | absent by that name; cmangos has `creature_ai_scripts`. WorldPackNpcsController |
| `quest_greeting` | 4 / 2 | S4 | absent; cmangos `questgiver_greeting` |
| `custom_spell_meta` | 11 / 3 | S6 | app-created lazily (`SpellConfigService.cs:44`) |
| `game_event_creature`, `reputation_reward_rate`, `player_xp_for_level`, `gossip_menu_option`, `areatrigger_involvedrelation` | — | S0 | identical |

TBC-only world tables that features should adopt (76 exist; the relevant ones): `creature_spawn_entry`,
`spawn_group*`, `creature_template_spells`, `creature_spell_list*`, `creature_template_addon`,
`creature_model_info`, `creature_template_classlevelstats`, `creature_immunities`. (M)

### 3.3 Characters DB (`characters` → `tbccharacters`)

| Table | Sites / files | Class | Notes |
|---|---|---|---|
| `characters` | 30 / 19 | S2+S7 | 11 unmapped: `skin`,`face`,`hair_style`,`hair_color`,`facial_hair` → packed `playerBytes`/`playerBytes2`; `played_time_total/level`→`totaltime`/`leveltime`; `instance`; `create_time`; **`honor_rank_points`, `honor_highest_rank` do not exist** (TBC: `totalHonorPoints`, `arenaPoints`, `totalKills`, `chosenTitle`, `knownTitles`) |
| `playerbot` | 14 / 6 | S6 | absent; ships with MSUI-TBC-Core (`playerbot_saved_data` exists on TBC but is cmangos's own, different shape) |
| `character_queststatus` | 8 / 6 | S1 | 8 case-renames. TBC also has `_daily/_weekly/_monthly` |
| `character_inventory` | 5 / 4 | S2 | `item_guid`→`item`, `item_id`→`item_template` (the code already probes these names) |
| `item_instance` | 3 / 3 (+13 refs in the three lootifiers via cross-DB) | S2 | `item_id`→`itemEntry`; explicit columns, no blob (Aug, re-confirmed by column list) |
| `character_pet` | 1 | S2 | `owner_guid`→`owner` |
| `mail`, `mail_items` | 1, 1 | S2 | `receiver_guid`→`receiver` |
| `guild`, `guild_member`, `guild_eventlog`, `group_instance` | 2, 2, 1, 1 | S1 | case-renames; guild bank columns/tables new |
| `character_deleted_items`, `character_forgotten_skills` | 1, 1 | S7 | absent; delete the statements (bot delete cascade) |
| `superui_*` ×9 | 2–6 each | S6 | RTS world tables; arrive with the RTS port (class C) |
| `character_spell`, `_action`, `_skills`, `_reputation`, `_homebind`, `_instance`, `_battleground_data`, `world` | — | S0 | identical |

`BotsController.Delete.cs` alone touches 22 characters tables (bot delete cascade); it should be
rewritten against the cmangos `Player::DeleteFromDB` table list rather than column-mapped. (A)

### 3.4 Realmd and logs

| Table | Sites / files | Class | Notes |
|---|---|---|---|
| `account` | 17 / 8 | S2 | `last_ip`, `last_login` → `account_logons` table; `online` → `active_realm_id <> 0`; `security` gone; gmlevel stays on `account` |
| `account_banned` | 6 / 3 | S2 | `id`→`account_id`, `bandate`→`banned_at`, `unbandate`→`expires_at`, `banreason`→`reason`; `realm`, `gmlevel` gone; `unbanned_at/by` new |
| `account_access` | 3 / 2 | S4 | absent; use `account.gmlevel` |
| `realmlist` | 4 / 2 | S0 used cols | 15 → 10 columns; the 9 used ones exist |
| `realmcharacters` | 1 | S0 | identical |
| `logs_battleground`, `logs_trade`, `logs_transactions` (+5 more the controller lists) | 2 each | S7 | `tbclogs` has only `logs_anticheat`, `logs_spamdetect`, `logs_db_version` |

---

## 4. Page-by-page classification

Classes: **A** schema rewrite only · **B** RA / command / conf / process dialect · **C** needs
MSUI-TBC-Core (feature named) · **D** needs the 2.4.3 client-asset pipeline (fork 4 owns the how) ·
**E** vanilla-only concept to drop or redesign · **F** TBC-new surface worth adding.
Size = controller + main services + js, S < 1 k lines touched, M 1–3 k, L 3–8 k, XL > 8 k.
Order = wave in §7. LOC figures are controller lines (M).

### 4.1 Operations and server

| Page (controller · view · js) | Touches | Class | Size | Wave | Notes |
|---|---|---|---|---|---|
| Dashboard / Diagnose (`Home` 960 · `home.js`) | realmd, characters, RA, process, conf | **B** | M | 1 | `ParseServerInfo` labels (`CMaNGOS/0.18`, `Online players:`), `account_access`→`account.gmlevel`, diagnose fix texts, client-MPQ probe (D, trivial) |
| Console (`ConsoleHub` · `console.js` · `commands.json`) | RA | **B** | M | 1 | regenerate catalog from `tbcmangos.command` (318 rows); drop vmangos/fork verbs |
| Players (`Players` 290) | characters, realmd, RA | A+B+**E**+F | S | 2 | honor rank display → honor points / arena points / titles; F: arena teams |
| Accounts (`Accounts` 404) | realmd, characters, RA | A+B | S | 2 | ban table reshape, `online`, `last_ip`/`last_login` via `account_logons`; GM ladder 0–3 not 0–7 |
| Realm (`Realm` 243) | realmd | A | S | 2 | — |
| Server Logs (`ServerLogs` 346) | logs | **E** | S | 2 | 8 expected tables, 3 exist. Redesign to anticheat + spamdetect, or hide |
| Live Logs (`LiveLogs` · `LogStreamHub`) | log files | B | S | 1 | 16 vmangos log names → `Server.log`, `Char.log`, `DBErrors.log`, `EventAIErrors.log`, `SD2Errors.log`, `Realmd.log` (M, `run/bin`) |
| Config (`Config` 340 · `config-metadata.json`) | conf, RA | **B** | M | 1 | 360-key metadata to author; add `realmd.conf` (never handled) |
| Settings (`Settings` 707) | server-config | B | S | 0 | section rename decision (§6.2) |
| Worlds (`Worlds` 543 · `WorldStateService` · `WorldArtifactService`) | all DBs, process, mysqldump | **B** (+C for RTS worlds) | L | 3 | backup groups → `tbc*` + `tbc_admin`; start/stop order with `cmangos-*` units; RTS world creation is class C |
| Changes (`Changes` · `ChangeGraphService` · `DivergenceService`) | admin | A | S | 3 | needs `og_*` baselines (§5) |
| Activity (`Activity`) | admin | A | S | 1 | admin-only |
| Baselines (`Baseline` 961) | world, admin | A | M | 3 | 13 snapshot tables, 16 patch sites |
| Database explorer (`Database` 1168 · `curated-relationships.json`) | all | A | M | 2 | regenerate whitelist + 589 edges with `discover_relationships.py` against `tbc*` |
| Downloads (`Downloads` 301 · `js/addonbuilder`) | world | A+D | S | 4 | addon TOC interface `20400`; generated Lua targets the 2.4.3 API |
| Wiki (`Wiki` · `Services/Wiki`) | admin `docs_*`, `docs_full/` | B+**E** | M | 5 | `docs_full` is generated vmangos documentation; regenerate over the cmangos tree or ship empty |
| Wiki Lua (`WikiController.Lua` · `wwwroot/data/framexml*`) | data files | D | S | 5 | 1.12 FrameXML index → 2.4.3 |
| Source Map (`SourceMap` 1089 · `SourceIndexerService`) | core source path | B | S | 1 | point at the MSUI-TBC-Core checkout; indexer is path-driven (A) |

### 4.2 Content and tuning

| Page | Touches | Class | Size | Wave | Notes |
|---|---|---|---|---|---|
| Items (`Items` 4578 · `items.js` 3025) | world, admin, DBC, MPQ (243 refs) | A+**D**+F | XL | 2 (browse/edit), 6 (3D, retexture) | editor whitelist = full `item_template` surface; F: sockets, gems, random suffix, extended cost |
| Retexture Engine (`RetextureEngine` 609) | MPQ, admin | **D** | M | 6 | — |
| Loot Tuner (`LootTuner` 701) | world, admin | A | M | 2 | 9-table map, `patch_min/max` |
| Instance Loot (`Instances` 785 · `InstanceCatalog` · `instance-bosses.json`) | world, DBC | A+**E**+F | M | 2 | 38 patch sites; boss catalog is vanilla data → TBC dungeons/raids, heroic entries (`HeroicEntry`) |
| Loot Browser (`LootBrowser` 936) | world, admin | A | M | 2 | raw `CommandText` SQL |
| ARPG Lootifier (`Lootifier` 4185) | world, admin, characters | A+E | L | 3 | 71 patch sites; pure table writes; affix/stat budget tables are level-60 vanilla → level 70 + combat ratings |
| Quest Lootifier (`QuestLootifier` 2218) | world, admin, characters | A+**C** | M | 3 (tables), 7 (award) | core: `Lootifiers/` award hook (352 lines C++) |
| Crafting Lootifier (`CraftingLootifier` 1873) | world, admin, DBC | A+**C** | M | 3, 7 | same hook family |
| Profession Tuning (`ProfessionTuning` 576) | world, admin, DBC | A+D-lite | M | 4 | `SkillLineAbility.dbc` 2.4.3 layout; F: Jewelcrafting, new recipes |
| Spells (`Spells` 585) | world, admin, DBC | A | M | 2 | 186-column editor; `og_spell_template` |
| Spell Creator (`Patch` 6408 + VisualLab + Experiments · `SpellCreatorService` · `PatchBuilderService` · `js/spells/*` 5146) | world, DBC, MPQ (345 refs) | A+**D** | XL | 4 (SQL stage), 6 (visuals/patch) | trainer flow via `npc_trainer` + DBC; id ranges re-verified for 2.4.3 |
| Spell Completer (`SpellCompleter` 1515) | world, RA, DBC, MPQ | A+B+D | L | 4, 6 | `lookup spell` over RA |
| Rates (`Rates` 230 · `RatesService`) | conf, RA, world, DBC | B+**C**+E+F | M | 1 (stock keys), 7 (hooks) | stock TBC keys exist incl. `Rate.XP.*.Vanilla/.BC` (M, F); `.sui rates` + `Rate.XP.LevelCurve` etc. need core; Honor page assumes rank/RP decay (E) |
| Weapon Forge (`WeaponForge` 3478 + Catalog · `Services/WeaponForge` 50 files) | admin, world, MPQ (327 refs), DBC | **D**+A | XL | 6 | DB side: 43-literal build service; native 2.4.3 client removes the TBC import lane |
| Armor Forge (`ArmorForge` 1121 · `AuthoredArmor` · `Services/ArmorForge` 22 files) | admin, world, MPQ, DBC | **D**+A | XL | 6 | `ItemSet.dbc`, `.reload item_template` |
| Unified Patch (`UnifiedPatch` 119) | MPQ | D | S | 6 | patch naming/order for 2.4.3 |
| Equipment evidence / reference, Character appearance, Icon, DBC browser (`EquipmentEvidence`, `EquipmentReference`, `CharacterAppearance`, `Icon`, `Dbc`) | MPQ, DBC | D | S each | 6 | Icon serving is needed early by every browse page (stopgap in §9 Q6) |
| Armory (`Armory` 397) | characters, world, DBC, MPQ | A+D+E | M | 2 (data), 6 (viewer) | appearance bytes unpack; new races; honor fields |

### 4.3 Worldbuilding

| Page | Touches | Class | Size | Wave | Notes |
|---|---|---|---|---|---|
| World Map (`WorldMap` 299 · `HeightMapService` · `VmangosMapParser` · `MinimapTileService`) | world, `.map` files, minimap MPQ | A+B+D | M | 4 | `.map` magic `s1.4` golden check (Aug); F: Outland (map 530), flight |
| World Editor (`WorldEditor` 6667 · `js/worldeditor` 13 k) | admin, ADT/WMO, vmaps | **D** | XL | 6 | 466 MPQ refs; hardcoded connection string at `WorldEditorController` (Aug) |
| Game Objects (`GameObjects` 752) | world, DBC, models | A+D | M | 2 (data), 6 (models) | 20 patch sites |
| NPC Dev (`NpcDev` 245 · `NpcDevApplyService` · `NpcDevBaselineService`) | world, admin | A+C | M | 3 | spawn model rewrite (`creature_spawn_entry`, `creature_linking`); `.npc reloadspawn` is a fork command (Aug) |
| Quest Atlas (`QuestAtlas` 142 · services · `js/questatlas` 2175) | world, DBC, relief | A+D | L | 4 | 4 tables go DBC-only or renamed (§3.2) |
| World Packs (`WorldPacks`, `WorldPackNpcs` · 23 services) | admin `wp_*`, world, ADT, navmesh, minimap | **D**+A | XL | 6 | built on vanilla archive set and mmap v6 tooling |

### 4.4 Bots (all class C)

| Page | Touches | Class | Size | Wave | Notes |
|---|---|---|---|---|---|
| Bots Index / Fleet / Fusion / Map (`Bots*` 2373 · `bots.js` 5870 · `BotBridgeService` · `BotBrainService` · `BotLogic/` 27 k) | bridge, RA, characters (`playerbot`), world, admin `bot_*` | **C** (SuiBots, bridge, `.bot` commands) + A + E | XL | 7 | `BotLogic/Tables` and planners hold vanilla data: level cap 60, zones, trainers, talent trees, class/race matrix |
| Bot Chat (`ChatSettings` 460 · `BotChat` views · `BotLogic/Core/Chat`) | admin `chat_*`, bridge, LLM | C | M | 7 | mostly emulator-neutral once the bridge exists; era pack text is vanilla |
| Rotations, Raid Plans (`Rotation`, `RaidPlan` · `Rotations/`, `RaidPlans/`) | bridge, files | C+E | M | 7 | content is vanilla raids/spell ids |
| Circuit Trace (`CircuitTrace` 548) | bridge, core source | C | M | 7 | — |
| RTS / freeze mode (`RtsWorldCreationService`, `RtsHeroSpellWorldStore`, Worlds page parts) | characters `superui_*`, world, core SuiWorld | C (SuiWorld/RTS, SUI opcodes) | L | 7 | web side is small; the feature is core + client |

Count by primary class (M from the table): A 17 · B 9 · C 10 · D 13 · E 6 as primary or strong
secondary. F items are listed in the notes and are optional scope (§9 Q4).

---

## 5. App-owned schema: `tbc_admin`

`vmangos_admin` has **68 live tables** (M). `tbc_admin` does not exist yet (M). Table creation is
spread over 17 source files (33 `CREATE TABLE` in `DbInitializationService` + `BotBrainDbInit`,
59 distinct `CREATE TABLE IF NOT EXISTS` targets overall) (M).

| Group | Tables | Provisioning on TBC | Regenerate / migrate |
|---|---|---|---|
| Core admin | `audit_log`, `config_history`, `scheduled_actions`, `schema_meta` | `DbInitializationService` on first boot, unchanged | none; start empty |
| Baselines | `og_baseline_meta` + 13 `og_*` (`og_item_template`, `og_spell_template`, 7 loot, `og_gameobject_template`, …) | `CREATE TABLE … LIKE tbcmangos.x` + copy | **must be captured from a pristine TBC-DB 1.11.0 world before any edit**; `source_database` default `'mangos'` → from config |
| Lootifier | `lootifier_generated_items`, `lootifier_loot_entries`, `lootifier_retexture_queue` | lazy, in the three controllers | columns that mirror `item_template` names need the §3 map |
| Forges | `custom_weapon_*` ×5, `custom_armor_*` ×4, `custom_id_allocator`, `custom_id_reservation`, `weapon_forge_config`, `custom_item_retexture*` ×2 | `DbInitializationService` + lazy | start empty; id ranges re-decided for TBC (items 900000+ etc. — verify free in TBC-DB) |
| World building | `custom_wmo_placements`, `custom_terrain_sculpts`, `wp_*` ×11 | lazy | start empty |
| Bots / chat | `bot_*` ×8, `chat_*` ×7 | `BotBrainDbInit` | start empty; chat presets/personas can be copied as content |
| Wiki | `docs_*` ×5 | `WikiIndexer` | rebuilt from `docs_full` |
| Profession | `profession_tuning` | `ProfessionTuningStore` | start empty |
| Orphans | `known_good_destinations`, `orphan_legendary_backup` | not created by code (0 references) | do not carry |

Also outside the admin DB: `custom_spell_meta` in the world DB (lazy), `superui_*` in characters
(RTS artifacts), `playerbot` columns (core).

What must be regenerated for TBC (all scripted, none hand-edited):

1. `wwwroot/data/curated-relationships.json` — 255 tables / 589 edges, via `Scripts/discover_relationships.py` against `tbc*`.
2. `wwwroot/data/config-metadata.json` — 360 keys.
3. `wwwroot/data/commands.json` — from `tbcmangos.command` (318 rows) + `.help` crawl.
4. `wwwroot/data/instance-bosses.json`, `superui-capabilities.json`.
5. `og_*` baselines (above).
6. `sql/vmangos_admin_schema.sql` → `sql/tbc_admin_schema.sql` (dump after first boot).

---

## 6. Repo bootstrap mechanics (hard fork)

### 6.1 Copy vs leave behind

| Item | Decision | Why |
|---|---|---|
| `MangosSuperUI/` source, `MangosSuperUI.Tests/`, `.sln` | copy with history (`git clone` + new remote, not a file copy) | keeps blame and lets fixes be cherry-picked both ways (A) |
| `wwwroot/lib` (three.js, bootstrap, fontawesome) | copy | vendored, emulator-neutral |
| `docs_full/` (generated vmangos docs, ~1 000 files) | leave behind | regenerate for cmangos or ship empty |
| Root design docs (`WEAPON_FORGE.md`, `ARMOR_FORGE.md`, `WORLD_STATE.md`, `RATES.md`, `QUEST_ATLAS.md`, …) | copy, add a dated "TBC status: unported" header to each | AGENTS.md rule 5 |
| `CMANGOS_PORT.md` | copy as historical; superseded by `docs/tbc-port/` | — |
| `tools/port/` (owner-local, git-ignored) | copy locally; promote the differ + this fork's scripts into a tracked `tools/tbcport/` | the port needs them as verifiers |
| `Screenshots/`, `artifacts*`, `scratch/`, `imgui.ini`, `botbrainservice-refs.txt`, `Find-BotBrainServiceRefs.ps1` | leave behind | junk or vanilla evidence |
| `wwwroot/data/tbc-item-catalog.json`, `wotlk-item-catalog.json`, `wow_era_5000_names.txt` | copy | forge import lanes; fork 4 decides their fate |
| `RaidPlans/`, `Rotations/`, `BotLogic/Tables` | copy, mark vanilla content | replaced during wave 7 |
| `AGENTS.md`, `.claude/` | copy and edit (locator repo ids, box paths) | locator must index the new repo |

### 6.2 Naming

| Topic | Recommendation (A) |
|---|---|
| Namespace / assembly `MangosSuperUI` | **do not rename.** 376 files, zero functional gain, and it destroys cherry-pick compatibility with the vanilla repo |
| Tests | `MangosSuperUI.Tests` builds against the project reference; 62 test files, almost all M2/forge/WorldPack/circuit logic with no DB. Keep; expect the vanilla-fixture tests (`VanillaWeaponSourcePreservationTests`, WorldPack probes) to need 1.12 client data and stay skipped on TBC until fork 4's work |
| `VmangosSettings` / `"Vmangos"` config section | rename to `Emulator` in one early commit (W0.3) with the property names kept; every later package then edits stable names |
| Admin DB | `tbc_admin` |
| Product strings | title/sidebar "MSUI-TBC"; `/opt/mangossuperui-tbc` |

### 6.3 Runtime layout on the box

Ports in use today (M, `ss -ltnp`): app `5000` and `5001`; bridge `3444`, `3445`; RA `3443`
(vmangos), `3446` (TBC), `3447` (bwl); world `8085`, `8086` (TBC), `8087`; realmd `3724`, `3725`
(TBC); SOAP `7878` (vmangos). Only `mangossuperui.service` exists as an app unit, so the `:5001`
instance is started some other way (A).

| Setting | TBC value | Status |
|---|---|---|
| App URL | `http://0.0.0.0:5002` | proposed (5001 is taken) |
| systemd unit | `mangossuperui-tbc.service`, `WorkingDirectory=/opt/mangossuperui-tbc` | to create (owner, sudo) |
| Bot bridge listener | `127.0.0.1:3448` | proposed; check how the bwl instance sets `3445` and reuse that key |
| RA | `127.0.0.1:3446`, user `ADMIN` | live (M) |
| DBs | `tbcmangos`, `tbccharacters`, `tbcrealmd`, `tbclogs`, `tbc_admin` | first four live; `tbc_admin` to create (needs `GRANT` for user `mangos`) |
| Units | `cmangos-mangosd`, `cmangos-realmd` | live (M); mangosd runs under `screen` |
| Paths | bin `/home/wowvmangos/cmangos/run/bin`, conf `…/run/etc/mangosd.conf`, data `…/run/data` (`dbc`, `maps`, `vmaps`, `mmaps`, `Cameras`), logs in `run/bin` | (M) |
| Client data | `/home/wowvmangos/cmangos/World of Warcraft 2.4.3/` + loose MPQs in `~/cmangos` | (M) |
| sudoers / `superui-privileged.sh` | extend for `cmangos-*` units | Aug says sudoers done for systemctl; the privileged script is newer and unverified (A) |
| .NET | SDK 8.0.134 on the box | (M) |

`server-config.json` for the TBC instance is owner-maintained (AGENTS.md rule 3). The port only
ships a `server-config.tbc.example.json`.

`tools/deploy-webapp.ps1` + `Scripts/deploy-auto.sh` hardcode `/opt/mangossuperui`, the unit name
and the staging path; they need a target parameter (W0.5).

### 6.4 Smoke / probe suite

One script, `tools/tbcport/probe_endpoints.py`, run against the live TBC instance (A, design):

| Tier | Checks | Gate for |
|---|---|---|
| P0 boot | app starts, `/Home/Diagnose` JSON all green except client-asset probes | wave 0 |
| P1 pages | every sidebar route returns 200 and no server exception in the app log | every wave |
| P2 data | per page, its main list endpoint returns ≥ 1 row and expected keys (items, spells, creatures, quests, loot tables, accounts, realm) | waves 1–4 |
| P3 write round-trip | on a scratch entry in the custom id range: create → read → edit → `.reload` → delete, for items, spells, gameobjects, loot rows, baselines restore | wave 3 |
| P4 ops | RA `.server info` parse, conf read/write of a harmless key + `.reload config`, backup + restore of a scratch world | waves 1, 3 |
| S schema lint | static: every `table.column` in every SQL literal exists in the live `tbc*` dump (the August "V2" verifier, single dialect) | every package |
| S coupling lint | static: zero `patch`/`build` predicates, zero `vmangos_admin`/`5875`/`/home/wowvmangos/vmangos` literals outside config defaults | waves 1–3 |

The two static lints are the highest-value tools in the port: they turn "did we miss a query" into
a number that must reach zero. (A)

---

## 7. Work packages

Sizes: S ≤ 1 day, M 2–4 days, L 1–2 weeks, XL > 2 weeks of focused agent work. Packages inside one
wave touch disjoint files unless noted and can run as parallel sessions. Class D packages are
listed only as hooks; fork 4 sizes them.

### Wave 0 — bootstrap (serial, one session)

| Id | Description | Size | Depends | Exit criterion |
|---|---|---|---|---|
| W0.1 | Create repo from a clone, prune per §6.1, edit `AGENTS.md`, register in the locator | S | owner creates the GitHub repo | `dotnet build` green; locator `stats` shows the new repo |
| W0.2 | `tools/tbcport/`: schema dump, table/column differ, generated `column_map.yaml` (auto + curated + strategy per §3), schema lint, coupling lint | M | W0.1 | lints run and print today's baseline counts (expected ≈ §2) |
| W0.3 | Config rename `Vmangos`→`Emulator`, defaults to cmangos paths, units/process names/log names/ports from config, remove the hardcoded connection string, `server-config.tbc.example.json` | M | W0.1 | coupling lint: 0 vmangos path literals; app boots on the box at `:5002` and reaches the dashboard (errors allowed) |
| W0.4 | `tbc_admin` provisioning: `DbInitializationService` + lazy creators run clean; capture `og_*` baselines from the pristine world | S | W0.3, owner `CREATE DATABASE` + grant | 13 `og_*` tables populated; row counts equal the live tables |
| W0.5 | Deploy path: parameterised `deploy-webapp.ps1` / `deploy-auto.sh`, unit file, probe suite P0/P1 skeleton | S | W0.3 | one-command deploy to `/opt/mangossuperui-tbc`; P0 runs |

### Wave 1 — ops dialect (4 parallel sessions)

| Id | Description | Size | Files | Exit criterion |
|---|---|---|---|---|
| W1.1 | RA dialect + server-info parse + diagnose probes | M | `RaService`, `HomeController`, `ConsoleHub` | P4 RA check green; dashboard shows version, players, uptime, world-DB version line |
| W1.2 | Command grammar: `StateCaptureService` reverse commands, `AuditService` categories, generated `commands.json` | M | those 2 + data file | each of the ~15 command families round-trips on a test character |
| W1.3 | Config editor + `config-metadata.json` (360 keys) + `realmd.conf`; Rates on stock keys with hooks reported absent | M | `ConfigController`, `MangosdConfigDocument`, `RatesService/Catalog`, data file | every live key has metadata; rate save → `.reload config` → value read back from conf |
| W1.4 | Process / logs / Source Map paths: `ProcessManagerService`, samplers, `LogStreamHub`, `PrivilegedOpsService`, `SourceIndexerService` | S | those | start/stop/restart of both units from the dashboard; live log tail works |

### Wave 2 — read paths and simple editors (5 parallel sessions, split by table family)

| Id | Description | Size | Files | Exit criterion |
|---|---|---|---|---|
| W2.1 | Accounts / Players / Realm / Armory data / Server Logs redesign | M | 5 controllers + views | P2 green; ban/unban/mute visible; honor fields replaced |
| W2.2 | Items browse + edit (no 3D/retexture), `ItemSourceResolver`, sockets/gems fields | L | `ItemsController` data regions, `items.js` | P2 + P3 item round-trip; schema lint 0 for these files |
| W2.3 | Spells browse + edit on the 186-column table | M | `SpellsController`, `spells.js`, `SpellDbcColumnMap` | P3 spell edit round-trip incl. `.reload` |
| W2.4 | Loot family read side: Loot Tuner, Instances (+ TBC instance catalog), Loot Browser, Game Objects data | L | 4 controllers + `InstanceCatalog` + data | P2 green on Karazhan and one heroic |
| W2.5 | Database explorer: whitelist/edges regeneration, DB names | M | `DatabaseController`, data file, script | every `tbc*` table opens; edges resolve |

### Wave 3 — writes and state (4 parallel sessions)

| Id | Description | Size | Files | Exit criterion |
|---|---|---|---|---|
| W3.1 | Baselines + Changes + Divergence | M | `BaselineController`, `ChangeGraphService`, `DivergenceService` | edit → divergence shows it → restore returns the row to baseline |
| W3.2 | ARPG Lootifier (table writes, reroll via `itemEntry`), level-70 budgets | L | `LootifierController`, js | generate + roll back a zone; no orphan rows |
| W3.3 | Quest + Crafting Lootifier table side (award hook stubbed off) | M | 2 controllers | generation + cleanup round-trip |
| W3.4 | Worlds: backup/restore groups, start/stop order, artifacts for `tbc*` + `tbc_admin`; NPC Dev spawn model | L | `WorldStateService`, `WorldArtifactService`, `NpcDev*` | park + resume a scratch world; mangosd comes back and P1 is green |

### Wave 4 — content pipelines, DB side (3 parallel sessions; DBC layouts from fork 4)

| Id | Description | Size | Depends | Exit criterion |
|---|---|---|---|---|
| W4.1 | Spell Creator SQL stage + trainer registration (`npc_trainer`, `SkillLineAbility.dbc` server patch) + Spell Completer data | L | 2.4.3 DBC layouts | a custom spell is trainable in-game on the server side |
| W4.2 | Profession Tuning | M | 2.4.3 DBC layouts | recipe change visible after reload |
| W4.3 | Quest Atlas facts + World Map data (`.map` `s1.4` golden check, DBC-backed areas) + Downloads/addon builder | L | DBC layouts, map check | atlas loads Hellfire Peninsula quests; map Z matches in-game `.gps` at 5 points |

### Wave 5 — generated content

| Id | Description | Size | Exit criterion |
|---|---|---|---|
| W5.1 | Wiki corpus for the cmangos tree, 2.4.3 FrameXML index | M | search returns cmangos files |

### Wave 6 — client-asset features (fork 4 owns; listed for dependency only)

Items 3D + retexture, Retexture Engine, Spell Creator visuals/patch, Weapon Forge, Armor Forge,
Unified Patch, World Editor, World Packs, Game Object models, Armory viewer, Icon/DBC/appearance
endpoints. Their DB halves (forge build services, `custom_*` tables, `.reload item_template`) are
covered by the §3 map and the lints.

### Wave 7 — core-dependent (after MSUI-TBC-Core exposes the feature)

| Id | Needs from core | Web work | Size |
|---|---|---|---|
| W7.1 Bots | SuiBots + bridge + `.bot` commands + `playerbot` schema | `BotBridgeService` (protocol should not change), bot delete cascade rewrite, `BotLogic` data to level 70 / Outland / TBC talents and class-race matrix | XL |
| W7.2 Rates hooks | `.sui rates`, `Rate.XP.LevelCurve` and the other SuiRates keys | re-enable read-back; honor page redesign | S |
| W7.3 Lootifier award hooks | `Lootifiers/` | un-stub | S |
| W7.4 RTS / freeze | SuiWorld RTS + `superui_*` | world creation artifacts on TBC schema | L |
| W7.5 Rotations / raid plans / circuit trace | bridge trace stream | content replacement | M |

### Five biggest packages (web side, excluding fork 4's)

W7.1 Bots (XL) · W2.2 Items (L) · W3.2 ARPG Lootifier (L) · W4.1 Spell Creator SQL stage (L) ·
W3.4 Worlds + NPC Dev (L).

---

## 8. Risks

| # | Risk | Evidence | Mitigation |
|---|---|---|---|
| 1 | Silent wrong-column queries: MariaDB is case-insensitive on column names, so many "renamed" columns keep working while the 8–21 semantic ones per table fail only at run time | §3: `spell_template` 18 curated, `creature_template` 21 | schema lint (W0.2) as a hard gate; P2/P3 probes per page |
| 2 | Semantic, not nominal, changes: `school` value → `SchoolMask` bitmask, appearance bytes packed, honor model, spawn model, GM ladder 0–3 | §3 notes | curated map entries carry a "semantic" flag that forces manual review |
| 3 | Vanilla data baked into code and JSON (level 60, item budgets, instance catalog, bot tables, id ranges) is not caught by any SQL lint | §4 class E rows | explicit E inventory per package; grep gates on `60`-as-level-cap are unreliable, so review by feature |
| 4 | Divergence from the vanilla repo: both forks keep moving (14 core commits and 5 web commits in the last weeks) | git log | keep namespaces; decide a cherry-pick policy (Q2); do wave 0–3 quickly |
| 5 | `og_*` baselines captured after someone edits the TBC world are permanently wrong | §5 | W0.4 before any write-capable page is deployed |
| 6 | Port / unit collisions with the bwl stack; shared MariaDB user can write to vanilla DBs from the TBC app | §6.3 | new ports; consider a separate MySQL user limited to `tbc%` (Q5) |
| 7 | Restart flows: August noted a DynamicObject shutdown assert on SIGINT restart of cmangos mangosd; mangosd is under `screen` | CMANGOS_PORT.md §4 | re-test in W1.4 before W3.4 relies on it |
| 8 | Wave 4 and most of §4.2/4.3 are blocked on 2.4.3 DBC layouts | `DbcService` used by 20 controllers | ask fork 4 to deliver server-DBC field maps first, ahead of MPQ/M2 work |
| 9 | Dynamic SQL sites escape static lint (table/column names built at run time) | Aug list: LootTuner map, Baseline snapshot list, ItemSourceResolver, NpcDevApply | enumerate them in W0.2 and cover each with a probe |
| 10 | My column-usage numbers are heuristic (file-level word match) | §3 method | W0.2 replaces them with a real SQL identifier extractor |

---

## 9. Open questions for the owner

| # | Question | Default if no answer |
|---|---|---|
| 1 | Confirm hard fork (no dual-profile seam, no vmangos regression gate) | hard fork |
| 2 | Cherry-pick policy between MangosSuperUI and MSUI-TBC for emulator-neutral code (viewer JS, forges, bot chat), or fully independent from day one | keep namespaces, cherry-pick by hand when wanted |
| 3 | Is the local Qwen harness of `CMANGOS_PORT.md` §5 still wanted for the mechanical rewrite, or is this done by Claude sessions with the lints as the gate | Claude sessions + lints |
| 4 | Class F scope: which TBC-new surfaces are in the first pass (sockets/gems, extended cost, heroics, arena, titles, Outland map, Jewelcrafting) | fields editable where the table has them; no new pages |
| 5 | Ports and isolation: `:5002` / bridge `3448` / unit `mangossuperui-tbc`, and a dedicated MySQL user restricted to `tbc%` | as proposed, shared `mangos` user |
| 6 | Until fork 4 lands: serve icons from the 2.4.3 MPQs if the reader copes, else from the 1.12 client, else hide | try 2.4.3 first |
| 7 | Server Logs page on TBC: redesign around `logs_anticheat` / `logs_spamdetect`, or remove | hide in wave 2, decide later |
| 8 | Wiki `docs_full`: regenerate for cmangos (needs the generator run) or ship without | ship without until wave 5 |
| 9 | Vanilla content assets (`RaidPlans/`, `Rotations/`, bot tables, era chat packs): carry and mark, or start empty | carry and mark |
| 10 | Who creates `tbc_admin`, the grant, the unit and the sudoers lines (all need root on the box) | owner, from a checklist W0 produces |

# MSUI-TBC port — 02 · Core world content, stock hooks, client-triggered contract

Planning fork 2 of 4 (2026-12-11). Research only. Scope: everything in the VMaNGOS fork
(`~/vmangos`, origin `Yafrovon/SuperUI-Core`, branch `development`, HEAD `07732dbf3` 2026-11-30)
**except `SuperUiContent/SuiBots`** (fork 1), and where it lands in a CMaNGOS-TBC fork
(`MSUI-TBC-Core`, base = stock `cmangos/mangos-tbc` `4f2ce18`, 2026-06-22, at `~/cmangos/source`).

Evidence tags: **[M]** measured this session (git/ssh/information_schema/locator), **[A]** assumed
(protocol knowledge or inference, verify before relying on it).

Working assumptions pending owner answers: MSUI-TBC-Core is a hard fork of mangos-tbc; MSUI-TBC is
a TBC-only fork of the web app; MSUIClient is not ported yet but its whole server-side contract must
exist on the TBC core.

Tooling note: the locator's `core` index was generated 2026-09-08 [M] and trails HEAD by ~3 months
(karting, commander raid, autopilot, rates are missing or stale in it), so core facts below come
from `git diff` / ssh against the live tree, not the locator. The locator was used for web/cli.

---

## 1. Summary

| Fact | Value | Tag |
|---|---|---|
| True fork point | `20389e730` — 2026-04-03, _BLU, "Use new ClientPackets in PlayerBots code (#3323)" (last upstream-authored commit reachable from HEAD; no later upstream merge) | M |
| Fork commits on top | 95 (first owner commit `70519d62e` 2026-06-29; includes 3 merged PRs from MightyDorf) | M |
| `SuperUiContent/` | 74 files, ~62.2K LOC: SuiBots 33.7K (fork 1) · **SuiWorld 28.0K** · **Lootifiers 0.35K** | M |
| Stock files touched outside `SuperUiContent/` | **97 source/build files** in `src/` + 2 extractor files + root CMake (not ~70) ; real delta ≈ 6.9K added lines after ignoring CRLF churn (`Chat.cpp` +42, `Unit.cpp` +102, not 4K/11K) | M |
| New stock-tree files | `Commands/RaidQaCheckpoint.cpp` 943, `Commands/SpecCommands.cpp` 775, `Commands/RaidQaCommands.cpp` 258, `Server/Packets/SuiControl.h` 559, `SuiPortalPackets.h` 77, `SuiRts.h` 44, 3 × `sui-raid-*.json.dist` | M |
| Custom wire | 52 opcode slots, values 828–879 (26 CMSG/SMSG pairs incl. 2 reserved pairs), 16 capability bits, `NUM_MSG_TYPES` 828→880 | M |
| Junk tracked in the fork (do **not** carry over) | `build-cxx20/`, `bot_analysis/`, `engine_analysis/` (≈660K lines JSON), `cube.html`, `Map.cpp.previs`, `PathFinder.cpp.bak-slopefix`, `TargetedMovementGenerator.cpp.prebotclip`, `PlayerBotAI.cpp.pretpfix`, `UpdateData.cpp.bak-msui-20260812` | M |
| CMaNGOS-TBC target | 893 files in `src/game`, C++20, `GLOB_RECURSE` sources, opcode table 0x000–0x423, `MAX_QUEST_LOG_SIZE` 25, sessions keyed by account id, incoming packet cap 0x2800 | M |

**Shape of the job.** SuiWorld is not a self-contained module: it is ~28K LOC of logic plus
~1,900 lines of hooks smeared across 20 opcode handlers, `Player`, `Unit`, `Spell`, `Map`, `Group`
and `WorldSession`. Two ideas carry almost all of the hook surface: **`GetSuiActor()`** (every
handler acts on the body the socket currently drives, not `_player`) and the **tactical-freeze
fence** (`IsSessionGameplayFrozen` / `IsInteractionTargetFrozen` / `IsSuiTacticallyFrozen`). Both
must be re-threaded through CMaNGOS handlers by hand — file names, class layout and the packet
abstraction all differ — so this is a re-implementation guided by the VMaNGOS diff, not a patch
rebase. The logic files (`SuiPossess.cpp`, `SuiTacticalFreeze.cpp`, …) port with API renames.

Hard dependency on fork 1: possession, companions, orders, facts, taxi, freeze-queue, autopilot and
commander raid all operate on **AiBot players on socket-less sessions**. VMaNGOS supplies that
substrate (`PlayerBotMgr`/`PlayerBotAI`/`CombatBotBaseAI`, 7 files touched); stock mangos-tbc has
only the deprecated `PlayerBot/` and the optional `modules/PlayerBots` [M]. Nothing in §5 beyond
rates/lootifier/spell hooks can be exercised until fork 1's "bot session substrate" exists.

---

## 2. Fork point and full stock-hook table

Method [M]: `git diff -w --ignore-cr-at-eol 20389e730 HEAD -- src contrib CMakeLists.txt`, excluding
`SuperUiContent/`, backups and `.dist` JSON. "+N" = added lines, whitespace-insensitive.
Hook kinds: **ACT** = acts as `GetSuiActor()` (driven bot) · **FRZ** = tactical-freeze fence ·
**POS** = possession lifecycle · **RTS** · **RATE** · **LOOT** = lootifier · **SPELL** = Spell
Creator runtime · **BOT** = AiBot support (fork 1 owns the design, listed for completeness) ·
**FIX** = stability fix unrelated to features · **WB** = World Builder tooling.

### 2.1 Handlers (20 files, +1,777)

| File (vmangos `src/game/Handlers/`) | + | Kind | What the hook does | CMaNGOS-TBC landing site |
|---|---:|---|---|---|
| `ItemHandler.cpp` | 294 | ACT FRZ | bag/equip/bank/vendor sell-buy-buyback on the driven bot; errors to the commander; re-snapshot owner-only fields | `Entities/ItemHandler.cpp` |
| `NPCHandler.cpp` | 263 | ACT FRZ RTS | bank, trainer list/buy, gossip, innkeeper bind, stable, spirit healer as the driven bot; hero rez block | `Entities/NPCHandler.cpp` |
| `TradeHandler.cpp` | 161 | ACT FRZ | trade as driven bot; cancel on freeze latch; counterparty fence at accept | `Trade/TradeHandler.cpp` |
| `QuestHandler.cpp` | 136 | ACT FRZ | quest accept/complete/reward as driven bot; held-quests-beyond-slots (PLAN_20 P2) | `Quests/QuestHandler.cpp` |
| `SpellHandler.cpp` | 123 | ACT FRZ | cast/use-item/cancel as driven bot; free-view rules | `Spells/SpellHandler.cpp` |
| `LootHandler.cpp` | 122 | ACT FRZ | loot/money/release as driven bot; `MirrorOwnerPacket` | `Loot/LootHandler.cpp` (TBC loot is `LootMgr`-based — different model) |
| `PetHandler.cpp` | 115 | ACT FRZ | pet action/name/abandon for the driven bot's pet | `Entities/PetHandler.cpp` |
| `MailHandler.cpp` | 112 | ACT FRZ | mail as driven bot; `CMSG_SEND_MAIL` moved to world-thread processing | `Mails/MailHandler.cpp` |
| `GroupHandler.cpp` | 85 | FRZ POS | fence on invite/uninvite/leader/loot-method; roster pushes | `Groups/GroupHandler.cpp` |
| `AuctionHouseHandler.cpp` | 68 | ACT FRZ | AH as driven bot | `AuctionHouse/AuctionHouseHandler.cpp` |
| `TaxiHandler.cpp` | 63 | ACT FRZ | taxi as driven bot, human rides along | `Entities/TaxiHandler.cpp` |
| `MiscHandler.cpp` | 54 | ACT FRZ RTS POS | area trigger, repop, rez, logout fence; teleport breaks possession | `Entities/MiscHandler.cpp` |
| `BattleGroundHandler.cpp` | 43 | FRZ RTS | BG queue fence; hero rez block | `BattleGround/BattleGroundHandler.cpp` |
| `CharacterHandler.cpp` | 33 | ACT FRZ | action bars / login-time state for driven bot | `Entities/CharacterHandler.cpp` |
| `CombatHandler.cpp` | 32 | ACT FRZ | attack swing / sheath as driven bot | `Combat/CombatHandler.cpp` |
| `SkillHandler.cpp` | 28 | ACT FRZ | talent learn / unlearn skill as driven bot | `Skills/SkillHandler.cpp` |
| `MovementHandler.cpp` | 24 | FRZ | movement input ignored while frozen; drain window after forced release | `Movement/MovementHandler.cpp` (already mover-based) |
| `LFGHandler.cpp` | 15 | FRZ | fence | `LFG/LFGHandler.cpp` |
| `ChatHandler.cpp` | 8 | FRZ | emotes fenced, chat stays live | `Chat/ChatHandler.cpp` |
| `DuelHandler.cpp`, `GuildHandler.cpp` | 8, 7 | FRZ | fence | `Entities/DuelHandler.cpp`, `Guilds/GuildHandler.cpp` |

### 2.2 Objects, spells, maps, groups, world

| File | + | Kind | What the hook does | CMaNGOS-TBC landing site |
|---|---:|---|---|---|
| `Objects/Player.cpp` / `.h` | 445 / 33 | POS FRZ RATE LOOT RTS BOT | freeze stop in `Update`; possession break on death / far teleport, keep on near teleport; `Rate.XP.LevelCurve` in XP award; per-source reputation rates; quest reward variant roll; `Quests.MaxHeld` held quests past slot array; RTS world-enter; honor suppression; proxy loot dedupe; in-memory homebind override | `Entities/Player.cpp` (`GiveXP` :2719, `CalculateReputationGain` :6621, `RewardHonor` :6829) [M] |
| `Objects/Unit.cpp` / `.h` | 102 / 12 | FRZ RTS | `m_suiTacticalFreezeRefs`, `m_suiTacticalFreezeStartedMs`, `IsSuiTacticallyFrozen()`; entrant latch after position step; raid telemetry on damage/kill; `SuiRts::OnUnitKill`; autopilot kill note; commander-raid observe | `Entities/Unit.cpp` (`Update` :476) [M] |
| `Objects/Creature.cpp` | 22 | FRZ | frozen creature skips AI/update; commander-raid observation of watched bosses | `Entities/Creature.cpp` (`Update` :732) |
| `Objects/SpellCaster.cpp` / `.h` | 21 / 19 | FRZ | heal telemetry; frozen-source/target suppression | **absent** — CMaNGOS has no `SpellCaster`; heal/damage live on `Unit`/`WorldObject` |
| `Objects/DynamicObject.cpp`, `Totem.cpp`, `Pet.cpp`, `TemporarySummon.cpp` | 6, 8, 4, 5 | FRZ | lifetimes do not tick while owner frozen; DynObjects skip frozen targets | `Entities/DynamicObject.cpp`, `Totem.cpp`, `Pet.cpp`, `TemporarySpawn.cpp` |
| `Objects/GameObject.cpp` / `.h` | 6 / 1 | POS | public pack portal visibility; `GetOwnerGroupId()` | `Entities/GameObject.cpp` |
| `Objects/Object.cpp` | 14 | POS | forced possession refresh sends owner-only fields to the commander | `Entities/Object.cpp` (`BuildValuesUpdate`) |
| `Objects/UpdateData.cpp` | 14 | FIX | force compression above the 0x8000 wire ceiling | `Entities/UpdateData.cpp` — re-verify, do not blind-port |
| `Objects/Corpse.cpp`, `ObjectAccessor.cpp`, `ObjectMgr.cpp/.h`, `Maps/Map.cpp` (part) | 7, 22, 26, – | FIX | corpse row delete ordering; duplicate-corpse boot tolerance; normalized player-name lookup key | CMaNGOS corpse handling differs — re-verify each bug exists |
| `ObjectGuid.cpp` | 19 | FIX | item GUID reuse reserves references in mail/auction/gift/petition | `Entities/ObjectGuid.cpp` — verify generator model first |
| `Spells/Spell.cpp` / `.h`, `SpellDefines.h` | 104 / 6 / 4 | FRZ SPELL | `SuiTacticalFreeze::BlocksEffect`; delayed-hit retry after thaw; `SPELL_CUSTOM_DEFERRED_DEST` (0x4000) deferred-destination missiles; commander-raid cast observation | `Spells/Spell.cpp` (CMaNGOS spell pipeline differs materially: `SpellEvent`, `m_delayMoment`) |
| `Spells/SpellEffects.cpp` | 81 | SPELL LOOT RTS | workshop child spells; deferred-dest totem; crafting variant roll in `DoCreateItem`; portal visibility; hero rez block | `Spells/SpellEffects.cpp` |
| `Maps/Map.cpp` | 30 | FRZ | `SuiTacticalFreeze::UpdateMap`; movement → latch → spells packet ordering | `Maps/Map.cpp` (`Update` :750); threading model is `MapUpdater` |
| `Maps/GridNotifiersImpl.h` | 11 | FRZ | area effects skip frozen units; neutral kart riders | `Grids/GridNotifiersImpl.h` |
| `Maps/MapPersistentStateMgr.cpp` | 6 | BOT | autopilot instance remap | `Maps/MapPersistentStateMgr.cpp` |
| `Maps/PathFinder.cpp`, `Movement/TargetedMovementGenerator.cpp`, `MotionMaster.h` | 7, 30, 6 | BOT | bots avoid steep-slope polys; no wall-clip fall-through; friend access for bot movement generator | `MotionGenerators/PathFinder.cpp`, `TargetedMovementGenerator.cpp`, `MotionMaster.h` (fork 1) |
| `Movement/WaypointManager.cpp/.h`, `WaypointMovementGenerator.cpp` | 41, 2 | — POS | `ReloadPath(id)` for `.npc reloadspawn`; `SuiPossess::OnTaxiLanded` | `MotionGenerators/WaypointManager.cpp` |
| `Group/Group.cpp` / `.h` | 49 / 4 | POS | break possession on leave/disband; roster re-push on every change; roll-won loot noted for autopilot loot council | `Groups/Group.cpp` |
| `HonorMgr.cpp` / `.h` | 20 / 2 | RATE | `HonorMgr::ApplyRate` per award type; `Rate.Honor.RankPoints` | **absent** — TBC has no `HonorMgr`/ranks; see §6 |
| `AuctionHouse/AuctionHouseMgr.cpp` | 11 | POS | anti-snipe IP lock judged by the commander's address | `AuctionHouse/AuctionHouseMgr.cpp` (check the lock exists) |
| `Battlegrounds/BattleGround.cpp`, `Transports/Transport.cpp`, `scripts/.../instance_blackwing_lair.cpp` | 4, 2, 2 | RTS | `SuiHero::BlocksResurrection` | `BattleGround/BattleGround.cpp`; BWL script → ScriptDevAI |
| `QuestDef.h` | 10 | — | documents slot count vs held cap | `Quests/QuestDef.h` (slot count **25** on TBC [M]) |
| `World.cpp` / `.h` | 47 / 9 | RTS RATE LOOT | **session map keyed by `GetSessionKey()` instead of account id**; load worldstate + RTS ruleset before zone scripts and bot load; `SuiRts::Tick`, `SuiKarting::Tick`; 9 new config enums; variant stores load; reload re-applies RTS rate overrides | `World/World.cpp` (`m_sessions[s->GetAccountId()]` :254) [M] |
| `Server/WorldSession.cpp` / `.h` | 15 / 66 | POS | `GetSuiActor()`, `IsSuiCapable`, controlled guid, pull throttles, 26 handler declarations; owner-packet mirror to `SMSG_SUI_PROXY`; logout breaks pairs | `Server/WorldSession.cpp/.h` |
| `Server/WorldSocket.cpp` | 9 | — | per-opcode incoming size cap (commander raid: 40 assignments + 32 KiB JSON); larger send queue for 40-member teleports | `Server/WorldSocket.cpp:184` (cap 0x2800) [M] |
| `Server/Protocol/Opcodes_1_12_1.h`, `Opcodes.cpp` | 86, 55 | — | 52 opcode values + handler registrations | `Server/Opcodes.h` / `Opcodes.cpp` (positional array, see §4.1) |
| `Server/Packets/SuiControl.h`, `SuiPortalPackets.h`, `SuiRts.h` | 559, 77, 44 | — | typed packet structs (`WorldPackets::SuiControl::*`) built on VMaNGOS's ClientPackets framework | **absent** — CMaNGOS reads raw `WorldPacket`; port structs as plain read/write helpers |
| `Chat/Chat.cpp` / `.h` | 42 / 23 | — | command tables (§4.3); player-level dot commands fenced while frozen | `Chat/Chat.cpp` (tables at :534, :607, :946) [M] |
| `Commands/ServerCommands.cpp` | 34 | LOOT SPELL | `.reload quest_variants|crafting_variants|spell_index`; `AssignInternalSpellFlags` on spell reload | `Chat/Level3.cpp` |
| `Commands/CreatureCommands.cpp` | 77 | — | `.npc reloadspawn` | `Chat/Level2.cpp` (`HandleNpcMoveCommand` :1955 is the model) |
| `Commands/SpecCommands.cpp` | 775 | — | `.spec save|load|show|bars|init|respec`, `.testbars` (MSUI_DualSpec) | new file |
| `Commands/RaidQa*.cpp` | 1,201 | BOT | `.group qaelixirs|qarepair|qacheckpoint` raid-lab QA tooling | new files (only with autopilot) |
| `Database/DBCStores.cpp/.h`, `shared/Database/DBCStore.h` | 17, 52 | SPELL | `DBCStorage::MergeNewRowsFrom` + `ReloadSpellIndexStores` (SpellCastTimes/Duration/Radius/Range hot-append) | `Server/DBCStores.cpp`, `shared/Database/DBCStore.h` (class shape matches) [M] |
| `PlayerBots/*` (7 files) | 936 | BOT | AiBot hosting, companions by session key, `.bot addai`, RTS bot cap, talents | fork 1 |
| `LFG/…`, `scripts/ScriptLoader.cpp` | –, 2 | — | `AddSC_sui_karting()` | `AI/ScriptDevAI/system/ScriptLoader.cpp` (`AddScripts` :370) |
| `game/CMakeLists.txt`, `mangosd/CMakeLists.txt`, root `CMakeLists.txt` | 70, 5, 1 | — | explicit source list + include dirs; install 3 JSON `.dist`; C++14→17 | globbed on CMaNGOS; only include dirs + install lines needed [M] |
| `mangosd/mangosd.conf.dist.in` | 48 | RATE | 11 new keys (§5.2); 3 log files defaulted off | `src/mangosd/mangosd.conf.dist.in` |
| `contrib/extractor/System.cpp`, `vmap_extractor/vmapexport.cpp` | 33, 26 | WB | `-m 0,1,800` map filter; numbered patches above patch-2 | CMaNGOS extractor already opens patch-2..5 [M]; map filter absent [M] |

---

## 3. SuiWorld / Lootifiers inventory

LOC measured. "Deps" = VMaNGOS APIs with no 1:1 CMaNGOS equivalent. Port class: **R** rename-level,
**A** adapt (same idea, different API), **D** redesign.

| Module (files) | LOC | What it does | Notable VMaNGOS deps | CMaNGOS-TBC landing / gap | Port |
|---|---:|---|---|---|---|
| `Shared/SuiWorldState` | 72 | boot latch: `characters.superui_worldstate` `mode=rts` → tier-2 mechanics on | `CharacterDatabase` | same API | R |
| `Shared/SuiRates` | 180 | `Rate.XP.LevelCurve` parser + `.sui rates` live readback for the web Rates pages | `sWorld.getConfig` enums | same; honor part changes (§6) | A |
| `CRPG/SuiPossess` | 3,368 | possession grant/release, roster, `SMSG_SUI_PROXY` mirror, snapshot, orders (17 types), member facts, item move, quest facts/acts, giver status/quests, party lead, cam, zone intel, `.sui possess/release/worldstate` | ClientPackets structs; `SMSG_CLIENT_CONTROL_UPDATE` + `CMSG_SET_ACTIVE_MOVER`; update-field layout (vanilla 1.12 fields in snapshot) | CMaNGOS already has `Player::SetMover/GetMover`, `UpdateClientControl`, `Camera` [M] — possession primitive is *better* supported; snapshot/quest-log payloads must be re-specified for 2.4.3 fields (25 quest slots, different `PLAYER_*` offsets) | A (+wire v2) |
| `CRPG/SuiTacticalFreeze` | 1,328 | ref-counted 100 yd freeze field, entrant latch, cooldown/GCD deadline shift, effect boundary, authoritative per-actor action FIFO | absolute-deadline cooldowns; continent thread model; `SpellCaster` | CMaNGOS cooldowns are `TimePoint`-based containers, map threading via `MapUpdater`, spell delay via `SpellEvent` → clock-shift and ordering logic re-derived | **D** |
| `CRPG/SuiCompanion` | 746 | owner's alts logged in on socket-less sessions keeping real account id; `.sui companion` | session map by key; PlayerBotMgr | needs W1 session-key change + fork 1 substrate | A |
| `CRPG/SuiTaxi` | 281 | party flight from Command View | taxi node masks | TBC taxi same shape (more nodes) | R |
| `CRPG/SuiAutopilot` | 11,786 | bot raid leader with no human: pull loop, wipe handling, route runner, loot council, `.autopilot` | AiBotAI internals everywhere; vanilla instance data ids | mechanism ports with fork 1; all route/boss knowledge is vanilla content | A (late) |
| `CRPG/SuiCommanderRaid` | 3,634 | encounter executor driven by client-sent plan (`CMSG_SUI_COMMANDER_RAID`, JSON ≤ 32 KiB) | AiBotAI; Spell cast observation | same as above | A (late) |
| `CRPG/SuiEncounterDefinition`, `SuiRaidPlaybook`, `SuiRaidPrepare`, `SuiRaidSupply`, `SuiRaidTelemetry` | 159, 474, 465, 296, 1,361 | encounter rule model; per-boss JSON playbook; ORDER_PREPARE; ORDER_SUPPLY quartermaster (JSON policy); damage/heal/death telemetry | JSON files beside `mangosd.conf`; item ids in policy are vanilla | code R/A; **data files are vanilla-only** (MC/BWL/Ony) — TBC raids need new authoring | A |
| `RTS/SuiRts` | 505 | RTS boot latch, KV ruleset, honor pool, rate overrides, tick/flush, `.sui rts` | reads `characters.superui_*` | same tables on `tbccharacters` | R |
| `RTS/SuiFactionControl` | 254 | same-faction bot census + non-party control authorization | — | — | R |
| `RTS/SuiHero` | 605 | hero bots, slots, non-respawn, rez blocks | spell rows from `superui_rules_hero`; rez hooks in 6 stock files | rez paths differ (spirit healer, BG, transports) | A |
| `RTS/SuiHonor` | 142 | faction honor pool on kill; suppress bot-on-bot HK | `HonorMgr` | TBC honor is `Player::RewardHonor` | A |
| `Bridge/SuiPortal` | 714 | capability trailer (16 bits), mage-portal prepare/ready handshake, cast-prewarm catalog (6 rows: spells 10059, 11416–11420) | `spell_target_position` | TBC adds Shattrath/Theramore/Stonard portals → catalog `rowCount` grows, version bump [A] | A |
| `Karting/SuiKarting`, `SuiKartingRace` | 98, 1,495 | kart = pack mount spell with `'KART'` dummy marker; race state machine; `CMSG_SUI_KART` | pack spell range 38000–39999 | **range collides with stock TBC spells** (max stock id 53085 [M]) → new range | A |
| `Lootifiers/QuestRewardVariantStore` | 123 | rolls generated variant on quest reward | hard-coded `` `vmangos_admin`.`lootifier_generated_items` `` [M] | make schema name a conf key (`tbc_admin`) | R |
| `Lootifiers/CraftingRewardVariantStore` | 229 | banded variant roll in `Spell::DoCreateItem` | same table, `creature_entry = -1` | same | R |

---

## 4. Client-triggered contract

### 4.1 Opcode space — the one thing that cannot be copied

- VMaNGOS: stock ends at 827; SUI block is 828–879 (0x033C–0x036F) [M].
- CMaNGOS-TBC: stock table is positional `opcodeTable[NUM_MSG_TYPES]`, `NUM_MSG_TYPES = 0x424` (1060) [M].
  Every vanilla SUI value is a **live 2.4.3 opcode** (0x33C `MSG_GM_RESETINSTANCELIMIT` … 0x36F
  `SMSG_LFG_UPDATE_QUEUED`) [M]. The block must move.
- Proposal: `SUI_OPCODE_BASE_TBC = 0x500`, `tbc = 0x500 + (vanilla − 828)` → 0x500–0x533. Preserves
  every relative offset, the two reserved pairs (848/849, 858/859) and the documentation tables;
  leaves 0x424–0x4FF free for upstream growth. `NUM_MSG_TYPES` becomes 0x534 with a gap of
  `Handle_NULL` rows, or (cleaner for rebases) a second small table consulted when
  `cmd >= SUI_OPCODE_BASE_TBC`; `WorldSocket.cpp:184` bound check changes either way.
- Header [A]: 2.4.3 uses the same framing as 1.12 (C→S: u16 BE size + u32 LE opcode; S→C: u16 BE
  size + u16 LE opcode), so 0x5xx fits. Header encryption differs (HMAC-SHA1-seeded key in TBC) but
  that is entirely inside stock CMaNGOS `AuthCrypt`; it only matters to whoever writes a client or
  test harness.
- Processing class: VMaNGOS registers all SUI CMSGs `PACKET_PROCESS_WORLD` (portal pair
  `PACKET_PROCESS_MAP`) [M]. CMaNGOS equivalents: `PROCESS_THREADUNSAFE` (world thread) and
  `PROCESS_THREADSAFE`/`PROCESS_MAP_THREAD` [M]. Freeze ordering ("movement → latch → spells")
  depends on this and must be re-proved on CMaNGOS.
- Incoming size: CMaNGOS rejects packets > 0x2800 (10,240 B) [M]; `CMSG_SUI_COMMANDER_RAID` needs
  ~33 KiB → per-opcode exception, as in the fork.
- Capability handshake stays: zero-guid `CMSG_SUI_CONTROL_REQUEST` → `SMSG_SUI_CONTROL_ACK` with
  trailer `u32 'SUI1'` + `u32 mask`. Recommend bumping the magic to `'SUI2'` (or adding an
  expansion byte) so a 1.12 MSUIClient can never mistake a TBC core for a compatible one [A].

### 4.2 Opcode table

"Stock test" = can an unmodified 2.4.3 client exercise the server path? "GM" = via the equivalent
dot command; "harness" = needs the wire probe (work package W3); "—" = no.
Bodies are specified in `~/vmangos/docs/SUI_WIRE_PROTOCOL.md` (1,132 lines) [M]; only deltas listed.

| Pair (vanilla values) | Cap bit | Handler module | State mutated | 2.4.3 port notes | Stock test |
|---|---:|---|---|---|---|
| `CONTROL_REQUEST` 828 / `CONTROL_RELEASE` 829 / `CONTROL_ROSTER` 831 / `CONTROL_ACK` 832 | — (probe) | SuiPossess | session controlled guid, mover, bot AI hold, `possessed` flag in bridge STATE | grant uses stock `SMSG_CLIENT_CONTROL_UPDATE` (0x159) + `CMSG_SET_ACTIVE_MOVER` (0x26A), both present [M]; ACK layout unchanged | **GM** `.sui possess` / `.sui release` |
| `ORDER` 830 | 2 (faction) | SuiPossess → AiBotAI | bot orders: move/attack/stop/queue/patrol/follow/link/formation ×2/sheath/conscript/dismiss/manual/auto/prepare/supply (0–16; 7 reserved) | payload unchanged; PREPARE/SUPPLY need TBC consumable data | harness |
| `PROXY` 833 / `SNAPSHOT` 834 | — | SuiPossess | none (mirror of bot's owner-only packets + field snapshot) | **payload re-spec**: wraps stock packets and update fields whose layout is 2.4.3, not 1.12 | harness |
| `CAM` 835 | — | SuiPossess | free-cam eye helper position (drives visibility/grid load) | CMaNGOS `Camera` class can replace the helper-unit trick [A] | harness |
| `ZONE_INTEL` 836/837 | — | SuiPossess | none (read) | zone ids differ (Outland) — data only | harness |
| `RTS_STATE` 838/839, `RTS_ACTION` 840/841 | — | SuiRts | `superui_faction`, hubs, heroes, honor pool | ruleset key list shared with web registry | GM `.sui rts` (partial) |
| `FORCE_ROSTER` 842/843 | 2 | SuiFactionControl | none (census, paged) | unchanged | harness |
| `PORTAL_PREPARE` 844 / `PORTAL_DESCRIPTOR` 845 / `PORTAL_READY` 846 / `PORTAL_STATE` 847 | 0, 1 | SuiPortal | portal ticket/lease per GO | catalog grows for TBC portals; fixed sizes 16/92/28/32 B | harness (stock `CMSG_GAMEOBJ_USE` path untouched) |
| 848/849 | — | reserved (dynamic-combat rotation) | — | keep reserved | — |
| `MEMBER_FACTS` 850 / `MEMBER_SPELLS` 851 | 3 | SuiPossess | pull throttle | bag layout: TBC adds keyring growth, same slot model [A] | harness |
| `MEMBER_ITEM_MOVE` 852/853 | 4 | SuiPossess | inventories of two members | unchanged | harness |
| `QUEST_FACTS` 854 / `QUEST_LOG` 855 | 5 | SuiPossess | pull throttle | slot count 20→25; `Quests.MaxHeld` floor 25 | harness |
| `PARTY_QUEST` 856/857 | 6 | SuiPossess | quest status of members | TBC adds daily quests / group quest flags [A] | harness |
| 858/859 | — | reserved (party vendor P4) | — | keep reserved | — |
| `GIVER_STATUS` 860/861, `GIVER_QUESTS` 864/865 | 8, 10 | SuiPossess | none | TBC dialog status enum has more values (daily, repeatable) [A] | harness |
| `PARTY_LEAD` 862/863 | 9 | SuiPossess | group leader / lead body | unchanged | harness |
| `COMPANION` 866/867 | 7 | SuiCompanion | logs alt in on bot session; group join | needs session-key map | **GM** `.sui companion` |
| `PARTY_TAXI` 868/869 | 11 | SuiTaxi | taxi flights of N members | unchanged | harness |
| `TACTICAL_FREEZE` 870/871, `TACTICAL_QUEUE` 872/873 | 12 | SuiTacticalFreeze | freeze refs on every Unit in field; cooldown shift; action FIFO | bodies `u8 version=1`, exact-length checks; keep | harness (no GM path today — add `.sui freeze on|off` in W3) |
| `COMMANDER_RAID` 874/875 | 13 | SuiCommanderRaid | armed encounter plan per group | oversized packet; plan content is per-raid | harness |
| `THREAT` 876/877 | 14 | SuiPossess/threat | none (read of threat list) | still needed: no threat opcodes in mangos-tbc `Opcodes.h` [M] (client threat packets are 3.x [A]) | harness |
| `KART` 878/879 | 15 | SuiKartingRace | race roster/state | new pack spell range | harness |

No addon-message channel is used by MSUIClient for server features [M: only chat-language handling
matches `CHAT_MSG_ADDON`/`LANG_ADDON` in `MSUIClient/`]. The Placer addon (stock `.gobject`/`.gps`)
is web-app scope.

### 4.3 GM / dot commands (RA from the web app, chat from the client)

| Command | Sec | Sent by [M] | Purpose | CMaNGOS-TBC status |
|---|---|---|---|---|
| `.sui possess [name]`, `.sui release` | admin | tester | possession without custom wire | port with SuiPossess |
| `.sui worldstate`, `.sui rts …` | admin | operator | show/set RTS latch, ruleset | port |
| `.sui companion …` | admin | tester | summon/dismiss own alt | port |
| `.sui rates` | admin (console ok) | web `RatesService`, `RatesController` | live readback of effective rates | port; honor rows change |
| `.reload config` | — | web `RatesController`, `ConfigController` | apply conf edits | stock on CMaNGOS |
| `.reload quest_variants`, `.reload crafting_variants` | dev | web `QuestLootifierController`, `CraftingLootifierController` | reload variant stores | port (trivial) |
| `.reload spell_index`, `.reload spell_template` | dev | web `SpellIndexRows`, `SpellCompleterController`; client Spell IDE | hot-append index DBC rows, then spells | **no `.reload spell_template` in mangos-tbc `Chat.cpp`** [M]; spells are `sSpellTemplate` SQLStorage loaded at boot → new reload path (D) |
| `.reload item_template`, `.reload creature_template` | — | web forges, `NpcDevApplyService`; client | hot reload | verify presence on CMaNGOS per table [A] |
| `.npc reloadspawn <guid>` | dev | web `NpcDevApplyService`/`NpcDevController`; client World Builder | re-read one spawn row + its path, re-home live creature | port against CMaNGOS spawn model (`creature`, `creature_movement`, spawn groups) |
| `.bot addai <class> [race] [name]`, `.bot add …` | admin | web `BotSpawnService`, `BotsController` | spawn AiBot | fork 1 |
| `.spec save|load|init|respec` (player), `.spec show|bars`, `.testbars` (GM) | player/GM | players | MSUI_DualSpec | port; TBC has no native dual spec [A] |
| `.autopilot on|off|route|status …` | admin | operator / raid-lab sessions | bot raid leader | with SuiAutopilot |
| `.group qaelixirs|qarepair|qacheckpoint` | admin | raid-lab sessions | QA tooling | with SuiAutopilot |
| stock `.additem`, `.learn`, `.gm`, `.tele`, `.modify money`, `.npc spawn add`, `.reload creature_groups` | — | client creator tools | — | stock; `.npc spawn add` / `creature_groups` are VMaNGOS names → CMaNGOS `.npc add` / spawn groups |

---

## 5. Core-owned schema and config

### 5.1 Tables (live `information_schema`, 2026-12-11) [M]

| DB (vanilla) | Table | Rows | Owner | TBC equivalent |
|---|---|---:|---|---|
| `characters` | `playerbot` — stock table **+8 cols**: `name`, `race`, `class`, `spec_tab`, `active_role`, `level`, `map`, `position_x/y/z` (10 extra vs stock 4) | 149 | core (fork 1) | none — `tbccharacters` has only `playerbot_saved_data` (deprecated PlayerBot) → new table in MSUI-TBC-Core |
| `characters` | `superui_worldstate`, `superui_rules_zone`, `superui_rules_hub`, `superui_rules_hero`, `superui_rules_dungeon`, `superui_faction`, `superui_heroes`, `superui_zone_control`, `superui_dungeon_control` (9) | 0–2 | web app creates (RTS world snapshot); core reads/writes | same DDL on `tbccharacters` (`sql/superui/01_characters_superui_rts.sql` is idempotent) |
| `characters` | `character_spec_test`, `character_spec_action_test` | 17 / 76 | core `.spec` (MSUI_DualSpec) — **new since the August divergence report** | create on `tbccharacters`; drop the `_test` suffix while porting |
| `mangos` | `custom_spell_meta` | 12 | web Spell Creator | create on `tbcmangos` (web scope) |
| `mangos` | `custom_texts` | 0 | native VMaNGOS, app populates | already exists on `tbcmangos` [M] |
| `mangos` | `superui_rts_spell_original[_state]` | absent on live | web RTS dump artifact | same mechanism |
| `mangos` | `tmp_spell` | 0 | manual leftover | do not port |
| `vmangos_admin` | `lootifier_generated_items` (read by core at boot, schema name hard-coded) ; `bot_combat_loadout_queue` + 10 other `bot_*` (fork 1/web) | — | web app; core reads | **`tbc_admin` does not exist yet** [M]; core must read the admin schema name from conf |
| `realmd` | no SuperUI tables | — | — | — |

Also on the box [M]: a parallel lab set `mangos_bwl`, `characters_bwl`, `logs_bwl`,
`vmangos_admin_bwl` (raid-autopilot work) — not part of the port, but proof the stack is already
run as multiple DB sets side by side. VMaNGOS-fork SQL shipped in-repo: `sql/superui/01–03` +
`sql/migrations/20260820120000_characters.sql`, `20260825120000_characters.sql` (playerbot columns).

### 5.2 Config keys added by the fork [M]

| Key | Default | Consumer | TBC mapping |
|---|---|---|---|
| `Rate.XP.LevelCurve` | `""` | `SuiRates::LevelCurveRate` in XP award | keep; composes with CMaNGOS `Rate.XP.Kill/Quest/Explore[.Vanilla|.BC]` [M]; bands to 70 |
| `Rate.Reputation.Kill` / `.Quest` / `.Spell` | 1 | per-source rep rate | keep; hook `Player::CalculateReputationGain(ReputationSource …)` (source enum already there) [M] |
| `Rate.Honor.Kill` / `.Bonus` / `.Quest` | 1 | `HonorMgr::ApplyRate` | keep, re-hook in `Player::RewardHonor` call sites; stock has single `Rate.Honor` [M] |
| `Rate.Honor.Dishonor`, `Rate.Honor.RankPoints` | 1 | vanilla rank system | **drop** (no DKs/ranks in 2.4.3) — or replace with an arena-points rate (owner call) |
| `Quests.MaxHeld` | 100 (min 20, max 1000) | held quests beyond slot array | keep; min becomes 25 |
| `SuiRaidSupply.Policy` | conf-dir `sui-raid-supply.json` | quartermaster | keep |
| `LogFile.Loot/LevelUp/Performance` | defaulted to `""` | — | n/a |
| (hard-coded) admin schema `vmangos_admin`; reads `LoginDatabase.Info`, `PlayerLimit` | — | lootifier stores, companions, RTS caps | add `SuperUI.AdminDatabase.Name = "tbc_admin"`; CMaNGOS key is `LoginDatabaseInfo` [A] |

RTS ruleset KV (in `superui_*`, not conf) [M]: `bots.cap.alliance|horde`, `control.faction_bots`,
`dungeon.enabled`, `hero.enabled`, `hero.slots_fixed`, `honor.enabled`, `honor.suppress_bot_hk`,
`state.flush_ms`, `territory.enabled`, plus `rate.*` overrides.

### 5.3 Data files installed beside `mangosd.conf` [M]

| File | Lines | Content | TBC |
|---|---:|---|---|
| `sui-raid-route.json.dist` | 973 | RouteRunner waypoints/pull order for vanilla raids | new authoring per TBC raid |
| `sui-raid-playbook.json.dist` | 167 | per-boss assignments keyed by creature entry + instance `doneData` ids | new authoring; instance data ids are ScriptDevAI's |
| `sui-raid-supply.json.dist` | 38 | per-role consumable loadout (vanilla item ids) | re-itemize for TBC |
| runtime: `sui-autopilot-cleared.txt`, `sui-autopilot-deferred.txt[.entries]` | — | autopilot state in `run/etc` | same mechanism |

---

## 6. VMaNGOS → CMaNGOS-TBC mapping and gaps

| Concern | VMaNGOS fork | CMaNGOS-TBC | Gap / decision |
|---|---|---|---|
| Source layout | `src/game/{Handlers,Objects,Commands,Group,…}` explicit CMake list | `src/game/{Entities,Chat,Groups,Server,World,…}`, `GLOB_RECURSE` [M] | drop `SuperUiContent/` under `src/game/`; add include dirs; no source list to maintain |
| C++ standard | 14 → 17 (`build-cxx20` experiment tracked) | 20 [M] | none |
| Packet structs | `WorldPackets::…` ClientPackets framework | raw `WorldPacket >>` | re-express `SuiControl.h` as plain structs with `Read/Write`; keep exact-length checks |
| Opcode ids | 828–879 | collide; table to 0x423 | rebase block to 0x500 (§4.1) |
| Session map | keyed by `GetSessionKey()` | keyed by account id (`World.cpp:254`) [M] | port key change — touches kick/duplicate-login/queue logic; high-blast-radius, do first |
| Mover / control | fork-added `GetSuiActor`, mover via stock packets | `Player::SetMover/GetMover`, `UpdateClientControl`, `Camera`, `Unit::TakePossessOf` [M] | use native mover; `GetSuiActor()` ≈ `GetMover()`-derived for Player bodies |
| Bot substrate | `PlayerBots/` (PlayerBotMgr, CombatBotBaseAI) + `IsBot()` | deprecated `PlayerBot/`, optional `modules/PlayerBots`; `Player::isRealPlayer()` [M] | fork 1 decision; SuiWorld needs: socket-less session, `IsAiBot`-style predicate, AI hold/resume |
| `SpellCaster` base | present | absent | fold hooks into `Unit`/`WorldObject` |
| Spell pipeline | `Spell::update` + custom flags | `SpellEvent`, different target-fill/delay code | freeze effect boundary + deferred-dest = redesign |
| Cooldowns | absolute ms deadlines (shiftable) | `TimePoint` cooldown containers [M: `TimePoint` in `Unit.h`] | freeze clock shift re-implemented |
| Map update threading | continents on threads + post-cell scan | `MapUpdater` pool | latch ordering re-proved |
| Honor | `HonorMgr`, CP/RP/ranks/DKs | `Player::RewardHonor`, honor points, arena | 3 of 5 honor rates survive; `SuiHonor` rewired |
| Quest log | 20 slots | 25 slots [M] | wire v2 for `SMSG_SUI_QUEST_LOG`/snapshot |
| Spell store | `spell_template` + `.reload spell_template`; index DBCs hot-merge | `sSpellTemplate` SQLStorage, **no reload command** [M] | new `.reload spell_template` (SQLStorage reload safety) — gates Spell Creator live-apply |
| Custom id ranges | pack spells 38000–39999; creator spells 40000+ | stock TBC spells to **53085**, items to **39656**, creatures to 29095, GOs to 328419 [M] | pick new floors (e.g. spells ≥ 60000; 2.4.3 spell ids are u32 on the wire [A]); shared constant with the web app (`WorldPackContent.SpellIdBase`) — cross-fork decision |
| Spawn reload | `creature` + `creature_movement` per guid | same tables, different columns (`spawndist`, no `path_id`), spawn groups, dynguid | `.npc reloadspawn` rewritten on `HandleNpcMoveCommand` model |
| Zone scripts (RTS territory) | VMaNGOS `ZoneScript` init | `OutdoorPvP` framework | adapt |
| Scripts | `src/scripts` + `ScriptLoader.cpp` | `AI/ScriptDevAI` | `AddSC_sui_karting` registers there |
| Dual spec | fork `.spec` over vanilla talents | no native dual spec in 2.4.3 [A] | port as-is against TBC talent storage |
| Threat to client | custom `SUI_THREAT` | none in 2.4.3 [M/A] | keep custom |
| Extractors | `-m` map filter, numbered patches | patch-2..5 opened [M]; no filter | port filter only (World Builder) |
| Stability fixes | corpse/guid/name-key/update-size/send-queue | different code | audit each; port only where the bug reproduces |

---

## 7. Work packages

Size: S ≤ 2 d · M ≤ 1 wk · L ≤ 3 wk · XL > 3 wk (single focused agent+owner review, compile on
the box). "No-client" = verifiable without a ported MSUIClient.

| Id | Package | Size | Depends on | Exit criterion (verifiable) | No-client |
|---|---|---|---|---|---|
| W0 | **Repo + build skeleton**: fork `cmangos/mangos-tbc`@`4f2ce18` → `MSUI-TBC-Core` (keep `upstream` remote), `src/game/SuperUiContent/{Shared,CRPG,RTS,Bridge,Karting,Lootifiers}` with include dirs, `sql/superui/`, conf section header; separate `~/msui-tbc-core/{source,build,run}`; own systemd units + ports | S | owner answers Q1–Q3 | clean build on the box; boots against a copy of `tbc*` DBs; stock 2.4.3 client logs in; stock cmangos stack still up | y |
| W1 | **Session-key session map** (`World::m_sessions`, add/remove/kick/queue paths) | M | W0 | two sessions sharing an account id coexist in a unit test or a `.sui` debug command; duplicate real login still kicks | y |
| W2 | **Opcode block + capability handshake**: `SUI_OPCODE_BASE_TBC`, table extension, socket bounds, per-opcode size cap, `IsSuiCapable`, ACK trailer; packet structs as plain readers; `docs/SUI_WIRE_PROTOCOL_TBC.md` (v2 deltas) | M | W0 | zero-guid `CONTROL_REQUEST` from the harness returns ACK + `'SUI2'` mask; unknown/oversized packets rejected; stock client unaffected (packet log clean) | y (W3) |
| W3 | **Wire probe**: `.sui wire <opcode> <hex>` GM injector that feeds a CMSG through the session's normal queue and echoes resulting `SMSG_SUI_*` as hex (stock-client/RA usable), plus a headless 2.4.3 login harness reusing MSUIClient `Net/` with TBC auth-crypt for scripted regression | M | W2 | scripted run sends every CMSG in §4.2 and asserts result opcode + length | y |
| W4 | **Rates**: `Rate.XP.LevelCurve`, `Rate.Reputation.*`, `Rate.Honor.Kill/Bonus/Quest`, `.sui rates`, `.reload config` behaviour | S | W0 | `.sui rates` over RA prints effective values; XP/rep/honor deltas measured in-game at 2× match | y |
| W5 | **Lootifier award hooks**: both variant stores, admin-schema conf key, `.reload quest_variants|crafting_variants`, hooks in quest reward + `DoCreateItem` | S | W0; `tbc_admin` exists (fork 3/4) | seeded variant rows → quest turn-in and craft yield variant items; reload picks up new rows | y |
| W6 | **Spell runtime hooks**: `MergeNewRowsFrom` + `.reload spell_index`; **new `.reload spell_template`** for SQLStorage; internal-flag rebuild; `SPELL_CUSTOM_DEFERRED_DEST`; workshop child spells; custom id floors | L | W0; id-range decision | append a custom spell + range row while running, reload, cast it from a stock client without restart | y |
| W7 | **`.npc reloadspawn`** + `WaypointManager::ReloadPath` equivalent | S–M | W0 | edit a spawn row + path in DB, run command, creature re-homes and walks the new path | y |
| W8 | **Possession core** (`SuiPossess` grant/release/roster/ACK, `.sui possess|release`, death/teleport/group/logout breakers, AI hold) | L | W1, W2, fork 1 bot substrate | from a **stock 2.4.3 client**: `.sui possess <bot>` moves the bot, `.sui release` returns control; every breaker returns the right ACK code in the packet log | y |
| W9 | **`GetSuiActor` threading through 20 handlers** (items, bank, vendor, trainer, quests, loot, mail, AH, trade, taxi, pets, talents, stable, bind) + `SMSG_SUI_PROXY`/`SNAPSHOT` v2 | XL | W8 | checklist port of MSUIClient `shared_docs/GAMEPLAY_INTERACTION_CHECKLIST.md` + `POSSESS_LAW.md`: each interaction performed while possessing via stock client mutates the **bot's** inventory/gold/quests, not the commander's | mostly (proxy/snapshot content via W3) |
| W10 | **Orders, facts, party wires**: `ORDER` 0–14, member facts/spells, item move, quest facts/acts, giver status/quests, party lead, cam, zone intel, threat, force roster | L | W8, W3 | W3 script: each CMSG → expected result packet; state change confirmed by DB/`.sui` readback | y |
| W11 | **Tactical freeze + action queue** (field, latch, Unit/Creature/Pet/Totem/DynObject clocks, cooldown shift, effect boundary, handler fence, `.sui freeze`) | XL | W8, W9, W10 | `shared_docs/CRPG_FREEZE_SYSTEM.md` cases scripted via W3 + stock-client observation: frozen units hold pose, cooldowns resume with shifted deadlines, no damage crosses the boundary, trade cannot commit across a freeze | y |
| W12 | **Companions + party taxi + portals** | M | W1, W8 | `.sui companion` summons an alt that joins the group and is not re-stamped in `characters.account`; taxi result packet lists stay-behinds; portal handshake v1 round-trips incl. Shattrath | y |
| W13 | **RTS tier-2** (`SuiWorldState`, `SuiRts`, `SuiFactionControl`, `SuiHero`, `SuiHonor`, territory) | L | W8, W10; web RTS world creation on `tbccharacters` (fork 3/4) | RTS snapshot restored → boot log shows latch; hero rez blocks, bot caps, honor pool observable via `.sui rts` | y |
| W14 | **Dual spec** (`SpecCommands.cpp`, tables without `_test`) | M | W0 | `.spec save/load` swaps talents + bars on a stock client across relog | y |
| W15 | **Karting** (pack spell range, marker, race, script registration) | M | W6, pack content on TBC (fork 3/4) | race start/finish via `.sui wire`; kart spell mounts on stock client | partly |
| W16 | **Raid stack**: commander raid, autopilot, playbook/supply/route, telemetry, RaidQa | XL (+ content) | fork 1 complete, W8–W11 | autopilot clears Karazhan trash to Attumen unattended with `[AUTOPILOT]`/`[TELEMETRY]` evidence | y |
| W17 | **Stability-fix audit + extractor `-m` filter** | S | W0 | written verdict per fix (reproduced/ported, or N/A on CMaNGOS) | y |

Suggested order: W0 → (W4, W5, W7, W17 in parallel; cheap, unblock the web fork) → W1 → W2 → W3 →
W6 → W8 → W10 → W9 → W12 → W11 → W14 → W13 → W15 → W16.
Everything up to W7 needs neither bots nor client and gives the web app's TBC fork a real core to
talk to within the first phase.

---

## 8. Risks

| # | Risk | Why it is real | Mitigation |
|---|---|---|---|
| R1 | SuiWorld is unverifiable until fork 1 delivers bots | possession/orders/freeze all take AiBot players | W8 can start against a *second real character on a bot session* (the companion path) before the full AiBot AI exists; agree the minimal substrate interface with fork 1 first |
| R2 | Freeze correctness on a different engine | VMaNGOS design leans on absolute cooldown deadlines, a specific packet ordering and its thread model; none carry over | treat as redesign with its own spec; keep `CRPG_FREEZE_SYSTEM.md` as acceptance tests; land after possession is stable |
| R3 | Handler drift vs upstream mangos-tbc | ~1,800 lines of hooks in 20 stock handlers = permanent merge conflicts | concentrate hooks into one-line calls (`SuiHooks::Actor(session)`, `SuiHooks::Fenced(...)`) at function heads; keep logic in `SuperUiContent/`; rebase upstream on a schedule |
| R4 | Wire fork between 1.12 and 2.4.3 clients | opcode values, quest slots, snapshot fields and catalog rows all change | one protocol doc with a per-expansion column; shared constants generated from one table; magic bump prevents cross-talk |
| R5 | Custom id ranges collide with stock TBC data | pack spells 38000–39999 and creator spells 40000+ sit inside live TBC spell ids (max 53085) [M] | decide new floors before any content is generated on TBC; single shared constants file for web + core + client |
| R6 | No `.reload spell_template` on CMaNGOS | Spell Creator's live-apply loop depends on it | W6 builds it; fallback is restart-to-apply (capability-flag in the web fork) |
| R7 | Session-key change breaks login/queue edge cases | touches the most security-sensitive map in the server | W1 isolated, tested with duplicate-login and queue scenarios before anything builds on it |
| R8 | Raid autopilot is content, not just code | route/playbook/supply JSON and many tactic assumptions are MC/BWL/Ony | scope W16 as mechanism port + one TBC raid; author the rest later |
| R9 | Three mangosd on one box | 31 GB RAM, 12 GB available, 32 cores, 502 GB free [M]; vmangos `mangosd` unit currently inactive [M] | fine if only two world servers run at once; if all three, budget ~4–6 GB each [A] and distinct ports |
| R10 | Stale reference material | locator `core` index (2026-09-08) and `DB_DIVERGENCE.md` (August) both predate ~3 months of core work | re-index before porting sessions; this document's tables are the current baseline |

---

## 9. Open questions for the owner

1. **Stack placement.** Does MSUI-TBC-Core *replace* the stock CMaNGOS install (reuse `tbc*` DBs,
   ports 3725/8086, RA 3446, units `cmangos-*`), or run as a **third** stack (`~/msui-tbc-core`,
   own DB set e.g. `msuitbc_*`, world 8087 / RA 3447, shared realmd with a second realm row)?
   Recommendation: third stack, keep stock cmangos as the diff/reference server. (Note both confs
   carry `SOAP.Port = 7878`; only vmangos has it enabled today [M].)
2. **Upstream policy.** Hard fork frozen at `4f2ce18`, or periodic rebases onto mangos-tbc? This
   decides how hard to push the "one-line hook" discipline (R3).
3. **Bot substrate** (fork 1's call, but it gates W8+): port VMaNGOS-style `PlayerBots` hosting,
   or build AiBot on `cmangos/playerbots`? SuiWorld only needs a socket-less session, an "is AiBot"
   predicate and AI hold/resume.
4. **Wire compatibility goal.** Should the TBC wire stay byte-identical to the 1.12 wire wherever
   the game allows (so one MSUIClient codebase can target both with an opcode offset), or is a
   clean v2 acceptable? Recommendation: identical bodies + offset, v2 only for quest log/snapshot.
5. **Custom id floors** for spells/items/creatures/GOs on TBC (R5) — pick once, for all three repos.
6. **Honor rates.** Drop `Rate.Honor.Dishonor`/`RankPoints` on TBC, or replace with arena-point /
   honor-point equivalents on the Rates page?
7. **Raid stack scope** (W16): port mechanism only, or include a first TBC raid (Karazhan research
   already exists in `docs/TBC_KARAZHAN_WORLDSPACE_RESEARCH.md`)? And is RaidQa tooling wanted on TBC?
8. **Karting / dual spec / RTS**: all three in the first TBC milestone, or only CRPG (possess +
   freeze) first? They are independent of each other after W8.
9. **Repo hygiene**: confirm the tracked junk listed in §1 is left behind, and that
   `character_spec_*_test` tables lose the `_test` suffix on TBC.

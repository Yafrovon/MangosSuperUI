# MSUI-TBC port — master plan

**Status (2026-12-11):** plan drafted, nothing built. Supersedes `CMANGOS_PORT.md` (2026-08-18,
dual-profile design); its measured facts remain valid background.

**Goal:** port MangosSuperUI (vanilla, VMaNGOS fork "SuperUI-Core") to two new repositories:

- **MSUI-TBC** — hard fork of this web app, converted in place to CMaNGOS-TBC (2.4.3, build 8606).
- **MSUI-TBC-Core** — fork of `cmangos/mangos-tbc` carrying everything in `SuperUiContent` plus the
  stock-file hooks, including the client-triggered surface (possession, tactical freeze / RTS mode,
  orders, companions). The custom client (MSUIClient) is not ported in this plan; every server-side
  feature it triggers must be exercisable from a stock 2.4.3 client, RA, or the wire probe.

Detail lives in the four workstream documents; this file is the order, the gates and the decisions.

| Doc | Scope | Package ids used below |
|---|---|---|
| [docs/tbc-port/01-bots.md](docs/tbc-port/01-bots.md) | SuiBots C++, bot base, bridge, C# BotLogic | `01:B0…B11`, `01:W1…W3` |
| [docs/tbc-port/02-core-world.md](docs/tbc-port/02-core-world.md) | SuiWorld, Lootifiers, stock hooks, SUI opcodes, schema/conf | `02:W0…W17` |
| [docs/tbc-port/03-web-db-ops.md](docs/tbc-port/03-web-db-ops.md) | SQL/schema dialect, ops, page-by-page classes, bootstrap | `03:W0.1…W7.5` |
| [docs/tbc-port/04-client-assets.md](docs/tbc-port/04-client-assets.md) | MPQ/DBC/M2/ADT for 2.4.3, forges, spell pipeline, world editor | `04:G1,G2,F1…F8,P1…P12` |

## 1. Owner decisions (2026-12-11)

| Topic | Decision |
|---|---|
| Web app shape | Hard fork, TBC-only. No `IEmulatorProfile` seam, no vanilla regression burden. |
| Content scope | Mechanism **plus TBC content**: 61–70 rotations/talents, Outland, Draenei/Blood Elf, a first TBC raid plan, TBC-new item/arena surfaces are part of done. |
| Repo creation | Claude creates the working folders; the owner does all git (init/commit/push). |
| Bot base | Decide after inventory → recommendation in §4 (D1). |

## 2. Size of the job (measured 2026-12-11)

| Surface | Scale |
|---|---|
| Web app | ~310K LOC: Controllers 52K, Services 110K, Views 37K, wwwroot/js 87K, BotLogic 27K; 67 controllers |
| Web ↔ DB coupling | 83 emulator tables touched (45 column deltas, 24 missing on TBC, 14 identical); 505 `ConnectionFactory` sites in 90 files; 227 `patch` predicates; 68 app tables in `vmangos_admin` |
| Page classes (55 groups) | 17 schema rewrite only · 9 ops dialect · 10 blocked on the core · 13 dominated by the 2.4.3 client pipeline · 6 vanilla-only concepts to redesign |
| Core fork | Fork point `20389e730` (2026-04-03), 95 commits. `SuperUiContent` 62K LOC (SuiBots 34K, SuiWorld 28K, Lootifiers 0.35K) + ~100 stock files with ~6.9K hook lines + 52 custom opcodes (828–879) |
| Bot base gap | `AiBotAI` derives from VMaNGOS `CombatBotBaseAI` (813 uses of its spell table); none of that exists in CMaNGOS |
| Client formats | All 2.4.3 MPQs open with the managed reader; 28 of 51 DBCs change shape (Spell 173 → 216 fields); client ships only M2 v260–263 and every M2 **writer** is v256-only; ADT/WDT/WMO unchanged; `.map` magic `s1.4`, mmaps v8 |

## 3. Cross-cutting rules (apply to every package)

1. **Ports and names.** The box already runs vmangos, a second vmangos (`*_bwl`: app 5001, bridge
   3445, RA 3447, world 8087) and stock cmangos (RA 3446, world 8086, realmd 3725). MSUI-TBC-Core
   runs as a further stack with its own units and ports; the web app on `:5002`, bridge `3448`.
   The bridge port and every unit/path come from config, never literals.
2. **Custom id floors.** Vanilla ranges collide with stock TBC data (pack spells 38000–39999,
   creator spells 40000+, SpellVisual/Kit bases ~10,000; stock spell max is 53,085 and the wire
   still carries `uint16` spell ids). One shared table of floors for spell / visual / display /
   item / creature / gameobject / ItemSet ids, used by both repos (`04:F4`, `02:W6`).
3. **SUI opcode block.** Every vanilla SUI opcode value is a live TBC opcode. Rebase the block
   (proposed 0x500+) and version the capability handshake (`02:W2`).
4. **Gates, not review, prove correctness.** Schema lint against the live `tbc*` dump and coupling
   lint (`03:W0.2`) gate every web package; the wire probe (`02:W3`) gates every core packet;
   golden files gate every format reader/writer; owner-in-client gates are listed in §6.
5. **Hooks stay thin.** Stock CMaNGOS files get one-line calls into `SuperUiContent`, so upstream
   merges stay possible.
6. **Baselines first.** `og_*` baselines are captured from the pristine TBC world before any
   write-capable page is deployed (`03:W0.4`).
7. Standing repo rules carry over: no commits by agents, no backup files in the tree, diagnostics
   as endpoints, `server-config.json` is owner-maintained, assets from client MPQs on demand.

## 4. Decisions still open (defaults apply if unanswered)

| # | Question | Default / recommendation |
|---|---|---|
| D1 | Bot base | **Raw-port the VMaNGOS base** (`PlayerBotAI`, `PlayerBotMgr` subset, `CombatBotBaseAI`, ~7.4K LOC) behind a compat shim; bridge protocol unchanged. `cmangos/playerbots` as reference only (not yet read — confirm before `01:B2`). |
| D2 | Third stack vs replacing stock cmangos | Separate stack at `~/msui-tbc-core/{source,build,run}` with its own units and ports. It takes over the existing `tbc*` databases (stock cmangos units stopped while it runs); separate DB copies only if asked |
| D3 | Upstream policy for the core | Frozen at `4f2ce18` with an `upstream` remote; rebase only on request |
| D4 | Wire protocol | Byte-identical packets + opcode offset + handshake version `SUI2` |
| D5 | Vanilla raid tactics (MC/BWL/Ony, 273 references in `AiBotAICombat.cpp`) | Park in a separate file, not compiled; first TBC raid is Karazhan |
| D6 | Client target for patches | Stock `Wow.exe` 2.4.3, `enGB` only |
| D7 | Existing vanilla custom content (weapons, armor, spells, world packs) | Start empty; no migration |
| D8 | First core milestone beyond bots | Possession + freeze (CRPG); RTS, dual spec, karting follow |
| D9 | Honor-rank rates/pages | Drop `Dishonor`/`RankPoints`; honor-point and arena rates instead |
| D10 | Folder creation method | `git clone` of the local repos (keeps history for cherry-picks, no remote, no commits); owner adds remotes |
| D11 | Root-only box steps (`tbc_admin` + grant, units, sudoers) | Owner runs them from a prepared script |

## 5. Phases

Three lanes run in parallel throughout; each lane owns disjoint files. **WEB** = DB/ops/pages in
MSUI-TBC. **ASSET** = format and content-creation services in MSUI-TBC. **CORE** = MSUI-TBC-Core on
the box (one writer at a time per build tree; bots and world alternate or use separate build dirs).

| Phase | WEB lane | ASSET lane | CORE lane | Exit |
|---|---|---|---|---|
| **0 Foundation** | `03:W0.1` repo + prune + AGENTS/locator · `W0.2` lints + `column_map` · `W0.3` config rename, paths/ports from config · `W0.4` `tbc_admin` + baselines · `W0.5` deploy + probe skeleton | `04:F1` 2.4.3 client mount · `F4` id floors · probe patch built for `G1`/`G2` | `02:W0`/`01:B0` fork + `SuperUiContent` skeleton + units/ports · `01:B1` hook ledger · `02:W17` stability audit | App boots at `:5002` to the dashboard; core fork builds and a stock 2.4.3 client logs in; lints print baselines |
| **1 Operable server** | Wave 1 (`W1.1–1.4` RA, commands, config editor, process/logs) → Wave 2 (`W2.1–2.5` accounts/players, items, spells, loot read side, DB explorer) | `F2` DBC layout table · `F3` `.map`/mmap golden · `F6` M2 read golden | `02:W4` rates · `W5` lootifier hooks · `W7` reloadspawn · `W1` session-key map · `W2` opcode block · `W3` wire probe · `01:B2` bot base · `B3` `.bot addai` | Every class A/B page passes its probe on live TBC; 10 stub bots online via RA; wire probe round-trips a control request |
| **2 Editing and content** | Wave 3 (`W3.1–3.4` baselines, lootifiers, worlds/NPC dev) → Wave 4 (`W4.1–4.3` spell creator SQL, professions, quest atlas data) · `W7.2`, `W7.3` un-stub | `F5` M2 v260 writers (scope set by `G2`) · `F7` ADT golden · `F8` `Item.dbc` · `P1` spell pipeline · `P6` unified patch · `P12` small readers | `02:W6` spell runtime hooks · `01:B4` SuiWorld header cut · `B5` SuiBots core through the shim | Custom spell trainable and castable in-client; bot sends HELLO + STATE to an unmodified `BotBridgeService` |
| **3 Bots alive, forges back** | `03:W7.1` / `01:W1`, `W2` bot SQL + race/class/home tables · `W5.1` wiki corpus | `P3` Weapon Forge · `P4` Armor Forge · `P7` viewer/Armory · `P8` World Editor · `P10` atlas/world map | `01:B6` movement · `B7` combat · `B8` bridge parity · `02:W8` possession · `W10` orders/facts | All 9 classes solo-grind 1–60 unattended; forged weapon and armor set visible in-client; `.sui possess` works from a stock client |
| **4 CRPG/RTS and TBC content** | `03:W7.4` RTS world artifacts · `W7.5` rotations/raid-plan pages · TBC-new surfaces (sockets/gems, heroics, arena, extended cost) | `P2` spell visuals · `P5` retexture · `P9` world packs · `P11` addons (interface 20400) | `02:W9` actor threading (20 handlers) · `W12` companions/taxi · `W11` freeze · `W14` dual spec · `W13` RTS · `W15` karting · `01:B9` 61–70 authoring · `01:W3` Outland | Freeze cases pass via wire probe; level-70 bot of each class uses TBC spells; a 58+ bot quests in Hellfire |
| **5 Raids** | raid plan UI on TBC data | — | `01:B10` + `02:W16` raid stack, Karazhan plan | 10 bots clear Attumen from a loaded plan |

Critical path: `02:W0` → `01:B2` → `01:B5` → `01:B6∥B7∥B8` → `02:W8` → `02:W9/W11` → raids.
The WEB and ASSET lanes never wait on it until Phase 3.

## 6. Owner-in-client gates

One sitting at a stock 2.4.3 client each; everything else is scripted.

| Gate | Decides | Needed before |
|---|---|---|
| `G1` patch load order (does `Data\patch-N.MPQ` beat `enGB\patch-enGB-2.MPQ`?) | patch naming for every content feature | `P1`, `P6` |
| `G2` does the client render a v256 M2? | whether `F5` (XL) is needed at all | `F5` |
| `F8` custom item visible to a second character | `Item.dbc` design | `P3`, `P4`, `P5` |
| Feature gates | `P1`–`P5`, `P8`, `P9`, `P11`, `F7` final steps | each feature's "done" |

## 7. How the work is run

- One orchestrating session holds this plan; each phase fans out to at most three or four
  sessions/subagents, one per lane or per disjoint package group listed in the workstream docs.
- Every package ends with its exit criterion demonstrated (probe output, lint count, wire probe
  transcript, golden test), and a dated status line appended to the owning workstream doc.
- Risks worth re-reading before each phase: silent semantic drift in the compat shim
  (`01` §8), semantic column renames that only fail at run time (`03` §8), SuiWorld headers
  dragging CRPG/RTS onto the bot critical path (`01:B4`), and the unproven client assumptions
  behind `G1`/`G2` (`04` §6).

## 8. Status log

- 2026-12-11 — scope measured, four workstream inventories written, plan drafted. Nothing built;
  no repos or folders created yet.

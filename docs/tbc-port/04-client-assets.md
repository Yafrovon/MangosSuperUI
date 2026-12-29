# MSUI-TBC port — workstream 04: client-asset pipelines and content creation (2.4.3)

Planning document, 2026-12-11. Research only; nothing was changed in the app, on the box, or in git.

**Working assumptions (owner answers pending):** MSUI-TBC is a hard fork of this repo, converted in
place to TBC-only; the target client is stock 2.4.3 (build 8606). All assets load from client MPQs on
demand.

**Claim marking:** **[M]** = measured in this session (method in §4), **[C]** = read from the code or a
design doc in this repo, **[A]** = assumed from general format knowledge and not yet proven here.

---

## 1. Summary

1. **The read side is mostly done already.** The managed MPQ reader opens all ten 2.4.3 archives
   (including the 3.6 GB `common.MPQ`) and extracts DBC, M2, ADT, WMO and BLP from them without a
   codec failure [M]. `M2Reader` already parses v260–263 [C]. This is the August import-lane work
   paying off.
2. **The write side is the real job.** Every M2 writer and patcher is strict v256
   (`RawM2Document`, `M2BinaryValidator`, `DonorScaffoldWriter`, `M2VariableTopologyBuilder`,
   `M2ParticlePatcher`, `M2EmitterParser`, `M2TextureParser`) [C]. The 2.4.3 client ships **no v256
   model at all** — a 1,633-file sample is v260 78 %, v261 6 %, v262 7 %, v263 8 % [M]. Whether the
   2.4.3 client will load a v256 file is unproven; assume not [A].
3. **DBC record shapes change for 28 of the 51 tables compared; 23 keep their size; 5 more are new
   in 2.4.3** [M]. Spell.dbc goes 173 → 216 fields, and every localized string block widens from
   9 to 17 fields. Unchanged in size among the tables the app reads: CharSections, CharHairGeosets,
   SkillLineAbility, SpellVisualEffectName, SpellIcon, ItemVisuals, ItemVisualEffects, Light,
   LightParams, LightIntBand, LightFloatBand, GroundEffectTexture, GroundEffectDoodad,
   AnimationData, Talent, WorldMapOverlay. Equal size is not proof of equal semantics.
4. **Terrain and world formats barely move.** ADT v18, WDT v18, WMO v17, per-chunk MCLQ liquid (no
   MH2O) on both Azeroth and Outland tiles [M]. Server `.map` magic is `s1.4` instead of `z1.4`, mmap
   version 8 instead of 6, vmap magic `VMAP_7.0` on both [M].
5. **The lane model inverts.** Today: vanilla is native, TBC and WotLK are imported and
   down-converted to v256. On a 2.4.3 target the TBC lane *is* the native lane (and vanilla art is
   already in the 2.4.3 client, re-exported as v260 [M]); only the WotLK lane still converts, and its
   output becomes v260–263 instead of v256.
6. **New client-side obligations appear:** `Item.dbc` exists on 2.4.3 (4 fields) and custom items
   very probably need a row in it [A]; DBCs live only in the locale archives [M], so the patch load
   order between `Data\patch-N.MPQ` and `Data\enGB\patch-enGB-N.MPQ` decides whether our DBC edits
   win — this is the first in-client gate.
7. **Spell id headroom shrinks.** Stock 2.4.3 Spell.dbc tops out at 53,085 [M] and CMaNGOS-TBC still
   sends spell ids as `uint16` in `SMSG_INITIAL_SPELLS` [M], leaving 12,449 ids for custom spells
   (vanilla stock tops out near 33,400 [A]; the live vanilla box already uses ids up to 50,025 [M]).

Rough size: 3 XL, 5 L, 9 M, 7 S packages (§5). Four in-client gates need the owner at a 2.4.3 client.

---

## 2. Format layer

"Reusable" names code that already does the 2.4.3 job or most of it.

| Component | 1.12 anchor today (file refs) | 2.4.3 requirement | Reusable existing code | Verified |
|---|---|---|---|---|
| **MPQ read** — `Services/SuperUiMPQ/MpqArchive.cs` | Header comment says "v1 only"; `Open` (75-128) reads a 32-byte header and 32-bit table offsets | 2.4.3 archives carry the 44-byte extended header (`wFormatVersion=1`) [M]. All are < 4 GB, so the 32-bit fields are sufficient and the reader works unchanged [M]. Add an explicit guard: fail loudly if the hi-word table offsets (header +36/+38) or the hi-block table offset (+32) are non-zero | `MpqArchive` as is | **y** — 10/10 archives opened, DBC/M2/ADT/WMO/BLP extracted |
| **MPQ mount** — `SuperUiMPQ/MpqReaderService.cs` | `Initialize` (177-251) enumerates `*.MPQ` in the top directory only; config `Vmangos:ClientDataPath`; default `/home/wowvmangos/wowclient/Data` | 2.4.3 keeps every DBC, the icons and FrameXML in `Data\<locale>\*.MPQ` [M]. Mount must add the locale folder, skip `speech-*` | `LegacyMpqSource.EnsureMountedLocked` (288-373) already does exactly this enumeration, including the client-root → `Data` fallback | y (same enumeration used by the probe) |
| **Patch order** — `SuperUiMPQ/MpqPatchOrder.cs` | Ranks `patch-N` and `patch-xxXX-N` both as 2,000,000 + N | Same model. Whether the *client* orders `patch-5.MPQ` above `patch-enGB-2.MPQ` is unproven [A] — gate G1 | `MpqPatchOrder` as is | n (client side) |
| **Live/skip patch names** — `MpqReaderService.IsSkipped`/`IsLivePatch` (151-161) | Skips `patch-Z/M/3`; live `patch-4/5/6`. Literal names appear 190× across cs/cshtml/js (`patch-4` 73, `patch-Z` 57, `patch-3` 30, `patch-5/6/7` 20) [M] | Stock 2.4.3 already owns `patch.MPQ` and `patch-2.MPQ` [M], same as 1.12 — `patch-3..7` and letters stay free. Keep the numbering; move the names into one constants class during the fork so they stop being literals | — | y (stock names) |
| **MPQ write** — `SuperUiMPQ/MpqArchiveWriter.cs`, `MpqBuilderService.cs` | Writes format v1 (32-byte header), zlib sectors, `(listfile)` | Probably unchanged: the 2.4.3 client is expected to read v1 archives [A] — gate G1 | writer as is | n |
| **DBC read** — `Services/DbcService.cs` (1,538 lines), `DbcService.Professions.cs`, `WowDbcFile.cs` | Per-table hand-coded offsets, e.g. ItemDisplayInfo "23 fields, 92 bytes" (581), GameObjectDisplayInfo "12 fields" (672), SpellRange "22 fields" name at field 4 (768-796), Spell "173 fields, 692 bytes" (808), HelmetGeosetVisData "6 fields × 24 bytes" (85); default path `/home/wowvmangos/vmangos/run/data/5875/dbc` (531) | Per-table 2.4.3 field maps (§4.2). Recommend one declarative layout table per DBC instead of 30 scattered offset sets, since the fork is TBC-only | The generic `ReadDbcFile` and the field-histogram diagnostic (`DbcService` 408-483) are layout-neutral | n |
| **DBC write** — `Services/DbcWriterService.cs` | "Generic WDBC round-trip for vanilla 1.12.1"; generic by field index | Generic; works on any WDBC. Callers pass field indexes, so callers are what change | as is | n |
| **ItemDisplayInfo layout** — `Services/ItemDisplayInfoLayout.cs` | Detects 23-field (component base 14) vs 25-field (base 15) | 2.4.3 is 25 fields / 100 bytes [M]; the class's own comment table needs a 2.4.3 row and `DetectComponentBase` must be proven on a stock 2.4.3 file (the second-icon column question) | `ItemDisplayInfoLayout` | n |
| **Spell column map** — `SpellServices/SpellDbcColumnMap.cs` | `FieldCount = 173`; map derived by comparing 21,693 stock rows of `spell_template` against Spell.dbc | Re-derive for 216 fields vs the 186-column CMaNGOS `spell_template` (which follows the DBC layout, so this should be near-mechanical) | The derivation method and `/SpellCompleter/ColumnMapCheck` | n |
| **Server-side DBC** | App patches the vmangos `data/5875/dbc` copies (`Vmangos:DbcPath`, `ArmorForge:ServerDbcPath`, `*:CleanDbcPath`) | CMaNGOS reads 185 DBCs from `run/data/dbc` [M]; spells come from SQL `spell_template`, not Spell.dbc [M]; `ItemSet.dbc`, `SkillLineAbility.dbc`, `Item.dbc`, `Talent.dbc` are read from disk [M]. Same patch-and-restart pattern, different path and layouts | existing clean-copy + patch flow | n |
| **BLP read** — `Services/VanillaBlpService.cs`, `SuperUiMPQ/BlpDecoder.cs` | BLP2 palettized + DXT1/3/5 | 2.4.3 is BLP2 with the same encodings in every sample (`enc=1` palettized, `enc=2` DXT) [M] | as is (rename only) | y (headers), n (pixel parity) |
| **BLP write** — `Services/BlpWriterService.cs` | BLP2 DXT / palettized | Unchanged [A] | as is | n |
| **M2 read** — `M2Handlers/M2Reader.cs` | Header comment says "vanilla v256"; version-gated for ≥ 260 at 720 (bone record +4 bytes), 1022 (submesh 48 vs 32 bytes), 1218/1375/1529 (compressed int16 quaternions, 8 vs 16 bytes); rejects ≥ 264 (506) | Already correct for v260–263 [C]. Needs golden tests on 2.4.3 samples of each of v260/261/262/263 | `M2Reader` | partly (headers parsed in probe; import lanes proven in August) |
| **M2 FX read** — `M2Fx/M2FxReader.cs`, `M2FxManifest.cs`, `ItemVisualEffects.cs` | Decodes ≤ v263 tracks (28-byte M2Track); particle record 504 bytes "measured on the 1.12 and 2.4.3 clients" (`M2Reader` 1592) | Same record shapes ≤ v263 [C] | as is | n |
| **M2 write / patch** — `WeaponForge/RawM2/*` (10 files), `WeaponForge/DonorScaffoldWriter.cs`, `WeaponAssetCompiler.cs` (240), `M2Handlers/M2ParticlePatcher.cs` (195), `M2EmitterParser.cs`, `M2TextureParser.cs` | All emit or require v256: `RawM2Document.Parse` rejects ≠ 256 (166); `M2BinaryValidator` errors on ≠ 256 (21); `M2ParticlePatcher` returns on ≠ 256 (195) | Emit and patch v260 (the dominant stock version): 48-byte submesh, 112-byte bone with compressed quaternions, same header and inline views. Either retarget the writers or add a v256 → v260 up-converter as the last step of every lane | `M2Reader`'s version gates document every delta; `M2WotlkReader` shows the pattern for a second layout | n |
| **M2 WotLK read** — `M2Handlers/M2WotlkReader.cs` | v264 → neutral `M2Model` | Unchanged; its consumers now write v260 instead of v256 | as is | n |
| **Character model / skin** — `CharacterModelService.cs`, `CharacterSkinCompositor.cs`, `BodyAtlasTextureService.cs`, `SkinnedGlbWriter.cs`, `GlbWriter.cs` | Race list ends at `"Scourge"` (`CharacterModelService` 51); `RaceNameToId` covers 8 races | Add Blood Elf (10) and Draenei (11). Character models are v263, 1.6–3.0 MB [M]. `CharSections` layout unchanged (10 fields) [M]; `CharacterFacialHairStyles` 9 → 11 fields and `HelmetGeosetVisData` 6 → 8 fields [M] | readers already handle v263; GLB writers are version-neutral | n |
| **Game object models** — `GameObjectModelService.cs` | GameObjectDisplayInfo 12 fields | 18 fields [M]; model name still field 1 [A] | as is after offset check | n |
| **ADT read** — `AdtTerrainReader.cs` (2,057 lines), `WorldPacks/AdtDocument.cs` | v18, MCLQ liquid | v18, MCLQ still present, no MH2O [M]. Outland MCNK shows flag `0x8000` and omits MCSH when there is no shadow [M] — handle absent sub-chunks by header offsets, not by fixed order | as is, plus Outland golden tiles | y (chunk structure) |
| **ADT write** — `AdtPatcherService.cs` (826 lines) | v18 MDDF/MODF insertion, MHDR/MCIN offset fix-up | Same chunk model [M]. Golden round-trip on one Azeroth and one Outland tile before enabling | as is | n |
| **WDT / WMO** — `WdtReader.cs`, `WmoReader.cs` | WDT v18, WMO v17 | Identical versions [M] | as is | y (versions) |
| **Server map** — `VmangosMapParser.cs`, `HeightMapService.cs` | `MAP_VERSION = "z1.4"` hard check (`HeightMapService` 19, 100-105) | `s1.4` [M]; header ints after the magic look the same (`0x28`, `0x08`) [M] but the area/height/liquid block layout must be golden-checked against in-game `.gps` | parser body | n |
| **Collision** — `VmapCollision.cs` | `VMAP_7.0` | `VMAP_7.0` on CMaNGOS-TBC too [M] | as is | y (magic) |
| **Nav mesh** — `WorldPacks/WorldPackNavMesh.cs`, MoveMapGen invocation | mmap v6 | mmap v8 (`MMAP_VERSION 8`, header bytes `MMAP 07 00 00 00 08 00 00 00`) [M]; generator is the CMaNGOS one | invocation wrapper | n |
| **Minimap** — `MinimapTileService.cs`, `WorldPacks/WorldPackMinimap.cs` | `Textures\Minimap\md5translate.trs` | Same file, same `dir:` / tab-separated format, served from `patch-2.MPQ` [M] | as is | y |
| **Light tables** — `LightTables.cs` | Light 12, LightParams 9, IntBand 34, FloatBand 34 fields | Record sizes identical [M]; `LightSkybox` 2 → 3 fields [M]. More rows (Outland) | as is | y (sizes) |
| **Ground effects** — `GroundEffectTables.cs` | GroundEffectTexture 7, GroundEffectDoodad 3 fields | Identical sizes [M] | as is | y (sizes) |

---

## 3. Features on top

Size is the 2.4.3 conversion effort for the client-asset part only. "Core/DB" names what the feature
needs from MSUI-TBC-Core or the `tbc*` databases (owned by the other planning forks).

| Feature | Formats it depends on | Core / DB dependency | Size |
|---|---|---|---|
| **Spell Creator / PatchBuilder** (`PatchBuilderService.cs` 2,374 lines, `SpellCreatorService.cs`) | Spell.dbc 216, SpellIcon, SpellVisual 25, SpellVisualKit 38, SpellVisualEffectName, SkillLineAbility, M2 particle patch, BLP write, MPQ write | `spell_template` (186 cols, DBC-shaped), `npc_trainer`, server `SkillLineAbility.dbc`; trainer wrapper spell 1173 logic (`PatchBuilderService` 129, 968-1006) must be re-checked — TBC trainers may teach the spell directly [A] | XL |
| **Spell Completer** (`SpellCompleterController.cs`, `CompleterStore.cs`) | Spell.dbc column map, tooltip formatter | `spell_template` | M |
| **SpellDNA / visual cloning** (`SpellDnaService.cs`, `SpellVisualCloner.cs`) | SpellVisual 16 → 25 fields, Kit 35 → 38 fields, M2 emitters | none | L |
| **Unified patch + pending queue** (`Services/UnifiedPatch/*`) | MPQ write, DBC write, lane contributions | deploy of server DBCs to `cmangos/run/data/dbc`, restart of `cmangos-mangosd` | M |
| **Weapon Forge** (`Services/WeaponForge/*`, 50 files; controller 5 partials) | M2 write, ItemDisplayInfo 25, ItemVisuals, **Item.dbc**, BLP, SoundEntries/ItemGroupSounds | `item_template` (TBC columns, sockets), id reservation | L (after M2 write) |
| **WeaponGen** (ComfyUI / TRELLIS image → 3D; `GlbWeaponImporter`, `WeaponNormalizer`, `UvPreservingDecimator`) | GLB in → M2 out | none | S (inherits the M2 writer) |
| **Armor Forge** (`Services/ArmorForge/*`, 22 files) — painted, modelled, cloak, authored lanes; tier sets | ItemDisplayInfo 25, **ItemSet.dbc 45 → 53 fields**, HelmetGeosetVisData 8, component M2 (shoulders, helms per race+sex incl. BE/Dr), body textures, **Item.dbc** | `item_template.itemset`, server `ItemSet.dbc` | L |
| **Retexture Engine** (`Services/ItemServices/*`, `RetextureEngineController`) | BLP read/write, ItemDisplayInfo, patch-4 | `item_template` display ids | M |
| **CustomDisplayRegistrar** | ItemDisplayInfo layout, display-id allocation | — | S |
| **Character viewer / Armory / Items character panel** (`wwwroot/js/character-viewer/*` 18 files, `ArmoryController`, `CharacterAppearanceController`) | Character M2 v263, CharSections, hair/facial geosets, helmet visibility, skin compositor | `characters` equipment + appearance bytes (TBC layout) | M |
| **World Editor** (`WorldEditorController.cs` + `.Collision`, `wwwroot/js/worldeditor/*` 20 files) | ADT read/write, WMO, WDT, vmap, `.map`, lights, ground effects, patch-Z | `.gobject` / spawn tables, MoveMapGen + vmap rebuild on the CMaNGOS toolchain | L |
| **World Packs** (`Services/WorldPacks/*`, 23 files) | ADT documents, minimap, world map, nav mesh, DBC (Map 42 → 125 fields, AreaTable 25 → 35, WorldMapArea 8 → 9) | quest/spawn overrides against TBC schema | L |
| **Worlds / RTS world creation artifacts** (`WorldArtifactService`, `RtsWorldCreationService`, `RtsHeroSpellWorldStore`) | DB dump artifacts; `CREATE TABLE … LIKE spell_template` | RTS core module in MSUI-TBC-Core; `superui_*` tables | M (asset side is small; gated on core) |
| **Quest Atlas** (`Services/QuestAtlas/*`) | WorldMapArea, AreaTable, minimap relief, `.map` heights | `quest_template` (TBC shape) | M |
| **World map / bot map** (`WorldMapController`, `worldmap.js`, `botmap.js`) | WorldMapArea 9 fields, WorldMapOverlay (unchanged 17), world-map BLPs (in locale archive [M]) | positions | S |
| **Icon / Dbc controllers, item and spell browse** | SpellIcon, ItemDisplayInfo icon field, BLP | sockets / gems / suffix columns for display | S |
| **Instances / loot browser art** (`InstanceCatalog.cs`) | Map.dbc, AreaTable | instance tables | S |
| **Downloads / addons** (`wwwroot/addons`: `MSUI_DualSpec`, `MSUI_LootBrowser`, `MagnosSuperUI_Placer`; `wwwroot/js/addonbuilder`) | `.toc` `## Interface: 20400` [M], Lua 5.1 and the 2.4.3 secure/taint model [A] | core-side addon channel handlers | M |
| **Wiki Lua** (`WikiController.Lua.cs`) | FrameXML read from the locale archive [M] | — | S |
| **JS model/FX viewers** (`m2fx.js`, `m2particles.js`, `geoset-rules.js`, `race-appearance.js`, `tier-sets.js`) | Consume GLB + manifest, so format-neutral; race and geoset tables are 1.12 data | — | S–M |
| **Profession tuning art side** (`DbcService.Professions.cs`, `ProfessionTuningStore`) | SkillLine 22 → 38 fields, SkillLineAbility (same size), Spell.dbc reagents | recipes in `spell_template` | S |

---

## 4. Empirical probe results

### 4.1 Method

- **MPQ headers:** Python script reading the first 44 bytes of every archive in the local Desktop
  clients (`World of Warcraft 2.4.3\Data`, `WoW Vanilla\Data`).
- **DBC headers and max ids:** Python over SSH (read-only) on the box:
  `~/cmangos/run/data/dbc` (185 files, stock 2.4.3 extract) and `~/vmangos/run/data/5875/dbc`
  (159 files; note this copy carries the app's custom rows).
- **Map / mmap / vmap magics:** `xxd` of the first bytes of one file per type in
  `~/cmangos/run/data` and `~/vmangos/run/data` (read-only).
- **Archive content:** a throwaway console project in the session scratchpad that compiles the
  repo's own `MpqArchive.cs`, `MpqCrypto.cs`, `PkwareExplode.cs`, `MpqPatchOrder.cs` (linked, not
  copied; nothing built into the repo) and mounts the local 2.4.3 `Data` folder plus `enGB`. It read
  DBC headers from the client, twelve named M2s, a version histogram over every ~9th `.m2`/`.mdx`
  name in the listfiles, chunk lists of ADT/WDT/WMO files, and BLP headers.
- **Core facts:** `grep` in `~/cmangos/source/src/game` (read-only).

### 4.2 Results

**MPQ**

| Client | Archives | Header | Note |
|---|---|---|---|
| 2.4.3 | 4 in `Data` + 8 in `Data\enGB` | all `hdr=44, wFormatVersion=1` | largest `common.MPQ` 3,603 MB (< 4 GB) |
| 1.12 | 13 | base archives `hdr=32, ver=0`; `patch.MPQ`, `patch-2.MPQ`, `backup.MPQ` `hdr=44, ver=1` | the reader has been opening v1-extended headers on vanilla all along |

Managed reader on 2.4.3: 10/10 non-speech archives opened; 1,633 of 1,638 sampled models read
(5 listfile names did not resolve); zero unsupported-codec exceptions.

**Where files live in 2.4.3:** every DBC resolved from `patch-enGB-2.MPQ` or `patch-enGB.MPQ`;
icons and FrameXML from `patch-enGB.MPQ`; world-map art from `locale-enGB.MPQ`; models and terrain
from `common.MPQ` / `patch.MPQ`; `md5translate.trs` from `patch-2.MPQ`.

**DBC record shapes (fields / record bytes), 1.12 → 2.4.3**

| DBC | 1.12 | 2.4.3 | Changed |
|---|---|---|---|
| Spell | 173 / 692 | 216 / 864 | yes |
| ItemDisplayInfo | 23 / 92 | 25 / 100 | yes |
| ItemSet | 45 / 180 | 53 / 212 | yes |
| SpellVisual | 16 / 64 | 25 / 100 | yes |
| SpellVisualKit | 35 / 140 | 38 / 152 | yes |
| SpellRange | 22 / 88 | 38 / 152 | yes (locale widening) |
| SkillLine | 22 / 88 | 38 / 152 | yes (locale widening) |
| CharacterFacialHairStyles | 9 / 36 | 11 / 44 | yes |
| HelmetGeosetVisData | 6 / 24 | 8 / 32 | yes |
| CreatureDisplayInfo | 12 / 48 | 14 / 56 | yes |
| CreatureDisplayInfoExtra | 19 / 76 | 21 / 84 | yes |
| CreatureModelData | 16 / 64 | 24 / 96 | yes |
| GameObjectDisplayInfo | 12 / 48 | 18 / 72 | yes |
| ChrRaces | 29 / 116 | 69 / 276 | yes |
| ChrClasses | 17 / 68 | 58 / 232 | yes |
| Map | 42 / 168 | 125 / 500 | yes |
| AreaTable | 25 / 100 | 35 / 140 | yes |
| WorldMapArea | 8 / 32 | 9 / 36 | yes |
| Faction | 37 / 148 | 53 / 212 | yes |
| TalentTab | 15 / 60 | 23 / 92 | yes |
| SpellItemEnchantment | 24 / 96 | 34 / 136 | yes |
| ItemClass / ItemSubClass | 12 / 28 fields | 20 / 44 fields | yes |
| TaxiNodes / TaxiPathNode | 16 / 9 fields | 24 / 11 fields | yes |
| SpellFocusObject | 10 | 18 | yes |
| ItemRandomProperties | 16 | 24 | yes |
| LightSkybox | 2 | 3 | yes |
| SoundEntries | (not compared) | 29 / 116 | — |
| CharSections, CharHairGeosets, SkillLineAbility, SpellVisualEffectName, SpellIcon, ItemVisuals, ItemVisualEffects, WorldMapOverlay, Light, LightParams, LightIntBand, LightFloatBand, GroundEffectTexture, GroundEffectDoodad, FactionTemplate, Talent, SpellCastTimes, SpellDuration, SpellRadius, AnimationData, TaxiPath, Lock, CharStartOutfit | same | same | no (size only) |
| Item, GemProperties, ItemExtendedCost, TotemCategory, ItemRandomSuffix | absent | 4 / 5 / 14 / 20 / 25 fields | new in 2.4.3 |

Client DBC headers read through the MPQ reader match the server-extracted set for every table read
both ways (19 tables).

**Max stock ids, 2.4.3:** Spell 53,085 · ItemDisplayInfo 51,926 · SpellVisual 11,460 ·
SpellVisualKit 10,778 · SpellVisualEffectName 4,413 · SpellIcon 2,717 · ItemSet 752 ·
CreatureDisplayInfo 25,958 · ItemVisuals 169 · ItemVisualEffects 195 · SkillLineAbility 17,514 ·
GameObjectDisplayInfo 8,005.
The live vanilla box's custom ranges (SpellVisual 10,011, Kit 10,018, EffectName 10,024, SpellIcon
60,001, ItemSet 5,199, CreatureDisplayInfo 71,000) show the app's current allocation bases; the
SpellVisual and SpellVisualKit bases (≈10,000) **collide with stock 2.4.3 ids** and must move.

**M2**

| Sample | Version | Source archive |
|---|---|---|
| `Sword_1H_Long_A_01.m2` (vanilla-era art) | 260 | common.MPQ |
| `LShoulder_Plate_A_01.m2`, `Helm_Plate_RaidWarrior_D_01_BeF.m2` | 260 | common.MPQ |
| `Fireball_Missile_High.m2`, `Frostbolt.m2` | 260 | common.MPQ |
| `Murloc.m2` | 262 | patch.MPQ |
| `HumanMale.m2`, `BloodElfFemale.m2`, `DraeneiMale.m2` | 263 | patch.MPQ |
| Histogram, 1,633 of 14,740 listed models | v260 = 1,279 · v261 = 101 · v262 = 119 · v263 = 134 · **v256 = 0** | all |

**Terrain / world**

| File | Result |
|---|---|
| `Azeroth_32_48.adt` | MVER 18; MHDR, MCIN, MTEX, MMDX, MMID, MWMO, MWID, MDDF, MODF, MCNK…; MCNK sub-chunks MCVT, MCNR, MCLY, MCRF, MCSH, MCAL, MCLQ, MCSE |
| `Expansion01_30_30.adt` (Outland) | MVER 18; same top-level chunks; MCNK flags `0x8000`; MCSH absent; MCLQ present |
| `Azeroth.wdt`, `Expansion01.wdt` | MVER 18; MPHD(32), MAIN(32768), MWMO |
| `Stormwind.wmo` root / `_000` group | MVER 17; MOHD, MOTX, MOMT, MOGN, MOGI, MOSB, MOPV / MOGP |
| CMaNGOS `.map` | `MAPS` + `s1.4` (vmangos: `MAPS` + `z1.4`) |
| CMaNGOS `.mmtile` | `MMAP`, Detour 7, mmap version **8** (vmangos: **6**) |
| CMaNGOS vmap | `VMAP_7.0` (same constant in vmangos reader) |

**BLP:** all samples `BLP2`, type 1; icon `enc=2` (DXT) 64×64 with 17 mip slots; Blood Elf skin
`enc=1` (palettized) 256×256; world-map tile DXT 256×256.

**Client / core facts:** `FrameXML.toc` declares `## Interface: 20400`. CMaNGOS-TBC
`Player::SendInitialSpells` writes `uint16` spell ids. CMaNGOS loads spells through
`SQLStorage sSpellTemplate(SpellEntryfmt, "id", "spell_template")`; `Item.dbc` is read with format
`niii`.

---

## 5. Work packages

Size: S ≤ 1 session, M 2–3 sessions, L about a week of sessions, XL more. "Gate" = needs the owner at
a 2.4.3 client. Packages in the same group have no dependency on each other and can run as parallel
sessions; file ownership is disjoint unless noted.

### Group 0 — gates and foundation (serial; do first)

| Id | Description | Size | Depends on | Exit criterion | Owner gate |
|---|---|---|---|---|---|
| **G1** | Hand-built probe patch for the 2.4.3 client: a v1-format `patch-5.MPQ` in `Data\` containing one edited DBC row (e.g. a renamed spell), one replaced BLP icon, one stock v260 M2 swapped onto another path. Answers: does the client load a v1 archive, does `Data\patch-5.MPQ` override `enGB\patch-enGB-2.MPQ` for a DBC, and which custom names (`patch-3..9`, letters, `patch-enGB-3`) are loaded | S | — | all three edits visible in-client; if the DBC edit loses, repeat with `enGB\patch-enGB-5.MPQ` and record the rule | **y** |
| **G2** | Same patch plus a **v256** M2 (one forged vanilla weapon) on a stock path. Decides whether the M2 writers must change format (F5) or can keep emitting v256 | S | G1 | model renders, or client rejects — record which | **y** |
| **F1** | Client mount for 2.4.3: `MpqReaderService` gains the locale-folder enumeration from `LegacyMpqSource`; config keys renamed away from `Vmangos:*`; patch names moved to one constants class; explicit > 4 GB / hi-block-table guard in `MpqArchive.Open` | M | — | app boots against the 2.4.3 client, `/Icon` and one DBC read succeed; unit test opening each of the 10 archives | n |
| **F2** | Declarative DBC layout table for 2.4.3 covering the ~40 DBCs the app reads (§4.2), consumed by `DbcService`; delete the per-method offset sets as each reader is moved | L | F1 | per-table golden test: row count and three known rows (id → name/model/icon) match values read from the stock client | n |
| **F3** | Server data formats: `.map` `s1.4` reader golden-checked against `.gps` Z at 5 points on two maps (one Outland); mmap v8 and the CMaNGOS MoveMapGen / vmap toolchain wrappers | M | — | interpolated Z within 0.1 yd of in-game at all points; one tile regenerated and loaded by mangosd | n (GM account on the box is enough) |
| **F4** | Id-allocation bases re-chosen above the 2.4.3 stock maxima (§4.2) for spell, SpellVisual, SpellVisualKit, SpellVisualEffectName, SpellIcon, display ids, ItemSet; spell ids stay < 65,535 | S | — | allocator unit tests; no base inside a stock range | n |

### Group 1 — format writers (parallel with each other, after Group 0)

| Id | Description | Size | Depends on | Exit criterion | Owner gate |
|---|---|---|---|---|---|
| **F5** | M2 write path to v260: `RawM2Document`, `RawM2View`, `M2BinaryValidator`, `M2VariableTopologyBuilder`, `DonorScaffoldWriter`, `M2GeometryPatcher`, emitter/colour/glow writers, `M2ParticlePatcher`, `M2EmitterParser`, `M2TextureParser`. Donors become stock 2.4.3 v260 models. (Skipped or reduced to a version stamp if G2 passes) | XL | G2 | byte-exact round-trip of 20 stock v260 models through parse → write; validator clean; one forged weapon and one patched spell model render in-client | **y** (final step) |
| **F6** | M2 read golden suite: one sample each of v260/261/262/263 (weapon, shoulder, helm, creature, character, spell) through `M2Reader` → GLB; compare vertex/triangle/bone counts to the raw header | S | F1 | counts equal for all samples | n |
| **F7** | ADT/WMO write golden: `AdtPatcherService` round-trip (no-op patch byte-identical; one MDDF + one MODF insertion re-parsed) on an Azeroth and an Outland tile; sub-chunk access by MCNK header offsets | M | F1 | byte-identical no-op; inserted object visible in-client at the expected position | **y** (final step) |
| **F8** | ItemDisplayInfo 25-field proof + new `Item.dbc` writer (id, displayId, inventoryType, sheath) + sockets/gems fields surfaced in item display helpers | M | F2 | a custom item with a new display id shows its model and icon in-client for the wearer and for a second character that has never seen it | **y** |

### Group 2 — features (parallel, after the format package each one names)

| Id | Description | Size | Depends on | Exit criterion | Owner gate |
|---|---|---|---|---|---|
| **P1** | Spell pipeline, data side: `SpellDbcColumnMap` re-derived for 216 fields; `PatchBuilderService` Spell.dbc row build, icon, SkillLineAbility, trainer registration re-designed for TBC; server DBC deploy | XL | F2, F4, G1 | `/SpellCompleter/ColumnMapCheck` green on stock data; a custom spell is trainable, castable, and shows the right tooltip in-client | **y** |
| **P2** | Spell visuals: `SpellVisualCloner` for SpellVisual 25 / Kit 38 fields; SpellDNA emitter patching on v260 models | L | F5, P1 | cloned visual chain plays precast / cast / missile / impact in-client | **y** |
| **P3** | Weapon Forge on 2.4.3: TBC lane becomes native clone; vanilla catalog reads from the 2.4.3 client; WotLK lane converts to v260; `Item.dbc` rows; `item_template` SQL for TBC columns | L | F5, F8 | one cloned TBC weapon, one WotLK import, one generated (WeaponGen) weapon equipped in-client with effects | **y** |
| **P4** | Armor Forge on 2.4.3: ItemSet.dbc 53-field writer (client + server copy), helmet visibility 8 fields, Blood Elf / Draenei component models, painted / modelled / cloak / authored lanes | L | F5, F8, P7 | a 5-piece custom set with a set bonus worn in-client on one old and one new race | **y** |
| **P5** | Retexture Engine + `CustomDisplayRegistrar` | M | F8 | retextured item visible in-client | **y** |
| **P6** | Unified patch + pending queue: patch naming per G1's rule, lane contributions, server-DBC deploy and restart signalling for CMaNGOS | M | G1, F2 | one build containing a spell, a weapon and an armor set installs cleanly | n (covered by P1/P3/P4 gates) |
| **P7** | Character viewer / Armory / skin compositor: races 10–11, facial-hair 11 fields, geoset rules, JS race and tier tables | M | F2, F6 | browser preview of each race × sex dressed in a tier set matches a client screenshot (owner eyeball) | optional |
| **P8** | World Editor: terrain read/render on Outland, placement commit, collision, lights and ground effects on TBC rows, vmap/mmap rebuild | L | F3, F7 | object placed from the editor is visible, collides, and NPCs path around it | **y** |
| **P9** | World Packs + Worlds/RTS artifacts (asset side): Map / AreaTable / WorldMapArea writers at 2.4.3 widths, minimap, nav mesh v8 | L | F2, F3, F7, core RTS module | a world pack builds, installs, and loads in-client; verifier green | **y** |
| **P10** | Quest Atlas, world map, bot map: WorldMapArea 9 fields, Outland continent (map 530), relief from `s1.4` maps | M | F2, F3 | atlas renders Hellfire Peninsula with quest markers at correct positions | n |
| **P11** | Addons for interface 20400: Placer, LootBrowser, DualSpec, addon builder; replace 1.12-only API (`this`/`arg1` globals, `getglobal`, Lua 5.0 idioms) and respect combat lockdown | M | core addon handlers | each addon loads without Lua errors in a 2.4.3 client and performs its main action | **y** |
| **P12** | Small readers: icons, GameObjectDisplayInfo 18 fields, instance catalog (Map.dbc), profession DBC reads (SkillLine 38), Wiki Lua from the locale archive, light/ground-effect row checks | M (sum of S items) | F2 | per-page smoke test against the 2.4.3 client | n |

**Suggested order:** G1 → G2 (one owner sitting) in parallel with F1; then F2, F3, F4; then F5–F8 in
parallel; then P1, P3, P4, P7, P8, P10, P12 in parallel (≤ 4 sessions at a time — P3 and P4 both
touch `UnifiedPatch` contributions, keep P6 with whichever lands first); P2, P5, P9, P11 last.

---

## 6. Risks

| # | Risk | Effect | Mitigation |
|---|---|---|---|
| 1 | The 2.4.3 client rejects v256 M2s [A] | All forge, WeaponGen and spell-visual output is invisible until F5 lands; F5 is the largest single package | G2 answers this in an hour before any writer work is planned in detail |
| 2 | Client patch precedence puts locale archives above `Data\patch-N.MPQ` [A] | Every DBC edit silently loses to stock | G1; fallback is to write DBC members into a locale-folder patch and art into a base patch (two output archives per build) |
| 3 | Custom items without an `Item.dbc` row [A] | Items show no model or a question-mark icon for other players, or fail to equip visually | F8 gate uses a second character on purpose |
| 4 | Spell id space: 12,449 ids between stock max and the `uint16` wire limit [M] | Mass spell generation (hero spells, RTS spell copies) can exhaust it | F4 sets a budget per feature; `superui_rts_spell_original` cloning counted against it |
| 5 | Existing allocation bases collide with stock 2.4.3 ids (SpellVisual / Kit ≈ 10,000) [M] | Custom visuals overwrite stock TBC visuals | F4 |
| 6 | Equal-size DBCs assumed equal-layout [A] | Wrong field read without any error (e.g. CharSections flags, Talent) | F2's golden rows per table, not just size checks |
| 7 | Server-side DBC edits on CMaNGOS (`ItemSet.dbc`, `SkillLineAbility.dbc`) need a restart and CMaNGOS validates more strictly [A] | Set bonuses / trainer skills not applied (the vanilla build hit exactly this, ARMOR_FORGE.md §10) | P6 owns deploy + restart signalling; verify from the server log |
| 8 | `.map` `s1.4` body differs from `z1.4` beyond the magic [A] | Wrong heights in World Editor, Quest Atlas relief, bot map | F3 golden check before anything consumes heights |
| 9 | Addon API differences (Lua 5.1, secure templates, protected functions in combat) [A] | Placer / DualSpec actions blocked or erroring | P11 gate in-client; keep protected actions server-driven |
| 10 | 2.4.3 Wow.exe checks signatures on stock interface files [A] | Only matters if a feature edits FrameXML/GlueXML inside a patch; addons are unaffected | Keep UI changes in addons; if a FrameXML edit is ever needed it requires a patched executable — owner decision |
| 11 | WDB cache hides server-side item/creature/quest changes, as on 1.12 [A] | "Change didn't apply" reports | Keep the existing clear-cache guidance in the patch UI; confirm the 2.4.3 cache folder name (`Cache\WDB\<locale>`) at G1 |
| 12 | Scale: 190 literal patch-name sites, 123 `Spell.dbc` and 106 `ItemSet.dbc` references [M] | Mechanical but wide edits collide across parallel sessions | F1 and F2 land first and alone; features start only after |

---

## 7. Open questions for the owner

1. **Client executable:** is the target a completely stock 2.4.3 `Wow.exe`, or may MSUI-TBC assume a
   patched one (large-address-aware, signature check removed)? The vanilla stack mentions a launcher
   in the patch UI; is one planned for TBC?
2. **Locale:** the local and box clients are `enGB`. Support only `enGB`, or `enUS` too (affects
   patch file names if G1 shows DBCs must go in a locale patch)?
3. **Vanilla-authored content:** should the existing custom weapons, armor sets and spells from the
   vanilla realm be carried to TBC (a migration lane: re-emit as v260 with new ids), or does MSUI-TBC
   start empty?
4. **WotLK import lane:** keep it on TBC (convert v264 → v260), or drop it for the first release?
5. **Gate sitting:** G1 and G2 need about an hour at a 2.4.3 client before the M2 writer scope can be
   fixed. When can that happen, and should the probe patch be delivered through the existing
   Downloads page or by hand?
6. **Out of scope for this fork but noticed:** the RTS world artifacts and the addon channel depend
   on core modules that do not exist on CMaNGOS yet; their asset-side packages (P9, P11) cannot be
   closed before the core workstream delivers.

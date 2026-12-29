# Vanilla leveling campaign: plan and rules

Started Dec 27, 2026, 22:02 EST. Taking over: [HANDOFF](HANDOFF.md). Newest state: [STATE](STATE.md). Clears: [TALLY](TALLY.md). Faults and fixes: [FAULTS](FAULTS.md).
Operated by one lead session. The model is the TBC campaign in the MSUI-TBC repo (`docs/tbc-port/raid/`), which another
session runs; nothing here may touch it.

## Goal

1. Two parties of five, level 1 to 60 together, every dungeon at its proper level with **two clean clears** each.
   Horde without the Stockade, Alliance without Ragefire Chasm.
2. Twenty solo levelers, ten per faction. They exist to expose overworld faults.
3. The general improvements made in MSUI-TBC, carried over where vanilla has the same fault.
4. On the second world: dungeons practised with copies ahead of the parties, then Blackwing Lair to its end, Zul'Gurub,
   both Ahn'Qiraj raids and Naxxramas.

Done means: both parties at 60 with their lists complete, single characters of every tried race and class carried to 60
without help, and raid preparation through Naxxramas on the second world.

## Rules

- **Overworld: general reactive rules only.** No place, quest id or character is named in a decision. If a behavior cannot
  be a general rule, Nico is asked first.
- **Nothing is faked on the main world.** No levels, gear, gold, teleports, forced revives or resets for the thirty.
  Copies on the second world may have all of that. Enemies are not softened without evidence and Nico's word.
- **Clean clear:** single deaths are fine; a full wipe, or about four dead in one fight, spoils it. After a wipe the party
  stays and the fight is engineered in the same save.
- Never outlevel a dungeon. The level bands are in TALLY.
- **The paused 40-character raid campaign is off limits** (R8, week 7: ids 115 to 142, 150 to 160, 171). The brain leaves
  every member of a native raid group alone (`BotBrainService.MayDrive`, web, Dec 27).
- The TBC side is off limits: services, databases, port 5002, its practice server and checkout.
- No commits, branches, worktrees or backup files; `server-config.json` untouched; ask before a permanent deletion.
- One operator per world. The box is shared: builds with `nice`, never two big ones at once.
- One fight proves nothing: eight to ten runs before and after a change, with exactly what the real characters carry.

## Who

| | Tank | Healer | Damage |
|---|---|---|---|
| **Party A**, Alliance, from Coldridge Valley | Corshade 163, dwarf warrior | Oringlade 168, dwarf priest | Fenstone 206, gnome mage · Yorrider 207, dwarf hunter · Vanishdruid 208, dwarf paladin |
| **Party H**, Horde, from the Valley of Trials | Keldvale 209, orc warrior | Torhoof 210, troll shaman | Nershadow 211, troll mage · Aeramar 212, orc rogue · Ninjaqueen 213, orc warlock |

Between them: every vanilla class but the druid, two different healers, one resurrection in each party.

| Solo, Alliance | Solo, Horde |
|---|---|
| Xanstrider 214 human warrior | Vorthorn 224 orc warrior |
| Mordcaller 215 human paladin | Forumsprime 225 orc hunter |
| Ravaris 216 human warlock | Berensteel 226 orc shaman |
| Lostearth 217 human priest | Crazyreaper 227 troll rogue |
| Xanwolf 218 dwarf rogue | Silentlava 228 troll mage |
| Vorhand 219 dwarf hunter | Haldbeard 229 undead priest |
| Bearraven 220 gnome mage | Discadin 230 undead warlock |
| Darbrook 221 gnome warrior | Valgrim 231 undead mage |
| Rendblade 222 night elf druid | Berenmane 232 tauren druid |
| Ventpro 223 night elf hunter | Haldguard 233 tauren warrior |

Parked, never to be used: 174 to 205, the first evening's characters. They were created before the normal rules and got
spells and skills for nothing (174 and 175 even level 60, FAULTS 1). They are offline, not deleted.

## Normal rules

Whoever the brain plays outside raid groups, parties led by a person, companions and battlegrounds lives by a player's
rules (Core, `SuiNormalRules.inl`; the brain sees `normal_rules` in STATE). Release, corpse run and reclaim or the spirit
healer; own food, water and ammunition, bought with own money; paid training and repairs; walking to the loot; known flight
points only; the own Hearthstone as the only way out of a dead end. No jump, no forced revival, no gift.

## Order of work

1. **Watch the engine as it is** and collect faults. No port on suspicion: first the fault, then the fix.
2. Carry over the TBC improvements that answer a fault seen here, a few at a time, with their tests. The web changes come
   from the same starting commit, so each rule can be taken over with its tests.
3. A Core of our own, built from the source the raid campaign runs, so that no raid tactic is lost. Before it goes live:
   check the raid's saved state again and write it down.
4. Copies of both parties on the second world, first dungeon Ragefire Chasm (H) and the Deadmines (A), well before the
   parties reach the level.
5. Raids on the second world after the first dungeons run there by themselves.

## Tools

`tools/vanilla-campaign/` (ignored by Git, because it holds the box address): `hb.sh` heartbeat report, `ro.sh` one read-only
statement, `gm.sh` one server command, `brain.sh` brain on, off or status, `deploy_web.sh` web release with automatic way
back, `loadouts.py` roles and talent plans. After every web release the brain is **off** until `brain.sh main on`.

# Dungeons for the two parties: how a party of five plays one by itself

Dec 28, 2026. Design, nothing of it is built yet.

## What there is
- The brain leads a party on the overworld: quests, hunting around a point (`GrindAt`), rest, supplies, lessons, standing guard over the dead.
- The Core knows no way into a dungeon for a leveling character, and a ghost whose body lies inside takes the spirit healer
  (`phase=healer_instead|reason=other_map`).
- MSUI-TBC has a dungeon sequence written for ten certain characters, fight by fight, with a file for each dungeon. That is not taken over.
  Taken over are its lessons: copies carry exactly what the real ones carry; no second pull while somebody drinks; count beforehand who joins.

## Rules
- General. A dungeon gives data (portal, order of the bosses, places to avoid), never a script for one fight. A fight that cannot be won by a
  general rule gets a note here first.
- Nothing faked on the main world: through the portal on foot, a ghost runs back in as a player's does.

## Pieces, in the order they are built
1. **Through the portal.** Bridge message `ENTER_DUNGEON {map}`. The Core takes the entrance from `areatrigger_teleport` (level, side), walks to the
   trigger and, standing in it, does what the server does when a client reports it (`HandleAreaTriggerOpcode`): level, group and lock are
   checked there. The leader goes first, so that all come into the same instance. `LEAVE_DUNGEON` the same with the exit trigger.
2. **The way.** From the entrance over the bosses to the last one, along the mesh of the map (`SearchRoad` with its stations). The order of the bosses
   comes from the length of the way. Doors, levers and keys: data per dungeon, handled as "use an object at a place" (`NormalUse`).
3. **Step by step.** The party stands at a station. In sight and near the next 25 yards of the way: whom would we wake (neighbours who come along
   counted, as in the watch on the road)? The nearest group first. The tank opens and draws them back to the station, the others wait until the
   tank has them (3 seconds or two hits).
4. **Before every pull:** nobody dead, health 80 % and mana 70 % at least, nobody missing, nobody in a fight. The healer's mana decides.
5. **When it goes wrong:** the weight of what is awake against the party's limit. Too much: back to the last station, that way is cleared.
6. **After it:** whoever can, revives (priest from level 10, shaman 12, paladin 12). Otherwise the ghost runs from the graveyard through the portal
   and rises at the entrance (that is the server's own rule for a body inside).
7. **The count.** Per run: deaths, wipes, bosses, duration. Clean = every boss dead, no wipe, never four dead in one fight.
8. **When to go:** the weakest at the level of the band in TALLY, repaired, supplied, 10 free places in the bags. Two clean clears, then never again.

## First two
| | Ragefire Chasm (Horde) | The Deadmines (Alliance) |
|---|---|---|
| Map, portal | 389, trigger 2230 in Orgrimmar, from level 8 | 36, trigger 78 in Moonbrook, from level 10 |
| Garrison | 132, of them 131 elite, level 13 to 16 | 208, of them 121 elite, up to level 21 |
| Bosses | to be read from the scripts, none is marked as a boss in the table | Edwin VanCleef 639, Mr. Smite 646, Miner Johnson 3586, others from the scripts |
| Special | many casters, lava | doors with levers, cannon and gate, patrol after each door |
| Practice | party 217 to 221 (Horde) at level 14 to 15 | party 214, 224, 225, 228, 230 (Alliance) at level 17 to 18 |

## The Deadmines, what is needed (read Dec 29, 00:26 from the world's tables and the Core's script)
- Way in: trigger 78 at (-11208.5, 1685.3, 25.8) in Moonbrook. Out: 119 at the entrance, 121 behind VanCleef (-110.8, -1009.2, 34.8).
- Order: Rhahk'Zor 644 (19), Miner Johnson 3586 (19, rare), Sneed's Shredder 642 (20, Sneed 643 comes out of it), Gilnid 1763 (20), Mr. Smite 646 (20), Captain
  Greenskin 647 (20), Edwin VanCleef 639 (21), Cookie 645 (20). Garrison 17 to 20, nearly all elite: the party goes at 18.
- **Three doors open by themselves** when Rhahk'Zor, Sneed and Gilnid die (`OnCreatureDeath`). A patrol comes 60 seconds after the first and 30 after the third.
- **The iron door** needs the cannon: Defias Gunpowder (object 17155, a chest at (-106.4, -617.3, 13.8), gives item 5397), then the cannon (16398, at
  (-107.6, -659.7, 7.2)) with it. That is the only new step: "use an object at a place" on the way, with `NormalUse`.
- Built Dec 29: the entry in `DungeonBook`; shut doors, gunpowder and cannon by the general rule of FAULTS 186 (seen at work Dec 29, 04:13:49). The way there needs the tram (FAULTS 175).

## Measure
Eight to ten runs for each dungeon on the second world before a real party goes in.

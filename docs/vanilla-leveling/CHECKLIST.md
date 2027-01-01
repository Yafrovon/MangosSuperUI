# Checklist before a test, a release and a report

Asked for by Nico on Dec 28, 2026, after a morning in which each of these points went wrong once. Points marked **(script)** are checked by a
tool and stop the work; the others are read here before the step.

## Before a test on the second world
1. **(script)** The build that is tested is the build that runs: `lab_check.py` compares the last line of `build.log`, the link and the running
   process. (07:46: a build had failed, the test ran five minutes on the old one.)
2. **(script)** Every copy equals the real character it stands for: class, talent tree, role, level asked for, the same slots filled, talents fit
   the tree. (07:18 to 08:28: the tank of the test party was a damage warrior, mage and warlock had other trees, the warlock had no weapon. Eight
   visits to Ragefire Chasm are therefore no measure of the real party.)
3. What must be seen in the log for the changed rule to count as used? Write the line down first, look for it afterwards.
   (08:30: two test characters followed other quests and never came near the lift.) The copy starts where the real one started, not near the goal.
   (08:39: tested from 220 yards away, passed; Haldguard came from 1000 yards and ended on the same ledge again.)
4. **(script)** The old log is kept: `lab_core.sh` stores it before each restart. (The lost fight against four could not be read any more.)

17. Is a party inside a dungeon? Since 11:48 a restart of the web app no longer takes its visit away (FAULTS 119). Afterwards look for "goes on with" or
    "takes it up" in the web log. (11:12: four of five in the lava eight seconds after a restart.)
18. A build counts only with its hash: look at it before the next step, and never chain a restart behind a build. (11:35: a build had failed, the chain
    restarted the second world on the old one.)
19. A scene played again proves something only if the old build fails in it. (11:44: "nobody in the lava", but troggs had stopped everybody before it.)

20. A rule that is live has to be seen in the log of the main world within a day; one that never speaks is a fault until proven otherwise. (13:39: the rule
    of FAULTS 107 had not fired once in four hours, its unit test was green.)

## Before a release on the main world
5. Who else walks through the changed place? Name at least two other uses of the same function and test one of them. (08:19: the rule against
   straight drops was tested in the world tree; under Thunder Bluff it stood before the lift and held two characters up.)
6. The way back is known (`core_release.sh back`), the raid check is run before and after (`release_main.sh` does both).
7. Two to five minutes after the release: count the new log lines by character. One character with many equal lines is a fault until proven otherwise.

## Before a report
8. The fight or run is over: end line seen (`over`, `lost`, `wipes`), not only "still alive". (08:06: "four of five lived", ten seconds later
   nobody did.)
9. Every number comes from a log or the database of this turn, with its time span.
10. An improvement is only called one if the changed rule was used, and other reasons are ruled out. (Failed talks fell from 428 to 19 because the
    party had moved on.)
11. One run is one run. Better or worse needs 8 to 10 on each side.
12. Own earlier statements that turned out wrong are corrected in the report and in STATE.md, first and plainly.

13. A figure of my own that surprises is checked against the log before it is used. (09:39: "26 minutes for handing in one quest" was my script: the
    lead had passed to somebody else and the time ran on under the old name.)

## When something looks odd
14. Same place, two characters: look for the rule, not for the character.
15. Ask the log who gave the order before blaming a rule, and look for two rules working against each other.
16. Parties: look at how far apart they are (`spread.sh main`), not only at who is online and earns experience. (Party H was two parties for twenty
    minutes, and the heartbeat showed nothing odd.)
21. **Before a Core release: which patches are in the build that the main world has not had yet?** Name each one and where it was proven. A rule still under test needs a switch that is off by default (Dec 29, 2026, 13:28: the untested rule of 224 went along).
22. **Before a Core release: is a party down?** Release through `quiet_release.sh`: it waits for such a moment and refuses otherwise. Look at the parties of the last half hour as well: is one torn apart? (Dec 31, 2026, 11:58 and 12:48: twice "quiet" by the old check, once beside elites, once with party A in the air.) Not into a recovery: the release of Dec 29, 16:46 took party H's plan while it lay at the Wailing Caverns, and it rose one by one into another ten deaths. Wait until nobody of the ten is dead, and nobody stands in the middle of a camp of elites (party A, Dec 30, 12:50 to 12:52). Nor while one of the ten rides the tram or a ship: the trip is forgotten and begins again; nor while a party is on its way to a merchant (`GroupVendor`), web releases too: twice on Dec 30 party H began again, with full bags for an hour (Yorrider, Dec 30, 16:36, five minutes).
23. **Before a Core release: is a person in the game?** `release_main.sh` refuses by itself (FAULTS 286); then wait until they have left, never work around it. Read its whole output, not the last lines: "people online" stands at the top.

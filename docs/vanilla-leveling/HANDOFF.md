# Handoff: how to take over the vanilla leveling campaign

Written Dec 28, 2026, 11:17 EST, at Nico's request, for the agent that takes over as lead. Read this first, then the top entry of
[STATE](STATE.md), then [CHECKLIST](CHECKLIST.md) and [PLAN](PLAN.md). [FAULTS](FAULTS.md) is the list of everything found, by number.

**Operator on record: the new lead, session `256712299534` (started from the MSUIClient folder), since Dec 28, 2026, 11:31 EST. The session that wrote this only reads.**

## 1. First ten minutes

1. **One operator per world.** Nothing was shut down. The old session still has a heartbeat of its own (cron job `4b8db1de`, minutes 8 and 38 of
   every hour, exists only in that session) and could act on the same world. Change the line above to yourself, and ask Nico to close the old session.
   Until it is closed, that session only reads when it finds another name here.
2. With the old session end three things, so start your own: the heartbeat (prompt in section 7), the alarm
   (`tools/vanilla-campaign/watch_main.sh` as a background task), and the locator (`dotnet run -c Release` in
   `C:\Users\nico\source\repos\SourceMapper\Locator`; look first whether `http://127.0.0.1:5077/stats` answers).
3. Look: `bash tools/vanilla-campaign/hb.sh main 30 --peek`. Expected: brain True, 30 of 30 online, raid idle 40.
4. Begin with section 5, item 1.

## 2. What Nico asked for

"Do the same thing" as the TBC campaign, for vanilla. In Nico's words: *"Start 2 groups of five, all level 1, 1 horde 1 alliance, and these groups
will level to 60 together, doing every dungeon (except stocks for horde, rfc for alliance) - with the 2 clear rule. The agent should also pre-build as
you have been doing in the engineering second world, all the way through Naxx. Of course we also already have MC/onyxia and part BWL, but there is still
plenty to fix in terms of overworld leveling etc - so it should bring over the improvements that can be ported - and further, I also want it to monitor
10 more solo levelers (10 ally, 10 horde, various races/classes) - so we can really refine the overworld leveling."*

Four jobs: the two parties; twenty solo levelers who expose overworld faults; porting what fits from MSUI-TBC, one at a time, after checking that
vanilla really has the fault; pre-building on the second world with copies (dungeons ahead of the parties, then Blackwing Lair to its end, Zul'Gurub,
AQ20, AQ40, Naxxramas). UBRS is made for more than five: tell Nico what is found there.

**Done** is: both parties at 60 with two clean clears of every dungeon on their list, single characters of every tried race and class carried to 60
without help, raid preparation through Naxxramas on the second world, all recorded here.

**How Nico wants it run:** work alone, make design decisions and write them down, do not stop just to ask. Report briefly in plain language, they/them
for characters, figures checked against a log or the database first. Weekly usage is shared with other sessions: keep checks lean. On Dec 28 Nico asked
for a checklist to be worked through before assuming, doing or letting things happen; that is CHECKLIST.md, extend it when a new kind of miss happens.

## 3. Rules that hold

From the task, all still in force:
- **Overworld: general reactive rules only.** No scripted special cases, places, quest ids or characters. If something cannot be a general rule,
  explain it to Nico and wait for approval of that exception.
- **On the main world nothing is faked** for the thirty: no given levels, gear or gold, no teleports, forced revives or resets. Those belong to copies on
  the second world only. Enemies are not softened without evidence and Nico's word.
- **A clean clear:** single deaths are fine; a full wipe or about four dead in one fight spoils it. After a wipe, engineer inside the same save instead of
  leaving. Two clean clears of each dungeon per party.
- **Do not touch the paused 40-character raid campaign** (R8, week 7; ids 115 to 142, 150 to 160, 171): not its characters, instance saves, gear, clocks
  or builds. If a restart or a new Core could cost its saved run anything, ask Nico first. `release_main.sh` compares it before and after.
- **Leave the TBC side alone:** the `msui-tbc-*` services, its core and web folders, the practice server, all `tbc*` databases, port 5002, the stock
  CMaNGOS install, and the MSUI-TBC checkout (read-only). Another session runs it. The box is shared: build with `nice`, never two big builds at once.
- Never commit, push, or make branches or worktrees; leave the work unstaged. No backup files in the tree. Never edit or swap `server-config.json`. Look
  before deleting anything, and ask before a permanent deletion.
- The address of the box is in the memory notes and in `box.env`; never write it into a tracked file.

Own rules, learned on the way: a test counts only if the log shows that the changed path was really walked; after a crash first the last proven Core, then
the repair; compare 8 to 10 runs before calling anything better.

**Waiting for Nico** (asked once, no answer; do not ask again without news): should leveling characters keep paying for repairs? They do until Nico says
otherwise. Not yet asked: may the parked characters 174 to 205 and the throwaways of the second world be deleted? Reported, not taken back: nine quest
rewards on the main world that were not earned (quests 62, 76, 754).

## 4. Where things run

| | Main world | Second world ("lab") |
|---|---|---|
| Core | `~/vmangos`, port 8085, screen `mangosd` under gdb | `~/bwl-world`, port 8087, screen `mangosd-bwl` |
| Web | port 5000, systemd `mangossuperui` | port 5001 |
| Databases | `characters`, `mangos`, `logs`, `vmangos_admin` | the same with `_bwl` |
| **Running at 20:50** | Core `d13f9033a17c` since Dec 31, 20:45, web `a99144b42c32` since 18:55; releases only through `quiet_release.sh` | The same two, everybody on, brain on, some switches differ from the main world, see STATE |

- Core log: `~/vmangos/run/bin/Server.log`, archived per release to `~/lvl/logs/`. Web log: `journalctl -u mangossuperui`. Releases: `~/lvl/releases.log`.
  Second world: `~/bwl-world/run/logs/Server.log` (starts empty at each restart, the old one is archived) and `~/bwl-world/webapp.log`.
- **The Core source is not in this repo.** It is `~/lvl/core` on the box, built from the raid campaign's source plus the patches in
  `tools/vanilla-campaign/patches/` (`normal_rules_patch.py` and the `SuiNormal*.inl` files). **`tools/` is git-ignored: patches and scripts exist only on
  this PC and as copies on the box.**
- **For Nico to commit** the Core part also goes into `~/vmangos` (first on Dec 28, 21:53, uncommitted). That tree has raid code the running Core lacks and the other way
  round, so never copy `~/lvl/core` there: patch a fresh copy of commit `07732dbf3` with the same scripts, build it, then copy only the changed files. No build, restart or commit there.
- The brain is this repo (`BotLogic/`, `Services/BotBrainService.cs`), unstaged. 799 tests passed at 11:09.
- Everything the campaign changed applies only to characters under "normal rules" (`NormalRules`), which the raid characters are not.

Scripts in `tools/vanilla-campaign/` (call with bash):

| Script | For |
|---|---|
| `hb.sh main\|lab [min] [--peek]` | who is where, who stands still, events; without `--peek` it resets "since last" |
| `spread.sh main` | how far apart the parties are |
| `fleet.sh`, `ro.sh main\|lab "SELECT …"`, `gm.sh main\|lab ".command"` | state of ids; read-only database; console (the first command after a restart is lost) |
| `brain.sh main\|lab on\|off\|status` | after `deploy_web.sh lab` the brain has to be switched on again |
| `core_push.sh --build > build.log` | push patches and build; the second-last line is the hash if it succeeded |
| `lab_core.sh mine`, `deploy_web.sh lab` | new Core and web on the second world, then `.bot add Name` for each character, then `brain.sh lab on` |
| `release_main.sh [--core-only\|--web-only]` | release on the main world with the raid check before and after |
| `core_release.sh back`, `bring_back.sh` | way back; bring characters back online |
| `lab_dungeon.sh`, `lab_dungeon_log.sh`, `lab_check.py`, `lab_party.sh`, `lab_put.sh` | dungeon tests with copies |
| `measure/` | scripts that evaluate the fight log, see its README |

Core releases on the main world at most every half hour (last Dec 30, 22:08, so **from 22:38**), and never with a person in the game (FAULTS 286); web only at any time.

## 5. In flight, in this order

**Dec 28, 11:49: items 1, 2 and 3 are done, see the top entry of STATE and FAULTS 118 to 121.**

1. **Lava (FAULTS 118), not built.** 11:12:47 on the second world: four of five dead in Ragefire Chasm within four seconds, by lava, not by enemies. What
   the log shows: the party had a grind order (item 2), at 11:12:42 the tank chose a Ragefire Trogg 66 yards away as its focus, three to five seconds later
   all five stood in the lava at about -210,-22. `[AIBOT-HAZARD] out of the lava` fired for everybody and saved only Malfury. Which mover took them there
   (chase or approach) is not in the log. Checked: the route filter for players (`PathInfo::createFilter`, `Maps/PathFinder.cpp`) contains water but no
   magma, and the walk orders before were short and safe. `NormalBurns` (`SuiNormalDungeon.inl`) knows burning ground, but only the step back from an
   enemy asks it. Wanted: whoever lives by normal rules neither chases nor approaches across burning ground, and does not choose prey behind it.
2. **A party in a dungeon loses its visit when the web app restarts (FAULTS 119), not built.** The visit lives in memory (`group.Plan.Dungeon`). After a
   restart the ordinary planner orders the party about inside the dungeon ("no shared quest -> grind together"), which led to item 1. Wanted: a leveling
   party that stands inside a dungeon of the book takes its visit up again by itself, at the first boss still alive instead of at boss 1.
   **Until then: no web release on the main world while a real party is inside a dungeon.** None is today.
3. **Built, tested, ready for the main world (web only):**
   - Elites (116): a character alone leaves a quest that needs an elite until three levels above it. Second world: `skipped=[314:elite-alone]`.
     On the main world Bearraven, Vorhand, Darbrook and Xanwolf carry quest 314 (Vagash); expect that line for them.
   - Class quests within 1,000 yards instead of 600 (111), so that Horde's tank Keldvale gets quest 1505 and in the end Taunt. Unit test only.
4. **Built, on trial on the second world (Core `9254a8027b37`), not ready for the main world:**
   - Retreat (117, `SuiNormalRetreat.inl`): a character alone runs back along its own steps when several enemies weigh more than 1.25 times what it can
     do. One use so far: Korvale ran 96 yards in 14 s, health 69 to 56, one enemy still behind. Wait for about ten uses (`grep AIBOT-RETREAT`), compare
     with fights where nobody runs. The enemies give up 50 yards from the start and 12 s after our last blow.
   - Lower limit against several (102): no floor of 0.9 when more than one enemy would come. The replay says 7 more of 71 lost fights seen in advance, 1 of 254
     won ones given up.
5. **Ragefire Chasm, twelfth visit** (copies 217 to 221): Oggleflint dead without a loss, 21 pulls without a death by 11:00, then the lava. The dead are walking
   back in. It counts as a test only. Next boss: Taragaman. Afterwards 8 to 10 runs, then the real Horde party at level 13 and above.
6. **Keldvale has neither Defensive Stance nor Taunt, the copy Critney has both.** The test party is stronger than the real one until Keldvale did 1505 and 1498.
   Corshade's party is on its way to Vejrek (1678).
7. Open faults: 114 (casters without mana against enemies who heal; learned weights per kind of enemy were replayed and rejected, see there), 113
   (druids: using Teleport: Moonglade and coming back), 109 (camp out of a caster's sight), 106 (quests with little time), quest 1640 and warlocks' 1473.
8. **Speed first (Nico asked, Dec 29, 11:00): flights (223, live), then parties against single enemies (224), then `GroupDefend`.** Measure with `measure/standing.py 480`, `measure/fly.py`. Fewer, bundled releases.
9. Later: walking quest givers, mounts at 40, ships and zeppelins, the rest of the TBC brain rules (`tools/vanilla-campaign/portion2/`), the
   Deadmines with the Alliance party (notes in [dungeons/DESIGN](dungeons/DESIGN.md)), then the raids.

## 6. What the last hours showed

- Fights of the characters alone, 07:34 to 10:56, 4,354 lines: against one enemy at a time under 1 % lost, against several 24 % (122 of 507). Low mana or
  health at the start plays almost no part. Whoever wants fewer deaths has to avoid or leave fights against several.
- Of the 71 lost fights in which several stood there from the beginning, 39 had not been chosen: the enemies came upon somebody walking or looting.
- Parties: Horde was torn apart for twenty minutes unnoticed (108); since then `spread.sh` belongs to the heartbeat.

## 7. Heartbeat prompt

Every half hour, in the new session:

> Vanilla leveling heartbeat (this session is the sole operator of the campaign; docs/vanilla-leveling/HANDOFF.md and STATE.md have the state). Run
> `bash C:/Users/nico/source/repos/MangosSuperUI/tools/vanilla-campaign/hb.sh main 30` and `spread.sh main`. Expect: brain True, 30 of 30 online, raid idle
> 40, experience moving for everybody, no one dead for long, no character without progress for more than 5 minutes, parties together. If the brain is off or
> characters are offline without a note in STATE.md saying why, find the reason first (box log, ~/lvl/releases.log, ~/lvl/logs/gdb-*.txt) and then bring them
> back with the core/bring_back tools. Look at who stands still, dies often or repeats one failure; ask the log who gave the order; write new faults into
> FAULTS.md, fix only by general rules, test on the second world, and never fake anything on the main world. Never touch the raid campaign's characters
> (115-142, 150-160, 171) or the TBC side. Keep the check short when all is well: one or two plain sentences.

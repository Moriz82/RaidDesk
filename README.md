# RaidDesk

Personal Escape from Tarkov progress tracker and raid planner. It runs in the background and shows
a page in Firefox on the second monitor, so the game screen stays clear.

## Run it

Double-click the **RaidDesk** shortcut on the desktop (or `Start RaidDesk.cmd` here). It opens
`http://127.0.0.1:5077` in your default browser; drag that tab into its own window on your second monitor.
Close the console window to stop it. After an update, close it and start it again so it rebuilds.

Command line: `dotnet run --project RaidDesk -c Release` from this folder.
Options: `--no-browser`, `--port 5099`, `--data <folder>`.

## The page

| Section | What it's for |
|---|---|
| Now | The best map for your next raid with your objectives there, rewards to collect, quick wins from your stash, quests to start next, items to keep |
| Map | tarkov.dev's drawn maps with floors. Opens by itself when a raid loads: your position, objective spots, extracts, transits, mines and snipers, locked doors, spawns, raid time left. Tick quests to get a route with numbered stops ending at an extract |
| Stash | What's in your stash, which quests you can hand in, which Hideout upgrades you can build, what's safe to sell. Lock items so they're never suggested for selling or hand-ins |
| Hideout | Every station: set its level, see what the next level needs, what you already have, and which ones you can build now |
| Quests | Every quest with its status; open one for objectives and counters |
| Story | Pick your ending, mark chapters and decisions, see what each choice loses you. Quest choices (finishing one fails another) with Kappa / Lightkeeper warnings |
| Profile | Level, faction, trader levels, activity log, raids, options |

## What's automatic

| From | What |
|---|---|
| Game logs (`C:\Battlestate Games\Escape from Tarkov\Logs`) | Quests you accept, hand in or fail; reward items waiting in trader messages; PvP / PvE / Seasonal; raid loading, start, end and map; flea sales |
| Quests you've accepted | A minimum for your level and trader levels (a level-22 quest means you're at least 22) |
| Tarkov's screenshot key in a raid (set in game: Settings, Controls, Screenshot; RaidDesk reads which key from `Control.ini`) | Your position and facing on the map, from the file name |
| Screenshot key in menus | A stash scan: open your stash or character screen and press it; scroll and press again. Shots within 5 minutes add up to one scan. Later shots only update the spots they show (see below) |
| Screenshot key on the character screen's Tasks tab | Which quests are running (each row's name and "active!"), story chapters from the Story tab, each quest's Progress bar as a percent, and for the quest that's open its objective counts like "0/3" and which objectives are ticked |
| Arena's logs (`C:\Battlestate Games\Escape from Tarkov Arena\Logs`, the `lifecycle` file only, read-only) | Each Arena match: map, mode, start, end, deaths, and whether you left early. Wins and kills aren't in Arena's logs |
| json.tarkov.dev | Quests, traders, Hideout, items, prices and maps, refreshed every 30 minutes |
| tarkov.dev map pictures (github + assets.tarkov.dev) | The drawn maps and their floors, downloaded once and kept in `data\cache\mapart` |

## What's manual

- Your exact level and faction. The game doesn't log your level; until you type it, RaidDesk uses the minimum
  your quests prove. Once typed, your level wins (tarkov.dev's quest levels are sometimes wrong).
- Hideout levels (Hideout page). Trader levels above what your quests prove.
- Story decisions (Story page). The game doesn't log them; chapters come from Tasks-tab screenshots.
- Finished objectives: the game logs when a quest starts and when it's done, but not objective progress in between.
  Tasks-tab screenshots give each quest's percent (its Progress bar, measured in pixels: the percent label itself
  reads unreliably), and for the open quest counts like "0/3" and the ticks after finished objectives (found by
  their blue colour), which mark those objectives done so they drop off the map and the route.
  Quests that share a name ("New Beginning" is four) are told apart by which one the logs say is running.
  Re-reading an old screenshot only moves progress forward and never undoes what the logs recorded after it.
  `POST /api/tasks/reread?since=2026-12-18T00:00` re-reads Tasks screenshots since then (stash ones are skipped).
- Corrections: quest status on the Quests page, item counts on the Stash page.

## Raid plan

On the Now page, each quest in the briefing has a checkbox; on the Map page the same ticks are in the "Raid plan"
list. Both are one plan per map, kept in the browser (`localStorage` `rd.route`). Running quests are in it until you
untick them; quests you haven't started only when you tick them. Unticked quests stay listed and on the map, greyed
out and drawn underneath; the route only goes through ticked ones.

## Arena

Ref's `[PVP ZONE]` quests in EFT (Arena Business, Professional Fitness, To Great Heights!, Hold the Lead,
Against the Conscience - Part 2) are done by playing Arena. RaidDesk reads Arena's own logs the same way it reads
EFT's, and while Arena is open the Now page shows:

- the match you're in (mode, map, time, deaths; also in the top bar), and whether it counts for an EFT quest you're running;
- which quest to start in EFT first when none are running (Arena matches only count for quests you've accepted);
- today's matches. If a running quest needs wins or kills, each match gets Won / Lost buttons and a kills box,
  because Arena's logs don't record either. Matches finished in a listed mode tick "Play a match" objectives by themselves.

Matches are kept in `data\arena.json`. `GET /api/arena` returns all of it; `POST /api/arena/matches/{id}` with
`{ "result": "win" | "loss" | "", "kills": n }` marks one.

## Finished quests you never logged

The Tasks tab only lists quests that are running. Since 1.x, many quests also unlock through hidden per-trader
counters ("finish more of this trader's quests") or by talking to a trader, not through a listed earlier quest.
So after a full set of Tasks-tab screenshots, RaidDesk marks a quest done (shown as `Done*`) when it is provably
unlocked for you but wasn't on your Tasks tab. This runs once on its own, 90 seconds after the last Tasks
screenshot. It needs your level and at least 10 quests seen on screen.

- It leaves alone: choice quests, `[PVP ZONE]` quests, quests from traders you have nothing running with, and
  quests whose counter isn't proven by something you're running.
- Wrong one? Press Reset on it and it stays unmarked. "Undo all" and "Work it out again" are on the Quests page.
- API: `POST /api/tasks/sweep?dry=true` lists what it would mark; `POST /api/tasks/sweep` applies;
  `POST /api/tasks/sweep/undo` removes them all.

## Stash scanning, and how sure it is

Each item in the stash shows its short name in the corner of its icon ("Salewa", "M.parts"). RaidDesk reads
those words from your screenshot with Windows' built-in text recognition (`RaidDesk\Tools\ocr.ps1`, run with
Windows PowerShell; nothing is installed) and matches them to tarkov.dev's item list.

- Tested on 48 real 1440p screenshots (1.3.5). Each is read at three zooms and the readings vote by position;
  rows that come back as junk (a line of "F-1" labels read as "uuuuuua") are cropped and read again enlarged.
  Tarkov's slashed zero reads as "Ø" and is handled.
- Only screens with the stash's "Sort table" button count. Skills, statistics and other screens are skipped.
  The tab bar, quick-use bar, equipment slot headings, stat numbers, money stacks (counts too small to read
  reliably) and the titles of open windows are ignored.
- Containers you renamed, and weapon builds, are matched by the short name on the icon, which can be wrong.
- "Read these screenshots again" on the Stash page re-reads the last scan after RaidDesk improves.
  `POST /api/stash/rescan?since=2026-12-18T16:00` re-reads every screenshot since then (stash and Tasks).
- It can't see whether an item is found in raid. Quick wins say so when a quest needs found-in-raid items.
- Overlapping screenshots: shots taken within 5 minutes are compared, and rows seen in the previous shot are
  only counted once. It needs at least two matching items in the overlap, so scrolling about half a screen is safest.
- After a raid, screenshot only the part that changed. A shot taken later is lined up with the earlier shots of the
  same spot (same items in the same columns, scrolled or not): items still there are kept, items gone from spots it
  shows are taken off, new ones are added, and the rest of the stash is left alone. It only takes items off when at
  least 3 items line up and most of the earlier ones are still there; otherwise it only adds. Six or more later
  shots in a row that cover most of the stash become a fresh scan instead.
- Items inside containers: open each case (double-click) so its window is on screen, open several at once,
  then press the screenshot key. Windows left open between shots are counted once.
- Locked items (lock icon on the Stash page) are kept by count: lock 2 of 5 and only 3 are offered for selling or hand-ins.
- "Any of these" hand-ins (e.g. any medical item) only count spare copies, cheapest first. Copies another
  quest or Hideout level asks for by name are kept for that, so a LEDX is never suggested for "any medical item".
- Two quests asking for the same item both count the same copies. Hand-in cards say what they'd use.

## Safety and privacy

- Reads log files (read-only, shared so the game is never blocked) and your screenshots. Never moves, changes or deletes them.
- Never touches the game process: no memory reading, no input, no hooks, no overlay, no admin rights.
- Network: public game data from json.tarkov.dev, item and map pictures from assets.tarkov.dev, and tarkov.dev's map
  list from raw.githubusercontent.com. No account, nothing about you is sent.
- The text reader runs `powershell.exe -ExecutionPolicy Bypass -File Tools\ocr.ps1` for that one script only.
- The page is served on 127.0.0.1 only, so nothing outside this PC can reach it.

## Your data

`..\data\` (next to this `app` folder):

- `progress.json`: your progress per mode. Back this up if you care about it.
- `stash.json`: the last stash scan per mode.
- `settings.json`: options, including `gameFolder` / `screenshotsFolder` overrides.
- `logstate.json`: how far each log file has been read, so a restart doesn't re-apply old events.
- `cache\`: downloaded game data. Safe to delete.

`..\log-copies\` holds copies of game logs taken for checking the log format. The originals are never edited.

## After a game patch

1. Game data updates by itself from tarkov.dev (usually within a day of a patch).
2. If quests stop updating, check Profile → Activity for "Log reading problem" and look at a fresh log in
   `Logs\log_*\`. The markers RaidDesk looks for are all in `RaidDesk\Logs\LogParser.cs`.
   The tools in `..\upstream\` show how other projects parse the same logs.
3. After changing code: `dotnet test` (tests are in `RaidDesk.Tests`), then restart RaidDesk.

## Layout

```
RaidDesk\
  Program.cs                 web server and API
  Core.cs                    paths, settings, mode names, safe JSON file writes
  GameData\                  tarkov.dev download, cache and parsing
  Logs\LogParser.cs          what each log line means (quests, rewards, raids)
  Logs\LogFileTail.cs        follows a growing log file safely
  Logs\LogWatcher.cs         finds the logs and turns events into progress
  Logs\ScreenshotWatcher.cs  position (in raid) or stash scan (in menus) from screenshots
  Logs\ArenaWatcher.cs       Arena's lifecycle log: matches, map, mode, deaths (Live\ArenaStore.cs keeps them)
  Planning\ArenaQuests.cs    EFT quests done in Arena, which modes count, progress from matches
  Stash\                     text reading, item-name matching and the saved stash scan
  Stash\TaskScreen.cs        reads the Tasks tab: quest rows, statuses, progress bars, objective counts, story chapters
  Tools\ocr.ps1              Windows text recognition helper
  Live\                      live raid state, progress store, page notifications
  Planning\Planner.cs        quests, level floors, raid grouping, items, Hideout, quick wins, money
  Planning\Choices.cs        quests that fail each other, and what each side opens or closes
  Planning\Story.cs          storyline chapters, endings and items from GameData\story.json
  GameData\MapArtService.cs  tarkov.dev map pictures and floors (download, cache, floor cut-outs)
  GameData\story.json        storyline data, hand-written from the wiki; edit it after a story patch
  wwwroot\                   the page (plain HTML/CSS/JS, no build step)
RaidDesk.Tests\              unit tests for logs, rewards, stash matching and planning
```

Parts of the log handling follow TarkovMonitor and TarkovTracker (GPL-3.0), so treat this as GPL-3.0.

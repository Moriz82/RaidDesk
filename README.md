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

| Page | What it's for |
|---|---|
| Raid | Which map to do next and the 3 to 6 quests that fit together there, with what to take split into what's missing and what's in your stash. "Open map" shows tarkov.dev's drawn map with floors: objective spots, extracts, transits, mines and snipers, and a route with numbered stops ending at an extract you can use. It opens by itself when a raid loads, and a recap comes up when the raid ends |
| Quests | Every quest by map or trader, almost finished ones first. Pick one for what to do, what to take, its rewards, your progress, and buttons to correct its status |
| Stash | **Keep**: everything your quests, Hideout, story, wishlist and locks need. **Hand in**, **Build** (Hideout levels) and **Sell**: what your stash is good for right now. **All items**: the scan itself, corrections and locks |
| Progress | **Overview**: Kappa, traders and loyalty levels, raids, activity, Arena. **Story**: your ending, chapters and decisions. **Quest choices**: quests that fail each other. **Settings**: level, faction, options |

The search box at the top (press `/`) finds any quest, item or key.

## What's automatic

| From | What |
|---|---|
| Game logs (`C:\Battlestate Games\Escape from Tarkov\Logs`) | Quests you accept, hand in or fail; reward items waiting in trader messages; PvP / PvE / Seasonal; raid loading, start, end and map; flea sales |
| Quests you've accepted | A minimum for your level and trader levels (a level-22 quest means you're at least 22) |
| Tarkov's screenshot key in a raid (set in game: Settings, Controls, Screenshot; RaidDesk reads which key from `Control.ini`) | Your position and facing on the map, from the file name. Taken standing on an objective's spot, it also ticks that objective (see "Screenshot on the spot") |
| Screenshot key in menus | A stash scan: open your stash or character screen and press it; scroll and press again. Shots within 5 minutes add up to one scan. Later shots only update the spots they show (see below) |
| Screenshot key on the character screen's Tasks tab | Which quests are running (each row's name and "active!"), story chapters from the Story tab, each quest's Progress bar as a percent, and for the quest that's open its objective counts like "0/3" and which objectives are ticked |
| Arena's logs (`C:\Battlestate Games\Escape from Tarkov Arena\Logs`, the `lifecycle` file only, read-only) | Each Arena match: map, mode, start, end, deaths, and whether you left early. Wins and kills aren't in Arena's logs |
| json.tarkov.dev | Quests, traders, Hideout, items, prices and maps, refreshed every 30 minutes |
| tarkov.dev map pictures (github + assets.tarkov.dev) | The drawn maps and their floors, downloaded once and kept in `data\cache\mapart` |
| Escape from Tarkov Wiki (escapefromtarkov.fandom.com) | A quest's trader dialogue and guide photos, fetched the first time you hover that quest and kept for a week in `data\cache\wiki` |
| SPT's copy of the game's location data (raw.githubusercontent.com/sp-tarkov) | Which spawn side can use which extract, per map, kept for a week in `data\cache\spt` |

## What's manual

- Your exact level and faction. The game doesn't log your level; until you type it, RaidDesk uses the minimum
  your quests prove. Once typed, your level wins (tarkov.dev's quest levels are sometimes wrong).
- Hideout levels (Stash, Build). Trader levels above what your quests prove.
- Story decisions (Progress, Story). The game doesn't log them; chapters come from Tasks-tab screenshots.
- Finished objectives: the game logs when a quest starts and when it's done, but not objective progress in between.
  Tasks-tab screenshots give each quest's percent (its Progress bar, measured in pixels: the percent label itself
  reads unreliably), and for the open quest counts like "0/3" and the ticks after finished objectives (found by
  their blue colour), which mark those objectives done so they drop off the map and the route.
  Quests that share a name ("New Beginning" is four) are told apart by which one the logs say is running.
  Re-reading an old screenshot only moves progress forward and never undoes what the logs recorded after it.
  `POST /api/tasks/reread?since=2026-12-18T00:00` re-reads Tasks screenshots since then (stash ones are skipped).
- Corrections: quest status on the Quests page, item counts under Stash, All items.

## Raid plan

RaidDesk suggests quests for each map (`Planning\RaidPlanner.cs`, `GET /api/raidplan?goal=quick|kappa|story`): it prefers
quests you can finish in one raid, that are nearly done, close together, open later quests, and whose keys you have.
"Most quests quickly", "Kappa" and "Story ending" change what counts most.

Add or remove quests on the Raid page or on the map's cards; it's one plan per map and mode, kept in the browser
(`localStorage` `rd.plan`). Until you change it, it follows the suggestion; "Back to the suggestion" undoes your changes.

When a raid loads, the plan is fixed for that raid. When it ends, the recap lists those quests: tick what you did, or
mark a quest failed. Nothing is marked unless you click it. If the page was closed during the raid, it asks first and
uses your current plan.

## Quest cards and spot photos

- Hover a quest name (Raid, map cards and route steps) for a card laid out like the game's Tasks tab:
  picture, the trader's words, starting gear, objectives with progress, keys, and rewards.
- Hovering a quest card or a route step lights up its spots on the map and dims the rest.
- Hover a spot on the map for a panel: which stop of the route it is, how far from you, what to do there, what to
  bring or pick up, keys for the map, and the wiki guide's photo of the spot with its caption.
- Click a spot (or the "Next" box's photo) to see that spot's photos big: arrows or ← → to page through, Esc or a
  click outside to close, and "All N quest photos" for the rest of the quest's.
- In a raid, the "Next" box on the map also shows the next stop's photo.
- Photos are matched to objectives from their captions: numbered ones ("Camera 2: ...") to "the second camera", the
  guide's section for the objective's map, shared words, or the whole guide when the quest has one place to go.
- Each spot of an objective then gets its own photos: captions naming a place ("Warehouse 17", "the boiler
  building") are tied to where that place is on the map (map labels, extracts, locked doors by key name, switches),
  and spots get the photos of the place they're nearest to (within 75 m). In a building with several floors,
  captions saying "second floor" go to the spot at that height. A caption naming a place carries on to the
  pictures after it in the same section.
- When no photo is labelled for a spot the panel says so and shows the quest's photos instead. A quest item that can
  be at one of several places in one room (numbered "1: ... 2: ...") shows all of them in order on every spot,
  since nothing says which number is which spot.

## Hand-checked quest notes

Every quest you haven't finished was read against its wiki page. `RaidDesk\GameData\quest-notes.json` holds the result
per quest id:

- `howTo`: a few short steps, shown on the quest card as "How to do it".
- `warnings`: what tarkov.dev's data doesn't say ("only Reserve counts", "PMC kills outside the marked areas don't
  count"). Ones that say "fail" are shown up front; the rest are "tips from the wiki", one click away.
- `hide`: objectives (`"objectiveId"`) or one map's spots (`"objectiveId@Customs"`) the map should never send you to.
- `photos`: which wiki photos show each spot (`"objectiveId:spot"`, or `"objectiveId:spot@Map"` for one map's spot
  number), as `"#n"` (nth photo, from 0) or a piece of the caption. `[]` means none of them shows it.
- `bring`: replaces the worked-out "take with you" list (`item` is an item id, name or short name; `count`, `label`,
  `map` and `why` are optional), for quests where the data is wrong or silent (flares to carry through transits).
- `keys`: keys the data doesn't list (same fields).
- `conditionsOff`: objective ids whose generated condition line is wrong and shouldn't show.

Edit it by hand and restart. The game data's own fail rules are shown too, e.g. Hot Wheels: its hidden helper
objective put spots on the Customs trucks where marking fails the quest. Those spots are dropped, and the Customs
trucks are drawn as red ✕ "don't do it here" marks instead.

"Take with you" (Raid page, map rail and each quest card) lists what the ticked quests need for that map: items to
plant, mark or use (one tile per item, counts added up), keys, gear to wear or not wear, weapon, time of day,
distance, body part, and what fails each quest. `GET /api/setup?tasks=a,b&map=` returns it.

## Screenshot on the spot

A screenshot in a raid taken standing on an objective's spot (within 3 m across and 2.5 m up or down) ticks that
objective (a go-to zone counts anywhere inside it, like in game): visit, mark, plant, find-a-quest-item and use-item objectives of quests you're running. Being near isn't
enough, so one screenshot never clears everything around you. An objective with several spots counts each spot once.
When two quests' spots are about as close, a box asks which one you did. Otherwise a box says what was ticked, with
Undo. Only quests you're running count; hidden objectives never do.

## Item check (Shift + click)

In Tarkov, hold Shift and click an item (stash, trader, container, flea). RaidDesk grabs a small piece of the screen
around the mouse, reads it with Windows' text recognition and works out the item from its name (the hover tooltip)
or its short-name label in the top-right corner, using the item's size in squares. A pop-up on this page says
what to do with it: **Keep** (and for what: quest, Hideout level, story, wishlist, locked), **Keep for later**,
**Spare** (you have more than everything needs), **Sell** (flea or trader, whichever pays clearly better, with the
price per slot), or **Not needed**. It takes about half a second and closes by itself.

- Only works when Tarkov is the window in front, and Tarkov has to run borderless or windowed (a fullscreen game
  can't be captured).
- It listens for the mouse with a low-level Windows mouse hook (the same kind RatScanner uses): it only sees
  clicks, never changes them, and does nothing unless Shift is held over Tarkov. Turn it off under Progress, Settings.
- On 180 test clicks on real stash screenshots it named 178 right; the misses were next to a panel edge or a
  tooltip already on screen.
- `GET /api/items/needed`, `GET /api/items/{id}/report`, `GET /api/itemchecks`, `POST /api/wishlist/{id}`.

## Spawn side and extracts

On most maps the extracts you can use depend on where you spawned. RaidDesk takes your first screenshot in a raid
(within 15 minutes of loading) as your spawn, finds which spawn zone it's in from the 5 nearest PMC spawn points,
and then:

- draws the extracts open to you bigger with a light ring, and greys out the ones for the other side;
- lists the extracts in the map's side panel open ones first, then "not sure", then "not from your spawn";
- ends the route at the nearest open extract; if you picked one you can't use, it says so and picks another;
- shows a "Spawn" marker and, in the Next box, your side and how many extracts are open.

So press the screenshot key once right after you spawn. Out of a raid, "Set start on map" does the same for planning.
The spawn-zone data is SPT's copy of the game's location files (github.com/sp-tarkov), which can lag the live patch:
extracts it doesn't list show as "not sure", never as closed. `GET /api/map/{id}/sides` returns it.
- Wiki text and photos are the Escape from Tarkov Wiki's (Fandom), CC BY-SA. `GET /api/wiki/task/{id}` returns them;
  `GET /api/tasks/{id}/card` returns the card's data.

## Arena

Ref's `[PVP ZONE]` quests in EFT (Arena Business, Professional Fitness, To Great Heights!, Hold the Lead,
Against the Conscience - Part 2) are done by playing Arena. RaidDesk reads Arena's own logs the same way it reads
EFT's, and while Arena is open the Raid page shows:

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
- "Read these screenshots again" under Stash, All items re-reads the last scan after RaidDesk improves.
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
- Locked items (lock icon under Stash) are kept by count: lock 2 of 5 and only 3 are offered for selling or hand-ins.
- "Any of these" hand-ins (e.g. any medical item) only count spare copies, cheapest first. Copies another
  quest or Hideout level asks for by name are kept for that, so a LEDX is never suggested for "any medical item".
- Two quests asking for the same item both count the same copies. Hand-in cards say what they'd use.

## Safety and privacy

- Reads log files (read-only, shared so the game is never blocked) and your screenshots. Never moves, changes or deletes them.
- Never touches the game process: no memory reading, no input, no overlay, no admin rights. The item check uses a
  Windows mouse hook that only watches for Shift + click while Tarkov is in front, and copies that bit of the screen.
- Network: public game data from json.tarkov.dev, item and map pictures from assets.tarkov.dev, tarkov.dev's map
  list and SPT's spawn and extract data (sp-tarkov) from raw.githubusercontent.com, and quest pages and photos from the wiki (escapefromtarkov.fandom.com,
  static.wikia.nocookie.net; only that image host is ever fetched). No account, nothing about you is sent.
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
2. If quests stop updating, check Progress → Activity for "Log reading problem" and look at a fresh log in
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
  Planning\RaidPlanner.cs    which quests fit together in one raid, per map and goal
  Planning\Choices.cs        quests that fail each other, and what each side opens or closes
  Planning\Story.cs          storyline chapters, endings and items from GameData\story.json
  GameData\MapArtService.cs  tarkov.dev map pictures and floors (download, cache, floor cut-outs)
  GameData\WikiService.cs    wiki quest pages: dialogue, guide photos, which photo shows which objective and spot
  GameData\SpawnSides.cs     spawn zones and which extracts each can use (SPT's location data)
  GameData\story.json        storyline data, hand-written from the wiki; edit it after a story patch
  GameData\quest-notes.json  hand-checked how-to, warnings, hidden spots and photo picks per quest (see above)
  Planning\QuestGuide.cs     what to take for a quest, its conditions, and what fails it, in plain words
  Planning\SpotCheck.cs      which objective a screenshot taken on its spot ticks
  Planning\ItemReport.cs     what an item is worth and what needs it, with a one-line verdict
  Live\ItemCheckService.cs   Shift + click: mouse hook, screen grab, text reading
  Stash\ItemLocator.cs       which item is under the mouse, from labels and item sizes
  wwwroot\                   the page (plain HTML/CSS/JS, no build step). app.js: navigation and shared helpers; raid.js, quests.js,
                             stash.js (with items.js, hideout.js) and progress.js (with story.js): the four pages; map.js and
                             maplabels.js: the map; taskcard.js: the quest card; search.js: the search box; pages.css: page layout
RaidDesk.Tests\              unit tests for logs, rewards, stash matching, planning, quest notes and spot ticks
```

Parts of the log handling follow TarkovMonitor and TarkovTracker (GPL-3.0), so treat this as GPL-3.0.
